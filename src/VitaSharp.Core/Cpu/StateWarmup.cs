using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu;

/// <summary>
/// Translates the blocks a game runs right after a save state (<see cref="StateBlockList"/>) during its load, so that the
/// game does not wait for them afterwards: FIFA 13 on a phone asked for ~70 thousand blocks in the 10 s after a load, each
/// ~2.6 s late, at 26 to 45 frames per second instead of 50. While the state's file is read the game still runs and only
/// the JIT workers' number of threads translate, behind its requests; once its memory is in place, with the game stopped,
/// every core does, for <see cref="StoppedLimit"/> at most. Nothing goes on after that: what is left is dropped and
/// translated when the game asks for it, as without this class. A background rest would have work only while the game's
/// requests leave the CPU free, and a low-priority thread that loses its core in the middle of a block keeps the game
/// waiting for that block. The blocks go where they run at once (<see cref="Block.FromState"/>).
/// </summary>
internal sealed class StateWarmup(BlockCache code, AddressSpace? space) : IDisposable
{
    /// <summary>On with <see cref="EnvVars.StateWarmup"/>=1 only, on the phone too until it is measured there (tests may
    /// change it).</summary>
    public static bool Enabled { get; set; } = EnabledBy(Environment.GetEnvironmentVariable(EnvVars.StateWarmup));

    /// <summary>The longest the game stays stopped for the translation.</summary>
    public static readonly TimeSpan StoppedLimit = TimeSpan.FromMilliseconds(800);

    /// <summary>The longest <see cref="Stop"/> waits for the blocks being translated (well under a millisecond each, more on
    /// a thread that lost its core). A thread that is not done by then is left to end by itself after its block.</summary>
    public static readonly TimeSpan StopLimit = TimeSpan.FromMilliseconds(250);

    private static string? s_lastLoad;

    private readonly object _lock = new();
    private Run? _run;
    private int _translated;
    private bool _disposed;

    /// <summary>One translation of a list. Its threads know only their own run, so one that outlives <see cref="Stop"/>
    /// never takes a block of the next run.</summary>
    private sealed class Run(IReadOnlyList<(uint Pc, bool Thumb)> blocks, bool gameStopped)
    {
        public readonly IReadOnlyList<(uint Pc, bool Thumb)> Blocks = blocks;
        public readonly bool GameStopped = gameStopped;
        public readonly List<Thread> Threads = [];
        public readonly ManualResetEventSlim AllDone = new();
        public int Next;
        public int Done;
        public volatile bool Stop;
    }

    /// <summary>Test point: called by a worker before each block, with the warm-up it works for.</summary>
    internal static Action<StateWarmup>? Translating { get; set; }

    /// <summary>The translation was told to end (tests).</summary>
    internal bool Stopping => Volatile.Read(ref _run) is not { Stop: false };

    /// <summary>The threads of the last run that did not end yet (tests).</summary>
    internal int LiveThreads => Volatile.Read(ref _run)?.Threads.Count(static thread => thread.IsAlive) ?? 0;

    /// <summary>Blocks translated so far.</summary>
    public int Translated => Volatile.Read(ref _translated);

    /// <summary>The last load's line for the session report (log and F8), with the frames after it
    /// (<see cref="StateLoadFrames"/>), whether or not it translated; null before the first one.</summary>
    public static string? Line
    {
        get
        {
            string? load = Volatile.Read(ref s_lastLoad);
            string? frames = StateLoadFrames.Text(EmulationPause.ActiveHostTicks);
            if (load == null && frames == null)
            {
                return null;
            }

            return "PERF load state: " + (load ?? "nothing translated during the load") + (frames == null ? "" : "; " + frames);
        }
    }

    /// <summary>What the variable's value means: 1 is on, anything else and unset is off.</summary>
    internal static bool EnabledBy(string? value) => IdleSavings.AskedFor(value);

    /// <summary>The summary of a load, kept for <see cref="Line"/>.</summary>
    public static string Report(int listed, int before, int stopped, int dropped, double stoppedMs, long? asked)
    {
        string after = asked is { } count ? $"{count} asked for by the game in the {CodeCache.StateAskedSeconds} s after" : "the game goes on";
        string text = string.Create(CultureInfo.InvariantCulture,
            $"{listed} blocks in the list, {before} translated with the game running and {stopped} in {stoppedMs:F0} ms with it stopped, 0 in the background after it, {dropped} dropped; {after}");
        Volatile.Write(ref s_lastLoad, text);
        return text;
    }

    /// <summary>Another load: the line no longer tells of the one before.</summary>
    internal static void ForgetReport()
    {
        Volatile.Write(ref s_lastLoad, null);
    }

    /// <summary>The game still runs: translates behind its requests until <see cref="Stop"/>.</summary>
    public void Start(IReadOnlyList<(uint Pc, bool Thumb)> blocks) => Start(blocks, Jit.WorkerCount, gameStopped: false);

    /// <summary>The game is stopped with the state's memory in place: translates on every core until all blocks have code
    /// or <paramref name="limit"/> passed, and ends. Returns how many blocks of the list were not reached.</summary>
    public int TranslateStopped(IReadOnlyList<(uint Pc, bool Thumb)> blocks, TimeSpan limit)
    {
        if (Start(blocks, Environment.ProcessorCount, gameStopped: true) is not { } run)
        {
            return blocks.Count;
        }

        run.AllDone.Wait(limit);
        Stop();
        return blocks.Count - Volatile.Read(ref run.Done);
    }

    private Run? Start(IReadOnlyList<(uint Pc, bool Thumb)> blocks, int workers, bool gameStopped)
    {
        lock (_lock)
        {
            Stop();
            if (_disposed || blocks.Count == 0)
            {
                return null;
            }

            var run = new Run(blocks, gameStopped);
            for (int i = 0; i < Math.Min(workers, blocks.Count); i++)
            {
                run.Threads.Add(new Thread(() => Work(run))
                {
                    IsBackground = true,
                    Name = $"JIT state {i}",
                    Priority = Jit.WorkerPriority,
                });
            }

            Volatile.Write(ref _run, run);
            foreach (Thread thread in run.Threads)
            {
                HostThreads.StartProcessWide(thread);
            }

            return run;
        }
    }

    /// <summary>Ends the translation and waits for its threads, <see cref="StopLimit"/> at most in all. A thread left behind
    /// ends with its block, which <see cref="BlockCache.Get"/> checks against the memory it finds then, as it does for the
    /// JIT workers, which nobody waits for either.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            if (_run is not { Stop: false } run)
            {
                return;
            }

            run.Stop = true;
            run.AllDone.Set();
            long started = Stopwatch.GetTimestamp();
            int left = 0;
            foreach (Thread thread in run.Threads)
            {
                TimeSpan wait = StopLimit - Stopwatch.GetElapsedTime(started);
                if (!thread.Join(wait > TimeSpan.Zero ? wait : TimeSpan.Zero))
                {
                    left++;
                }
            }

            if (left > 0)
            {
                Log.Warn($"Load state: {left} translation threads still in a block after {StopLimit.TotalMilliseconds:F0} ms; not waited for");
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            Stop();
        }
    }

    private void Work(Run run)
    {
        NativeThread.Register("JIT state", NativeThread.Role.JitWorker);
        using AddressSpace.Activation activation = AddressSpace.Use(space);
        while (!run.Stop)
        {
            if (!run.GameStopped && Jit.RequestsWaiting)
            {
                Thread.Sleep(1);
                continue;
            }

            int index = Interlocked.Increment(ref run.Next) - 1;
            if (index >= run.Blocks.Count)
            {
                return;
            }

            Translating?.Invoke(this);
            (uint pc, bool thumb) = run.Blocks[index];
            if (!Translate(pc, thumb))
            {
                run.Next = run.Blocks.Count; // no room: the others end too
                run.AllDone.Set();
                return;
            }

            if (Interlocked.Increment(ref run.Done) == run.Blocks.Count)
            {
                run.AllDone.Set();
            }
        }
    }

    /// <summary>Gives a block code unless it has some; false when the arena's room is the game's
    /// (<see cref="Jit.ArenaKeptForRequests"/>).</summary>
    private bool Translate(uint pc, bool thumb)
    {
        if (Jit.ArenaLeft() <= Jit.ArenaKeptForRequests)
        {
            return false;
        }

        try
        {
            if (Jit.CompileAheadOne(code.Get(pc, thumb), (byte)CodePrecompiler.Priority.Cached, fromState: true))
            {
                Interlocked.Increment(ref _translated);
            }
        }
        catch (OutOfMemoryException)
        {
            return false;
        }
        catch (Exception e)
        {
            Log.WarnOnce($"jit-state-{e.GetType().Name}", $"[JIT] {pc:X8} of the state's list not translated: {e.GetType().Name} {e.Message}");
        }

        return true;
    }
}
