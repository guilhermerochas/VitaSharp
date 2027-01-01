using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Ordered queue of GPU work executed on a dedicated worker thread. Without a backend (headless runs) the
/// commands are simply retired, so notifications and sync points still advance and games keep running.
/// </summary>
public sealed partial class GpuQueue : IDisposable
{
    // ConcurrentQueue + SemaphoreSlim instead of BlockingCollection: a timed TryTake allocates a cancellation source per
    // poll, and the worker polls thousands of times per second
    private readonly ConcurrentQueue<GpuCommand> _queue = new();
    private readonly SemaphoreSlim _available = new(0);
    private readonly Thread _worker;
    private readonly object _progress = new();
    private long _submitted;
    private long _completed;
    private volatile bool _stopping;

    private IGpuBackend? _backend;

    /// <summary>The backend the worker executes on. Setting it waits until the worker is out of the old backend
    /// (it runs <see cref="IGpuBackend.Idle"/> whenever the queue is empty, under <see cref="_backendLock"/>), so the
    /// caller can dispose the old one right after: disposing a Vulkan renderer under the worker's Idle killed the test
    /// host natively on a loaded machine.</summary>
    public IGpuBackend? Backend
    {
        get => _backend;
        set
        {
            lock (_backendLock)
            {
                InstallBackend(value);
            }
        }
    }

    /// <summary>Installs <paramref name="value"/>; the caller holds <see cref="_backendLock"/> (a swap on the
    /// <see cref="ReplaceOn"/> thread runs while the requesting thread holds it, so it must not take it again).</summary>
    private void InstallBackend(IGpuBackend? value)
    {
        _backend = value;
        _prefetchRequests = new PrefetchRequests(); // after the backend (GpuQueue.Prefetch.cs)
        value?.Attach(this);
    }

    /// <summary>Drains the queue, disposes the current backend and installs a new one (process exec).</summary>
    /// <summary>Held by the worker while it is inside the backend (Execute / Idle); backend replacement takes it too, so a
    /// renderer is never destroyed while the worker is still using it (crashed on LoadExec in windowed mode).</summary>
    private readonly object _backendLock = new();

    /// <summary>Runs a backend swap (the old one's Dispose and the factory) on the thread that owns the presentation
    /// surface and waits for it (desktop: the window thread); null = on the caller.</summary>
    public Action<Action>? ReplaceOn;

    /// <param name="sameTitle">the same title goes on (state load, a new internal resolution or MSAA mode): the new
    /// backend opens the old one's per-title caches (<see cref="IGpuBackend.BeginTitle"/>) once the old one closed them,
    /// so it prewarms the title's shaders and pipelines instead of translating and compiling them all again (every F1
    /// press froze Resistance for 0.6-0.9 s on ~100 shaders and ~50 pipelines). False for LoadExec: the next
    /// executable announces its own title.</param>
    public void ReplaceBackend(Func<IGpuBackend?>? factory, bool sameTitle = false)
    {
        WaitIdle();
        lock (_backendLock)
        {
            SwapBackend(factory, sameTitle);
        }
    }

    /// <summary>Disposes the current backend and installs the one <paramref name="factory"/> makes, on the thread
    /// <see cref="ReplaceOn"/> names; the caller holds <see cref="_backendLock"/>.</summary>
    private void SwapBackend(Func<IGpuBackend?>? factory, bool sameTitle)
    {
        void Swap()
        {
            IGpuBackend? old = Backend;
            string? title = sameTitle ? old?.TitleId : null;
            InstallBackend(null);
            if (factory != null)
            {
                old?.DisposeForReplacement();
            }
            else
            {
                old?.Dispose();
            }

            if (factory != null)
            {
                InstallBackend(factory());
            }

            if (title != null && Backend is { } b)
            {
                try
                {
                    b.BeginTitle(title);
                }
                catch (Exception e)
                {
                    Log.Warn($"GPU backend title setup failed: {e.Message}");
                }
            }
        }
        if (ReplaceOn is { } on)
        {
            on(Swap);
        }
        else
        {
            Swap();
        }
    }

    /// <summary>A backend swap the worker makes at its next scene boundary (<see cref="ReplaceBackendBetweenScenes"/>).</summary>
    private sealed class ReplaceRequest(Func<IGpuBackend?> factory, bool sameTitle)
    {
        public readonly Func<IGpuBackend?> Factory = factory;
        public readonly bool SameTitle = sameTitle;
        public readonly ManualResetEventSlim Done = new();
        public Exception? Error;
    }

    private ReplaceRequest? _replaceRequest;

    /// <summary>A <see cref="ReplaceBackendBetweenScenes"/> swap waits for the worker's next scene boundary.</summary>
    internal bool ReplacePending => Volatile.Read(ref _replaceRequest) != null;

    /// <summary>GPU worker only: the processes whose scene the worker began (BeginScene executed) and has not ended yet.
    /// The backend records a scene's draws into the render pass its BeginScene opened, so a new backend can only take
    /// over where no scene is open in the executed stream.</summary>
    private readonly HashSet<int> _executedOpenScenes = [];

    /// <summary>
    /// Replaces the backend while the game runs (live graphics options: the internal resolution and MSAA hotkeys, the
    /// Android pause menu): the GPU worker makes the swap itself, in command order, at the first point of its stream
    /// where no scene is open (between two scenes, at the latest at the next frame), and the new backend builds its
    /// caches again from guest memory, as after a state load. It only touches the renderer, so the guest threads keep
    /// running: they are not held at a safe point like for a save state (a system thread that never reaches one, the
    /// shell's SceShellMusicCoreCacheIo, refused every change and the retries dropped the frame rate). Commands the
    /// guest submits meanwhile wait in the queue and run on the new backend. Null when done, else why it was not
    /// (a scene stayed open for <paramref name="timeoutMs"/>, another change is in progress).
    /// </summary>
    public string? ReplaceBackendBetweenScenes(Func<IGpuBackend?> factory, bool sameTitle = true, int timeoutMs = 3000)
    {
        var request = new ReplaceRequest(factory, sameTitle);
        if (Interlocked.CompareExchange(ref _replaceRequest, request, null) != null)
        {
            return "another GPU backend change is in progress";
        }

        try
        {
            _available.Release(); // wakes an idle worker
        }
        catch (ObjectDisposedException)
        {
            Interlocked.CompareExchange(ref _replaceRequest, null, request);
            return "the GPU is stopping";
        }

        if (!request.Done.Wait(timeoutMs))
        {
            if (Interlocked.CompareExchange(ref _replaceRequest, null, request) == request)
            {
                return $"a GPU scene stayed open for {timeoutMs} ms";
            }

            request.Done.Wait(); // the worker took it just now: wait for the swap to finish
        }

        if (request.Error is { } error)
        {
            throw new InvalidOperationException($"GPU backend change failed: {error.Message}", error);
        }

        return null;
    }

    /// <summary>GPU worker, between two commands: makes a pending <see cref="ReplaceBackendBetweenScenes"/> swap when no
    /// scene is open in the executed stream and no process's commands are held back.</summary>
    private void ReplaceAtSceneBoundary()
    {
        if (_executedOpenScenes.Count > 0 || HeldInsideScene())
        {
            return;
        }

        ReplaceRequest? request = Interlocked.Exchange(ref _replaceRequest, null);
        if (request == null)
        {
            return; // the caller gave up meanwhile
        }

        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            lock (_backendLock)
            {
                SwapBackend(request.Factory, request.SameTitle);
            }

            Log.Info($"GPU backend replaced between two scenes in {System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds:F0} ms");
        }
        catch (Exception e)
        {
            request.Error = e;
        }
        finally
        {
            request.Done.Set();
        }
    }

    /// <summary>GPU worker: follows which processes have a scene open in the executed stream.</summary>
    private void TrackExecutedScene(GpuCommand cmd)
    {
        switch (cmd)
        {
            case BeginSceneCommand:
                _executedOpenScenes.Add(cmd.Pid);
                break;
            case EndSceneCommand:
                // a scene begun before a second process shared the GPU carries pid 0 (GpuCommand.Pid)
                if (!_executedOpenScenes.Remove(cmd.Pid))
                {
                    _executedOpenScenes.Remove(0);
                }

                break;
            case ProcessEndedCommand:
                _executedOpenScenes.Remove(cmd.Pid);
                break;
        }
    }

    /// <summary>Experiment hook (VITASHARP_UB_LATE): runs on the worker before a draw executes.</summary>
    public static Action<DrawCommand>? LateUniformCopy;

    /// <summary>The uniform copies of a held scene's kick this queue's worker shares while it waits (<see cref="Gpu.HeldKickShare"/>).</summary>
    internal HeldKickShare HeldKickShare { get; } = new();
    /// <summary>
    /// Set by the backend once a program stored to memory (it keeps such ranges in its mirror): from then on the guest
    /// takes a dirty-page sweep when it ends a scene (<see cref="SceneGate.SweepEpoch"/>), so the worker can tell the
    /// guest writes made before a draw's scene ended from the ones made after, while it is still behind.
    /// </summary>
    public static volatile bool SceneEndSweeps;
    /// <summary>GPU worker: the scene-end sweep of the draw being executed (<see cref="SceneGate.ReadBound"/>),
    /// <see cref="uint.MaxValue"/> for other commands or when unknown.</summary>
    public static uint ReadBound { get => t_readBoundPlus1 - 1; set => t_readBoundPlus1 = value + 1; }
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static uint t_readBoundPlus1; // 0 (a thread's default): no bound

    /// <summary>Pulsed whenever a notification value is written (guest waiters re-check).</summary>
    public static readonly object NotificationSync = new();

    /// <summary>How many times the GPU signalled finished work (notification writes), under
    /// <see cref="NotificationSync"/>: the SGX driver's signal counter that sceGpuSignalWait waits on.</summary>
    public static uint SignalCount { get; private set; }
    public object NotificationLock => NotificationSync;

    /// <summary>Writes a notification value in <paramref name="space"/> (the submitting process's) and wakes guest
    /// waiters (used by backends once the GPU really finished).</summary>
    public static void SignalNotification(AddressSpace? space, uint address, uint value)
    {
        lock (NotificationSync)
        {
            using (AddressSpace.Use(space ?? AddressSpace.Current))
            {
                GuestMemory.W32(address, value);
                // --watch: the GPU's writes too (a guest that polls a notification value instead of waiting for it)
                if (Cpu.WriteWatch.Enabled)
                {
                    Cpu.WriteWatch.HitRange(address, 4);
                }
            }

            SignalCount++;
            Monitor.PulseAll(NotificationSync);
        }
    }

    /// <summary>The memory the guest freed, in command order (the guest memory records into it: <see cref="GuestMemory.Released"/>).</summary>
    public ReleasedMemory Released { get; }

    public GpuQueue()
    {
        Released = new ReleasedMemory(this);
        _worker = new Thread(Run) { Name = "GPU worker", IsBackground = true };
        _worker.Start();
    }

    // Draw commands are recycled once the backend executed them (it copies what it needs during Execute); this keeps
    // the thousands of draws per frame from churning the garbage collector.
    // A queue, not a ConcurrentBag: the worker adds and the guest thread takes, so every bag take was a steal (a lock on
    // the worker's list) and every bag Count froze the whole bag (all its locks) once per executed draw.
    // In batches (FIFA 13 on the phone): a take per draw still moved the queue's cache lines between the worker's core
    // and the game thread's, ~0.35 us a draw. The worker fills a batch of its own and hands it over whole
    // (DrawBatchSize draws, or what it has when it goes idle); a renting thread serves its draws from a stock of its
    // own and takes the next batch only when the stock is empty, handing its empty batch back for the worker to fill.
    // The handover is the queue's release/acquire, once per batch: a draw is still rented only after the worker
    // executed it. (The per-thread magazines of Bonwick's slab allocator, as in .NET's ArrayPool and Ryujinx's
    // object pools: thread-local stock, exchanged with the shared depot a whole magazine at a time.)
    private readonly ConcurrentQueue<DrawCommand> _drawPool = new();
    private int _drawPoolCount;

    /// <summary>Up to <see cref="DrawBatchSize"/> returned draws, handed over whole.</summary>
    private sealed class DrawBatch
    {
        public readonly DrawCommand?[] Items = new DrawCommand?[DrawBatchSize];
        public int Count;
    }

    /// <summary>A renting thread's stock of returned draws of one queue.</summary>
    private sealed class DrawStock(GpuQueue owner)
    {
        public readonly GpuQueue Owner = owner;
        public DrawBatch Batch = new();
    }

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    // A thread that outlives its queue (a pool or test thread) keeps its stock, up to DrawBatchSize draws and the queue
    // object, until it rents from another queue or ends; the game's guest threads end with their session.
    [ThreadStatic] private static DrawStock? t_drawStock;
    /// <summary>Full batches the worker handed over, and empty ones given back to it.</summary>
    private readonly ConcurrentQueue<DrawBatch> _returnedDraws = new();
    private readonly ConcurrentQueue<DrawBatch> _emptyDrawBatches = new();
    /// <summary>Worker only: the batch being filled.</summary>
    private DrawBatch? _returning;

    /// <summary>VITASHARP_GC_FEWER_REFS=1 (temporary A/B key): the returned batches are taken newest first. A rent fills
    /// the draw's reference fields, and under Native AOT with regions each of those stores marks the draw's card until
    /// the next young GC, which scans every marked card twice (phone FIFA 13: 7-18 ms of a 20-46 ms GC). Taken oldest
    /// first, every pooled draw comes round in turn, so a pool grown once (a held scene, a loading burst: up to 16384)
    /// keeps all its cards marked; newest first, the same few batches come back, as many as are in flight. Which
    /// returned batch is taken is not visible: every draw in it was executed, and Rent resets it.</summary>
    private static readonly bool s_fewerRefs = Environment.GetEnvironmentVariable(EnvVars.GcFewerRefs) == "1";

    /// <summary>Whether this queue takes its returned batches newest first (<see cref="s_fewerRefs"/>; tests set it
    /// before the first draw).</summary>
    internal bool StackPool { get; set; } = s_fewerRefs;

    /// <summary>With <see cref="StackPool"/>: the handed-over batches, newest on top (under its own lock: one push and
    /// one pop per batch, not per draw; the stack's array grows once to the pool's size and is reused).</summary>
    private readonly Stack<DrawBatch> _returnedStack = new();

    /// <summary>Returned draws the worker hands the renting threads at once.</summary>
    public const int DrawBatchSize = 32;

    /// <summary>Statistics (PERF draw body): times a renting thread took from the queue of returned draws.</summary>
    public static long DrawPoolTakesTotal => Interlocked.Read(ref s_drawPoolTakes);
    private static long s_drawPoolTakes;

    /// <summary>Times a thread renting draws of this queue took from its queue of returned draws (tests).</summary>
    public long DrawPoolTakes => Interlocked.Read(ref _drawPoolTakes);
    private long _drawPoolTakes;

    public DrawCommand RentDraw()
    {
        DrawStock? stock = t_drawStock;
        if (stock == null || stock.Owner != this)
        {
            t_drawStock = stock = new DrawStock(this); // the thread's first draw of this queue
        }

        DrawBatch batch = stock.Batch;
        DrawCommand? d;
        if (batch.Count > 0 || TakeReturnedDraws(stock, out batch))
        {
            d = batch.Items[--batch.Count]!;
            batch.Items[batch.Count] = null;
        }
        else if (_drawPool.TryDequeue(out d))
        {
            Interlocked.Decrement(ref _drawPoolCount); // one returned off the worker thread
        }
        else
        {
            d = new DrawCommand();
        }

        d.Reset();
        d.Space = null;
        d.Pid = 0;
        return d;
    }

    /// <summary>The thread's stock is empty: takes the next batch the worker handed over, giving the empty one back.</summary>
    private bool TakeReturnedDraws(DrawStock stock, out DrawBatch batch)
    {
        Interlocked.Increment(ref _drawPoolTakes);
        Interlocked.Increment(ref s_drawPoolTakes);
        if (!TryTakeReturnedBatch(out DrawBatch? full))
        {
            batch = stock.Batch;
            return false;
        }

        Interlocked.Add(ref _drawPoolCount, -full.Count);
        _emptyDrawBatches.Enqueue(stock.Batch);
        stock.Batch = batch = full;
        return true;
    }

    /// <summary>The next handed-over batch: the oldest, or with <see cref="StackPool"/> the newest.</summary>
    private bool TryTakeReturnedBatch([NotNullWhen(true)] out DrawBatch? full)
    {
        if (!StackPool)
        {
            return _returnedDraws.TryDequeue(out full);
        }

        lock (_returnedStack)
        {
            return _returnedStack.TryPop(out full);
        }
    }

    /// <summary>An executed draw goes back to the renting threads, a batch at a time (worker; another thread's return
    /// goes to the shared queue one by one).</summary>
    private void ReturnDraw(DrawCommand draw)
    {
        if (Volatile.Read(ref _drawPoolCount) >= 16384)
        {
            return;
        }

        if (Thread.CurrentThread != _worker)
        {
            Interlocked.Increment(ref _drawPoolCount);
            _drawPool.Enqueue(draw);
            return;
        }

        DrawBatch batch = _returning ??= _emptyDrawBatches.TryDequeue(out DrawBatch? empty) ? empty : new DrawBatch();
        batch.Items[batch.Count++] = draw;
        if (batch.Count == DrawBatchSize)
        {
            HandOverReturnedDraws();
        }
    }

    /// <summary>Worker: hands the batch being filled over (it is full, or the worker goes idle).</summary>
    private void HandOverReturnedDraws()
    {
        if (_returning is { Count: > 0 } batch)
        {
            _returning = null;
            Interlocked.Add(ref _drawPoolCount, batch.Count);
            if (StackPool)
            {
                lock (_returnedStack)
                {
                    _returnedStack.Push(batch); // the lock's release: as the queue's below
                }
            }
            else
            {
                _returnedDraws.Enqueue(batch); // release: the draws' last writes happen before a renting thread takes them
            }
        }
    }

    public long Completed => Interlocked.Read(ref _completed);
    public long Submitted => Interlocked.Read(ref _submitted);

    // ---- several processes on one GPU: a scene (BeginScene .. EndScene) is one process's at a time. The backend records
    // a scene's draws into the render pass BeginScene opened, so another process's commands must not land in between:
    // while a process has a scene open, the other processes' submissions wait (the GPU is busy with that scene).
    private readonly object _sceneLock = new();
    private int _sceneOwner;

    /// <summary>Set once a second process shares this GPU; until then submissions skip the scene arbitration.</summary>
    public volatile bool SharedByProcesses;

    /// <summary>True while process <paramref name="pid"/> has a scene open (its threads are not parked then: see
    /// <see cref="Kernel.GuestThread"/> suspension).</summary>
    public bool HasOpenScene(int pid) => pid != 0 && (InterleaveScenes ? _openScenes.ContainsKey(pid) : Volatile.Read(ref _sceneOwner) == pid);

    /// <summary>
    /// Processes never wait for each other's scenes (VITASHARP_GPU_SCENE_INTERLEAVE=0: the old arbitration). As on the Vita (each process has
    /// its own GXM context and the GPU interleaves them), every process may have a scene open: the backend records each
    /// process's scene into renderings of its own, suspending the open scene of one process while another's commands
    /// run (<see cref="GpuCommand.Pid"/>). Off: a scene is one process's at a time (the others' submissions wait).
    /// </summary>
    public static readonly bool InterleaveScenes = Environment.GetEnvironmentVariable(EnvVars.GpuSceneInterleave) != "0";

    /// <summary>Processes with a scene open (<see cref="InterleaveScenes"/>).</summary>
    private readonly ConcurrentDictionary<int, byte> _openScenes = new();

    // ---- held draws (InterleaveScenes with a second process): a draw whose uniform buffers are read at its scene's end
    // (SceneGate) is not waited for on the worker, which would hold up every other process's work behind it (the shell
    // keeps its scenes open while it waits for the vblank). The worker puts it, and the process's commands after it,
    // aside in the process's lane and goes on with the other processes' commands; the lane runs once the scene ended, the
    // process waits for one of its commands, or after SceneGateTimeoutMs. The renderer keeps each process's scene apart
    // (GpuCommand.Pid), so the order between processes does not matter; within a process it is kept.

    private bool HoldsScenes => InterleaveScenes && SharedByProcesses;

    private sealed class HeldLane
    {
        public readonly Queue<GpuCommand> Commands = new();
        /// <summary>When the command at the head started waiting.</summary>
        public long Since;
        /// <summary>The open scene of the draw at the head, and how long the draw has been held for it
        /// (<see cref="SceneGateOver"/>).</summary>
        public SceneGate? Gate;
        public HoldTime GateWaited;
        /// <summary>The display wait at the head, and how long it has lasted (<see cref="DisplayWaitOver"/>).</summary>
        public CallbackCommand? DisplayWait;
        public HoldTime DisplayWaited;
        /// <summary>When the lane was made (PERF scenes per process: the time the process's draws were held).</summary>
        public long Created;
    }

    /// <summary>Worker only: the lanes of processes with held commands.</summary>
    private readonly Dictionary<int, HeldLane> _held = new();
    /// <summary>The sequence of the first held command of each process with a lane (read by waiting threads).</summary>
    private readonly ConcurrentDictionary<int, long> _heldHead = new();
    /// <summary>The highest command sequence a thread of each process waits for; pid 0 = host threads.</summary>
    private readonly ConcurrentDictionary<int, long> _maxWaitedByPid = new();
    /// <summary>The last command the worker took from the queue (run or held).</summary>
    private long _processed;
    private readonly List<int> _drained = new();

    /// <summary>The longest a scene waits for the display to release the buffer it renders into (milliseconds in which the
    /// game goes on, <see cref="HoldTime"/>): a flip takes a few vblanks, and a buffer that never leaves the screen must not
    /// hang the GPU. Tests raise it so only the display's release lets the scene run.</summary>
    public int DisplayHoldTimeoutMs { get; set; } = 250;

    /// <summary>Host threads inside <see cref="WaitFor"/>.</summary>
    private int _hostWaiters;

    /// <summary>The host waits for the worker, whether the game is stopped or not (a save state waits for the GPU with the
    /// threads stopped): a held scene may not wait for a vblank that cannot come.</summary>
    private bool HostNeedsGpu => _stopping || Volatile.Read(ref _hostWaiters) > 0 || GpuDumpRecorder.Current is { Stopping: true };

    /// <summary>How often the worker looks at what it holds: seldom while the emulation is paused, which may last.</summary>
    private int HeldWakeMs => EmulationPause.IsPaused && !HostNeedsGpu ? Math.Max(2, Backend?.IdleWakeMs ?? 50) : 2;

    /// <summary>Worker: a lane holds commands from inside a scene. A lane whose next command waits for the display
    /// (<see cref="CallbackCommand.Ready"/>) stands between two scenes of its process, like work still in the queue.</summary>
    private bool HeldInsideScene()
    {
        foreach (HeldLane lane in _held.Values)
        {
            if (!lane.Commands.TryPeek(out GpuCommand? head) || head is not CallbackCommand { Ready: not null })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Worker: runs the flips process <paramref name="pid"/> submitted while its next scene waits for the display
    /// (<see cref="SubmitFlip"/>): the flip that releases the buffer sits behind that scene in the process's lane.</summary>
    private void RunFlipsOf(int pid)
    {
        if (_flips.IsEmpty)
        {
            return;
        }

        foreach (PresentCommand flip in _flips)
        {
            if (flip.Pid == pid)
            {
                ExecuteOne(flip); // nothing when it already ran
            }
        }
    }

    /// <summary>Worker: <paramref name="wait"/> is the next command of process <paramref name="pid"/>'s lane. True when the
    /// process's commands go on: the display released the buffer, or the time limit passed.</summary>
    private bool DisplayWaitOver(int pid, HeldLane lane, CallbackCommand wait, Func<bool> isReady)
    {
        bool ready = isReady();
        RunFlipsOf(pid); // after the check: the display thread submits a flip before it releases the buffer
        if (lane.DisplayWait != wait)
        {
            lane.DisplayWait = wait;
            lane.DisplayWaited = HoldTime.Start();
        }

        lane.DisplayWaited.Advance(HostNeedsGpu);
        if (!ready && !_stopping && lane.DisplayWaited.LivedMs <= DisplayHoldTimeoutMs)
        {
            return false;
        }

        lane.DisplayWait = null;
        wait.ReadyExpired = !ready;
        wait.ReadyWaited = lane.DisplayWaited;
        CountDisplayHeld(pid, System.Diagnostics.Stopwatch.GetTimestamp() - lane.Since);
        return true;
    }

    /// <summary>The display released a buffer: a worker asleep with commands held for it looks at them now.</summary>
    public void DisplayReleased()
    {
        if (!_heldHead.IsEmpty && Interlocked.CompareExchange(ref _workerSleeping, 0, 1) == 1)
        {
            _available.Release();
        }
    }

    private bool WaitedFor(int pid, long sequence) =>
        _maxWaitedByPid.TryGetValue(pid, out long w) && w >= sequence || _maxWaitedByPid.TryGetValue(0, out long h) && h >= sequence;

    /// <summary>Worker: the next command of <paramref name="lane"/> is a draw of the open scene <paramref name="gate"/>. True
    /// when <see cref="SceneGateTimeoutMs"/> passed.</summary>
    private bool SceneGateOver(HeldLane lane, SceneGate gate)
    {
        if (lane.Gate != gate)
        {
            lane.Gate = gate;
            lane.GateWaited = HoldTime.Start();
        }

        lane.GateWaited.Advance(HostNeedsGpu);
        return SceneGateTimeoutMs != Timeout.Infinite && lane.GateWaited.LivedMs > SceneGateTimeoutMs;
    }

    private static void EndGateEarly(SceneGate gate, int pid, bool timedOut)
    {
        CountEarlyGate(pid, timedOut);
        gate.End();
        if (Interlocked.Increment(ref SceneGateReleases) == 1)
        {
            Log.Info("[gpu] a draw of an open scene ran before the scene ended (a guest waited for it, or the scene gate timeout passed): its uniform buffers were read early");
        }
    }

    /// <summary>Worker: runs what the lanes may run now (see above).</summary>
    private void ReleaseHeld()
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        bool waitsForDisplay = false;
        foreach ((int pid, HeldLane? lane) in _held)
        {
            while (lane.Commands.TryPeek(out GpuCommand? gpuCommand))
            {
                if (gpuCommand is DrawCommand { Gate: { Ended: false } g })
                {
                    if (!WaitedFor(pid, gpuCommand.Sequence) && !_stopping && !SceneGateOver(lane, g))
                    {
                        break;
                    }

                    EndGateEarly(g, pid, !WaitedFor(pid, gpuCommand.Sequence));
                }

                if (gpuCommand is CallbackCommand { Ready: { } isReady } wait && !DisplayWaitOver(pid, lane, wait, isReady))
                {
                    waitsForDisplay = true;
                    break;
                }

                lane.Commands.Dequeue();
                ExecuteOne(gpuCommand);
                lane.Since = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            if (lane.Commands.Count == 0)
            {
                CountHeldLane(pid, now - lane.Created);
                _drained.Add(pid);
            }
        }

        _laneWaitsForDisplay = waitsForDisplay;
        foreach (int pid in _drained)
        {
            _held.Remove(pid);
            _heldHead.TryRemove(pid, out _);
        }
        _drained.Clear();
        Processed(Interlocked.Read(ref _processed));
    }

    /// <summary>Worker: the queue was taken up to <paramref name="sequence"/>; everything before the first held command
    /// is complete.</summary>
    private void Processed(long sequence)
    {
        Interlocked.Exchange(ref _processed, sequence);
        long done = sequence;
        foreach ((int pid, HeldLane? lane) in _held)
        {
            if (lane.Commands.TryPeek(out GpuCommand? gpuCommand))
            {
                _heldHead[pid] = gpuCommand.Sequence;
                if (gpuCommand.Sequence - 1 < done)
                {
                    done = gpuCommand.Sequence - 1;
                }
            }
        }

        if (done > Interlocked.Read(ref _completed))
        {
            Interlocked.Exchange(ref _completed, done); // full fence before reading the waiter count
        }
        else
        {
            Interlocked.MemoryBarrier();
        }

        if (!s_lightSignals || Volatile.Read(ref _progressWaiters) > 0)
        {
            lock (_progress)
            {
                Monitor.PulseAll(_progress);
            }
        }
    }

    /// <summary>A process ended: the backend drops what it holds of it (and the scene it left open), and a process that
    /// ends with a scene open gives the GPU back. <paramref name="space"/> is the process's address space (default: the
    /// caller's) and <paramref name="sharedMemory"/> the CDRAM and kernel blocks it held, still allocated: the backend
    /// runs the command before the memory goes and drops what it made of both.</summary>
    public void ReleaseScene(int pid, AddressSpace? space = null, (uint Address, uint Size)[]? sharedMemory = null)
    {
        space ??= AddressSpace.Current;
        sharedMemory ??= [];
        if (InterleaveScenes)
        {
            // the backend drops the scene the process left open (its suspended renderings name surfaces of its memory)
            bool open = _openScenes.TryRemove(pid, out _);
            Enqueue(new ProcessEndedCommand { Pid = pid, Space = space, HadOpenScene = open, SharedMemory = sharedMemory });
            return;
        }

        Enqueue(new ProcessEndedCommand { Pid = pid, Space = space, SharedMemory = sharedMemory });
        lock (_sceneLock)
        {
            if (_sceneOwner != pid)
            {
                return;
            }

            _sceneOwner = 0;
            Monitor.PulseAll(_sceneLock);
        }
    }

    /// <summary>Queues <paramref name="cmd"/> once no other process has a scene open (the caller is the current
    /// process; host-side work, pid 0, is never held back) and tracks the scene it opens or closes.</summary>
    private long SubmitArbitrated(GpuCommand cmd)
    {
        int pid = Kernel.ProcessScope.CurrentPid;
        cmd.Pid = pid;
        if (InterleaveScenes)
        {
            if (pid != 0 && cmd is BeginSceneCommand)
            {
                _openScenes[pid] = 0;
            }
            else if (pid != 0 && cmd is EndSceneCommand)
            {
                _openScenes.TryRemove(pid, out _);
            }

            return Enqueue(cmd);
        }

        return SubmitInTurn(cmd, pid);
    }

    /// <summary>The old arbitration (<see cref="InterleaveScenes"/> off): waits while another process has a scene open.</summary>
    internal long SubmitInTurn(GpuCommand cmd, int pid)
    {
        lock (_sceneLock)
        {
            if (pid == 0 || _sceneOwner == 0 || _sceneOwner == pid)
            {
                return EnqueueInTurn(cmd, pid);
            }

            using Scheduler.Blocked blocked = Kernel.Scheduler.Block(_sceneLock);
            while (_sceneOwner != 0 && _sceneOwner != pid && !_stopping)
            {
                Monitor.Wait(_sceneLock, 50);
            }

            return EnqueueInTurn(cmd, pid); // before it leaves the lock for a core: its turn is now
        }
    }

    /// <summary>Queues the command of the process whose turn it is and tracks its scene (<see cref="_sceneLock"/> held).</summary>
    private long EnqueueInTurn(GpuCommand cmd, int pid)
    {
        long seq = Enqueue(cmd);
        if (pid != 0 && cmd is BeginSceneCommand)
        {
            _sceneOwner = pid;
        }
        else if (cmd is EndSceneCommand && _sceneOwner == pid && pid != 0)
        {
            _sceneOwner = 0;
            Monitor.PulseAll(_sceneLock);
        }

        return seq;
    }

    public long Submit(GpuCommand cmd)
    {
        DrawStageTimer untimed = default;
        return SubmitTimed(cmd, ref untimed);
    }

    /// <summary><see cref="Submit"/> of a draw whose body may be timed (PERF draw body).</summary>
    internal long SubmitTimed(GpuCommand cmd, ref DrawStageTimer timer)
    {
        cmd.Space ??= AddressSpace.Current; // the submitting thread's process, unless the command names another
        PrefetchSubmitted(cmd); // here, or repeated draws on the worker (GpuQueue.Prefetch.cs)
        timer.End(DrawStage.Prefetch);
        long seq = SharedByProcesses ? SubmitArbitrated(cmd) : Enqueue(cmd);
        TrackSceneThread(cmd);
        if (cmd is BeginSceneCommand or EndSceneCommand)
        {
            CountSubmittedScene(cmd, cmd.Pid != 0 ? cmd.Pid : Kernel.ProcessScope.CurrentPid);
        }

        timer.End(DrawStage.Queue);
        return seq;
    }

    // ---- display flips. On the Vita the display controller is not part of the GPU's command stream: the display queue
    // flips to a buffer once the scene that rendered it completed (its fence), and the GPU does not start a later scene
    // into that buffer before the flip away from it (the fragment sync object of sceGxmBeginScene). Here a flip is a
    // PresentCommand the display queue thread submits from its callback, and it takes its place at the tail of the
    // queue. With the sync object wait on (10/11/2026) the work in front of it could be a later scene into the same
    // buffer, held by the worker until this very flip released it: the flip ran after part of that scene and showed the
    // buffer cleared or half drawn (F1 2011: isolated black frames; Killzone Mercenary: the HUD flickered). The worker
    // holding a scene for a sync object therefore runs the flips submitted meanwhile (WorkerWait), as the display
    // controller flips while the GPU waits (a sync object wait sits before its BeginScene, so these flips never split a
    // scene). Everywhere else a flip keeps its queue position: running every flip at the worker's next command (5ce57aa6,
    // VITASHARP_DISPLAY_FLIP_ORDER=next) also fixed those two games, but it presents in the middle of whatever scene the
    // worker is drawing (Metal Gear Solid HD: 6-22% of its presents split a scene, none in queue order), and the renderer
    // ends its frame at a present (render pass, frame submit, per-frame caches such as the once-per-frame texture
    // check): MGS fell into stretches of alternating pictures (its [flash]/[picture-order] frames) far more often.

    /// <summary>VITASHARP_DISPLAY_FLIP_ORDER: queue (A/B) = flips only in queue order; next (A/B) = every flip at the
    /// worker's next command (5ce57aa6); default = queue order, and inside a sync object wait.</summary>
    private static readonly string? s_flipOrder = Environment.GetEnvironmentVariable(EnvVars.DisplayFlipOrder);
    private static readonly bool s_flipsAtTail = s_flipOrder == "queue";
    private static readonly bool s_flipsAtNextCommand = s_flipOrder == "next";

    /// <summary>Flips submitted with <see cref="SubmitFlip"/> that a sync object wait may run ahead of their queue
    /// position, in submission order; the worker drops the ones that ran.</summary>
    private readonly ConcurrentQueue<PresentCommand> _flips = new();

    /// <summary>
    /// Submits a display flip the GXM display queue issues once its frame's fence was reached. It goes to the tail of the
    /// queue like any command, and the worker runs it earlier when it holds a scene for a sync object before getting
    /// there (<see cref="WorkerWait"/>): that scene waits for the flip, the flip must not wait behind the scene. Only the
    /// display queue thread uses this (a flip from a game thread stays in its queue order).
    /// </summary>
    public void SubmitFlip(PresentCommand cmd)
    {
        if (s_flipsAtTail)
        {
            Submit(cmd);
            return;
        }

        cmd.IsFlip = true;
        Submit(cmd);
        _flips.Enqueue(cmd);
    }

    /// <summary>Worker: runs the flips submitted so far that have not run yet (<see cref="SubmitFlip"/>), keeping the
    /// address space of the command it is inside of.</summary>
    private void RunFlips()
    {
        if (_flips.IsEmpty)
        {
            return;
        }

        AddressSpace? space = AddressSpace.Current;
        while (_flips.TryDequeue(out PresentCommand? flip))
        {
            ExecuteOne(flip); // nothing when its queue copy already ran
        }

        AddressSpace.MakeCurrent(space);
    }

    /// <summary>Worker: a flip is about to run. False when it already ran (from <see cref="RunFlips"/> or its queue
    /// position); the flips that ran leave the front of <see cref="_flips"/>.</summary>
    private bool ClaimFlip(PresentCommand flip)
    {
        if (flip.FlipRan)
        {
            return false;
        }

        flip.FlipRan = true;
        while (_flips.TryPeek(out PresentCommand? head) && head.FlipRan)
        {
            _flips.TryDequeue(out _);
        }

        return true;
    }

    /// <summary>Which guest thread has a scene open (it finishes the scene while the emulation is paused, see
    /// <see cref="EmulationPause"/>).</summary>
    private static void TrackSceneThread(GpuCommand cmd)
    {
        if (cmd is not (BeginSceneCommand or EndSceneCommand) || Kernel.GuestThread.Current is not { } t)
        {
            return;
        }

        t.Process.OpenSceneThread = cmd is BeginSceneCommand ? t : null;
    }

    /// <summary>Held while a command gets its number and its place in the queue.</summary>
    private readonly Lock _enqueueLock = new();

    private long Enqueue(GpuCommand cmd)
    {
        long sequence;
        // The number and the place are one step: "complete up to N" (Completed) means every command before N ran. Between
        // the two, a command of another thread (the display queue's flip) got the next number and the place in front: once
        // it had run, sceGxmFinish returned with its own scene still in the queue, and the game read old memory.
        lock (_enqueueLock)
        {
            sequence = Interlocked.Increment(ref _submitted);
            cmd.Sequence = sequence;
            _queue.Enqueue(cmd);
            GcRefWrites.NoteStore(GcRefWrites.Site.Queue);
        }

        // wake the worker only when it sleeps: a Release per command took the semaphore's lock on both threads for
        // every draw (the worker also took it back with Wait(0))
        if (!s_lightSignals)
        {
            _available.Release();
        }
        else if (Interlocked.CompareExchange(ref _workerSleeping, 0, 1) == 1)
        {
            _available.Release();
        }

        return sequence; // (a draw may already be back in the pool)
    }

    /// <summary>VITASHARP_GPU_QUEUE_LIGHT (default on): the submit/complete handshake signals only a sleeping side
    /// instead of taking the semaphore's and the progress lock's monitor on every command.</summary>
    private static readonly bool s_lightSignals = Environment.GetEnvironmentVariable(EnvVars.GpuQueueLight) is not ("0" or "off");
    /// <summary>1 while the worker waits for commands (set before its last look at the queue).</summary>
    private int _workerSleeping;
    /// <summary>Threads inside <see cref="WaitFor"/> (the worker pulses the progress monitor only when there are any).</summary>
    private int _progressWaiters;

    /// <summary>VITASHARP_UB_SCENE_END=check: also counts the held draws whose bound uniform buffers changed between the
    /// worker getting the draw and the scene's end (what an early copy would have read wrong).</summary>
    private static readonly bool s_gateCheck = (Environment.GetEnvironmentVariable(EnvVars.UbSceneEnd) ?? "").Contains("check");
    private long _gateHeld, _gateChanged, _gateChangedAfterScene;

    private static uint CopyAndHash(DrawCommand d)
    {
        using (UniformArena.Access())
        {
            LateUniformCopy?.Invoke(d);
            return System.IO.Hashing.XxHash32.HashToUInt32(d.VertexUniformSpan) ^ System.IO.Hashing.XxHash32.HashToUInt32(d.FragmentUniformSpan) * 31;
        }
    }

    /// <summary>The highest command sequence a guest thread waits for (<see cref="WaitFor"/>).</summary>
    private long _maxWaited;
    /// <summary>Scene gates given up on (a guest waited for a draw of its still open scene, or the timeout).</summary>
    public static long SceneGateReleases;

    /// <summary>The longest the worker holds a draw of an open scene (milliseconds in which the game goes on,
    /// <see cref="HoldTime"/>; <see cref="Timeout.Infinite"/>: until the scene ends or a guest waits for it). A liveness
    /// fallback of the emulator's own, not a console rule: tests set it to infinite so only the scene's end or the guest's
    /// wait can release the draw, whatever the host's speed.</summary>
    public int SceneGateTimeoutMs { get; set; } = 250;

    /// <summary>Worker: holds <paramref name="d"/>, whose bound uniform buffers are read late, until the guest ends its
    /// scene. Not when a guest thread waits for this draw or a later command (it would wait for itself), nor longer than
    /// <see cref="SceneGateTimeoutMs"/>.</summary>
    private void WaitSceneGate(DrawCommand d, SceneGate gate)
    {
        long ti = FrameLedger.GpuIdleBegins();
        uint before = s_gateCheck ? CopyAndHash(d) : 0, atSceneEnd = before;
        bool ended = false, sceneSeen = gate.SceneEnded;
        int timeoutMs = SceneGateTimeoutMs;
        var waited = HoldTime.Start();
        BeginWorkerWait(SceneGateSubject, System.Diagnostics.Stopwatch.GetTimestamp());
        while (!_stopping && Interlocked.Read(ref _maxWaited) < d.Sequence && (timeoutMs == Timeout.Infinite || waited.LivedMs <= timeoutMs))
        {
            RunPendingPrefetches();
            // the work recorded so far goes to the GPU and finished frames retire while the draw waits: a sync point
            // before the open scene (the display queue entry of the previous frame, which the guest may wait on before it
            // ends this scene) must still fire
            try
            {
                lock (_backendLock)
                {
                    Backend?.Idle();
                }
            }
            catch (Exception e)
            {
                Log.WarnOnce("gpu-gate-idle", $"GPU backend idle failed during a scene gate wait: {e.Message}");
            }
            if (ended = gate.Wait(Math.Max(10, HeldWakeMs)))
            {
                break;
            }

            waited.Advance(HostNeedsGpu);
            if (s_gateCheck && !sceneSeen && gate.SceneEnded)
            {
                sceneSeen = true;
                atSceneEnd = CopyAndHash(d);
            }
        }
        EndWorkerWait();
        FrameLedger.GpuIdleEnds(ti);
        if (s_gateCheck)
        {
            long held = ++_gateHeld;
            uint after = CopyAndHash(d);
            if (!sceneSeen)
            {
                atSceneEnd = after;
            }

            if (atSceneEnd != before)
            {
                _gateChanged++;
            }

            if (after != atSceneEnd)
            {
                _gateChangedAfterScene++;
            }

            if ((held & (held - 1)) == 0 || held % 20000 == 0)
            {
                Log.Info($"[gpu] scene gate: {held} draws held, {_gateChanged} had uniform buffers rewritten before their scene ended, {_gateChangedAfterScene} between the scene's end and the frame's end (=frame mode only)");
            }
        }
        if (!ended && !gate.Ended)
        {
            gate.End();
            if (Interlocked.Increment(ref SceneGateReleases) == 1)
            {
                Log.Info("[gpu] a draw of an open scene ran before the scene ended (a guest waited for it, or the scene gate timeout passed): its uniform buffers were read early");
            }
        }
    }

    public void WaitFor(long sequence, GuestWait site = GuestWait.Other)
    {
        if (Completed >= sequence)
        {
            return;
        }
        // a guest waiting for a draw of a scene it has not ended: the worker must not hold that draw back
        for (long m = Interlocked.Read(ref _maxWaited); m < sequence; m = Interlocked.Read(ref _maxWaited))
        {
            if (Interlocked.CompareExchange(ref _maxWaited, sequence, m) == m)
            {
                break;
            }
        }

        int pid = HoldsScenes ? Kernel.ProcessScope.CurrentPid : -1;
        if (pid >= 0)
        {
            _maxWaitedByPid.AddOrUpdate(pid, sequence, (_, w) => Math.Max(w, sequence));
        }

        using Scheduler.Blocked blocked = Kernel.Scheduler.Block();
        using FrameLedger.Scope ledger = FrameLedger.Time(FrameLedger.Cat.GuestGpuWait);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int hostWaiter = Kernel.GuestThread.Current == null ? 1 : 0;
        lock (_progress)
        {
            Interlocked.Add(ref _hostWaiters, hostWaiter);
            Interlocked.Increment(ref _progressWaiters); // full fence before reading Completed (pairs with the worker's)
            try
            {
                while (!Done(sequence, pid) && !_stopping)
                {
                    Monitor.Wait(_progress, pid >= 0 ? 10 : 100);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _progressWaiters);
                Interlocked.Add(ref _hostWaiters, -hostWaiter);
            }
        }
        CountGuestWait(site, t0);
    }

    /// <summary>Command <paramref name="sequence"/> and every earlier one complete, as seen by process
    /// <paramref name="pid"/> (-1: the whole queue): another process's held commands do not count.</summary>
    private bool Done(long sequence, int pid) =>
        Completed >= sequence || pid > 0 && Interlocked.Read(ref _processed) >= sequence && !(_heldHead.TryGetValue(pid, out long h) && h <= sequence);

    /// <summary>The viewport width of each presented frame's main scene (PERF scene viewport line).</summary>
    public SceneViewportStats SceneViewports { get; } = new();

    /// <summary>Where guest threads block on the GPU (PERF guest waits line).</summary>
    public enum GuestWait
    {
        Notification, DisplayQueue, Finish, Throttle, Other
    }

    private static readonly long[] s_guestWaitTicks = new long[5], s_guestWaitCount = new long[5];

    public static void CountGuestWait(GuestWait site, long t0)
    {
        long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        CountProcessGpuWait(Kernel.ProcessScope.CurrentPid, ticks);
        Interlocked.Add(ref s_guestWaitTicks[(int)site], ticks);
        Interlocked.Increment(ref s_guestWaitCount[(int)site]);
    }

    private static long s_displayHoldTicks, s_displayHoldCount;

    /// <summary>Stopwatch ticks the worker was held for the display so far (<see cref="CountDisplayHold"/>).</summary>
    public static long DisplayHoldTicks => Interlocked.Read(ref s_displayHoldTicks);

    /// <summary><see cref="DisplayHoldTicks"/> as a plain 64-bit read (the GPU worker's per-command meter).</summary>
    internal static long DisplayHoldTicksRelaxed => Volatile.Read(ref s_displayHoldTicks);

    /// <summary>The worker held the GPU from <paramref name="t0"/> until the display released the buffer the next scene
    /// renders into (Gxm's fragment sync object wait, <see cref="WorkerWait"/>): counted in the PERF guest waits line.</summary>
    public static void CountDisplayHold(long t0)
    {
        Interlocked.Add(ref s_displayHoldTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        Interlocked.Increment(ref s_displayHoldCount);
    }

    /// <summary>PERF guest waits: blocked guest time per site, in ms per presented frame, and the GPU worker's holds for
    /// the display (<see cref="CountDisplayHold"/>).</summary>
    public static string GuestWaitReport(long frames)
    {
        frames = Math.Max(1, frames);
        double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var sb = new System.Text.StringBuilder("PERF guest waits on the GPU (ms/frame, waits/frame):");
        for (int i = 0; i < s_guestWaitTicks.Length; i++)
        {
            sb.Append($" {(GuestWait)i} {Interlocked.Read(ref s_guestWaitTicks[i]) * tickMs / frames:F2} ({Interlocked.Read(ref s_guestWaitCount[i]) / (double)frames:F2});");
        }

        sb.Append($" GPU worker held for the display (sync objects) {Interlocked.Read(ref s_displayHoldTicks) * tickMs / frames:F2} ({Interlocked.Read(ref s_displayHoldCount) / (double)frames:F2});");
        return sb.ToString();
    }

    public void WaitIdle() => WaitFor(Submitted);

    public int Pending => (int)(Submitted - Completed);

    // ---- what the worker waits for inside a command (hang cause: the GPU waiting for a sync object). On the Vita the
    // GPU waits at a scene's fragment sync object until the display released the buffer (sceGxmBeginScene), and the
    // guest's libgxm/SceGpuEs4 calls wait for the GPU's notifications: a hang report names both sides without the game.

    /// <summary>A wait of the GPU worker that a hang report describes (read only when a report is made).</summary>
    public interface IWaitSubject
    {
        /// <summary>"sync object 0x.. to leave the display (released 3 of 4)".</summary>
        string DescribeWait();
    }

    private const string SyncPointSubject = "a sync point";
    private const string SceneGateSubject = "the guest to end the open scene of a held draw (scene gate)";
    private object? _workerWaitSubject;
    private long _workerWaitSince;
    private long _workerWaitTimeouts;
    private string? _lastWorkerWaitTimeout;

    /// <summary>Waits of the worker (<see cref="WorkerWait"/>) that ran out of time.</summary>
    public long WorkerWaitTimeouts => Interlocked.Read(ref _workerWaitTimeouts);

    /// <summary>Threads inside <see cref="WaitFor"/> now (guest threads waiting for the GPU's progress).</summary>
    public int ProgressWaiters => Volatile.Read(ref _progressWaiters);

    /// <summary>The highest command sequence a thread waited for (<see cref="WaitFor"/>).</summary>
    public long MaxWaited => Interlocked.Read(ref _maxWaited);

    /// <summary>A scene of any process waits for the display to leave the buffer it renders into: the worker itself does,
    /// or the process's commands are put aside (the times of a save state).</summary>
    public bool WaitsForDisplay => Volatile.Read(ref _workerWaitSubject) is IWaitSubject || _laneWaitsForDisplay;

    private volatile bool _laneWaitsForDisplay;

    private void BeginWorkerWait(object subject, long since)
    {
        Volatile.Write(ref _workerWaitSince, since);
        Volatile.Write(ref _workerWaitSubject, subject);
    }

    private void EndWorkerWait() => Volatile.Write(ref _workerWaitSubject, null);

    private static string DescribeSubject(object subject) => subject is IWaitSubject waitSubject ? waitSubject.DescribeWait() : subject.ToString() ?? "";

    /// <summary>" waiting 120 ms for sync object 0x.. to leave the display (...)" while the worker waits inside a
    /// command, then, when any of its waits ran out of time, "; N of its sync waits ran out of time (last: ...)"; empty
    /// when neither.</summary>
    public string DescribeWorkerWait(long nowTimestamp)
    {
        string now = "";
        if (Volatile.Read(ref _workerWaitSubject) is { } subject)
        {
            double ms = (nowTimestamp - Volatile.Read(ref _workerWaitSince)) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            now = string.Create(System.Globalization.CultureInfo.InvariantCulture, $" waiting {Math.Max(0, ms):F0} ms for {DescribeSubject(subject)}");
        }

        long timeouts = WorkerWaitTimeouts;
        return timeouts == 0 ? now : $"{now}; {timeouts} of its sync waits ran out of time (last: {Volatile.Read(ref _lastWorkerWaitTimeout)})";
    }

    /// <summary>The command the worker is executing (null between commands): hang reports show where the GPU thread is stuck.</summary>
    public GpuCommand? Executing => _executing;
    private volatile GpuCommand? _executing;

    private void Run()
    {
        NativeThread.Register("GPU worker", NativeThread.Role.Gpu);
        HostThreads.Apply(HostThreads.Role.Gpu);
        GpuWorkerMeter.NoteWorkerThread();
        while (!_stopping)
        {
            GpuCommand? cmd;
            if (Volatile.Read(ref _replaceRequest) != null)
            {
                ReplaceAtSceneBoundary();
            }

            if (s_flipsAtNextCommand)
            {
                RunFlips(); // A/B: every flip before the work queued after it (see SubmitFlip)
            }

            try
            {
                if (_held.Count > 0)
                {
                    ReleaseHeld();
                }

                if (!_queue.TryDequeue(out cmd))
                {
                    HandOverReturnedDraws(); // nothing queued: the draws returned so far need not wait for a full batch
                    GpuWorkerMeter.Region idleWork = GpuWorkerMeter.Begin();
                    try
                    {
                        lock (_backendLock)
                        {
                            Backend?.Idle();
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Error($"GPU backend idle failed: {e}");
                    }
                    GpuDumpRecorder.Current?.AfterIdle(this);
                    GpuWorkerMeter.Charge(GpuWorkerMeter.Kind.IdleWork, idleWork);
                    int idleWakeMs = _held.Count > 0 ? HeldWakeMs : Backend?.IdleWakeMs ?? 50;
                    long ti = FrameLedger.GpuIdleBegins();
                    if (s_lightSignals)
                    {
                        // announce the sleep, then look once more: a submit after the flag is set releases the semaphore
                        // (a leftover count only makes a later wait return early)
                        Interlocked.Exchange(ref _workerSleeping, 1);
                        if (_queue.IsEmpty)
                        {
                            _available.Wait(idleWakeMs);
                        }

                        Interlocked.Exchange(ref _workerSleeping, 0);
                        FrameLedger.GpuIdleEnds(ti);
                        if (!_queue.TryDequeue(out cmd))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        bool got = _available.Wait(idleWakeMs);
                        FrameLedger.GpuIdleEnds(ti);
                        if (!got || !_queue.TryDequeue(out cmd))
                        {
                            continue;
                        }
                    }
                }
                else if (!s_lightSignals)
                {
                    _available.Wait(0);
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            // the command just taken, and those behind it, are prefetched before it runs (GpuQueue.Prefetch.cs)
            RunPendingPrefetches();
            if (s_flipsAtNextCommand)
            {
                RunFlips(); // one submitted while the worker slept or took this command
            }

            if (HoldsScenes && cmd.Pid != 0)
            {
                // the worker holds a process's draws until its scene ends while other processes' work goes on
                if (_held.Count > 0)
                {
                    ReleaseHeld(); // a scene that ended before this command was queued comes first
                }

                // (nor does a scene waiting for the display to release its buffer hold back another process: with the
                // shell's keyboard over an application each one's frame waited for the other's flip, 30 fps for both)
                if (_held.TryGetValue(cmd.Pid, out HeldLane? lane) || cmd is DrawCommand { Gate.Ended: false } && !WaitedFor(cmd.Pid, cmd.Sequence)
                    || cmd is CallbackCommand { Ready: { } isReady } && !isReady())
                {
                    if (lane == null)
                    {
                        long heldSince = System.Diagnostics.Stopwatch.GetTimestamp();
                        _held[cmd.Pid] = lane = new HeldLane { Since = heldSince, Created = heldSince };
                    }

                    lane.Commands.Enqueue(cmd);
                    Processed(cmd.Sequence);
                    continue;
                }
            }
            if (HoldsScenes && cmd is DrawCommand { Gate: { Ended: false } waited })
            {
                EndGateEarly(waited, cmd.Pid, timedOut: false); // its process waits for it
            }

            ExecuteOne(cmd);
            Processed(cmd.Sequence);
        }

        AddressSpace.MakeCurrent(null); // a worker that ends works in no process's space (Memory.ThreadSpaces counts them)
    }

    /// <summary>Runs one command on the backend (in its process's address space) and retires it, charging its time to
    /// its kind (<see cref="GpuWorkerMeter"/>); after a present the worker also reads its own CPU.</summary>
    private void ExecuteOne(GpuCommand cmd)
    {
        GpuWorkerMeter.Region region = GpuWorkerMeter.Begin();
        ExecuteOneUnmetered(cmd);
        GpuWorkerMeter.Charge(GpuWorkerMeter.KindOf(cmd), region);
        if (cmd is PresentCommand && Thread.CurrentThread == _worker)
        {
            GpuWorkerMeter.SampleWorkerCpu();
        }
    }

    private void ExecuteOneUnmetered(GpuCommand cmd)
    {
        if (cmd is PresentCommand { IsFlip: true } flip && !ClaimFlip(flip))
        {
            return; // a sync object wait ran it ahead of its queue position
        }

        TrackExecutedScene(cmd);
        CountExecutedScene(cmd);
        // set before the command's callback and its scene gate run: a hang report names the command the worker is held
        // in (a sync object wait inside a callback, a held draw), not "nothing"
        _executing = cmd;

        // the command's guest addresses are its process's: the worker reads and writes that address space until the
        // next command (deferred work in Idle runs in the last one; results that outlive it carry their own space)
        AddressSpace.MakeCurrent(cmd.Space);
        if (cmd is CallbackCommand xfer && (xfer.ReadSize > 0 || xfer.WriteSize > 0))
        {
            try
            {
                lock (_backendLock)
                {
                    xfer.Deferred = Backend?.DeferCallback(xfer) ?? false;
                }
            }
            catch (Exception e)
            {
                Log.WarnOnce("gpu-defercallback", $"GPU backend failed to defer a transfer: {e}");
            }
        }

        if (cmd is CallbackCommand { Deferred: false } pre)
        {
            // CPU work (transfers) happens first so the backend sees the memory it produced; a transfer that reads a
            // rendered surface needs its pixels in memory first
            if (pre.ReadSize > 0)
            {
                try
                {
                    lock (_backendLock)
                    {
                        Backend?.BeforeCallback(pre);
                    }
                }
                catch (Exception e)
                {
                    Log.WarnOnce("gpu-beforecallback", $"GPU backend failed to prepare a transfer source: {e}");
                }
            }

            try
            {
                pre.Action();
            }
            catch (Exception e)
            {
                Log.Error($"GPU callback failed: {e}");
            }
        }
        ReadBound = uint.MaxValue;
        if (cmd is DrawCommand lateDraw)
        {
            if (lateDraw.Gate is { Ended: false } gate)
            {
                WaitSceneGate(lateDraw, gate);
            }

            if (LateUniformCopy is { } lateUniformCopy)
            {
                // writes into the draw's arena chunks (UniformArena.Access)
                using (UniformArena.Access())
                {
                    lateUniformCopy(lateDraw);
                }
            }

            if (lateDraw.Scene is { } scene)
            {
                ReadBound = scene.ReadBound;
            }
        }
        GpuDumpRecorder? dump = GpuDumpRecorder.Current; // GPU dump recording (null when off)
        dump?.BeforeExecute(this, cmd);
        // a draw kicked while the worker was held reads its geometry from the copy taken at the kick
        GeometrySnapshot? geometry = (cmd as DrawCommand)?.Geometry;
        if (geometry != null)
        {
            GeometrySnapshot.Current = geometry;
        }

        try
        {
#if VITASHARP_DEVELOPER
            Util.Developer.DevTrace.GpuCommand(cmd is PresentCommand);
#endif
#if VITASHARP_DEVELOPER
            long tx = WorkerSlowdown > 1 ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
#endif
            lock (_backendLock)
            {
                Backend?.Execute(cmd);
            }
#if VITASHARP_DEVELOPER
            if (tx != 0)
            {
                SlowDown(tx);
            }

            if (cmd is PresentCommand)
            {
                Util.Developer.DevTrace.GpuPresented();
            }
#endif

        }
        catch (Exception e)
        {
            Log.WarnOnce($"gpu-{cmd.GetType().Name}{e.GetType().Name}", $"GPU backend failed on {cmd.GetType().Name}: {e}");
        }
        if (geometry != null)
        {
            GeometrySnapshot.Current = null;
        }

        if (dump != null)
        {
            lock (_backendLock)
            {
                dump.AfterExecute(this, cmd, Backend);
            }
        }

        SceneViewports.Observe(cmd);
        switch (cmd)
        {
            case DrawCommand draw:
                draw.ReleaseUniforms(); // executed: its uniform slice is no longer read
                ReturnDraw(draw);
                break;
            case SignalCommand signal:
                bool deferred = false;
                // an immediate signal still hands the backend an empty deferred one: the work recorded so far starts
                // on the GPU now (the guest will wait on later sync points for it), not at the next present
                try
                {
                    lock (_backendLock)
                    {
                        deferred = (Backend?.DeferSignal(signal.Immediate ? s_noOp : signal.Signal) ?? false) && !signal.Immediate;
                    }
                }
                catch (Exception e)
                {
                    Log.Error($"GPU backend signal failed: {e}");
                }
                if (!deferred)
                {
                    signal.Signal();
                }

                break;
            case EndSceneCommand end:
                if (end.Notifications.Length > 0 && !end.NotificationsDeferred)
                {
                    lock (NotificationLock)
                    {
                        foreach ((uint addr, uint value) in end.Notifications)
                        {
                            GuestMemory.W32(addr, value);
                        }

                        SignalCount++;
                        Monitor.PulseAll(NotificationLock);
                    }
                }
                break;
        }

        if (cmd is ProcessEndedCommand)
        {
            // the backend dropped what it held of the process: nothing is left to do in its space, which the next
            // process gets
            AddressSpace.MakeCurrent(null);
        }

        _executing = null;
    }

#if VITASHARP_DEVELOPER
    /// <summary><see cref="EnvVars.GpuWorkerSlowdown"/>: phone-like worker cost on a PC.</summary>
    static readonly double WorkerSlowdown = double.TryParse(Environment.GetEnvironmentVariable(EnvVars.GpuWorkerSlowdown),
        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ws) ? ws : 1;

    static void SlowDown(long t0)
    {
        long until = t0 + (long)((System.Diagnostics.Stopwatch.GetTimestamp() - t0) * WorkerSlowdown);
        while (System.Diagnostics.Stopwatch.GetTimestamp() < until)
        {
            Thread.SpinWait(20);
        }
    }
#endif

    /// <summary>
    /// Writes a notification in GPU order: after all previously submitted work completed and its results (writebacks,
    /// visibility results) are in guest memory.
    /// </summary>
    public void Notify(uint address, uint value)
    {
        AddressSpace? space = AddressSpace.Current;
        Submit(new SignalCommand { Signal = () => SignalNotification(space, address, value) });
    }

    /// <summary>A sync point the host can wait on: set once all work submitted before it is complete and published.</summary>
    public sealed class Fence
    {
        private bool _done;
        public void Set()
        {
            lock (this)
            {
                _done = true;
                Monitor.PulseAll(this);
            }
        }
        /// <summary>Waits until set (or <paramref name="keepWaiting"/> turns false).</summary>
        public void Wait(Func<bool> keepWaiting)
        {
            lock (this)
            {
                while (!_done && keepWaiting())
                {
                    Monitor.Wait(this, 50);
                }
            }
        }
    }

    /// <param name="immediate">set once the worker reached it (<see cref="SignalCommand.Immediate"/>), not once the GPU
    /// finished the work before it</param>
    public Fence SubmitFence(bool immediate = false)
    {
        var f = new Fence();
        Submit(new SignalCommand { Signal = f.Set, Immediate = immediate });
        return f;
    }

    /// <summary>
    /// GPU worker only (inside a <see cref="CallbackCommand"/>): holds the GPU until <paramref name="done"/> (checked
    /// under <paramref name="monitor"/>, which the releasing thread pulses) or the timeout. The work recorded so far is
    /// submitted and finished frames keep retiring meanwhile, so sync points queued before this one still fire (the
    /// display queue waits on them before it flips), and the display queue's flips run (<see cref="SubmitFlip"/>: the
    /// flip that releases the buffer a held scene renders into shows that buffer before the scene draws into it).
    /// Returns false on the timeout.
    /// </summary>
    public bool WorkerWait(Func<bool> done, object monitor, int timeoutMs, IWaitSubject? subject = null)
    {
        var waited = HoldTime.Start();
        return WorkerWait(done, monitor, timeoutMs, subject, ref waited);
    }

    /// <summary><see cref="WorkerWait(Func{bool}, object, int, IWaitSubject?)"/> that goes on from
    /// <paramref name="waited"/>, the time the limit is measured in.</summary>
    internal bool WorkerWait(Func<bool> done, object monitor, int timeoutMs, IWaitSubject? subject, ref HoldTime waited)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        object what = subject ?? (object)SyncPointSubject;
        BeginWorkerWait(what, t0);
        HeldKickShare.WorkerWaitsOn(monitor);
        try
        {
            if (WorkerWaitLoop(done, monitor, timeoutMs, ref waited))
            {
                return true;
            }

            Interlocked.Increment(ref _workerWaitTimeouts);
            Volatile.Write(ref _lastWorkerWaitTimeout, DescribeSubject(what));
            return false;
        }
        finally
        {
            HeldKickShare.WorkerWaitsOn(null);
            EndWorkerWait();
        }
    }

    private bool WorkerWaitLoop(Func<bool> done, object monitor, int timeoutMs, ref HoldTime waited)
    {
        while (true)
        {
            // a held scene's kick on a game thread shares its uniform copies with the waiting worker (HeldKickShare):
            // first, the game's thread waits for them
            HeldKickShare.Help();
            // the commands queued behind this wait are prefetched while it lasts (GpuQueue.Prefetch.cs)
            RunPendingPrefetches();
            RunFlips();
            try
            {
                lock (_backendLock)
                {
                    Backend?.Idle();
                }
            }
            catch (Exception e)
            {
                Log.WarnOnce("gpu-workerwait", $"GPU backend idle failed during a wait: {e.Message}");
            }
            bool released;
            lock (monitor)
            {
                released = done();
                if (!released)
                {
                    waited.Advance(HostNeedsGpu);
                    if (timeoutMs == 0 || waited.LivedMs > timeoutMs)
                    {
                        return false;
                    }

                    // a kick published after the Help above pulses the monitor only once the worker is in the wait
                    if (!HeldKickShare.HasWork)
                    {
                        Monitor.Wait(monitor, HeldWakeMs);
                    }
                }
            }

            if (released)
            {
                // the display thread submits a flip before it releases the buffer that flip leaves: the flips that
                // arrived after the RunFlips above (during Idle) still go before the scene this wait holds
                RunFlips();
                return true;
            }
        }
    }
    private static readonly Action s_noOp = static () => { };

    /// <summary>How long <see cref="Shutdown"/> waits for the worker to stop before it logs that it is still inside a
    /// command (it keeps waiting for it: see there).</summary>
    internal static int WorkerStopWaitMs { get; set; } = 2000;

    /// <summary>How long <see cref="Shutdown"/> waits, after that, for the worker to leave the backend before it gives up
    /// disposing it (a worker stuck in the driver: the process ends without the backend's Dispose).</summary>
    internal static int BackendLeaveWaitMs { get; set; } = 60_000;

    /// <summary>
    /// The session ends: stops the worker, then disposes the backend once the worker is out of it, and takes it off the
    /// queue in the same step, so a worker still running a command afterwards finds no backend. The worker can still be
    /// inside a command well after the guest stopped (a present waiting for the previous frame's fence on a slow, loaded
    /// software GPU): disposing the renderer as soon as the 2 s stop wait ended destroyed its command pools under that
    /// present (0xC0000005 in vkResetCommandPool on the GPU worker, the process ended after "Run finished"; 25/11/2026).
    /// </summary>
    public void Shutdown()
    {
        StopWorker();
        if (_worker.IsAlive)
        {
            Log.Warn($"GPU worker still running a command {WorkerStopWaitMs} ms after the end: the GPU backend is disposed once the worker leaves it");
        }

        if (!Monitor.TryEnter(_backendLock, BackendLeaveWaitMs))
        {
            Log.Error($"GPU worker did not leave the GPU backend in {BackendLeaveWaitMs} ms: the process ends without disposing it");
            return;
        }

        try
        {
            IGpuBackend? backend = _backend;
            InstallBackend(null);
            backend?.Dispose();
        }
        finally
        {
            Monitor.Exit(_backendLock);
        }

        Dispose();
    }

    private void StopWorker()
    {
        bool firstStop = !_stopping;
        _stopping = true;
        lock (_progress)
        {
            Monitor.PulseAll(_progress);
        }

        // a worker asleep on an empty queue leaves now, not when its sleep ends; only the first stop wakes it: Dispose
        // stops again after Shutdown did, and a repeated Dispose finds the semaphore disposed
        if (firstStop)
        {
            _available.Release();
        }

        _worker.Join(WorkerStopWaitMs);
    }

    public void Dispose()
    {
        StopWorker();
        _available.Dispose();
    }
}
