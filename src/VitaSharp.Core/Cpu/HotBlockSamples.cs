using System.Globalization;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The guest blocks a thread runs, sampled while an F8 capture records (hot_blocks.tsv): after one pacing check in
/// <see cref="ChecksPerBurst"/> (a pacing check comes every ~0.25 ms of guest time) the dispatcher runs the next
/// <see cref="BurstBlocks"/> blocks one at a time and counts each. Native code chains blocks without telling anyone, so
/// this is what says which of them are hot; the counts are proportional to how often each block runs. Written by the
/// owning thread only, read racily by the capture (statistics).
/// </summary>
public sealed class HotBlockSamples
{
    /// <summary>The capture's file.</summary>
    public const string FileName = "hot_blocks.tsv";

    /// <summary>Blocks counted in a burst.</summary>
    public const int BurstBlocks = 32;

    /// <summary>Pacing checks per burst.</summary>
    public const int ChecksPerBurst = 4;

    /// <summary>The most rows the file holds.</summary>
    private const int MaxRows = 500;

    /// <summary>Distinct blocks counted per thread (a power of two); the blocks that find no room are not counted.</summary>
    private const int Capacity = 8192;

    private const int Probes = 16;

    private static int s_recording;

    private uint[]? _keys; // address, bit 0: Thumb; 0: free
    private int[]? _counts;
    // the JIT block profile (JitBlockProfile.Enabled): native runs of each block in a burst, and those that returned to the
    // dispatcher instead of going on in native code; null without the key
    private int[]? _nativeRuns;
    private int[]? _dispatcherReturns;
    private int _lastSlot = -1;
    private int _recording;
    private int _left;
    private int _checks;

    /// <summary>A capture records: the threads count (each reads it when it enters <see cref="CpuCore.Run"/>).</summary>
    public static bool Enabled { get; set; }

    /// <summary>A recording begins: every thread starts its counts again.</summary>
    public static void Begin()
    {
        Interlocked.Increment(ref s_recording);
        Enabled = true;
    }

    /// <summary>The dispatcher is at a pacing check.</summary>
    internal void PacingCheck()
    {
        if (++_checks < ChecksPerBurst)
        {
            return;
        }

        _checks = 0;
        _left = BurstBlocks;
        if (_keys == null)
        {
            _counts = new int[Capacity];
            _keys = new uint[Capacity];
        }

        if (_nativeRuns == null && JitBlockProfile.Enabled)
        {
            _nativeRuns = new int[Capacity];
            _dispatcherReturns = new int[Capacity];
        }

        if (_recording != Volatile.Read(ref s_recording))
        {
            _recording = s_recording;
            Array.Clear(_keys);
            Array.Clear(_counts!);
            if (_nativeRuns != null)
            {
                Array.Clear(_nativeRuns);
                Array.Clear(_dispatcherReturns!);
            }
        }
    }

    /// <summary>The dispatcher is about to run the block at <paramref name="pc"/>: counted in a burst. True: this turn
    /// runs one block only.</summary>
    internal bool Turn(uint pc, bool thumb)
    {
        if (_left == 0)
        {
            return false;
        }

        _left--;
        _lastSlot = -1;
        uint key = pc | (thumb ? 1u : 0u);
        uint at = (key * 0x9E3779B1u) >> 19;
        for (int i = 0; i < Probes; i++, at = (at + 1) & (Capacity - 1))
        {
            uint held = _keys![at];
            if (held == key || held == 0)
            {
                _keys[at] = key;
                _counts![at]++;
                _lastSlot = (int)at;
                break;
            }
        }

        return true;
    }

    /// <summary>The JIT block profile: the block this turn counted ran in native code and returned; <paramref name="toDispatcher"/>:
    /// for a reason of its own (an exit, a callout that stops, an unlinked or missed exit), not at the pacing stop a burst
    /// asks for, where its exit would have gone on in native code (a linked branch or the dispatch table).</summary>
    internal void NativeReturned(bool toDispatcher)
    {
        int slot = _lastSlot;
        _lastSlot = -1;
        if (slot < 0 || _nativeRuns == null)
        {
            return;
        }

        _nativeRuns[slot]++;
        if (toDispatcher)
        {
            _dispatcherReturns![slot]++;
        }
    }

    /// <summary>Bytes the JIT block profile's counters hold (0 without <see cref="JitBlockProfile.Enabled"/>).</summary>
    public long ProfileBytes => _nativeRuns == null ? 0 : 2L * sizeof(int) * _nativeRuns.Length;

    /// <summary>The blocks counted in the current recording, with their native runs and returns to the dispatcher (0 without
    /// the JIT block profile).</summary>
    internal IEnumerable<(uint Pc, bool Thumb, int Count, int NativeRuns, int DispatcherReturns)> ProfileCounts()
    {
        if (_keys == null || _recording != Volatile.Read(ref s_recording))
        {
            yield break;
        }

        for (int i = 0; i < Capacity; i++)
        {
            if (_keys[i] != 0)
            {
                yield return (_keys[i] & ~1u, (_keys[i] & 1) != 0, _counts![i], _nativeRuns?[i] ?? 0, _dispatcherReturns?[i] ?? 0);
            }
        }
    }

    /// <summary>The blocks counted in the current recording.</summary>
    internal IEnumerable<(uint Pc, bool Thumb, int Count)> Counts()
    {
        if (_keys == null || _recording != Volatile.Read(ref s_recording))
        {
            yield break;
        }

        for (int i = 0; i < Capacity; i++)
        {
            if (_keys[i] != 0)
            {
                yield return (_keys[i] & ~1u, (_keys[i] & 1) != 0, _counts![i]);
            }
        }
    }

    /// <summary>The lines of <see cref="FileName"/>, the most run block first.</summary>
    public static IEnumerable<string> Lines(IEnumerable<(string Thread, HotBlockSamples Samples)> threads)
    {
        var rows = threads.SelectMany(t => t.Samples.Counts().Select(c => (t.Thread, c.Pc, c.Thumb, c.Count))).OrderByDescending(r => r.Count).ToList();
        yield return string.Create(CultureInfo.InvariantCulture, $"# thread\taddress\tmode\texecutions (sampled; all blocks: {rows.Sum(r => (long)r.Count)})");
        foreach ((string thread, uint pc, bool thumb, int count) in rows.Take(MaxRows))
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{thread}\t0x{pc:X8}\t{(thumb ? 'T' : 'A')}\t{count}");
        }
    }
}
