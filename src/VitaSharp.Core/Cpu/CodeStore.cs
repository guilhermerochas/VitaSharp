using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.Arm;
using System.Text;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using XxHash64 = System.IO.Hashing.XxHash64; // the whole namespace has a Crc32 too

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The translated ARM64 code of a process's modules, kept between sessions (<see cref="EnvVars.JitCodeStore"/>), as
/// Ryujinx's PPTC and RPCS3's PPU cache keep theirs: a block an earlier session translated is read, checked and given this
/// process's addresses (<see cref="CodeRelocation"/>) instead of being translated again. <see cref="CodeCache"/> goes on
/// saying which blocks to prepare and in which order; this says what their code is.
/// <para>
/// Nothing runs unchecked. A file is for one build of the emulator, one processor, one set of options and one module image
/// at one address (<see cref="CodeStoreFile"/>). A block is used only when the guest code it was made from, its own and the
/// code of the following blocks its translation read, is in memory now. Anything else is translated as without a store.
/// The installed code is an ordinary block: rewriting its guest code, or the code it depends on, drops it.
/// </para>
/// <para>
/// The folder must be the app's own: another app that could write there could choose what this process runs, and a hash does
/// not prevent that.
/// </para>
/// </summary>
public sealed class CodeStore : IDisposable
{
    /// <summary>The most one module's file holds: the blocks this session ran go in first.</summary>
    public const long MaxFileBytes = 96L << 20;

    /// <summary>The most the folder holds: the files used longest ago go first.</summary>
    public const long MaxFolderBytes = 256L << 20;

    /// <summary>The most one session keeps in its temporary file.</summary>
    private const long MaxJournalBytes = 256L << 20;

    /// <summary>A file is written again while the game runs only for this many new blocks, or a 20th of what it has.</summary>
    private const int MinNewBlocks = 256;

    /// <summary>On with <see cref="EnvVars.JitCodeStore"/>=1 (tests may change it).</summary>
    public static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.JitCodeStore)?.Trim() == "1";

    /// <summary>Why a block was translated although its module has a file.</summary>
    internal enum Refusal
    {
        NotKept,
        GuestCode,
        Dependency,
        Rewritten,
        Damaged,
        Count,
    }

    private static readonly long[] s_refused = new long[(int)Refusal.Count];
    private static readonly long[] s_files = new long[(int)CodeStoreFileState.Damaged + 1];
    private static long s_otherAddress, s_filesBytes;
    private static long s_installed, s_installedBytes, s_openTicks, s_readTicks, s_installTicks;
    private static long s_kept, s_keptBytes, s_changedMeanwhile, s_writtenBlocks, s_writtenBytes, s_writeTicks;

    /// <summary>A loaded module and its file.</summary>
    private sealed class StoredModule(LoadedModule module, ulong identity, string path, (uint Start, uint End)[] ranges)
    {
        public LoadedModule Module { get; } = module;
        public ulong Identity { get; } = identity;
        public string Path { get; } = path;

        private CodeStoreFile? _file;

        public CodeStoreFile? File
        {
            get => Volatile.Read(ref _file);
            set => Volatile.Write(ref _file, value);
        }

        public bool Contains(uint pc)
        {
            foreach ((uint start, uint end) in ranges)
            {
                if (pc >= start && pc < end)
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static readonly Lock s_leftoversLock = new();
    private static readonly HashSet<string> s_cleanedFolders = [];

    private readonly string _directory;
    private readonly BlockCache _code;
    private readonly Func<CodeStoreKey> _makeKey;
    private readonly Lock _lock = new();
    private readonly Lock _saveLock = new();
    private StoredModule[] _modules = []; // copied on write
    private CodeStoreKey? _key;
    private CodeStoreJournal? _journal;
    private volatile bool _disposed;

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static byte[]? t_record;

    /// <summary>Test point: the block's dependencies are registered and their guest code is about to be checked.</summary>
    internal Action<Block>? DependenciesRegistered { get; set; }

    /// <summary>Test point: the guest code was checked and the block's code is about to be placed.</summary>
    internal Action<Block>? GuestCodeChecked { get; set; }

    /// <param name="directory">Folder of the files, in the app's own storage.</param>
    /// <param name="code">The process's translation cache.</param>
    /// <param name="key">What the files are made by and for (tests); null: this process's.</param>
    public CodeStore(string directory, BlockCache code, CodeStoreKey? key = null)
    {
        _directory = directory;
        _code = code;
        _makeKey = key is { } given ? () => given : static () => KeyOf(NativeRuntime.Instance.Arm64Stubs);
        DeleteLeftovers(directory);
    }

    /// <summary>The store of a process, or null: switched off, no folder, or a host whose code is not kept.</summary>
    public static CodeStore? Create(string? directory, BlockCache code) =>
        Enabled && directory != null && BuildIdentity() != 0 && NativeArm64Compiler.Instance.IsSupported
            ? new CodeStore(directory, code)
            : null;

    /// <summary>The store that has or takes <paramref name="block"/>'s code; null: none, or something is on that changes
    /// the code and that a file does not name (the verifier, probes), or the block is a short-vector expansion.</summary>
    internal static CodeStore? For(Block block) =>
        block.Owner?.Store is { } store && !store._disposed && block.VectorFpscr == 0 && !NativeVerifier.Enabled && !Arm64Emitter.LogStores
        && CpuCore.Probes == null && !WriteWatch.Enabled
            ? store
            : null;

    // ------------------------------------------------------------------ what the code depends on

    /// <summary>The build of the emulator: the identity the compiler gives this assembly changes with any of its code, so
    /// no number has to be changed by hand with the translator. 0: unknown.</summary>
    private static ulong BuildIdentity()
    {
        Guid build = typeof(CodeStore).Module.ModuleVersionId;
        return build == Guid.Empty ? 0 : XxHash64.HashToUInt64(build.ToByteArray()) | 1;
    }

    /// <summary>The key of the files this process can use with code for <paramref name="stubs"/>.</summary>
    internal static CodeStoreKey KeyOf(Arm64Emitter.Runtime stubs) => new(BuildIdentity(), HashOf(ProcessorText()), HashOf(OptionsText(stubs)));

    private static ulong HashOf(string text) => XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(text));

    private static string ProcessorText() =>
        $"{RuntimeInformation.ProcessArchitecture}|{RuntimeInformation.OSArchitecture}|page {Environment.SystemPageSize}|simd {AdvSimd.Arm64.IsSupported}|aes {Aes.Arm64.IsSupported}"
        + $"|crc {Crc32.Arm64.IsSupported}|dp {Dp.Arm64.IsSupported}|rdm {Rdm.Arm64.IsSupported}|sha1 {Sha1.Arm64.IsSupported}|sha256 {Sha256.Arm64.IsSupported}";

    private static string OptionsText(Arm64Emitter.Runtime stubs) =>
        $"{(ulong)Arm64Emitter.Opts:x}|{Arm64Emitter.MaxTempRegisters}|{stubs.PinnedCounters}|{stubs.PatchLinks}|{stubs.NoBlockCounts}|{stubs.TwoWayDispatch}"
        + $"|{stubs.StaticRegs}|{stubs.NativeFlags}|{stubs.DispatchTable != 0}|{stubs.CodeBase != 0}|{NativeRuntime.NoLink}|{NativeArm64Compiler.WideVfp}|{NativeArm64Compiler.HleCallouts}"
        + $"|{ArmFrontend.InlineVmsr}|{DirtyPages.Enabled}|{Environment.GetEnvironmentVariable(EnvVars.NativeNoinline)}"
        + $"|{Environment.GetEnvironmentVariable(EnvVars.NativeVcvtFixed)}|{Environment.GetEnvironmentVariable(EnvVars.DataAbortFaults)}";

    /// <summary>What can change while the process runs and changes the code: how data aborts are found (bits 0-1: not at
    /// all, a guard per access, host faults) and whether the guest space wraps at its top (bit 2).</summary>
    internal static byte ModeOf(BlockCache cache)
    {
        int aborts = 0;
        if (cache.DataAbortGuards)
        {
            aborts = HostFaultAborts.Arm64FaultExits && cache.HostFaultAborts ? 2 : 1;
        }

        return (byte)(aborts | (GuestMemory.TopWraps ? 4 : 0));
    }

    private static ulong KeyOf(uint start, bool thumb, byte mode) => ((ulong)mode << 32) | start | (thumb ? 1u : 0u);

    // ------------------------------------------------------------------ modules

    private static ulong IdentityOf(LoadedModule module)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{module.ImageHash:x16}");
        foreach (KeyValuePair<int, SegmentInfo> segment in module.Segments.OrderBy(static segment => segment.Key))
        {
            text.Append(CultureInfo.InvariantCulture, $"|{segment.Key}:{segment.Value.Address:x8}+{segment.Value.Size:x}");
        }

        return HashOf(text.ToString());
    }

    /// <summary>A module was loaded or a code region placed: its file is opened. The same image at another address has a
    /// file of its own, since the code has the guest's addresses in it.</summary>
    public void Open(LoadedModule module)
    {
        long began = Stopwatch.GetTimestamp();
        ulong identity = IdentityOf(module);
        var ranges = new List<(uint Start, uint End)>(module.Segments.Count);
        foreach (SegmentInfo segment in module.Segments.Values)
        {
            ranges.Add((segment.Address, segment.Address + segment.Size));
        }

        string path = Path.Combine(_directory, $"{module.ImageHash:x16}-{identity:x16}{CodeStoreFile.Extension}");
        var stored = new StoredModule(module, identity, path, [.. ranges]);
        OpenFile(stored, count: true);
        lock (_lock)
        {
            Volatile.Write(ref _modules, [.. _modules, stored]);
        }

        Interlocked.Add(ref s_openTicks, Stopwatch.GetTimestamp() - began);
    }

    private CodeStoreKey Key
    {
        get
        {
            lock (_lock)
            {
                return _key ??= _makeKey();
            }
        }
    }

    private void OpenFile(StoredModule stored, bool count)
    {
        CodeStoreFile? file = CodeStoreFile.Open(stored.Path, Key, stored.Identity, out CodeStoreFileState state);
        stored.File = file;
        if (!count)
        {
            return;
        }

        Interlocked.Increment(ref s_files[(int)state]);
        if (file != null)
        {
            Interlocked.Add(ref s_filesBytes, file.Length);
            MarkUsed(stored.Path);
        }
        else if (state == CodeStoreFileState.Missing)
        {
            if (Directory.Exists(_directory) && Directory.EnumerateFiles(_directory, $"{stored.Module.ImageHash:x16}-*{CodeStoreFile.Extension}").Any())
            {
                Interlocked.Increment(ref s_otherAddress);
            }
        }
        else
        {
            Log.Info($"Code store: the file of {stored.Module.ImageHash:x16} is not used ({state}): its code is translated again");
        }
    }

    /// <summary>The time of the file's last use, for <see cref="LimitFolder"/>.</summary>
    private static void MarkUsed(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // only the order in which old files go
        }
    }

    /// <summary>A module is unloaded: what it ran is written first.</summary>
    public void Close(LoadedModule module)
    {
        lock (_saveLock)
        {
            StoredModule? stored = Array.Find(Volatile.Read(ref _modules), candidate => candidate.Module == module);
            if (stored == null || _disposed)
            {
                return;
            }

            SaveModule(stored, RanBlocks(), final: true);
            lock (_lock)
            {
                Volatile.Write(ref _modules, Array.FindAll(_modules, candidate => candidate != stored));
            }

            stored.File?.Dispose();
            stored.File = null;
        }
    }

    private StoredModule? ModuleOf(uint pc)
    {
        foreach (StoredModule module in Volatile.Read(ref _modules))
        {
            if (module.Contains(pc))
            {
                return module;
            }
        }

        return null;
    }

    // ------------------------------------------------------------------ installing

    /// <summary>
    /// Reads <paramref name="block"/>'s code into <paramref name="code"/> when a file has it and the guest code it was made
    /// from is in memory now. The block's dependencies are registered before they are checked: a rewrite that comes
    /// after the check finds the block and drops it, one that comes before it is seen by the check.
    /// </summary>
    internal bool TryRead(Block block, StoredCode code)
    {
        if (ModuleOf(block.Start)?.File is not { } file)
        {
            return false; // no file: nothing is refused
        }

        byte mode = ModeOf(_code);
        long began = Stopwatch.GetTimestamp();
        byte[] buffer = t_record ?? [];
        CodeStoreRead read = file.Read(KeyOf(block.Start, block.Thumb, mode), ref buffer, out int length);
        t_record = buffer;
        bool whole = read == CodeStoreRead.Found && code.Read(buffer.AsSpan(0, length))
            && code.Start == block.Start && code.Thumb == block.Thumb && code.Mode == mode;
        Interlocked.Add(ref s_readTicks, Stopwatch.GetTimestamp() - began);
        if (!whole)
        {
            return Refuse(read == CodeStoreRead.Missing ? Refusal.NotKept : Refusal.Damaged);
        }

        if (code.End != block.End || code.Instructions != block._instructionCount || code.Fingerprint != block._encodingFingerprint)
        {
            return Refuse(Refusal.GuestCode);
        }

        block.SetDependencies(RangesOf(code.Dependencies));
        DependenciesRegistered?.Invoke(block);
        if (!DependenciesUnchanged(code.Dependencies, decodeInCache: true))
        {
            return Refuse(Refusal.Dependency);
        }

        if (block.Invalidated || ModeOf(_code) != mode)
        {
            return Refuse(Refusal.Rewritten);
        }

        GuestCodeChecked?.Invoke(block);
        return true;
    }

    /// <summary>Counts a block that is translated after all; always false.</summary>
    internal static bool Refuse(Refusal reason)
    {
        Interlocked.Increment(ref s_refused[(int)reason]);
        return false;
    }

    internal static void CountInstalled(int bytes, long ticks)
    {
        Interlocked.Increment(ref s_installed);
        Interlocked.Add(ref s_installedBytes, bytes);
        Interlocked.Add(ref s_installTicks, ticks);
    }

    private static uint[]? RangesOf(List<CodeDependency> dependencies)
    {
        if (dependencies.Count == 0)
        {
            return null;
        }

        uint[] ranges = new uint[dependencies.Count * 2];
        for (int i = 0; i < dependencies.Count; i++)
        {
            ranges[i * 2] = dependencies[i].Start;
            ranges[(i * 2) + 1] = dependencies[i].End;
        }

        return ranges;
    }

    /// <summary>Whether the guest code of <paramref name="dependencies"/> in memory is what they were made from.</summary>
    /// <param name="dependencies">The code to compare.</param>
    /// <param name="decodeInCache">Also put their blocks in the cache, as the translation does: a save state load keeps a
    /// block only when the blocks it depends on are there (<see cref="BlockCache.Revalidate"/>).</param>
    private bool DependenciesUnchanged(List<CodeDependency> dependencies, bool decodeInCache)
    {
        if (dependencies.Count == 0)
        {
            return true;
        }

        try
        {
            using AddressSpace.Activation activation = AddressSpace.Use(_code.Space ?? AddressSpace.Current);
            foreach (CodeDependency dependency in dependencies)
            {
                // from the memory, not from the block in the cache: that one can be from before a rewrite whose
                // invalidation already passed, and be about to leave the cache (BlockCache.Get)
                if (BlockBuilder.FingerprintOf(BlockBuilder.Decode(dependency.Start, dependency.Thumb, 0)) != dependency.Fingerprint)
                {
                    return false;
                }

                if (decodeInCache)
                {
                    _code.Get(dependency.Start, dependency.Thumb);
                }
            }

            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false; // whatever the guest has there now, the block is translated
        }
    }

    // ------------------------------------------------------------------ keeping

    /// <summary>
    /// Keeps a block that was just translated. Not when guest code changed since <paramref name="codeChanges"/> (the
    /// process's <see cref="BlockCache.Invalidations"/> before the translation) or memory no longer has what the
    /// translation read: the record would pair the old code with the new one's fingerprint.
    /// </summary>
    internal void Keep(Block block, StoredCode code, long codeChanges)
    {
        int bytes = code.RecordBytes;
        if (bytes == 0 || bytes > CodeStoreFile.MaxRecordBytes || ModuleOf(block.Start) == null)
        {
            return; // code outside the modules and the code regions has no file
        }

        if (BlockBuilder.FingerprintOf(block.Insts) != block._encodingFingerprint || !DependenciesUnchanged(code.Dependencies, decodeInCache: false)
            || block.Invalidated || _code.Invalidations != codeChanges || ModeOf(_code) != code.Mode)
        {
            Interlocked.Increment(ref s_changedMeanwhile);
            return;
        }

        byte[] buffer = t_record ?? [];
        if (buffer.Length < bytes)
        {
            buffer = new byte[Math.Max(bytes, 4096)];
            t_record = buffer;
        }

        Span<byte> record = buffer.AsSpan(0, bytes);
        code.Write(record);
        if (JournalOrNull()?.Add(KeyOf(block.Start, block.Thumb, code.Mode), record) == true)
        {
            Interlocked.Increment(ref s_kept);
            Interlocked.Add(ref s_keptBytes, bytes);
        }
    }

    private CodeStoreJournal? JournalOrNull()
    {
        if (Volatile.Read(ref _journal) is { } journal)
        {
            return journal;
        }

        lock (_lock)
        {
            if (_journal == null && !_disposed)
            {
                try
                {
                    Volatile.Write(ref _journal, new CodeStoreJournal(_directory, MaxJournalBytes));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.WarnOnce("code-store-journal", $"Code store: not used in this session: {e.GetType().Name}");
                    _disposed = true;
                }
            }

            return _journal;
        }
    }

    // ------------------------------------------------------------------ writing the files

    /// <summary>The guest addresses (bit 0: Thumb) of the blocks the process ran: what a file keeps. Most of the blocks
    /// translated ahead never run.</summary>
    private HashSet<uint> RanBlocks()
    {
        var ran = new HashSet<uint>();
        foreach (Block block in _code.LiveBlocks)
        {
            if (!block.Invalidated && (block.JitState == 2 || (block.FirstRan != 0 && block.JitState != 3)))
            {
                ran.Add(block.Start | (block.Thumb ? 1u : 0u));
            }
        }

        return ran;
    }

    /// <summary>Writes the files of the modules with enough new blocks; with <paramref name="final"/>, with any. On the
    /// caller's thread: the code cache's timer, or the end of the process.</summary>
    public void Save(bool final)
    {
        lock (_saveLock)
        {
            if (_disposed)
            {
                return;
            }

            HashSet<uint> ran = RanBlocks();
            foreach (StoredModule module in Volatile.Read(ref _modules))
            {
                SaveModule(module, ran, final);
            }
        }
    }

    private void SaveModule(StoredModule module, HashSet<uint> ran, bool final)
    {
        if (Volatile.Read(ref _journal) is not { } journal)
        {
            return; // nothing was translated
        }

        var added = new List<KeyValuePair<ulong, CodeStoreJournal.Entry>>();
        foreach (KeyValuePair<ulong, CodeStoreJournal.Entry> record in journal.Snapshot())
        {
            uint address = (uint)record.Key;
            if (ran.Contains(address) && module.Contains(address & ~1u))
            {
                added.Add(record);
            }
        }

        CodeStoreFile? old = module.File;
        if (added.Count == 0 || (!final && added.Count < Math.Max(MinNewBlocks, (old?.Count ?? 0) / 20)))
        {
            return;
        }

        long began = Stopwatch.GetTimestamp();
        try
        {
            using var writer = new CodeStoreFile.Writer(_directory, Key, module.Identity);
            var taken = new HashSet<ulong>(added.Count);
            byte[] buffer = new byte[16 * 1024];
            foreach (KeyValuePair<ulong, CodeStoreJournal.Entry> record in added)
            {
                if (Fits(writer, record.Value.Length) && journal.Read(record.Value, ref buffer))
                {
                    writer.Add(record.Key, buffer.AsSpan(0, record.Value.Length));
                }

                taken.Add(record.Key);
            }

            if (old != null)
            {
                CopyOld(old, writer, taken, ran, ranNow: true, ref buffer);
                CopyOld(old, writer, taken, ran, ranNow: false, ref buffer);
            }

            // closed first: Windows does not replace an open file. Blocks prepared meanwhile find no file
            module.File = null;
            old?.Dispose();
            try
            {
                writer.Commit(module.Path);
                journal.Forget(added);
                Interlocked.Add(ref s_writtenBlocks, writer.Count);
                Interlocked.Add(ref s_writtenBytes, writer.Length);
            }
            finally
            {
                OpenFile(module, count: false);
            }

            LimitFolder(_directory, MaxFolderBytes, module.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.WarnOnce("code-store-write", $"Code store: a file was not written: {e.GetType().Name}");
        }

        Interlocked.Add(ref s_writeTicks, Stopwatch.GetTimestamp() - began);
    }

    private static bool Fits(CodeStoreFile.Writer writer, int length) => writer.Length + length + 64 <= MaxFileBytes;

    /// <summary>Copies the old file's blocks that ran in this session, or the ones that did not.</summary>
    private static void CopyOld(CodeStoreFile old, CodeStoreFile.Writer writer, HashSet<ulong> taken, HashSet<uint> ran, bool ranNow, ref byte[] buffer)
    {
        foreach (ulong key in old.Keys)
        {
            if (taken.Contains(key) || ran.Contains((uint)key) != ranNow || !Fits(writer, old.LengthOf(key)))
            {
                continue;
            }

            if (old.Read(key, ref buffer, out int length) == CodeStoreRead.Found)
            {
                writer.Add(key, buffer.AsSpan(0, length)); // a damaged one is left out
            }
        }
    }

    /// <summary>Deletes the files used longest ago until the folder holds <paramref name="maxBytes"/>; never
    /// <paramref name="keep"/>.</summary>
    internal static void LimitFolder(string directory, long maxBytes, string keep)
    {
        FileInfo[] files = new DirectoryInfo(directory).GetFiles("*" + CodeStoreFile.Extension);
        Array.Sort(files, static (left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));
        long total = files.Sum(static file => file.Length);
        foreach (FileInfo file in files)
        {
            if (total <= maxBytes)
            {
                return;
            }

            if (file.Name == Path.GetFileName(keep))
            {
                continue;
            }

            long length = file.Length;
            try
            {
                file.Delete();
                total -= length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // another process has it open
            }
        }
    }

    /// <summary>Deletes what a process that ended in the middle of its work left in the folder: once per run, before this
    /// process writes there.</summary>
    private static void DeleteLeftovers(string directory)
    {
        lock (s_leftoversLock)
        {
            if (!s_cleanedFolders.Add(directory) || !Directory.Exists(directory))
            {
                return;
            }

            foreach (string path in Directory.GetFiles(directory))
            {
                if (path.EndsWith(CodeStoreFile.TemporaryExtension, StringComparison.Ordinal) || path.EndsWith(CodeStoreJournal.Extension, StringComparison.Ordinal))
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        // another process is using it
                    }
                }
            }
        }
    }

    /// <summary>The process ends: nothing more is read or kept. Blocks already installed stay as they are.</summary>
    public void Dispose()
    {
        lock (_saveLock)
        {
            CodeStoreJournal? journal;
            lock (_lock)
            {
                _disposed = true;
                journal = _journal;
                Volatile.Write(ref _journal, null);
            }

            journal?.Dispose();
            foreach (StoredModule module in Volatile.Read(ref _modules))
            {
                module.File?.Dispose();
                module.File = null;
            }
        }
    }

    // ------------------------------------------------------------------ log and F8 report

    /// <summary>Blocks installed from the files since the process started (tests).</summary>
    internal static long Installed => Interlocked.Read(ref s_installed);

    /// <summary>Blocks refused for <paramref name="reason"/> since the process started (tests).</summary>
    internal static long Refused(Refusal reason) => Interlocked.Read(ref s_refused[(int)reason]);

    /// <summary>The code store's part of the "CPU backend report" line (log and F8 report); empty with the key off.</summary>
    public static string Text()
    {
        if (!Enabled)
        {
            return "";
        }

        const double Mb = 1024 * 1024;
        double perMs = Stopwatch.Frequency / 1000.0;
        double installMs = Interlocked.Read(ref s_installTicks) / perMs;
        long otherFiles = s_files[(int)CodeStoreFileState.Module] + s_files[(int)CodeStoreFileState.Format];
        var text = new StringBuilder("; code store: ");
        text.Append(CultureInfo.InvariantCulture, $"{s_files[(int)CodeStoreFileState.Valid]} files used ({s_filesBytes / Mb:F1} MB, opened in {s_openTicks / perMs:F1} ms), ");
        text.Append(CultureInfo.InvariantCulture, $"not used: {s_files[(int)CodeStoreFileState.Missing]} missing ({s_otherAddress} of them modules at another address), ");
        text.Append(CultureInfo.InvariantCulture, $"{s_files[(int)CodeStoreFileState.Build]} another build, {s_files[(int)CodeStoreFileState.Processor]} another processor, ");
        text.Append(CultureInfo.InvariantCulture, $"{s_files[(int)CodeStoreFileState.Options]} other options, {otherFiles} another module or format, {s_files[(int)CodeStoreFileState.Damaged]} damaged; ");
        text.Append(CultureInfo.InvariantCulture, $"{s_installed} blocks installed ({s_installedBytes / Mb:F1} MB; {installMs:F1} ms, {installMs * 1000 / Math.Max(1, s_installed):F1} us each; ");
        text.Append(CultureInfo.InvariantCulture, $"reading, refused ones too, {s_readTicks / perMs:F1} ms); ");
        text.Append(CultureInfo.InvariantCulture, $"translated although there was a file: {s_refused[(int)Refusal.NotKept]} not in it, {s_refused[(int)Refusal.GuestCode]} other guest code, ");
        text.Append(CultureInfo.InvariantCulture, $"{s_refused[(int)Refusal.Dependency]} other code after them, {s_refused[(int)Refusal.Rewritten]} rewritten meanwhile, {s_refused[(int)Refusal.Damaged]} damaged; ");
        text.Append(CultureInfo.InvariantCulture, $"{s_kept} translated blocks kept ({s_keptBytes / Mb:F1} MB), {s_changedMeanwhile} not kept (guest code changed meanwhile); ");
        text.Append(CultureInfo.InvariantCulture, $"files written: {s_writtenBlocks} blocks, {s_writtenBytes / Mb:F1} MB, {s_writeTicks / perMs:F0} ms");
        return text.ToString();
    }
}
