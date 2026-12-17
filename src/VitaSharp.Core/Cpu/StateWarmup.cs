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
/// every core does, for <see cref="StoppedLimit"/> at most; what is left goes on in the background, again behind the
/// game's requests. The blocks go where they run at once (<see cref="Block.FromState"/>).
/// </summary>
internal sealed class StateWarmup(BlockCache code, AddressSpace? space) : IDisposable
{
    /// <summary>On with <see cref="EnvVars.StateWarmup"/>=1 and by default on the phone (tests may change it).</summary>
    public static bool Enabled { get; set; } = PhoneDefaults.On(EnvVars.StateWarmup);

    /// <summary>The longest the game stays stopped for the translation.</summary>
    public static readonly TimeSpan StoppedLimit = TimeSpan.FromMilliseconds(800);

    private static string? s_lastLine;

    private readonly object _lock = new();
    private readonly List<Thread> _threads = [];
    private readonly ManualResetEventSlim _allDone = new();
    private IReadOnlyList<(uint Pc, bool Thumb)> _blocks = [];
    private int _next;
    private int _done;
    private int _translated;
    private bool _disposed;
    private volatile bool _stop;
    private volatile bool _gameStopped;

    /// <summary>Test point: called by a worker before each block, with the warm-up it works for.</summary>
    internal static Action<StateWarmup>? Translating { get; set; }

    /// <summary>The translation was told to end (tests).</summary>
    internal bool Stopping => _stop;

    /// <summary>Blocks translated so far.</summary>
    public int Translated => Volatile.Read(ref _translated);

    /// <summary>The last load's line for the session report (log and F8); null before the first one.</summary>
    public static string? Line => Volatile.Read(ref s_lastLine);

    /// <summary>The summary of a load, kept for <see cref="Line"/>.</summary>
    public static string Report(int listed, int before, int stopped, double stoppedMs, long? asked)
    {
        string after = asked is { } count ? $"{count} asked for by the game in the {CodeCache.StateAskedSeconds} s after" : "the game goes on";
        string text = string.Create(CultureInfo.InvariantCulture,
            $"{listed} blocks in the list, {before} translated with the game running and {stopped} in {stoppedMs:F0} ms with it stopped; {after}");
        Volatile.Write(ref s_lastLine, "PERF load state: " + text);
        return text;
    }

    /// <summary>The game still runs: translates behind its requests until <see cref="Stop"/>.</summary>
    public void Start(IReadOnlyList<(uint Pc, bool Thumb)> blocks) => Start(blocks, Jit.WorkerCount, gameStopped: false);

    /// <summary>The game is stopped with the state's memory in place: translates on every core until all blocks have code
    /// or <paramref name="limit"/> passed; the rest goes on in the background.</summary>
    public void TranslateStopped(IReadOnlyList<(uint Pc, bool Thumb)> blocks, TimeSpan limit)
    {
        Start(blocks, Environment.ProcessorCount, gameStopped: true);
        _allDone.Wait(limit);
        _gameStopped = false;
    }

    /// <summary>Waits until the list is done (tests).</summary>
    internal bool Wait(TimeSpan limit) => _allDone.Wait(limit);

    private void Start(IReadOnlyList<(uint Pc, bool Thumb)> blocks, int workers, bool gameStopped)
    {
        lock (_lock)
        {
            Stop();
            if (_disposed || blocks.Count == 0)
            {
                return;
            }

            _blocks = blocks;
            _next = 0;
            _done = 0;
            _stop = false;
            _gameStopped = gameStopped;
            _allDone.Reset();
            for (int i = 0; i < Math.Min(workers, blocks.Count); i++)
            {
                bool stays = i < Jit.WorkerCount;
                var thread = new Thread(() => Work(stays))
                {
                    IsBackground = true,
                    Name = $"JIT state {i}",
                    Priority = Jit.WorkerPriority,
                };
                _threads.Add(thread);
                HostThreads.StartProcessWide(thread);
            }
        }
    }

    /// <summary>Ends the translation and waits for its threads: the guest memory they read may go.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stop = true;
            foreach (Thread thread in _threads)
            {
                thread.Join();
            }

            _threads.Clear();
            _allDone.Set();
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

    private void Work(bool stays)
    {
        NativeThread.Register("JIT state", NativeThread.Role.JitWorker);
        using AddressSpace.Activation activation = AddressSpace.Use(space);
        while (!_stop)
        {
            if (!_gameStopped)
            {
                if (!stays)
                {
                    return;
                }

                if (Jit.RequestsWaiting)
                {
                    Thread.Sleep(1);
                    continue;
                }
            }

            int index = Interlocked.Increment(ref _next) - 1;
            if (index >= _blocks.Count)
            {
                return;
            }

            Translating?.Invoke(this);
            (uint pc, bool thumb) = _blocks[index];
            if (!Translate(pc, thumb))
            {
                _stop = true;
                _allDone.Set();
                return;
            }

            if (Interlocked.Increment(ref _done) == _blocks.Count)
            {
                _allDone.Set();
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
