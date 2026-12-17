using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// ARM64 hot code (<see cref="EnvVars.JitHotCode"/>): the code of a block the guest waits for is placed next to that of the
/// block reached before it, the cold paths apart (<see cref="ExecutableMemory.TryPlaceSplit"/>); a block translated ahead
/// is copied there when the guest first reaches it. Until then that block was never published, so no thread is in the old code, no exit links to it and it can be given back.
/// Most blocks of a large game are translated ahead and never run; they no longer sit between the ones that do.
/// </summary>
public sealed unsafe partial class NativeRuntime
{
    /// <summary>On with <see cref="EnvVars.JitHotCode"/>=1 (tests may change it).</summary>
    public static bool HotCode = PhoneDefaults.On(EnvVars.JitHotCode);

    /// <summary>Blocks moved, their executed and cold bytes, and the blocks that stayed in one piece (statistics).</summary>
    private static long s_movedBlocks, s_movedHotBytes, s_movedColdBytes, s_keptBlocks;

    /// <summary>Of the blocks moved, those that the guest waited for: written there only.</summary>
    private static long s_placedBlocks;

    /// <summary>Blocks written once, where they run, so far.</summary>
    internal static long PlacedInHotCode => Interlocked.Read(ref s_placedBlocks);

    /// <summary>The words of a move record before its fault sites: the executed bytes, the instruction bytes, the address
    /// of the link slots (two words) and the number of fault sites.</summary>
    private const int MoveRecordWords = 5;

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static byte[]? t_record;
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static List<(uint Start, uint End, uint Stub)>? t_sites;

    /// <summary>
    /// A block's code followed by what moving it needs, in a buffer of this thread (valid until the next call):
    /// <see cref="Arm64Emitter.HotBytes"/>, <see cref="Arm64Emitter.InstructionBytes"/>,
    /// <see cref="Arm64Emitter.FaultSites"/> and its link slots. <paramref name="record"/>: the bytes added; 0 when the
    /// block is too long to be split.
    /// </summary>
    internal static ReadOnlySpan<byte> WithMoveRecord(ReadOnlySpan<byte> code, int hotBytes, int instructionBytes, List<(uint Start, uint End, uint Stub)> faultSites,
        nint* slots, out ushort record)
    {
        record = 0;
        int bytes = (MoveRecordWords + 3 * faultSites.Count) * 4;
        if (code.Length > ExecutableMemory.MaxSplitBytes || bytes > ushort.MaxValue)
        {
            return code;
        }

        int length = code.Length + bytes;
        if (t_record == null || t_record.Length < length)
        {
            t_record = new byte[Math.Max(length, 4096)];
        }

        code.CopyTo(t_record);
        Span<uint> words = MemoryMarshal.Cast<byte, uint>(t_record.AsSpan(code.Length, bytes));
        words[0] = (uint)hotBytes;
        words[1] = (uint)instructionBytes;
        words[2] = (uint)(ulong)slots;
        words[3] = (uint)((ulong)slots >> 32);
        words[4] = (uint)faultSites.Count;
        int at = MoveRecordWords;
        foreach ((uint start, uint end, uint stub) in faultSites)
        {
            words[at++] = start;
            words[at++] = end;
            words[at++] = stub;
        }

        record = (ushort)bytes;
        return t_record.AsSpan(0, length);
    }

    /// <summary>
    /// Puts the encoded code of a block that the guest waits for in the hot code, with its link slots' patch sites
    /// (<paramref name="patchSites"/>, per exit) and its fault sites. Null when it stays in one piece: nothing was placed.
    /// </summary>
    internal byte* PlaceInHotCode(Block b, ReadOnlySpan<byte> code, int hotBytes, int instructionBytes, List<(uint Start, uint End, uint Stub)> faultSites,
        List<int> patchSites, nint* slots)
    {
        if (!Code.TryPlaceSplit(code, hotBytes, instructionBytes, out byte* hot, out byte* cold))
        {
            Interlocked.Increment(ref s_keptBlocks);
            return null;
        }

        uint gap = (uint)(cold - hot) - (uint)hotBytes;
        List<(uint Start, uint End, uint Stub)> sites = t_sites ??= [];
        sites.Clear();
        foreach ((uint start, uint end, uint stub) in faultSites)
        {
            sites.Add((Moved(start, hotBytes, gap), Moved(end - 4, hotBytes, gap) + 4, Moved(stub, hotBytes, gap)));
        }

        for (int exit = 0; exit < patchSites.Count; exit++)
        {
            if (patchSites[exit] >= 0)
            {
                slots[exit * 2 + 1] = (nint)(hot + Moved((uint)patchSites[exit], hotBytes, gap));
            }
        }

        SettleInHotCode(b, hot, hotBytes, cold, code.Length - hotBytes, sites);
        Interlocked.Increment(ref s_placedBlocks);
        return hot;
    }

    /// <summary>An offset in the encoded code, from the start of its executed part once its cold one is
    /// <paramref name="gap"/> bytes further.</summary>
    private static uint Moved(uint offset, int hotBytes, uint gap) => offset < (uint)hotBytes ? offset : offset + gap;

    /// <summary>Both parts of a block are where they run: the fault handler and the crash reports know them.</summary>
    private void SettleInHotCode(Block b, byte* hot, int hotBytes, byte* cold, int coldBytes, List<(uint Start, uint End, uint Stub)> sites)
    {
        HostFaultAborts.Register((ulong)hot, sites);
        RegisterCode((nint)hot, hotBytes, b);
        RegisterCode((nint)cold, coldBytes, b);
        Interlocked.Increment(ref s_movedBlocks);
        Interlocked.Add(ref s_movedHotBytes, hotBytes);
        Interlocked.Add(ref s_movedColdBytes, coldBytes);
    }

    /// <summary>
    /// Moves a block's code, which nothing has run yet, to the hot code; the caller publishes it afterwards. Its link
    /// slots get the new patch sites and its fault sites are registered where they now are. Returns the entry: the old
    /// one when the block stays in one piece.
    /// </summary>
    internal nint MoveToHotCode(Block b, nint entry, ref NativeCodeInfo info)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        int size = info.Size;
        int codeBytes = size - info.MoveRecord;
        var words = new ReadOnlySpan<uint>((void*)(entry + codeBytes), info.MoveRecord / 4);
        int hotBytes = (int)words[0];
        int instructionBytes = (int)words[1];
        nint* slots = (nint*)(words[2] | ((ulong)words[3] << 32));
        bool split = Code.TryPlaceSplit(new ReadOnlySpan<byte>((void*)entry, codeBytes), hotBytes, instructionBytes, out byte* hot, out byte* cold);
        uint gap = split ? (uint)(cold - hot) - (uint)hotBytes : 0;
        nint start = split ? (nint)hot : entry;

        List<(uint Start, uint End, uint Stub)> sites = t_sites ??= [];
        sites.Clear();
        for (int at = MoveRecordWords; at + 3 <= words.Length; at += 3)
        {
            sites.Add((Moved(words[at], hotBytes, gap), Moved(words[at + 1] - 4, hotBytes, gap) + 4, Moved(words[at + 2], hotBytes, gap)));
        }

        info = info with
        {
            MoveRecord = 0,
        };
        if (!split)
        {
            HostFaultAborts.Register((ulong)start, sites);
            RegisterCode(entry, codeBytes, b);
            Interlocked.Increment(ref s_keptBlocks);
            CountMove(began);
            return entry;
        }

        for (int exit = 0; exit < info.Exits; exit++)
        {
            nint site = slots[exit * 2 + 1];
            if (site != 0)
            {
                // the kind of the site stays in the low bits (Arm64Emitter.SiteKindMask)
                slots[exit * 2 + 1] = start + (nint)Moved((uint)(site - entry), hotBytes, gap);
            }
        }

        SettleInHotCode(b, hot, hotBytes, cold, codeBytes - hotBytes, sites);
        Code.FreePassing((byte*)entry, size); // not registered anywhere yet (NativeArm64Compiler.Compile)
        info = info with
        {
            Size = hotBytes,
        };
        CountMove(began);
        return start;
    }

    /// <summary>A piece of a block's code is where it runs: crash reports and the code map name the block for it. Code
    /// that waits to be moved is not registered: nothing runs it, and the precompilation's idle threads would hold the
    /// table's lock against the guest threads that reach their first blocks.</summary>
    internal void RegisterCode(nint start, int size, Block b)
    {
        Register(start, size, b);
        if (NativeCodeMap.Enabled)
        {
            NativeCodeMap.Add(start, size, b.Start, b.Thumb);
        }
    }

    /// <summary>Host time of the moves, on the threads that reached the blocks, and of the slowest one (statistics).</summary>
    private static long s_moveTicks, s_slowestMove;

    private static void CountMove(long began)
    {
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - began;
        Interlocked.Add(ref s_moveTicks, ticks);
        if (ticks > Volatile.Read(ref s_slowestMove))
        {
            Volatile.Write(ref s_slowestMove, ticks); // racy on purpose: statistics only
        }
    }

    private static string MoveCostText()
    {
        double perMs = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Interlocked.Read(ref s_moveTicks) / perMs:F1} ms moving them (slowest {Volatile.Read(ref s_slowestMove) * 1000 / perMs:F0} us)");
    }

    /// <summary>The hot code part of the "CPU backend report" line (log and F8 report); empty with the key off.</summary>
    public static string HotCodeText() => HotCode
        ? $"; hot code: {s_movedBlocks} blocks moved when first reached ({s_placedBlocks} written there at once), {s_movedHotBytes / 1024} KB executed and {s_movedColdBytes / 1024} KB cold in {(IsCreated ? Instance.Code.HotChunks : 0)} chunks of {ExecutableMemory.HotChunkBytes / 1024} KB, {s_keptBlocks} in one piece, {MoveCostText()}"
        : "";
}
