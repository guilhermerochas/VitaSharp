using System.Diagnostics;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// The blocks a save state's load translates (<see cref="StateWarmup"/>) and the record of what the game runs after it
/// (<see cref="StateBlockList"/>), for the next load.
/// </summary>
public sealed partial class CodeCache
{
    /// <summary>The played seconds after a load in which the game's requests are counted.</summary>
    internal const int StateAskedSeconds = 10;

    /// <summary>The played seconds after a load whose blocks are recorded.</summary>
    internal const int StateRecordSeconds = 30;

    private StateLoad? _stateLoad;

    /// <summary>One load, from its start until its blocks are recorded.</summary>
    private sealed class StateLoad(ulong game, ulong state, List<StateBlock> listed, StateWarmup warmup) : IDisposable
    {
        public ulong Game { get; } = game;
        public ulong State { get; } = state;
        public List<StateBlock> Listed { get; } = listed;
        public StateWarmup Warmup { get; } = warmup;
        public Timer? EachSecond;
        public int PlayedSeconds;
        public int TranslatedBefore;
        public int TranslatedStopped;
        public int Dropped;
        public double StoppedMs;

        /// <summary>The game's requests and the order of first use (<see cref="Jit.NextUse"/>) when it went on.</summary>
        public long AskedBefore, UsesBefore;

        public void Dispose()
        {
            EachSecond?.Dispose();
            Warmup.Dispose();
        }
    }

    /// <summary>A load of the state <paramref name="state"/> begins (keys: <see cref="StateBlockList.KeyOf"/>); the game
    /// still runs.</summary>
    internal void StateLoading(ulong game, ulong state)
    {
        if (!StateWarmup.Enabled || !Jit.Enabled || _directory == null)
        {
            return;
        }

        List<StateBlock> listed = StateBlockList.Read(_directory, game, state, _configurationKey);
        var load = new StateLoad(game, state, listed, new StateWarmup(_code, _code.Space ?? AddressSpace.Current));
        StateLoad? previous;
        lock (_lock)
        {
            if (_stopped)
            {
                return;
            }

            previous = _stateLoad;
            _stateLoad = load;
        }

        previous?.Dispose();
        load.Warmup.Start(TargetsOf(listed));
    }

    /// <summary>The guest memory is about to be replaced: the translation stops, and what an earlier load was still to
    /// record is of another course of the game.</summary>
    internal void StatePaused()
    {
        if (_stateLoad is { } load)
        {
            load.EachSecond?.Dispose();
            load.Warmup.Stop();
        }
    }

    /// <summary>The load failed or was refused: nothing of it goes on, and nothing is recorded for its state.</summary>
    internal void StateDropped()
    {
        Interlocked.Exchange(ref _stateLoad, null)?.Dispose();
    }

    /// <summary>The warm-up of the load in course or last done (tests).</summary>
    internal StateWarmup? Warmup => _stateLoad?.Warmup;

    /// <summary>The state's memory is in place and its code checked (<see cref="BlockCache.Revalidate"/>), the game still
    /// stopped: the blocks of the list get code now, for <paramref name="limit"/> at most.</summary>
    internal void StateLoaded(TimeSpan limit)
    {
        if (_stateLoad is not { } load)
        {
            return;
        }

        long started = Stopwatch.GetTimestamp();
        load.TranslatedBefore = load.Warmup.Translated;
        load.Dropped = load.Warmup.TranslateStopped(TargetsOf(load.Listed), limit);
        load.TranslatedStopped = load.Warmup.Translated - load.TranslatedBefore;
        load.StoppedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        load.AskedBefore = JitRequests.Shared.Asked;
        load.UsesBefore = Jit.NextUse();
        Log.Info($"Load state: {StateWarmup.Report(load.Listed.Count, load.TranslatedBefore, load.TranslatedStopped, load.Dropped, load.StoppedMs, asked: null)}");
        lock (_lock)
        {
            if (!_stopped && _stateLoad == load)
            {
                load.EachSecond = new Timer(_ => StateSecond(load), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
        }
    }

    private void StateSecond(StateLoad load)
    {
        if (EmulationPause.IsPaused)
        {
            return; // only played time counts
        }

        int seconds = Interlocked.Increment(ref load.PlayedSeconds);
        if (seconds == StateAskedSeconds)
        {
            long asked = JitRequests.Shared.Asked - load.AskedBefore;
            Log.Info($"Load state: {StateWarmup.Report(load.Listed.Count, load.TranslatedBefore, load.TranslatedStopped, load.Dropped, load.StoppedMs, asked)}");
        }

        if (seconds == StateRecordSeconds)
        {
            load.EachSecond?.Dispose();
            RecordState(load);
        }
    }

    /// <summary>Records what the game ran since the load (tests do not wait for the time).</summary>
    internal void RecordStateNow()
    {
        if (_stateLoad is { } load)
        {
            RecordState(load);
        }
    }

    /// <summary>
    /// Writes the load's list: the blocks that ran since it, in that order; then those of the list before that ran earlier
    /// in this session (a kept translation runs without being noticed again); then the ones that did not run this time, up
    /// to half of the others, so that another course of the game finds its blocks and the list stays bounded.
    /// </summary>
    private void RecordState(StateLoad load)
    {
        ModuleRecord[] records;
        lock (_lock)
        {
            if (_stopped || _stateLoad != load)
            {
                return;
            }

            records = [.. _modules];
        }

        var since = new List<(long Use, StateBlock Block)>();
        var earlier = new HashSet<StateBlock>();
        foreach (Block block in _code.Blocks)
        {
            if (HasRun(block) && EntryOf(records, block) is { } entry)
            {
                long use = block.FirstRan > load.UsesBefore ? block.FirstRan : block.FirstUse;
                if (use > load.UsesBefore)
                {
                    since.Add((use, entry));
                }
                else
                {
                    earlier.Add(entry);
                }
            }
        }

        since.Sort(static (a, b) => a.Use.CompareTo(b.Use));
        var blocks = new List<StateBlock>(since.Count + load.Listed.Count);
        blocks.AddRange(since.Select(static item => item.Block));
        var known = new HashSet<StateBlock>(blocks);
        blocks.AddRange(load.Listed.Where(block => earlier.Contains(block) && known.Add(block)));
        blocks.AddRange(load.Listed.Where(known.Add).Take(blocks.Count / 2));
        if (blocks.Count == 0)
        {
            return;
        }

        try
        {
            StateBlockList.Write(_directory!, load.Game, load.State, _configurationKey, blocks);
            Log.Info($"Load state: {blocks.Count} blocks recorded for the next load of this state ({since.Count} first reached after this one)");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"Load state: the list of blocks was not written: {e.Message}");
        }
    }

    /// <summary>The module image and position of a block; null outside every record.</summary>
    private static StateBlock? EntryOf(ModuleRecord[] records, Block block)
    {
        foreach (ModuleRecord record in records)
        {
            foreach (KeyValuePair<int, SegmentInfo> segment in record.Module.Segments)
            {
                uint offset = block.Start - segment.Value.Address;
                if (block.Start >= segment.Value.Address && offset < segment.Value.Size)
                {
                    return new StateBlock(record.Module.ImageHash, new CodeCacheEntry(segment.Key, offset, block.Thumb));
                }
            }
        }

        return null;
    }

    /// <summary>Where a list's blocks are now, in its order; those of no loaded image are left out.</summary>
    private List<(uint Pc, bool Thumb)> TargetsOf(List<StateBlock> listed)
    {
        var modules = new Dictionary<ulong, LoadedModule>();
        lock (_lock)
        {
            foreach (ModuleRecord record in _modules)
            {
                modules[record.Module.ImageHash] = record.Module;
            }
        }

        var targets = new List<(uint Pc, bool Thumb)>(listed.Count);
        foreach (StateBlock block in listed)
        {
            if (modules.TryGetValue(block.ImageHash, out LoadedModule? module) && module.Segments.TryGetValue(block.Entry.Segment, out SegmentInfo segment) && block.Entry.Offset < segment.Size)
            {
                targets.Add((segment.Address + block.Entry.Offset, block.Entry.Thumb));
            }
        }

        return targets;
    }
}
