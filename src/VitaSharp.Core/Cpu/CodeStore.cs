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
    /// <summary>The most one module's files hold: the blocks a session runs first go in first. On the phone a football
    /// game's files had 65 MB and one session translated 119 MB more; the rest of the folder is for the other titles.</summary>
    public const long MaxFileBytes = 192L << 20;

    /// <summary>The most the folder holds unless <see cref="EnvVars.JitCodeStoreMb"/> says otherwise: the files used longest
    /// ago go first. The phone's default is <see cref="PhoneMaxFolderBytes"/>.</summary>
    public const long MaxFolderBytes = 256L << 20;

    /// <summary>The phone's default: a football game's files have 119-124 MB, so <see cref="MaxFolderBytes"/> held two games
    /// of that size and the third one put the oldest out, whose next session translated everything again.</summary>
    public const long PhoneMaxFolderBytes = 1L << 30;

    /// <summary>The folder grows past <see cref="MaxFolderBytes"/> only while the storage keeps this much free.</summary>
    public const long MinFreeBytes = 2L << 30;

    /// <summary>The most one session keeps in its temporary file.</summary>
    private const long MaxJournalBytes = 256L << 20;

    /// <summary>A file is added while the game runs only for this many new blocks, or a 20th of what the module has.</summary>
    private const int MinNewBlocks = 256;

    /// <summary>The most one file written while the game runs holds; a save writes as many as it needs.</summary>
    private const long MaxRunningWriteBytes = 8L << 20;

    /// <summary>With this many files the end of the process joins a module's files in one.</summary>
    private const int MaxParts = 8;

    /// <summary>With this many files no more are added while the game runs.</summary>
    private const int MaxPartsWhileRunning = 24;

    /// <summary><see cref="EnvVars.JitCodeStore"/>, on by default on the phone only (tests may change it).</summary>
    public static bool Enabled { get; set; } = PhoneDefaults.On(EnvVars.JitCodeStore);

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
    private static long s_aheadBytes, s_aheadTicks;
    private static long s_kept, s_keptBytes, s_changedMeanwhile, s_writtenBlocks, s_writtenBytes, s_writeTicks, s_slowestWrite, s_writes;

    /// <summary>One file of a module: what one save wrote.</summary>
    private sealed record StoredPart(CodeStoreFile File, string Path);

    /// <summary>A loaded module and its files.</summary>
    private sealed class StoredModule(LoadedModule module, ulong identity, (uint Start, uint End)[] ranges)
    {
        public LoadedModule Module { get; } = module;
        public ulong Identity { get; } = identity;

        /// <summary>The number of the next file.</summary>
        public uint NextPart { get; set; }

        /// <summary>Files that cannot be used now (other options, damaged): deleted once there is a new one.</summary>
        public List<string> Unusable { get; } = [];

        private StoredPart[] _parts = [];

        /// <summary>The files, the newest first (copied on write).</summary>
        public StoredPart[] Parts
        {
            get => Volatile.Read(ref _parts);
            set => Volatile.Write(ref _parts, value);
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

    private static readonly long s_askedFolderBytes =
        FolderLimitFrom(Environment.GetEnvironmentVariable(EnvVars.JitCodeStoreMb), OperatingSystem.IsAndroid());
    private static string? s_folder; // the newest store's, for the report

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
    private long _lastSave; // the number of the newest save (under the save lock)
    private Task _readAhead = Task.CompletedTask;

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static byte[]? t_record;

    /// <summary>Test point: the block's dependencies are registered and their guest code is about to be checked.</summary>
    internal Action<Block>? DependenciesRegistered { get; set; }

    /// <summary>Test point: the guest code was checked and the block's code is about to be placed.</summary>
    internal Action<Block>? GuestCodeChecked { get; set; }

    /// <summary>Test point: a save wrote a file and holds no lock.</summary>
    internal Action? FileWritten { get; set; }

    /// <summary><see cref="MaxFileBytes"/> (tests: less).</summary>
    internal long MaxModuleBytes { get; set; } = MaxFileBytes;

    /// <param name="directory">Folder of the files, in the app's own storage.</param>
    /// <param name="code">The process's translation cache.</param>
    /// <param name="key">What the files are made by and for (tests); null: this process's.</param>
    public CodeStore(string directory, BlockCache code, CodeStoreKey? key = null)
    {
        _directory = directory;
        _code = code;
        _makeKey = key is { } given ? () => given : static () => KeyOf(NativeRuntime.Instance.Arm64Stubs);
        DeleteLeftovers(directory);
        Volatile.Write(ref s_folder, directory);
    }

    /// <summary>The folder's limit as asked for (tests: less).</summary>
    internal long AskedFolderBytes { get; set; } = s_askedFolderBytes;

    /// <summary><see cref="EnvVars.JitCodeStoreMb"/> in bytes; unset or not a number of MB from 1 on:
    /// <see cref="PhoneMaxFolderBytes"/> where <paramref name="phone"/>, else <see cref="MaxFolderBytes"/>.</summary>
    internal static long FolderLimitFrom(string? value, bool phone)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long megabytes) && megabytes is > 0 and <= 1 << 20)
        {
            return megabytes << 20;
        }

        return phone ? PhoneMaxFolderBytes : MaxFolderBytes;
    }

    /// <summary>The limit in force: <paramref name="asked"/>, but past <see cref="MaxFolderBytes"/> no more than what leaves
    /// <see cref="MinFreeBytes"/> free on a storage with <paramref name="freeBytes"/> free and a folder of
    /// <paramref name="folderBytes"/>.</summary>
    internal static long FolderLimit(long asked, long folderBytes, long freeBytes)
    {
        if (asked <= MaxFolderBytes)
        {
            return asked;
        }

        return Math.Clamp(folderBytes + Math.Min(freeBytes, long.MaxValue / 2) - MinFreeBytes, MaxFolderBytes, asked);
    }

    /// <summary>The store's files in <paramref name="directory"/>: how many, their bytes and the limit in force.</summary>
    private static (int Files, long Bytes, long Limit) Measure(string directory, long asked)
    {
        int count = 0;
        long bytes = 0;
        foreach (FileInfo file in new DirectoryInfo(directory).EnumerateFiles("*" + CodeStoreFile.Extension))
        {
            count++;
            bytes += file.Length;
        }

        long free = 0; // unknown: the folder does not grow past the old limit
        try
        {
            free = (long)Math.Min(HostDisk.Of(directory).Free, long.MaxValue);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.WarnOnce("code-store-space", $"Code store: the free space cannot be read: {e.GetType().Name}");
        }

        return (count, bytes, FolderLimit(asked, bytes, free));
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
        + $"|{stubs.StaticRegs}|{stubs.NativeFlags}|{stubs.DispatchTable != 0}|{stubs.CodeBase != 0}|{NativeRuntime.NoLink}|{NativeArm64Compiler.WideVfp}|{Arm64Emitter.GroupFaultMarks}|{NativeArm64Compiler.HleCallouts}"
        + $"|{ArmFrontend.InlineVmsr}|{DirtyPages.Enabled}|{Environment.GetEnvironmentVariable(EnvVars.NativeNoinline)}"
        + $"|{Environment.GetEnvironmentVariable(EnvVars.NativeVcvtFixed)}|{Environment.GetEnvironmentVariable(EnvVars.DataAbortFaults)}"
        // a block kept without a tier-up counter would never go to the next backend where there is one
        + $"|{NativeX64Compiler.TierUp}|{Jit.Chain.Contains(IlJitCompiler.Instance)}";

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

    /// <summary>A module was loaded or a code region placed: its files are opened. The same image at another address has
    /// files of its own, since the code has the guest's addresses in it.</summary>
    public void Open(LoadedModule module)
    {
        long began = Stopwatch.GetTimestamp();
        ulong identity = IdentityOf(module);
        var ranges = new List<(uint Start, uint End)>(module.Segments.Count);
        foreach (SegmentInfo segment in module.Segments.Values)
        {
            ranges.Add((segment.Address, segment.Address + segment.Size));
        }

        var stored = new StoredModule(module, identity, [.. ranges]);
        OpenFiles(stored);
        lock (_lock)
        {
            Volatile.Write(ref _modules, [.. _modules, stored]);
            if (stored.Parts is { Length: > 0 } parts)
            {
                _readAhead = _readAhead.ContinueWith(_ => ReadAhead(parts), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            }
        }

        Interlocked.Add(ref s_openTicks, Stopwatch.GetTimestamp() - began);
    }

    /// <summary>
    /// Reads a module's files from begin to end, the oldest first, in the background. The blocks are read one by one while
    /// the game runs and wait for the storage each time; after this the system has the files in its file cache. That is
    /// memory the system takes back when it is short of it (nothing here keeps the bytes), and each record is still
    /// checked when it is used.
    /// </summary>
    private void ReadAhead(StoredPart[] parts)
    {
        long began = Stopwatch.GetTimestamp();
        for (int i = parts.Length - 1; i >= 0 && !_disposed; i--)
        {
            Interlocked.Add(ref s_aheadBytes, parts[i].File.ReadAhead(parts[i].Path, () => _disposed));
        }

        Interlocked.Add(ref s_aheadTicks, Stopwatch.GetTimestamp() - began);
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

    /// <summary>How the names of a module's files begin; the file's number follows.</summary>
    private static string PrefixOf(StoredModule stored) => $"{stored.Module.ImageHash:x16}-{stored.Identity:x16}-";

    private void OpenFiles(StoredModule stored)
    {
        string prefix = PrefixOf(stored);
        var found = new List<(uint Number, string Path)>();
        bool otherAddress = false;
        try
        {
            if (Directory.Exists(_directory))
            {
                foreach (string path in Directory.GetFiles(_directory, $"{stored.Module.ImageHash:x16}-*{CodeStoreFile.Extension}"))
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    if (!name.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        otherAddress = true;
                    }
                    else if (uint.TryParse(name.AsSpan(prefix.Length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint number)
                        && number < uint.MaxValue)
                    {
                        found.Add((number, path));
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.WarnOnce("code-store-folder", $"Code store: the folder cannot be read: {e.GetType().Name}"); // the module loads without it
        }

        found.Sort(static (left, right) => right.Number.CompareTo(left.Number));
        stored.NextPart = found.Count > 0 ? found[0].Number + 1 : 0;
        var parts = new List<StoredPart>(found.Count);
        foreach ((_, string path) in found)
        {
            var file = CodeStoreFile.Open(path, Key, stored.Identity, out CodeStoreFileState state);
            Interlocked.Increment(ref s_files[(int)state]);
            if (file == null)
            {
                Refuse(stored, path, state);
                continue;
            }

            Interlocked.Add(ref s_filesBytes, file.Length);
            MarkUsed(path);
            parts.Add(new StoredPart(file, path));
        }

        stored.Parts = [.. parts];
        if (found.Count == 0)
        {
            Interlocked.Increment(ref s_files[(int)CodeStoreFileState.Missing]);
            if (otherAddress)
            {
                Interlocked.Increment(ref s_otherAddress);
            }
        }
    }

    /// <summary>A file that was not opened. One of another build, processor or format can never be used again and is deleted
    /// now: waiting for a new file of its module kept it for good where the module translates little or the app is killed,
    /// and it counted against the folder's limit. Other options may come back, and a damaged one may be a read that failed:
    /// those go when there is a new file.</summary>
    private static void Refuse(StoredModule stored, string path, CodeStoreFileState state)
    {
        long kilobytes = 0;
        long days = 0;
        try
        {
            var info = new FileInfo(path);
            kilobytes = (info.Length + 1023) / 1024;
            days = Math.Max(0, (long)(DateTime.UtcNow - info.LastWriteTimeUtc).TotalDays);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // only the line's numbers are lost
        }

        bool deleted = state is CodeStoreFileState.Build or CodeStoreFileState.Processor or CodeStoreFileState.Format && DeleteFile(path);
        if (!deleted)
        {
            stored.Unusable.Add(path);
        }

        Log.Info($"Code store: a file of {stored.Module.ImageHash:x16} is not used ({state}, {kilobytes} KB, last used {days} days ago): "
            + $"{(deleted ? "deleted, " : "")}its code is translated again");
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

    /// <summary>A module is unloaded: what it ran is written first. On the guest's thread, so only what is new.</summary>
    public void Close(LoadedModule module)
    {
        lock (_saveLock)
        {
            StoredModule? stored = Array.Find(Volatile.Read(ref _modules), candidate => candidate.Module == module);
            if (stored == null || _disposed)
            {
                return;
            }

            if (Volatile.Read(ref _journal) is { } journal)
            {
                SaveModule(stored, journal, journal.Snapshot(), RanBlocks(), final: true, join: false, _lastSave);
            }

            lock (_lock)
            {
                Volatile.Write(ref _modules, Array.FindAll(_modules, candidate => candidate != stored));
            }

            CloseFiles(stored);
        }
    }

    private static void CloseFiles(StoredModule stored)
    {
        StoredPart[] parts = stored.Parts;
        stored.Parts = [];
        foreach (StoredPart part in parts)
        {
            part.File.Dispose();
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
        if (ModuleOf(block.Start)?.Parts is not { Length: > 0 } parts)
        {
            return false; // no file: nothing is refused
        }

        byte mode = ModeOf(_code);
        long began = Stopwatch.GetTimestamp();
        byte[] buffer = t_record ?? [];
        ulong key = KeyOf(block.Start, block.Thumb, mode);
        CodeStoreRead read = CodeStoreRead.Missing;
        int length = 0;
        foreach (StoredPart part in parts)
        {
            CodeStoreRead now = part.File.Read(key, ref buffer, out length);
            if (now != CodeStoreRead.Missing)
            {
                read = now;
            }

            if (now == CodeStoreRead.Found)
            {
                break;
            }
        }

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
                // the block in the cache first: a save state load decides by it whether the code made from it stays
                // (BlockCache.Revalidate), so it must be the one the stored code was made from
                if (decodeInCache)
                {
                    Block cached = _code.Get(dependency.Start, dependency.Thumb);
                    if (cached.End != dependency.End || cached._encodingFingerprint != dependency.Fingerprint)
                    {
                        return false;
                    }
                }

                // and the memory: the block in the cache can be from before a rewrite whose invalidation already
                // passed, and be about to leave the cache (BlockCache.Get)
                if (BlockBuilder.FingerprintOf(BlockBuilder.Decode(dependency.Start, dependency.Thumb, 0)) != dependency.Fingerprint)
                {
                    return false;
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

    /// <summary>The guest addresses (bit 0: Thumb) of the blocks the process ran, with when each first ran: what a file keeps.
    /// Most of the blocks translated ahead never run.</summary>
    private Dictionary<uint, long> RanBlocks()
    {
        var ran = new Dictionary<uint, long>();
        foreach (Block block in _code.LiveBlocks)
        {
            if (!block.Invalidated && (block.JitState == 2 || (block.FirstRan != 0 && block.JitState != 3)))
            {
                ran[block.Start | (block.Thumb ? 1u : 0u)] = CodeCache.FirstRanOrUsed(block);
            }
        }

        return ran;
    }

    /// <summary>A record a save may write, from this session's journal or from an old file.</summary>
    /// <param name="Key">The block.</param>
    /// <param name="Order">When the block first ran in this session; <see cref="long.MaxValue"/>: it did not.</param>
    /// <param name="Length">The record's length.</param>
    /// <param name="Entry">Where the journal has it (<paramref name="File"/> null).</param>
    /// <param name="File">The old file that has it; null: the journal.</param>
    private readonly record struct Candidate(ulong Key, long Order, int Length, CodeStoreJournal.Entry Entry, CodeStoreFile? File);

    /// <summary>The order of first use: where there is not room for all, the blocks a session needs first stay.</summary>
    private static int ByFirstUse(Candidate left, Candidate right)
    {
        int order = left.Order.CompareTo(right.Order);
        return order != 0 ? order : left.Key.CompareTo(right.Key);
    }

    /// <summary>Writes the new blocks of each module with enough of them; with <paramref name="final"/>, of any. Only the
    /// new blocks are written: the files that are there are not copied or closed, except to join many of them at the end of
    /// the process. On the caller's thread: the code cache's timer, or the end of the process. While the game runs each
    /// module gets all its new blocks in files of <see cref="MaxRunningWriteBytes"/>, one after the other (a phone ends the
    /// app without its end), and a guest thread that unloads a module waits for one file at most.</summary>
    public void Save(bool final)
    {
        if (final)
        {
            lock (_saveLock)
            {
                SaveModules(final: true);
            }

            return;
        }

        SaveModules(final: false);
    }

    private void SaveModules(bool final)
    {
        CodeStoreJournal? journal;
        KeyValuePair<ulong, CodeStoreJournal.Entry>[] records;
        Dictionary<uint, long> ran;
        long save;
        lock (_saveLock)
        {
            journal = Volatile.Read(ref _journal);
            if (_disposed || journal == null)
            {
                return; // nothing was translated
            }

            records = journal.Snapshot(); // one copy for all the modules
            if (records.Length < (final ? 1 : MinNewBlocks))
            {
                return;
            }

            ran = RanBlocks();
            save = ++_lastSave;
        }

        foreach (StoredModule module in Volatile.Read(ref _modules))
        {
            SaveModule(module, journal, records, ran, final, join: final, save);
        }
    }

    /// <param name="module">The module.</param>
    /// <param name="journal">This session's records.</param>
    /// <param name="records">The records in it when the save began.</param>
    /// <param name="ran">The blocks that ran (<see cref="RanBlocks"/>).</param>
    /// <param name="final">Write however few there are.</param>
    /// <param name="join">The old files may be copied into the new one (no game waits for it).</param>
    /// <param name="save">The save's number: it stops when another one began, whose records are newer.</param>
    private void SaveModule(StoredModule module, CodeStoreJournal journal, KeyValuePair<ulong, CodeStoreJournal.Entry>[] records, Dictionary<uint, long> ran,
        bool final, bool join, long save)
    {
        var added = new List<Candidate>();
        foreach (KeyValuePair<ulong, CodeStoreJournal.Entry> record in records)
        {
            uint address = (uint)record.Key;
            if (ran.TryGetValue(address, out long order) && module.Contains(address & ~1u))
            {
                added.Add(new Candidate(record.Key, order, record.Value.Length, record.Value, null));
            }
        }

        added.Sort(ByFirstUse);
        int next = 0;
        while (next < added.Count)
        {
            lock (_saveLock)
            {
                if (_disposed || save != _lastSave || Array.IndexOf(Volatile.Read(ref _modules), module) < 0
                    || (next == 0 && !final && !WorthAFile(module, added.Count)))
                {
                    return;
                }

                int written = WriteFile(module, journal, added, next, ran, final, join);
                if (written == 0)
                {
                    return; // no room, or the disk failed
                }

                next += written;
            }

            FileWritten?.Invoke();
        }
    }

    /// <summary>Whether a save while the game runs adds files to <paramref name="module"/>'s for this many new blocks.</summary>
    private static bool WorthAFile(StoredModule module, int newBlocks)
    {
        StoredPart[] parts = module.Parts;
        return parts.Length < MaxPartsWhileRunning && newBlocks >= Math.Max(MinNewBlocks, parts.Sum(static part => part.File.Count) / 20);
    }

    /// <summary>Writes one file with the new blocks from <paramref name="next"/> on, as many as fit; returns how many of them
    /// are dealt with (0: none was written). Under the save lock.</summary>
    private int WriteFile(StoredModule module, CodeStoreJournal journal, List<Candidate> added, int next, Dictionary<uint, long> ran, bool final, bool join)
    {
        StoredPart[] old = module.Parts;
        long oldBytes = old.Sum(static part => part.File.Length);
        long addedBytes = 0;
        for (int i = next; i < added.Count; i++)
        {
            addedBytes += added[i].Length;
        }

        bool whole = join && old.Length > 0 && (old.Length >= MaxParts - 1 || oldBytes + addedBytes > MaxModuleBytes);
        long room = whole ? MaxModuleBytes : Math.Min(MaxModuleBytes - oldBytes, final ? MaxModuleBytes : MaxRunningWriteBytes);
        List<Candidate> candidates = added;
        if (whole)
        {
            candidates = WithOld(added, old, ran);
            next = 0;
        }

        int dealtWith = 0;
        long began = Stopwatch.GetTimestamp();
        try
        {
            string path = Path.Combine(_directory, $"{PrefixOf(module)}{module.NextPart:x8}{CodeStoreFile.Extension}");
            using var writer = new CodeStoreFile.Writer(_directory, Key, module.Identity);
            var written = new List<KeyValuePair<ulong, CodeStoreJournal.Entry>>();
            byte[] buffer = new byte[16 * 1024];
            for (int i = next; i < candidates.Count && Fits(writer, candidates[i].Length, room); i++)
            {
                Candidate candidate = candidates[i];
                bool read = candidate.File == null
                    ? journal.Read(candidate.Entry, ref buffer)
                    : candidate.File.Read(candidate.Key, ref buffer, out _) == CodeStoreRead.Found;
                if (read)
                {
                    writer.Add(candidate.Key, buffer.AsSpan(0, candidate.Length)); // a damaged one is left out
                }

                if (candidate.File == null)
                {
                    written.Add(new(candidate.Key, candidate.Entry)); // also one the disk does not give back
                }
            }

            if (writer.Count == 0)
            {
                return 0;
            }

            writer.Commit(path);
            module.NextPart++;
            journal.Forget(written);
            dealtWith = whole ? added.Count : written.Count; // a join has what there is room for
            Interlocked.Add(ref s_writtenBlocks, writer.Count);
            Interlocked.Add(ref s_writtenBytes, writer.Length);
            Interlocked.Increment(ref s_writes);
            if (CodeStoreFile.Open(path, Key, module.Identity, out _) is { } file)
            {
                // the new file is there before the old ones go: a block prepared meanwhile always finds one
                var newest = new StoredPart(file, path);
                module.Parts = whole ? [newest] : [newest, .. old];
                if (whole)
                {
                    foreach (StoredPart part in old)
                    {
                        part.File.Dispose();
                        DeleteFile(part.Path);
                    }
                }
            }

            foreach (string unusable in module.Unusable)
            {
                DeleteFile(unusable);
            }

            module.Unusable.Clear();
            LimitFolder(_directory, Measure(_directory, AskedFolderBytes).Limit, PrefixOf(module));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.WarnOnce("code-store-write", $"Code store: a file was not written: {e.GetType().Name}");
        }

        long ticks = Stopwatch.GetTimestamp() - began;
        Interlocked.Add(ref s_writeTicks, ticks);
        if (ticks > Volatile.Read(ref s_slowestWrite))
        {
            Volatile.Write(ref s_slowestWrite, ticks); // statistics only
        }

        return dealtWith;
    }

    /// <summary>The new blocks and the old files' ones that no newer file has, in the order of first use; last, the ones
    /// that did not run in this session.</summary>
    private static List<Candidate> WithOld(List<Candidate> added, StoredPart[] old, Dictionary<uint, long> ran)
    {
        var all = new List<Candidate>(added);
        var taken = new HashSet<ulong>(added.Select(static candidate => candidate.Key));
        foreach (StoredPart part in old)
        {
            foreach (ulong key in part.File.Keys)
            {
                if (taken.Add(key))
                {
                    long order = ran.TryGetValue((uint)key, out long first) ? first : long.MaxValue;
                    all.Add(new Candidate(key, order, part.File.LengthOf(key), default, part.File));
                }
            }
        }

        all.Sort(ByFirstUse);
        return all;
    }

    private static bool DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // another process has it open: it goes with the next join or with LimitFolder
        }
    }

    private static bool Fits(CodeStoreFile.Writer writer, int length, long room) => writer.Length + length + 64 <= room;

    /// <summary>Deletes the files used longest ago until the folder holds <paramref name="maxBytes"/>; never the ones
    /// whose name begins with <paramref name="keep"/>'s.</summary>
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

            if (file.Name.StartsWith(Path.GetFileName(keep), StringComparison.Ordinal))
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

            string[] paths = [];
            try
            {
                paths = Directory.GetFiles(directory);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // the process starts without it
            }

            foreach (string path in paths)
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
            Task readAhead;
            lock (_lock)
            {
                _disposed = true;
                readAhead = _readAhead;
                journal = _journal;
                Volatile.Write(ref _journal, null);
            }

            readAhead.Wait(); // stops within one read
            journal?.Dispose();
            foreach (StoredModule module in Volatile.Read(ref _modules))
            {
                CloseFiles(module);
            }
        }
    }

    // ------------------------------------------------------------------ log and F8 report

    /// <summary>Blocks installed from the files since the process started (tests).</summary>
    internal static long Installed => Interlocked.Read(ref s_installed);

    /// <summary>Blocks refused for <paramref name="reason"/> since the process started (tests).</summary>
    internal static long Refused(Refusal reason) => Interlocked.Read(ref s_refused[(int)reason]);

    /// <summary>Bytes of the files read ahead since the process started (tests).</summary>
    internal static long ReadAheadBytes => Interlocked.Read(ref s_aheadBytes);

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
        text.Append(CultureInfo.InvariantCulture, $"reading, refused ones too, {s_readTicks / perMs:F1} ms); files read ahead: {s_aheadBytes / Mb:F1} MB in {s_aheadTicks / perMs:F0} ms; ");
        text.Append(CultureInfo.InvariantCulture, $"translated although there was a file: {s_refused[(int)Refusal.NotKept]} not in it, {s_refused[(int)Refusal.GuestCode]} other guest code, ");
        text.Append(CultureInfo.InvariantCulture, $"{s_refused[(int)Refusal.Dependency]} other code after them, {s_refused[(int)Refusal.Rewritten]} rewritten meanwhile, {s_refused[(int)Refusal.Damaged]} damaged; ");
        text.Append(CultureInfo.InvariantCulture, $"{s_kept} translated blocks kept ({s_keptBytes / Mb:F1} MB), {s_changedMeanwhile} not kept (guest code changed meanwhile); ");
        text.Append(CultureInfo.InvariantCulture, $"{s_writes} files written: {s_writtenBlocks} blocks, {s_writtenBytes / Mb:F1} MB, {s_writeTicks / perMs:F0} ms (slowest {s_slowestWrite / perMs:F0} ms)");
        AppendFolder(text);
        if (BuildIdentity() == 0)
        {
            text.Append("; off: this build has no identity");
        }

        return text.ToString();
    }

    private static void AppendFolder(StringBuilder text)
    {
        if (Volatile.Read(ref s_folder) is not { } folder || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            (int files, long bytes, long limit) = Measure(folder, s_askedFolderBytes);
            text.Append(CultureInfo.InvariantCulture, $"; folder: {files} files, {bytes / (1024.0 * 1024):F1} MB of {limit >> 20} MB");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // a file went while it was counted: the next report has the numbers
        }
    }
}
