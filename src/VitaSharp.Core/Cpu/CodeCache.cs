using System.Buffers.Binary;
using System.IO.Hashing;
using System.Runtime.InteropServices;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Cpu;

/// <summary>A translated block of a module, by where it is in the module: the segment and the offset from the
/// segment's load address, so the entry holds wherever the loader places the module. <paramref name="VectorFpscr"/>
/// not 0: the block's VFP short-vector expansion for that FPSCR mode (LEN/STRIDE bits, <see cref="BlockBuilder.ForVectorMode"/>)
/// ran compiled, not the block itself.</summary>
public readonly record struct CodeCacheEntry(int Segment, uint Offset, bool Thumb, uint VectorFpscr = 0);

/// <summary>
/// The on-disk file of <see cref="CodeCache"/>: the blocks one module's code ran with compiled code, in the order they
/// first ran, for one module image and one translator configuration. Layout (little endian): magic "VSJC", format version, configuration key
/// (<see cref="ConfigurationKey"/>), module image hash, entry count, then per entry the offset (u32), the segment (u8)
/// and the instruction set (u8, 1 = Thumb), and last the XxHash64 of everything before it. A file of another format,
/// configuration or image, a truncated or corrupted one, is ignored (and rewritten at the next save).
/// <para>
/// A short-vector expansion (<see cref="CodeCacheEntry.VectorFpscr"/>) has bit 7 of its segment byte set and its
/// FPSCR mode in bits 1-6 of the instruction-set byte (FPSCR bits 16-21: LEN and STRIDE). A build that does not know
/// them finds no segment 128 or above in the module and skips them, so the format version (part of the
/// configuration key: a new one would leave every cache of every game cold) stays.
/// </para>
/// </summary>
public static class CodeCacheFile
{
    /// <summary>Bit of the segment byte that marks a short-vector expansion entry.</summary>
    private const byte VectorEntryBit = 0x80;

    /// <summary>The FPSCR mode bits of an entry's instruction-set byte (bits 1-6) for <paramref name="fpscr"/>.</summary>
    private static byte PackVectorMode(uint fpscr) => (byte)(((fpscr & Vfp.FpscrVectorMask) >> 16) << 1);

    /// <summary>The FPSCR mode (LEN/STRIDE bits) of an entry's instruction-set byte.</summary>
    private static uint UnpackVectorMode(byte flags) => (uint)((flags >> 1) & 0x37) << 16;
    public const uint Magic = 0x434A5356; // "VSJC"

    /// <summary>The file layout and meaning; bump when either changes (2: only blocks that ran, in first-use order).</summary>
    public const int FormatVersion = 2;

    /// <summary>
    /// What makes the recorded block starts valid besides the guest code itself: where the block decoder splits blocks
    /// (<see cref="BlockBuilder.MaxInstructions"/>, its end-of-block rules: bump <see cref="TranslatorVersion"/> when
    /// they change), the host architecture and the CPU backend the blocks were translated for.
    /// </summary>
    public const int TranslatorVersion = 1;

    private const int HeaderSize = 4 + 4 + 8 + 8 + 4;
    private const int EntrySize = 6;

    /// <summary>The configuration this build and host translate with (the key every file must carry).</summary>
    public static ulong ConfigurationKey => KeyOf(Jit.Mode, RuntimeInformation.ProcessArchitecture);

    /// <summary>The configuration key of a translator version, backend and host architecture.</summary>
    public static ulong KeyOf(string backend, Architecture host, int translatorVersion = TranslatorVersion) =>
        XxHash64.HashToUInt64(System.Text.Encoding.UTF8.GetBytes(
            $"{FormatVersion}|{translatorVersion}|{BlockBuilder.MaxInstructions}|{backend}|{host}"));

    /// <summary>The file of a module image in <paramref name="directory"/>.</summary>
    public static string PathFor(string directory, ulong imageHash) => Path.Combine(directory, $"{imageHash:x16}.vsjc");

    public static byte[] Serialize(ulong imageHash, ulong configurationKey, IReadOnlyCollection<CodeCacheEntry> entries)
    {
        byte[] data = new byte[HeaderSize + EntrySize * entries.Count + 8];
        Span<byte> span = data;
        BinaryPrimitives.WriteUInt32LittleEndian(span, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], FormatVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(span[8..], configurationKey);
        BinaryPrimitives.WriteUInt64LittleEndian(span[16..], imageHash);
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], entries.Count);
        int at = HeaderSize;
        foreach (CodeCacheEntry entry in entries)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span[at..], entry.Offset);
            bool vector = (entry.VectorFpscr & Vfp.FpscrVectorMask) != 0;
            span[at + 4] = (byte)((entry.Segment & 0x7F) | (vector ? VectorEntryBit : 0));
            span[at + 5] = (byte)((entry.Thumb ? 1 : 0) | (vector ? PackVectorMode(entry.VectorFpscr) : 0));
            at += EntrySize;
        }

        BinaryPrimitives.WriteUInt64LittleEndian(span[at..], XxHash64.HashToUInt64(span[..at]));
        return data;
    }

    /// <summary>The entries of a file's bytes, or null when they are not a valid file for this image and configuration.</summary>
    public static List<CodeCacheEntry>? Deserialize(ReadOnlySpan<byte> data, ulong imageHash, ulong configurationKey)
    {
        if (data.Length < HeaderSize + 8
            || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic
            || BinaryPrimitives.ReadInt32LittleEndian(data[4..]) != FormatVersion
            || BinaryPrimitives.ReadUInt64LittleEndian(data[8..]) != configurationKey
            || BinaryPrimitives.ReadUInt64LittleEndian(data[16..]) != imageHash)
        {
            return null;
        }

        int count = BinaryPrimitives.ReadInt32LittleEndian(data[24..]);
        if (count < 0 || (long)HeaderSize + (long)EntrySize * count + 8 != data.Length)
        {
            return null;
        }

        int end = HeaderSize + EntrySize * count;
        if (XxHash64.HashToUInt64(data[..end]) != BinaryPrimitives.ReadUInt64LittleEndian(data[end..]))
        {
            return null;
        }

        var entries = new List<CodeCacheEntry>(count);
        for (int at = HeaderSize; at < end; at += EntrySize)
        {
            byte segment = data[at + 4];
            byte flags = data[at + 5];
            bool vector = (segment & VectorEntryBit) != 0;
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
            entries.Add(new CodeCacheEntry(segment & 0x7F, offset, (flags & 1) != 0, vector ? UnpackVectorMode(flags) : 0));
        }

        return entries;
    }

    /// <summary>Reads a module's file; null when there is none or it is not valid (<see cref="Deserialize"/>).</summary>
    public static List<CodeCacheEntry>? Read(string directory, ulong imageHash, ulong configurationKey)
    {
        string path = PathFor(directory, imageHash);
        try
        {
            return File.Exists(path) ? Deserialize(File.ReadAllBytes(path), imageHash, configurationKey) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes a module's file (through a temporary file: a crash never leaves half a file behind).</summary>
    public static void Write(string directory, ulong imageHash, ulong configurationKey, IReadOnlyCollection<CodeCacheEntry> entries)
    {
        Directory.CreateDirectory(directory);
        string path = PathFor(directory, imageHash);
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, Serialize(imageHash, configurationKey, entries));
        File.Move(temporary, path, overwrite: true);
    }
}

/// <summary>Progress of <see cref="CodeCache.PrecompilePending"/>: blocks translated so far, out of those queued.</summary>
public readonly record struct CodePrecompileProgress(int Done, int Total, bool Finished);

/// <summary>
/// The ARM code precompilation of a process (like RPCS3's "Compiling PPU modules"). The blocks a module's code really
/// ran in earlier sessions are recorded per module image, in the order they first ran (<see cref="CodeCacheFile"/>);
/// when the module is loaded again, at any address, the boot step translates them first, on every core the process may
/// use, and lets the process start as soon as they are ready (<see cref="PrecompilePending"/>). The static analysis of
/// the modules (<see cref="CodePrecompiler"/>) then goes on in the background on a few low-priority threads; in a first
/// session, with nothing recorded, the boot step waits for the code reached from the modules' entry points instead.
/// <para>
/// A precompiled block is published (made reachable from the dispatcher and from other blocks' exits) the first time
/// the guest reaches it (<see cref="Jit.ActivateAhead"/>), which is how the cache learns which of them the game runs.
/// Precompiled blocks are ordinary blocks of the process's <see cref="BlockCache"/>: rewriting their code invalidates
/// them like any other translation, and the block decoder reads the module's memory as it is now (its relocations
/// applied), so an entry only says where code starts. The translated machine code itself is kept apart, by the ARM64
/// backend only and when asked for (<see cref="CodeStore"/>).
/// </para>
/// </summary>
public sealed partial class CodeCache
{
    private readonly string? _directory;
    private readonly BlockCache _code;
    private readonly CodeStore? _store;
    private readonly ulong _configurationKey;
    private readonly object _lock = new();
    private readonly List<ModuleRecord> _modules = [];
    private readonly List<(uint Pc, bool Thumb)> _pending = [];
    private readonly List<CodePrecompiler> _runs = [];
    private CodePrecompiler[] _active = [];
    private bool _started;
    private bool _stopped;

    /// <summary>Recorded short-vector expansions waiting for <see cref="PrecompilePending"/>.</summary>
    private readonly List<(uint Pc, bool Thumb, uint Mode)> _pendingVectors = [];

    /// <summary>The address ranges the records cover (every module's segments and every code region), copied on write:
    /// the first run of a block outside them looks for the executable memory it is in (<see cref="HeapRegionFound"/>).</summary>
    private (uint Start, uint End)[] _codeRanges = [];

    /// <summary>Guest memory blocks already looked at for code outside the records (taken as a region or not): each is
    /// looked up once, not at every first run of a block in it.</summary>
    private (uint Start, uint End)[] _examined = [];

    private int _regionsPending;
    private int _regionNumber;

    /// <summary>Whether code outside the modules becomes code regions (<see cref="Util.EnvVars.CodeCacheHeapRegions"/>=0: no, for A/B).</summary>
    private static readonly bool s_heapRegionsOn = Environment.GetEnvironmentVariable(Util.EnvVars.CodeCacheHeapRegions) != "0";

    /// <summary>
    /// The largest guest memory block taken as a code region (<see cref="HeapRegionFound"/>): its bytes are hashed once
    /// when it is found. An Android port's text (Dead Space's game library: ~20 MB) fits; a bigger block is most
    /// likely a heap that only holds some code among changing data, whose hash would not match in the next session.
    /// </summary>
    public const uint MaxHeapRegionBytes = 64u << 20;

    /// <summary>Code regions taken from executable memory outside the modules (statistics, F8 report).</summary>
    public int HeapRegions { get; private set; }

    /// <summary>A module's recorded blocks: the order matters (first use), the set avoids duplicates.</summary>
    private sealed class ModuleRecord(LoadedModule module, List<CodeCacheEntry> known)
    {
        public LoadedModule Module { get; } = module;
        public List<CodeCacheEntry> Known { get; } = known;
        public HashSet<CodeCacheEntry> Set { get; } = [.. known];
        public int SavedCount = known.Count;
    }

    /// <param name="directory">Folder of the cache files; null: no cache (only the static analysis).</param>
    /// <param name="code">The process's translation cache.</param>
    /// <param name="configurationKey">Key the files must carry (tests); null: <see cref="CodeCacheFile.ConfigurationKey"/>.</param>
    /// <param name="coveredDemandRuns">The runs of <see cref="BlockCache.CoveredDemandRuns"/> (tests); null: the system's.</param>
    /// <param name="storeDirectory">Folder of the translated code (<see cref="CodeStore"/>), in the app's own storage; null: none.</param>
    public CodeCache(string? directory, BlockCache code, ulong? configurationKey = null, int? coveredDemandRuns = null, string? storeDirectory = null)
    {
        _directory = directory;
        _code = code;
        _store = CodeStore.Create(storeDirectory, code);
        code.Store = _store;
        _configurationKey = configurationKey ?? CodeCacheFile.ConfigurationKey;
        code.FirstUse = OnFirstUse;
        code.FirstRun = OnFirstRun;
        int demandRuns = coveredDemandRuns ?? CoveredDemandRunsOf(OperatingSystem.IsAndroid() || Util.PhoneProfile.Active);
        code.CoveredDemandRuns = demandRuns;
        code.CoveredDemand = demandRuns > 0 ? OnCoveredDemand : null;
    }

    /// <summary>The interpreted runs after which a block a record covers, still with no compiled code, goes to the demand
    /// work, once per load: 2 on a phone (the first run already goes to it), 0 (off) elsewhere. A block that ran before a
    /// save-state load otherwise waits for the JIT's threshold (64 runs and 2000 instructions on ARM64).</summary>
    internal static int CoveredDemandRunsOf(bool phone) => phone ? 2 : 0;

    /// <summary>The run whose modules hold the code at <paramref name="pc"/> (the newest: a module may take the addresses of
    /// an unloaded one), null when none does.</summary>
    private CodePrecompiler? OwnerOf(uint pc)
    {
        CodePrecompiler[] runs = Volatile.Read(ref _active);
        for (int i = runs.Length - 1; i >= 0; i--)
        {
            if (runs[i].Owns(pc))
            {
                return runs[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Hands a block the game reached to one run: its module's, or the first one that follows code when it is outside
    /// every module. There is a run per module loaded after the boot, and each used to get every block: FIFA 13 on a
    /// phone queued 312 thousand items for 76.7 thousand blocks in 10 s, and spent 8.1 s of CPU in the next 10 s
    /// without translating one.
    /// </summary>
    private void HandToOneRun(Block block, bool interpreted)
    {
        if (!Util.IdleSavings.Enabled)
        {
            foreach (CodePrecompiler every in Volatile.Read(ref _active))
            {
                every.Expand(block, interpreted);
            }

            return;
        }

        CodePrecompiler? run = OwnerOf(block.Start);
        if (run == null)
        {
            foreach (CodePrecompiler candidate in Volatile.Read(ref _active))
            {
                if (candidate.FollowsCode)
                {
                    run = candidate;
                    break;
                }
            }
        }

        run?.Expand(block, interpreted);
    }

    /// <summary>
    /// The interpreter ran a block with no compiled code again (<see cref="BlockCache.CoveredDemandRuns"/> runs or more,
    /// once per load): when a record covers it, the game is running it now. With <see cref="GameFirst"/> it goes straight to the JIT workers
    /// (<see cref="Jit.Request"/>), ahead of every guess and whatever the limit of the code translated ahead. As one more
    /// item of the background's queue it waited behind up to 1.2 million others (FIFA 13 on a phone, first minute: no
    /// block came out for 10 s), and at the limit it was dropped. What follows it is queued once its code runs
    /// (<see cref="OnFirstUse"/>).
    /// The first run is not enough after a save-state load: the blocks kept by the load ran before it, and below the
    /// JIT's threshold (64 runs and 2000 instructions on ARM64) a block that runs once a frame waited ~9 s for code (FIFA
    /// 13 on a phone: 540 exits a frame to kept blocks without code, ~7 us each, minutes after the load). Dynarmic, Box64,
    /// FEX and ARMeilleure translate at the first run; Ryujinx's PPTC translates the recorded profile at boot. Code
    /// outside every record keeps the JIT's threshold.
    /// </summary>
    private void OnCoveredDemand(Block block)
    {
        CheckCovered(block);
        if (block.OutsideCodeCache)
        {
            return;
        }

        if (block.FirstRan == 0)
        {
            block.FirstRan = Jit.NextUse();
        }

        if (GameFirst)
        {
            Jit.Request(block);
        }
        else
        {
            HandToOneRun(block, interpreted: true);
        }
    }

    /// <summary>On only with <see cref="Util.EnvVars.JitGameFirst"/>=1 (tests switch it).</summary>
    internal static bool GameFirst { get; set; } = Util.PhoneDefaults.On(Util.EnvVars.JitGameFirst);

    /// <summary>A block's compiled code ran for the first time: its run widens its frontier around it.</summary>
    private void OnFirstUse(Block block)
    {
        CheckCovered(block);
        HandToOneRun(block, interpreted: false);
    }

    /// <summary>The interpreter ran a block for the first time: its order of first use is taken (it is recorded even if
    /// it never gets hot, <see cref="Block.FirstRan"/>) and its run widens its frontier around it too.</summary>
    private void OnFirstRun(Block block)
    {
        if (block.FirstRan == 0)
        {
            block.FirstRan = Jit.NextUse();
        }

        CheckCovered(block);
        HandToOneRun(block, interpreted: true);
    }

    private static bool InRanges((uint Start, uint End)[] ranges, uint pc)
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

    /// <summary>Whether a record (a module or a code region) covers <paramref name="pc"/>.</summary>
    public bool Covers(uint pc) => InRanges(Volatile.Read(ref _codeRanges), pc);

    /// <summary>
    /// A block ran for the first time (on its guest thread): when no record covers it, it is marked
    /// (<see cref="Block.OutsideCodeCache"/>, the F8 report's reason for its interpreted cycles) and the guest memory
    /// block it is in, looked at once, may become a code region (<see cref="HeapRegionFound"/>).
    /// </summary>
    private void CheckCovered(Block block)
    {
        if (Covers(block.Start))
        {
            return;
        }

        block.OutsideCodeCache = true;
        if (!s_heapRegionsOn || InRanges(Volatile.Read(ref _examined), block.Start) || GuestMemory.Instance is not { } memory)
        {
            return;
        }

        // also called on a JIT worker (a block compiled because it got hot): the lookup is in the process's space
        AddressSpace? space = _code.Space ?? AddressSpace.Current;
        GuestMemory.Block? found;
        using (AddressSpace.Use(space))
        {
            found = memory.FindBlock(block.Start);
        }

        uint start = found?.Address ?? block.Start & ~0xFFFu;
        uint end = found != null ? found.Address + found.Size : start + 0x1000;
        bool take;
        lock (_lock)
        {
            if (_stopped || InRanges(_examined, block.Start))
            {
                return;
            }

            _examined = [.. _examined, (start, end)];
            take = found != null && found.Size <= MaxHeapRegionBytes && !OverlapsRecords(start, end);
            if (take)
            {
                _regionsPending++;
            }
        }

        if (!take)
        {
            if (found != null && found.Size > MaxHeapRegionBytes)
            {
                Util.Log.Info($"Code cache: code runs outside the modules at 0x{start:X8} ({found.Size >> 20} MB), larger than a code region ({MaxHeapRegionBytes >> 20} MB): not recorded");
            }

            return;
        }

        ThreadPool.UnsafeQueueUserWorkItem(static work => work.Cache.HeapRegionFound(work.Start, work.Size, work.Space), (Cache: this, Start: start, found!.Size, Space: space), preferLocal: false);
    }

    /// <summary>Whether [start, end) overlaps a record's range (a memory block holding part of a module stays out).</summary>
    private bool OverlapsRecords(uint start, uint end)
    {
        foreach ((uint rangeStart, uint rangeEnd) in _codeRanges)
        {
            if (rangeStart < end && rangeEnd > start)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Code ran in a guest memory block outside every module: memory the guest mapped executable and wrote code into
    /// itself (the library text an Android port's so_loader copies, relocates and patches into a memory block before
    /// it calls it; a homebrew's own loader). The console runs such code like any other; here it gets what a module's
    /// code gets: it is recorded, by the hash of its bytes now (<see cref="CodeRegionPlaced"/>, taken off the guest
    /// thread), and what ran is precompiled in the next session, in the background (no analysis of its own). The translations stay ordinary blocks: a
    /// rewrite of the code drops them as it drops any (the guest's cache maintenance, a module load or unload), and a
    /// later session whose bytes differ (another build of the library, another load address with relocated text) gets
    /// another hash and finds nothing.
    /// </summary>
    private void HeapRegionFound(uint address, uint size, AddressSpace? space)
    {
        // by number and hash: a memory block's name can be a third-party module's file or a name it chose
        string name = $"code region {Interlocked.Increment(ref _regionNumber)}";
        try
        {
            using AddressSpace.Activation activation = AddressSpace.Use(space);
            bool stopped;
            lock (_lock)
            {
                stopped = _stopped;
            }

            if (stopped)
            {
                return;
            }

            LoadedModule region = CodeRegionPlaced(name, address, size, heapRegion: true);
            HeapRegions++;
            int recorded = 0;
            lock (_lock)
            {
                ModuleRecord? record = _modules.Find(r => r.Module == region);
                recorded = record?.SavedCount ?? 0;
            }

            Util.Log.Info($"Code cache: {name} at 0x{address:X8} ({size / 1024} KB, hash {region.ImageHash:x16}): {recorded} recorded blocks");
            // the blocks that ran there before it was found are no longer outside the records
            foreach (Block block in _code.Blocks)
            {
                if (block.Start >= address && block.Start - address < size)
                {
                    block.OutsideCodeCache = false;
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Util.Log.Warn($"Code cache: {name} at 0x{address:X8} not recorded: {e.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _regionsPending);
        }
    }

    /// <summary>Waits until the code regions found so far are registered (tests).</summary>
    internal bool WaitHeapRegions(TimeSpan timeout) => SpinWait.SpinUntil(() => Volatile.Read(ref _regionsPending) == 0, timeout);

    /// <summary>Recorded blocks waiting for <see cref="PrecompilePending"/>.</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Recorded blocks the last <see cref="PrecompilePending"/> started from.</summary>
    public int CachedSeeds { get; private set; }

    /// <summary>The runs started so far (the boot step first; then one per module loaded while the process runs).</summary>
    public IReadOnlyList<CodePrecompiler> Runs
    {
        get
        {
            lock (_lock)
            {
                return [.. _runs];
            }
        }
    }

    /// <summary>Whether the static analysis runs (boot step and later module loads); off: only the recorded blocks.</summary>
    public bool Analyze { get; set; } = true;

    /// <summary>The recorded blocks of <paramref name="module"/> at its addresses now: the blocks, and apart the
    /// short-vector expansions (with their FPSCR mode).</summary>
    private static (List<(uint Pc, bool Thumb)> Blocks, List<(uint Pc, bool Thumb, uint Mode)> Vectors) Targets(LoadedModule module, List<CodeCacheEntry> entries)
    {
        var targets = new List<(uint Pc, bool Thumb)>(entries.Count);
        var vectors = new List<(uint Pc, bool Thumb, uint Mode)>();
        foreach (CodeCacheEntry entry in entries)
        {
            if (!module.Segments.TryGetValue(entry.Segment, out SegmentInfo segment) || entry.Offset >= segment.Size)
            {
                continue;
            }

            if (entry.VectorFpscr == 0)
            {
                targets.Add((segment.Address + entry.Offset, entry.Thumb));
            }
            else if ((entry.VectorFpscr & Vfp.FpscrVectorMask) != 0)
            {
                vectors.Add((segment.Address + entry.Offset, entry.Thumb, entry.VectorFpscr & Vfp.FpscrVectorMask));
            }
        }

        return (targets, vectors);
    }

    /// <summary>A module was loaded (its image hash set, its segments placed and relocated): its recorded blocks wait for
    /// the boot step or, once the process runs, are translated in the background with the module's analysis.</summary>
    public void ModuleLoaded(LoadedModule module) => ModuleLoaded(module, heapRegion: false);

    /// <param name="module">The module, or a region of code outside every module.</param>
    /// <param name="heapRegion">Executable memory the guest mapped and ran code from (<see cref="HeapRegionFound"/>):
    /// only its recorded blocks are translated, in the background, with no analysis or frontier of its own (a frontier
    /// over a 4 MB library on the first session took the host cores from the boot: Dead Space's first frame 13.7 ->
    /// 24.8 s on two cores); the blocks the game reaches there are still translated next by the modules' runs.</param>
    private void ModuleLoaded(LoadedModule module, bool heapRegion)
    {
        _store?.Open(module); // before its blocks are translated
        _code.AheadModules.Add(module);
        List<CodeCacheEntry> entries = (_directory != null ? CodeCacheFile.Read(_directory, module.ImageHash, _configurationKey) : null) ?? [];
        (List<(uint Pc, bool Thumb)> targets, List<(uint Pc, bool Thumb, uint Mode)> vectors) = Targets(module, entries);
        bool started;
        lock (_lock)
        {
            _modules.Add(new ModuleRecord(module, entries));
            Volatile.Write(ref _codeRanges, [.. _codeRanges, .. RangesOf(module)]);
            started = _started;
            if (!started)
            {
                _pending.AddRange(targets);
                _pendingVectors.AddRange(vectors);
            }
        }

        if (started)
        {
            PrecompileVectors(vectors);
            Start(targets, [module], waitFor: null, null, CancellationToken.None, 0, analyze: !heapRegion);
        }
    }

    /// <summary>The segments of <paramref name="module"/> as [start, end) ranges.</summary>
    private static (uint Start, uint End)[] RangesOf(LoadedModule module)
    {
        var ranges = new List<(uint Start, uint End)>(module.Segments.Count);
        foreach (KeyValuePair<int, SegmentInfo> segment in module.Segments)
        {
            ranges.Add((segment.Value.Address, segment.Value.Address + segment.Value.Size));
        }

        return [.. ranges];
    }

    /// <summary>
    /// Code outside every module was written into the process's memory at [<paramref name="address"/>,
    /// <paramref name="address"/> + <paramref name="size"/>) (the HLE routines written as guest code): it is recorded
    /// and precompiled like a module with one code segment, identified by the hash of its bytes, so the same code in a
    /// later session (the same build) finds what it ran, wherever it is placed. Code that changes between sessions gets
    /// another hash and simply finds nothing.
    /// </summary>
    public LoadedModule CodeRegionPlaced(string name, uint address, uint size) => CodeRegionPlaced(name, address, size, heapRegion: false);

    private LoadedModule CodeRegionPlaced(string name, uint address, uint size, bool heapRegion)
    {
        var region = new LoadedModule
        {
            Name = name,
            ImageHash = System.IO.Hashing.XxHash64.HashToUInt64(GuestMemory.ReadSpan(address, (int)size)),
            Segments = { [0] = new SegmentInfo(address, address, size) },
            SegmentFlags = { [0] = (5, size, size) }, // R X
        };
        ModuleLoaded(region, heapRegion);
        return region;
    }

    /// <summary>A module is about to be unloaded: what it ran is recorded first.</summary>
    public void ModuleUnloaded(LoadedModule module)
    {
        ModuleRecord? record;
        lock (_lock)
        {
            record = _modules.Find(r => r.Module == module);
            if (record != null)
            {
                _modules.Remove(record);
                var ranges = new List<(uint Start, uint End)>();
                foreach (ModuleRecord left in _modules)
                {
                    ranges.AddRange(RangesOf(left.Module));
                }

                Volatile.Write(ref _codeRanges, [.. ranges]);
            }
        }

        if (record != null)
        {
            Collect([record]);
            SaveRecord(record);
            _store?.Close(module);
        }
    }

    /// <summary>
    /// The boot step. With <paramref name="wait"/>, translates the recorded blocks (in the order they first ran) before
    /// returning, or, when nothing is recorded (a first session), the code the analysis reaches from the modules' entry
    /// points; the rest of the analysis (<see cref="Analyze"/>) continues in the background. Without, everything runs in
    /// the background at once (the cached blocks first). Progress is reported on the calling thread; cancelling lets the
    /// process start at once.
    /// </summary>
    public CodePrecompiler.Result PrecompilePending(Action<CodePrecompileProgress>? progress, CancellationToken cancel, bool wait = true, int workers = 0)
    {
        (uint Pc, bool Thumb)[] targets;
        List<(uint Pc, bool Thumb, uint Mode)> vectors;
        LoadedModule[] modules;
        lock (_lock)
        {
            targets = [.. _pending];
            _pending.Clear();
            vectors = [.. _pendingVectors];
            _pendingVectors.Clear();
            _started = true;
            modules = new LoadedModule[_modules.Count];
            for (int i = 0; i < modules.Length; i++)
            {
                modules[i] = _modules[i].Module;
            }
        }

        CachedSeeds = targets.Length;
        PrecompileVectors(vectors);
        CodePrecompiler.Priority? waitFor = !wait ? null : targets.Length > 0 || !Analyze ? CodePrecompiler.Priority.Cached : CodePrecompiler.Priority.Flow;
        CodePrecompiler? run = Start(targets, modules, waitFor, progress == null ? null : (done, known) => progress(new CodePrecompileProgress(done, known, false)), cancel, workers);
        CodePrecompiler.Result result = run?.Statistics ?? default;
        progress?.Invoke(new CodePrecompileProgress(result.Visited, result.Visited, true));
        return result;
    }

    /// <summary>Whether an earlier session recorded blocks of <paramref name="module"/> (its code cache file).</summary>
    private bool HasRecord(LoadedModule module)
    {
        lock (_lock)
        {
            ModuleRecord? record = _modules.Find(r => r.Module == module);
            return record != null && record.SavedCount > 0;
        }
    }

    /// <summary>
    /// What the precompilation asks about the loaded modules' code: whether to follow an address, the start of the
    /// function holding it, and the functions a function references. The threads ask for every exit they follow, so
    /// the calls allocate nothing (one closure over <paramref name="maps"/>, made here): the Array.Find lambdas that
    /// captured the address allocated a closure and a predicate per call (Dead Space boot on the PC, phone profile:
    /// 133 MB of the 875 MB allocated, on the threads that triggered most of the collections).
    /// </summary>
    internal static (Func<uint, bool> Follow, Func<uint, uint> FunctionStart, Action<uint, List<(uint Pc, bool Thumb)>> PointersOf) PrecompileQueries(ModuleCodeMap[] maps)
    {
        return (
            pc => ModuleCodeMap.Containing(maps, pc) != null,
            pc => ModuleCodeMap.Containing(maps, pc)?.FunctionContaining(pc) ?? 0,
            (function, targets) => ModuleCodeMap.Containing(maps, function)?.PointersOfFunction(function, targets));
    }

    private CodePrecompiler? Start(IReadOnlyList<(uint Pc, bool Thumb)> targets, LoadedModule[] modules, CodePrecompiler.Priority? waitFor,
        Action<int, int>? progress, CancellationToken cancel, int workers, bool analyze = true)
    {
        if (!Jit.Enabled || Jit.Chain.Length == 0)
        {
            return null;
        }

        var seeds = new List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)>(targets.Count);
        foreach ((uint Pc, bool Thumb) target in targets)
        {
            seeds.Add((target, CodePrecompiler.Priority.Cached));
        }

        Func<uint, bool>? follow = null;
        Func<uint, uint>? functionStart = null;
        Action<uint, List<(uint Pc, bool Thumb)>>? pointersOf = null;
        if (Analyze && analyze && modules.Length > 0)
        {
            var maps = new ModuleCodeMap[modules.Length];
            for (int i = 0; i < modules.Length; i++)
            {
                // the exception index only says where functions start (the frontier fills in the functions the game
                // runs); the analysis itself starts from the module's entry points, but only for a module no earlier
                // session ran: with a record, what ran is known and the frontier fills in around it as the game runs,
                // so walking everything reachable from the entry points only translates code that does not run
                // (God of War II on a phone: 138k blocks with it, 53k without, the same frame rate, 1.4 s more at
                // the load and a 1 s collection)
                if (!HasRecord(modules[i]))
                {
                    seeds.AddRange(CodePrecompiler.ModuleEntryPoints(modules[i]).Where(e => e.Priority != CodePrecompiler.Priority.Index));
                }

                maps[i] = ModuleCodeMap.Build(modules[i]);
            }

            (follow, functionStart, pointersOf) = PrecompileQueries(maps);
        }
        if (seeds.Count == 0)
        {
            return null;
        }

        lock (_lock)
        {
            if (_stopped)
            {
                return null;
            }
        }

        var run = CodePrecompiler.Run(_code, AddressSpace.Current, seeds, follow, waitFor, workers, progress, cancel, functionStart, pointersOf);
        run.OwnerOf = OwnerOf; // before it is handed its first block
        bool stopNow;
        lock (_lock)
        {
            _runs.Add(run);
            Volatile.Write(ref _active, [.. _runs]);
            stopNow = _stopped;
        }

        if (stopNow)
        {
            run.Stop();
        }

        return run;
    }

    /// <summary>Short-vector expansions translated ahead from the records (statistics, tests).</summary>
    public int VectorsPrecompiled => Volatile.Read(ref _vectorsPrecompiled);

    private int _vectorsPrecompiled;
    private int _vectorsPending;

    /// <summary>Waits until the recorded short-vector expansions queued so far are translated (tests).</summary>
    internal bool WaitVectors(TimeSpan timeout) => SpinWait.SpinUntil(() => Volatile.Read(ref _vectorsPending) == 0, timeout);

    /// <summary>
    /// Translates the recorded short-vector expansions ahead (<see cref="CpuCore.PrecompileVector"/>), on one thread at
    /// the JIT workers' priority, before the blocks: they are few (a mixer's inner loops) and, interpreted, each vector
    /// instruction goes element by element through the managed VFP handler (Dead Space's first mixer job: 15.5k of its
    /// 42k cycles), so the first run of a recorded one runs compiled, as a recorded block does.
    /// </summary>
    private void PrecompileVectors(List<(uint Pc, bool Thumb, uint Mode)> vectors)
    {
        if (vectors.Count == 0 || !Jit.Enabled || Jit.Chain.Length == 0)
        {
            return;
        }

        AddressSpace? space = _code.Space ?? AddressSpace.Current;
        Interlocked.Increment(ref _vectorsPending);
        var thread = new Thread(() =>
        {
            try
            {
                Util.NativeThread.Register("JIT precompile vector", Util.NativeThread.Role.JitWorker);
                Util.HostThreads.Apply(Util.HostThreads.Role.JitWorker);
                using AddressSpace.Activation activation = AddressSpace.Use(space);
                foreach ((uint pc, bool thumb, uint mode) in vectors)
                {
                    if (Volatile.Read(ref _stopped))
                    {
                        break;
                    }

                    try
                    {
                        if (CpuCore.PrecompileVector(_code.GetFromAnyThread(pc, thumb), mode, space))
                        {
                            Interlocked.Increment(ref _vectorsPrecompiled);
                        }
                    }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        Console.Error.WriteLine($"[JIT] precompile vector {pc:X8}: {e.Message}");
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _vectorsPending);
            }
        })
        {
            IsBackground = true,
            Name = "JIT precompile vector",
            Priority = Jit.WorkerPriority,
        };
        thread.Start();
    }

    /// <summary>The process ends: the background translation stops.</summary>
    public void Stop()
    {
        CodePrecompiler[] runs;
        lock (_lock)
        {
            _stopped = true;
            runs = [.. _runs];
            Volatile.Write(ref _active, []);
        }

        if (_code.FirstUse == OnFirstUse)
        {
            _code.FirstUse = null;
        }

        if (_code.FirstRun == OnFirstRun)
        {
            _code.FirstRun = null;
        }

        if (_code.CoveredDemand == OnCoveredDemand)
        {
            _code.CoveredDemand = null;
        }

        _stateLoad?.Dispose();
        foreach (CodePrecompiler run in runs)
        {
            run.Stop();
        }
    }

    /// <summary>When <paramref name="block"/> first ran: interpreted (<see cref="Block.FirstRan"/>) or, never
    /// interpreted, as compiled code (<see cref="Block.FirstUse"/>; the same sequence).</summary>
    internal static long FirstRanOrUsed(Block block) => block.FirstRan != 0 ? block.FirstRan : block.FirstUse;

    private static bool HasRun(Block block) => !block.Invalidated && (block.JitState == 2 || (block.FirstRan != 0 && block.JitState != 3));

    /// <summary>Adds the blocks the process ran so far to the records, in the order they first ran (before the
    /// translation cache is cleared, and before every save).</summary>
    public void Collect()
    {
        ModuleRecord[] records;
        lock (_lock)
        {
            records = [.. _modules];
        }

        Collect(records);
    }

    private void Collect(ModuleRecord[] records)
    {
        if (records.Length == 0)
        {
            return;
        }

        var ran = new List<Block>();
        var vectors = new List<Block>();
        foreach (Block block in _code.Blocks)
        {
            // it ran: compiled (a block compiled while running got hot; a precompiled one is published, state 2, only
            // once the guest reaches it), or only interpreted (FirstRan). A block that runs a few times per task never
            // reaches the JIT's threshold, and without a frontier around it (code outside the modules) nothing else
            // translates it: recorded only when compiled, it ran interpreted in every session (Dead Space's mixer
            // workers: their first job 42k cycles, 26k of them in such scalar blocks). The references translate at the
            // first run and keep everything translated (Ryujinx PPTC, Box64's dynacache); here the next session
            // translates what ran before it runs. A block no backend takes (state 3) stays out.
            if (HasRun(block))
            {
                ran.Add(block);
            }

            // a short-vector expansion is compiled once it ran (RunVectorBlock), or translated from a record
            if (!block.Invalidated && block.VectorVariant is { JitState: 2, VectorFpscr: not 0 } vector && vector.HasCode)
            {
                vectors.Add(vector);
            }
        }

        ran.Sort(static (a, b) => FirstRanOrUsed(a).CompareTo(FirstRanOrUsed(b)));
        ran.AddRange(vectors);
        foreach (Block block in ran)
        {
            foreach (ModuleRecord record in records)
            {
                foreach (KeyValuePair<int, SegmentInfo> segment in record.Module.Segments)
                {
                    uint offset = block.Start - segment.Value.Address;
                    if (block.Start >= segment.Value.Address && offset < segment.Value.Size)
                    {
                        var entry = new CodeCacheEntry(segment.Key, offset, block.Thumb, block.VectorFpscr);
                        lock (record.Known)
                        {
                            if (record.Set.Add(entry))
                            {
                                record.Known.Add(entry);
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// What the precompilation covered (session end): of the blocks the process ran with compiled code, how many were
    /// precompiled and how many the JIT compiled while it ran (by module, or outside every module: code the HLE placed,
    /// heap code), with a sample of where the latter start and the instruction before them (a call or a conditional
    /// branch means plain control flow the analysis did not reach; anything else, a computed branch target).
    /// </summary>
    public string? DescribeMisses(int samples = 24)
    {
        LoadedModule[] modules;
        lock (_lock)
        {
            if (!_started)
            {
                return null;
            }

            modules = new LoadedModule[_modules.Count];
            for (int i = 0; i < modules.Length; i++)
            {
                modules[i] = _modules[i].Module;
            }
        }

        var byModule = new Dictionary<string, int>();
        var lines = new List<string>();
        int used = 0;
        int unused = 0;
        int missed = 0;
        int late = 0;
        IReadOnlyList<CodePrecompiler> runs = Runs;
        var unfoundAfter = new Dictionary<string, int>();
        var unfoundKinds = new Dictionary<string, int>();
        var unfoundMaps = new ModuleCodeMap[modules.Length];
        for (int i = 0; i < modules.Length; i++)
        {
            unfoundMaps[i] = ModuleCodeMap.Build(modules[i]);
        }

        var unfoundLines = new List<string>();
        int levels = Enum.GetValues<CodePrecompiler.Priority>().Length;
        int[] aheadBy = new int[levels];
        int[] ranBy = new int[levels];
        long[] bytesBy = new long[levels];
        foreach (Block block in _code.Blocks)
        {
            if (block.Ahead && block.AheadPriority < levels)
            {
                aheadBy[block.AheadPriority]++;
                ranBy[block.AheadPriority] += block.JitState == 2 ? 1 : 0;
                bytesBy[block.AheadPriority] += block.NativeInfo is { } info ? info.Size : 0;
            }

            if (block.JitState == Jit.AheadPending)
            {
                unused++;
                continue;
            }

            if (block.JitState != 2)
            {
                continue;
            }

            if (block.Ahead)
            {
                used++;
                continue;
            }

            missed++;
            LoadedModule? owner = Array.Find(modules, m => CodePrecompiler.InCode(m, block.Start));
            string name = owner?.DisplayName ?? $"(outside the modules: {OutsideName(block)})";
            byModule[name] = byModule.GetValueOrDefault(name) + 1;
            // queued: the analysis found it, the game got there first; else no analysis reached it
            bool queued = runs.Any(run => run.Queued(block.Start, block.Thumb));
            string previous = PreviousInstruction(block);
            if (queued)
            {
                late++;
            }
            else
            {
                unfoundAfter[previous] = unfoundAfter.GetValueOrDefault(previous) + 1;
                string kind = UnfoundKind(Array.Find(unfoundMaps, map => map.InCode(block.Start)), block, previous);
                unfoundKinds[kind] = unfoundKinds.GetValueOrDefault(kind) + 1;
                if (unfoundLines.Count < samples)
                {
                    unfoundLines.Add($"{block.Start:X8} {(block.Thumb ? "T" : "A")} {kind}{TableContext(Array.Find(unfoundMaps, map => map.InCode(block.Start)), block, kind)}");
                }
            }

            if (lines.Count < samples)
            {
                uint baseAddress = owner != null ? owner.Segments.Values.Where(s => block.Start >= s.Address && block.Start - s.Address < s.Size).Select(s => s.Address).FirstOrDefault() : 0;
                lines.Add($"{name}+0x{block.Start - baseAddress:X} {(block.Thumb ? "T" : "A")} after {previous}{(queued ? " (queued)" : "")}");
            }
        }

        double coverage = 100.0 * used / Math.Max(1, used + missed);
        return $"ARM code precompilation: {used} precompiled blocks ran, {missed} compiled while running ({coverage:F1}% of the run blocks were precompiled), "
            + $"{unused} precompiled and not reached, {Jit.AheadBytes / (1024.0 * 1024):F1} MB of precompiled code in the arena (budget {Jit.AheadBudget >> 20} MB), "
            + $"{Jit.SpeculativeBytes / (1024.0 * 1024):F1} MB of it speculative and not run (budget {Jit.SpeculativeBudget >> 20} MB), "
            + $"{Jit.EvictedBlocks} speculative blocks evicted ({Jit.EvictedBytes / (1024.0 * 1024):F1} MB), {ArenaUse()}; while running: "
            + string.Join(", ", byModule.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")) + "; " + DescribeMissKinds(modules)
            + $"; of those, {late} queued by the precompilation but reached first by the game, {missed - late} found by no analysis, after: "
            + string.Join(", ", unfoundAfter.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key} {kv.Value}"))
            + "; found by no analysis, by kind: " + string.Join(", ", unfoundKinds.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}"))
            + " (" + string.Join("; ", unfoundLines) + ")"
            + "; precompiled by priority (translated/ran/MB): " + string.Join(", ", Enumerable.Range(0, levels).Where(i => aheadBy[i] > 0)
                .Select(i => $"{(CodePrecompiler.Priority)i} {aheadBy[i]}/{ranBy[i]}/{bytesBy[i] / (1024.0 * 1024):F1}"))
            + "; samples: " + string.Join("; ", lines)
            + $"; code regions found in executable memory outside the modules: {HeapRegions}; short-vector expansions precompiled from the records: {VectorsPrecompiled}";
    }

    /// <summary>
    /// Why the blocks the JIT compiled while the process ran were not precompiled, by the function (exception index)
    /// they are in: the function had other blocks precompiled (the analysis reached it, but not this path, or not in
    /// time), the precompilation never reached the function, or the block is in no known function; and when they first
    /// ran, by tenths of the order in which the process's blocks first ran (late misses point at a full arena or a
    /// frontier that lags behind the game).
    /// </summary>
    private string DescribeMissKinds(LoadedModule[] modules)
    {
        var maps = new ModuleCodeMap[modules.Length];
        for (int i = 0; i < modules.Length; i++)
        {
            maps[i] = ModuleCodeMap.Build(modules[i]);
        }

        var reachedFunctions = new HashSet<uint>();
        var missedBlocks = new List<uint>();
        int outside = 0;
        var ranUses = new List<long>();
        var missedUses = new List<long>();
        foreach (Block block in _code.Blocks)
        {
            bool missed = block.JitState == 2 && !block.Ahead;
            if (block.JitState == 2 && block.FirstUse != 0)
            {
                ranUses.Add(block.FirstUse);
                if (missed)
                {
                    missedUses.Add(block.FirstUse);
                }
            }

            if (!missed && !block.Ahead)
            {
                continue;
            }

            ModuleCodeMap? map = Array.Find(maps, m => m.InCode(block.Start));
            if (map == null)
            {
                outside += missed ? 1 : 0;
                continue;
            }

            uint function = map.FunctionContaining(block.Start);
            if (missed)
            {
                missedBlocks.Add(function);
            }
            else if (function != 0)
            {
                reachedFunctions.Add(function);
            }
        }

        int partial = 0;
        int notReached = 0;
        int noFunction = 0;
        foreach (uint function in missedBlocks)
        {
            if (function == 0)
            {
                noFunction++;
            }
            else if (reachedFunctions.Contains(function))
            {
                partial++;
            }
            else
            {
                notReached++;
            }
        }

        // when they first ran, by tenths of the order in which the process's blocks first ran
        ranUses.Sort();
        int[] tenths = new int[10];
        foreach (long use in missedUses)
        {
            int rank = ranUses.BinarySearch(use);
            tenths[Math.Clamp((int)(10L * Math.Max(0, rank) / Math.Max(1, ranUses.Count)), 0, 9)]++;
        }

        return $"compiled while running, by function: {partial} in functions with precompiled blocks, {notReached} in functions the precompilation never reached, "
            + $"{noFunction} in no indexed function, {outside} outside the modules; "
            + $"by tenth of the run order: {string.Join(" ", tenths)}";
    }

    /// <summary>
    /// Why no analysis reached a block the game ran (diagnostics): it starts a function (reached by a call from code
    /// never translated, or through a pointer), it is the return point of a call, or it follows another kind of
    /// instruction; then, in the function it is in, the computed branches that could reach it (a table branch, a load
    /// or move of a register into PC other than a return) or none ("direct branch").
    /// </summary>
    private static string UnfoundKind(ModuleCodeMap? map, Block block, string previous)
    {
        if (map == null)
        {
            return "outside";
        }

        uint function = map.FunctionContaining(block.Start);
        if (function == block.Start)
        {
            return "function start";
        }

        if (previous.StartsWith("T32_Bl", StringComparison.Ordinal) || previous.StartsWith("A32_Bl", StringComparison.Ordinal))
        {
            return "return point"; // diagnostics only: the decoder's op names (fixed by this build)
        }

        if (function == 0)
        {
            return "no function";
        }

        using AddressSpace.Activation activation = AddressSpace.Use(block.Owner?.Space ?? AddressSpace.Current);
        uint end = map.FunctionEnd(function);
        string computed = ComputedBranchesIn(function, Math.Min(end, block.Start + 0x400), block.Thumb);
        return computed.Length > 0 ? "after " + computed : "direct branch";
    }

    /// <summary>For a block after a table branch (diagnostics): the halfwords before the last TBB/TBH of its function
    /// that precedes it, and the table branch itself, to see how the table's bound is set.</summary>
    private static string TableContext(ModuleCodeMap? map, Block block, string kind)
    {
        if (map == null || !block.Thumb || !kind.Contains("TB", StringComparison.Ordinal))
        {
            return "";
        }

        using AddressSpace.Activation activation = AddressSpace.Use(block.Owner?.Space ?? AddressSpace.Current);
        uint at = map.FunctionContaining(block.Start);
        uint table = 0;
        while (at + 4 <= block.Start && GuestMemory.IsMapped(at + 3))
        {
            ushort first = GuestMemory.Read<ushort>(at);
            if (Decoder.IsThumb32(first))
            {
                if ((first & 0xFFF0) == 0xE8D0 && (GuestMemory.Read<ushort>(at + 2) & 0xFFE0) == 0xF000)
                {
                    table = at;
                }

                at += 4;
                continue;
            }

            at += 2;
        }

        if (table == 0 || !GuestMemory.IsMapped(table - 24))
        {
            return "";
        }

        var words = new System.Text.StringBuilder(" [");
        for (uint half = table - 24; half < table + 4; half += 2)
        {
            words.Append(GuestMemory.Read<ushort>(half).ToString("X4")).Append(half + 2 == table ? " | " : " ");
        }

        return words.Append($"at {table:X8}]").ToString();
    }

    /// <summary>The computed branches other than returns in [start, end) decoded linearly (diagnostics).</summary>
    private static string ComputedBranchesIn(uint start, uint end, bool thumb)
    {
        var kinds = new SortedSet<string>(StringComparer.Ordinal);
        uint at = start;
        while (at + 4 <= end && GuestMemory.IsMapped(at) && GuestMemory.IsMapped(at + 3))
        {
            if (!thumb)
            {
                uint word = GuestMemory.R32(at);
                if (((word & 0x0E50F000) == 0x0610F000 || (word & 0x0E50F000) == 0x0410F000) && ((word >> 16) & 0xF) != 13)
                {
                    kinds.Add("LDR PC"); // LDR PC, [Rn, ...] (register or immediate offset), not a POP
                }
                else if ((word & 0x0DE0F000) == 0x0080F000)
                {
                    kinds.Add("ADD PC");
                }
                else if ((word & 0x0FFFFFF0) == 0x012FFF10 && (word & 0xF) != 14)
                {
                    kinds.Add("BX Rm");
                }

                at += 4;
                continue;
            }

            ushort first = GuestMemory.Read<ushort>(at);
            if (Decoder.IsThumb32(first))
            {
                ushort second = GuestMemory.Read<ushort>(at + 2);
                if ((first & 0xFFF0) == 0xE8D0 && (second & 0xFFE0) == 0xF000)
                {
                    kinds.Add((second & 0x10) != 0 ? "TBH" : "TBB");
                }
                else if ((first & 0xFFF0) == 0xF850 && (second & 0xF000) == 0xF000 && (first & 0xF) != 13)
                {
                    kinds.Add("LDR.W PC"); // not a POP (LDR PC, [SP], #4)
                }
                else if ((first & 0xFFF0) == 0xF8D0 && (second & 0xF000) == 0xF000)
                {
                    kinds.Add("LDR.W PC imm");
                }

                at += 4;
                continue;
            }

            if ((first & 0xFF87) == 0x4487)
            {
                kinds.Add("ADD PC, Rm");
            }
            else if ((first & 0xFF87) == 0x4687)
            {
                kinds.Add("MOV PC, Rm");
            }
            else if ((first & 0xFF87) == 0x4700 && ((first >> 3) & 0xF) != 14)
            {
                kinds.Add("BX Rm");
            }
            else if ((first & 0xFF87) == 0x4780)
            {
                kinds.Add("BLX Rm");
            }

            at += 2;
        }

        return string.Join("+", kinds);
    }

    /// <summary>The native code arena's use (diagnostics): its end and the freed bytes not reused yet.</summary>
    private static string ArenaUse()
    {
        if (!Native.NativeRuntime.IsCreated)
        {
            return "no native arena";
        }

        Native.ExecutableMemory arena = Native.NativeRuntime.Instance.Code;
        return $"arena {arena.Used / (1024.0 * 1024):F1} MB used, {arena.FreeBytes / (1024.0 * 1024):F1} MB of it free for reuse";
    }

    /// <summary>The guest memory block holding code outside every module (diagnostics), by its place: its name can be a
    /// third-party module's.</summary>
    private static string OutsideName(Block block)
    {
        using AddressSpace.Activation activation = AddressSpace.Use(block.Owner?.Space ?? AddressSpace.Current);
        return GuestMemory.Instance?.FindBlock(block.Start) is { } found ? $"memory at 0x{found.Address:X8}, {found.Size / 1024} KB" : "?";
    }

    private static string PreviousInstruction(Block block)
    {
        try
        {
            using AddressSpace.Activation activation = AddressSpace.Use(block.Owner?.Space ?? AddressSpace.Current);
            if (!block.Thumb)
            {
                return GuestMemory.IsMapped(block.Start - 4) ? Decoder.DecodeArm(GuestMemory.R32(block.Start - 4), block.Start - 4).Op.ToString() : "?";
            }

            uint at = block.Start - 4;
            if (GuestMemory.IsMapped(at) && Decoder.IsThumb32(GuestMemory.Read<ushort>(at)))
            {
                uint word = ((uint)GuestMemory.Read<ushort>(at) << 16) | GuestMemory.Read<ushort>(at + 2);
                return Decoder.DecodeThumb32(word, at, false, 14).Op + "?";
            }

            return GuestMemory.IsMapped(block.Start - 2) ? Decoder.DecodeThumb16(GuestMemory.Read<ushort>(block.Start - 2), block.Start - 2, false, 14).Op.ToString() : "?";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return "?";
        }
    }

    /// <summary>Writes the files of the modules whose records grew (session end, and periodically while it runs).</summary>
    public void Save()
    {
        Collect();
        ModuleRecord[] records;
        bool stopped;
        lock (_lock)
        {
            records = [.. _modules];
            stopped = _stopped;
        }

        foreach (ModuleRecord record in records)
        {
            SaveRecord(record);
        }

        if (_store is not { } store)
        {
            return;
        }

        store.Save(final: stopped);
        if (stopped)
        {
            // the process ended: its cache can be the next program's, which has a store of its own
            if (_code.Store == store)
            {
                _code.Store = null;
            }

            store.Dispose();
        }
    }

    private void SaveRecord(ModuleRecord record)
    {
        if (_directory == null)
        {
            return;
        }

        CodeCacheEntry[] entries;
        lock (record.Known)
        {
            if (record.Known.Count == record.SavedCount)
            {
                return;
            }

            entries = [.. record.Known];
            record.SavedCount = entries.Length;
        }

        try
        {
            CodeCacheFile.Write(_directory, record.Module.ImageHash, _configurationKey, entries);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Util.Log.Warn($"Code cache: could not save {record.Module.DisplayName}: {e.Message}");
        }
    }
}
