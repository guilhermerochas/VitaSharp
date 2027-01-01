using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// VITASHARP_GXM_HELD_SHARE=1: the uniform copies of a held scene's kick (Gxm.SnapshotHeldDraws) are shared with the GPU
/// worker when it is waiting inside the queue (<see cref="GpuQueue.WorkerWait(System.Func{bool}, object, int, GpuQueue.IWaitSubject?)"/>:
/// the display release the scene is held behind, or an earlier one). The game's thread splits the draws into chunks of
/// <see cref="ChunkDraws"/>, publishes them here and wakes the worker; the worker takes chunks and copies their bound
/// uniform buffers while the game's thread copies the geometry, then the game's thread takes the chunks left and returns
/// from the kick only once every chunk, the worker's too, is copied. On the console the vertex phase reads that memory
/// when the scene is kicked and the game may write it right after sceGxmEndScene returns: every byte is still copied
/// before the kick returns, as on the serial path (the earlier attempts that let the worker copy after the kick raced
/// the game's next writes). A worker that is not waiting (busy in a command) takes nothing and the game's thread copies
/// everything, as before. One instance per queue (one worker); the chunks are claimed with a compare-and-swap on one
/// word that also holds the kick's generation, so a stale claim of an earlier kick can never take a chunk of a later
/// one. Nothing is allocated per kick.
/// </summary>
public sealed class HeldKickShare
{
    /// <summary>Draws per chunk: ~30-60 µs of copies on the phone, the longest the game's thread waits for the worker.</summary>
    public const int ChunkDraws = 32;

    /// <summary>On by <see cref="EnvVars.GxmHeldShare"/>=1 (off by default until measured on the phone); tests switch it.</summary>
    internal static bool Enabled { get; set; } = Environment.GetEnvironmentVariable(EnvVars.GxmHeldShare) == "1";

    /// <summary>Copies the bound uniform buffers of draws [start, end) of the list; the last argument is true on the
    /// GPU worker (Gxm installs it).</summary>
    public static Action<List<DrawCommand>, int, int, bool>? CopyChunk;

    private const int IndexBits = 20;
    private const long IndexMask = (1L << IndexBits) - 1;

    // generation (bits 40-63) | chunks (bits 20-39) | next chunk to take (bits 0-19)
    private long _state;
    private int _completed;
    private List<DrawCommand>? _draws;
    private object? _workerMonitor;
    private int _workerChunks;
    private int _owner;
    private volatile bool _workerFailed;

    /// <summary>Tests: called on the worker once it took a chunk, before it copies it.</summary>
    internal static Action? WorkerTookChunk { get; set; }

    /// <summary>Tests: called on the worker once it copied a chunk, before the chunk counts as done.</summary>
    internal static Action? WorkerCopiedChunk { get; set; }

    /// <summary>Tests: called on the game's thread after the geometry, before it takes the chunks left.</summary>
    internal static Action? BeforeGuestChunks { get; set; }

    /// <summary>Tests: the game's thread waits for a chunk the worker is still copying.</summary>
    internal bool GuestWaits => _guestWaits;

    private volatile bool _guestWaits;

    private static long ChunkCount(long state) => (state >> IndexBits) & IndexMask;

    private static long NextChunk(long state) => state & IndexMask;

    /// <summary>The worker is waiting in the queue (<see cref="WorkerWaitsOn"/>): a kick now can share its copies.</summary>
    public bool WorkerWaiting => Volatile.Read(ref _workerMonitor) != null;

    /// <summary>A kick's chunks are waiting to be taken.</summary>
    public bool HasWork
    {
        get
        {
            long state = Volatile.Read(ref _state);
            return NextChunk(state) < ChunkCount(state);
        }
    }

    /// <summary>GPU worker: it waits on <paramref name="monitor"/> (null: it stopped waiting). A kick pulses it.
    /// A full fence (Dekker with <see cref="Run"/>): either the worker sees the kick's chunks before it sleeps, or the
    /// kick sees the monitor and pulses it.</summary>
    internal void WorkerWaitsOn(object? monitor) => Interlocked.Exchange(ref _workerMonitor, monitor);

    /// <summary>GPU worker, in its wait: copies chunks of a published kick until none is left; true if it copied any.</summary>
    internal bool Help()
    {
        bool helped = false;
        while (TryCopyOne(worker: true))
        {
            helped = true;
        }

        return helped;
    }

    /// <summary>
    /// Game thread, at a held scene's kick, under the hold's lock: publishes the draws' uniform copies to the worker,
    /// runs <paramref name="geometry"/> meanwhile, copies the chunks left and waits for the worker's. Returns the chunks
    /// the worker copied in <paramref name="workerChunks"/> and the Stopwatch ticks the game's thread waited for them
    /// in <paramref name="waitTicks"/>; false (nothing done) when another kick is using the share (the processes of a
    /// session share one queue: the caller copies serially). The caller must not be inside a
    /// <see cref="UniformArena.Access"/> scope (the wait would hold up a detach).
    /// </summary>
    internal bool TryRun(List<DrawCommand> draws, Action<List<DrawCommand>> geometry, out int chunks, out int workerChunks, out long waitTicks)
    {
        waitTicks = 0;
        workerChunks = 0;
        chunks = 0;
        if (Interlocked.CompareExchange(ref _owner, 1, 0) != 0)
        {
            return false;
        }

        try
        {
            workerChunks = Run(draws, geometry, out chunks, out waitTicks);
            return true;
        }
        finally
        {
            Volatile.Write(ref _owner, 0);
        }
    }

    private int Run(List<DrawCommand> draws, Action<List<DrawCommand>> geometry, out int chunks, out long waitTicks)
    {
        waitTicks = 0;
        chunks = (draws.Count + ChunkDraws - 1) / ChunkDraws;
        long generation = (Volatile.Read(ref _state) >> (2 * IndexBits)) + 1;
        _draws = draws;
        Volatile.Write(ref _completed, 0);
        Volatile.Write(ref _workerChunks, 0);
        // a full fence: the draws and the reset counters are seen before the chunks can be taken, and the monitor is
        // read after the chunks are published (WorkerWaitsOn)
        Interlocked.Exchange(ref _state, (generation << (2 * IndexBits)) | ((long)chunks << IndexBits));
        if (Volatile.Read(ref _workerMonitor) is { } monitor)
        {
            lock (monitor)
            {
                Monitor.PulseAll(monitor);
            }
        }

        try
        {
            geometry(draws);
            BeforeGuestChunks?.Invoke();
            while (TryCopyOne(worker: false))
            {
            }
        }
        finally
        {
            // also after a failure here (the geometry, a chunk): the chunks nobody took are closed, and the kick does
            // not return before the chunks the worker took are done (it still reads the list)
            CloseUntakenChunks();
            waitTicks = WaitForChunks(chunks);
            _draws = null;
            if (_workerFailed)
            {
                // what the worker's failed chunk left is copied here, still before the kick returns (copying the
                // draws whose uniforms are already copied does nothing)
                _workerFailed = false;
                CopyChunk!(draws, 0, draws.Count, false);
            }
        }

        return Volatile.Read(ref _workerChunks);
    }

    /// <summary>Takes every chunk still free at once and counts it done without copying it.</summary>
    private void CloseUntakenChunks()
    {
        while (true)
        {
            long state = Volatile.Read(ref _state);
            long next = NextChunk(state);
            long count = ChunkCount(state);
            if (next >= count)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _state, state - next + count, state) == state)
            {
                Interlocked.Add(ref _completed, (int)(count - next));
                return;
            }
        }
    }

    /// <summary>Waits until all <paramref name="chunks"/> are done; the Stopwatch ticks it waited.</summary>
    private long WaitForChunks(int chunks)
    {
        if (Volatile.Read(ref _completed) >= chunks)
        {
            return 0;
        }

        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        _guestWaits = true;
        var spin = new SpinWait();
        while (Volatile.Read(ref _completed) < chunks)
        {
            spin.SpinOnce(sleep1Threshold: -1);
        }

        _guestWaits = false;
        return System.Diagnostics.Stopwatch.GetTimestamp() - began;
    }

    private bool TryCopyOne(bool worker)
    {
        while (true)
        {
            long state = Volatile.Read(ref _state);
            long next = NextChunk(state);
            if (next >= ChunkCount(state))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _state, state + 1, state) != state)
            {
                continue;
            }

            // the kick waits for this chunk before it resets anything: the list is this generation's
            List<DrawCommand> draws = _draws!;
            if (worker)
            {
                WorkerTookChunk?.Invoke();
            }

            int start = (int)next * ChunkDraws;
            try
            {
                CopyChunk!(draws, start, Math.Min(draws.Count, start + ChunkDraws), worker);
                if (worker)
                {
                    WorkerCopiedChunk?.Invoke();
                    Interlocked.Increment(ref _workerChunks);
                }
            }
            catch (Exception e) when (worker)
            {
                // the worker goes on with its wait and passes the hold; the game's thread copies the chunk
                _workerFailed = true;
                Log.WarnOnce("gxm-held-share-worker", $"[gpu] the GPU worker's copy of a held kick's chunk failed: {e.Message}");
            }
            finally
            {
                // release: the chunk's copies before the kick returns (also after a failed copy: the kick never hangs)
                Interlocked.Increment(ref _completed);
            }

            return true;
        }
    }
}
