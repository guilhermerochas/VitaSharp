using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>The kinds of threads the placement knows (from <c>NativeThread.Roles</c> and names).</summary>
public enum ThreadKind
{
    Guest, Gpu, JitWorker, ShaderWorker, Background, Other,
    /// <summary>The GC pacer's thread (<see cref="NativeThread.Role.Gc"/>).</summary>
    Gc,
}

/// <summary>One thread at a placement step: its CPU use over the last window (1.0 = one core all the time) and the
/// order it registered in (the first guest thread is the game's main thread until the loads say otherwise).</summary>
public readonly record struct ThreadSample(int Tid, ThreadKind Kind, string Name, double Load, long Order);

/// <summary>Where a thread may run.</summary>
public enum Placement
{
    /// <summary>Left as the system placed it.</summary>
    Unchanged,
    /// <summary>The fastest cluster.</summary>
    Big,
    /// <summary>The second fastest cluster (three-cluster SoCs).</summary>
    Mid,
    /// <summary>Every core but the fastest cluster's.</summary>
    NotBig,
    /// <summary>Every core.</summary>
    All,
    /// <summary>The fastest cluster and the second fastest one.</summary>
    BigAndMid,
}

/// <summary>How the planner places the hot threads (<c>VITASHARP_ANDROID_PLACEMENT</c>, A/B).</summary>
public enum PlacementPolicy
{
    /// <summary>Loads compared in fast-core units (see the planner's summary), the main thread changes only after a
    /// sustained difference and a minimum dwell, and the busy guest threads beyond the fast-core slots stay on the slow
    /// cores.</summary>
    Fit,
    /// <summary>As <see cref="Fit"/>, but the busy guest threads beyond the fast-core slots may run on every core, so the
    /// system scheduler (EAS misfit migration) can give them the fast cores' idle time.</summary>
    Share,
    /// <summary>The hot threads (main guest thread, GPU worker, busy guest threads) are not pinned: they run on every
    /// core and the system scheduler places them (as Skyline and the yuzu forks leave them); the ADPF session and the
    /// helpers' placement (JIT workers, quiet guest threads, shader workers off the fast cores) stay.</summary>
    System,
    /// <summary>The rule before 28/11/2026, to compare: raw CPU time, and the main thread changes at the first window in
    /// which another guest thread used 1.5x its time + 0.1 core. A thread on a slow core shows 2-3x the CPU time of the
    /// same work on a fast one, so two equal threads swapped the fast core every second (God of War 2: 111 swaps in
    /// 115 s).</summary>
    Raw,
}

/// <summary>A placement decision: the cores of each thread and the hot threads (the ADPF session's).</summary>
/// <summary>One thread at one placement step, for the F8 report's placement history: its CPU time over the window
/// (1.0 = one core, on the cores it was allowed), the cores it was allowed before and the ones the step gave it, and
/// whether the misfit rule (<see cref="ThreadPlacementPlanner.PromoteMisfits"/>) made it busy.</summary>
public readonly record struct PlacementStepRecord(int Step, int Tid, string Name, ThreadKind Kind, double Load, Placement Before, Placement After, bool Misfit);

// GcTid: the GC pacer's thread (0: none), on the fastest cluster and among HotTids
public sealed record PlacementPlan(IReadOnlyDictionary<int, Placement> Placements, int[] HotTids, int MainTid, int GpuTid, bool ShadersOnBig, int GcTid = 0)
{
    public static readonly PlacementPlan None = new(new Dictionary<int, Placement>(), [], 0, 0, false);

    /// <summary>The thread placed as the GXM scenes' recorder (0: none), and where it goes once another one records.</summary>
    public int RecorderTid { get; init; }

    /// <summary>See <see cref="RecorderTid"/>.</summary>
    public Placement RecorderOtherwise { get; init; }
}

/// <summary>
/// Chooses the cores of the emulator's threads on a phone with fast and slow cores (docs/android/README.md, "CPU cores
/// and ADPF"):
/// <list type="bullet">
/// <item>the hot threads go to the fastest cluster: the busiest guest thread (the game's main thread; until there are
/// loads, the first guest thread), the GPU worker, then other guest threads that use at least <see cref="HotLoad"/> of
/// a fast core, as long as there is a fast core for each;</item>
/// <item>with a single fast core (1+3+4 layouts) the main guest thread gets it and the GPU worker goes to the mid
/// cluster (the slow cores when there is none);</item>
/// <item>the other guest threads (audio, file and job threads) and the JIT compiler workers run on the other cores, so
/// they never take a fast core's time from a hot thread; a guest thread that becomes busy is moved at the next step;</item>
/// <item>shader compile workers run on the other cores while the hot threads keep the fast cores busy, and on every
/// core while they leave at least half a fast core idle (the GPU thread waiting for a shader, a loading screen): a
/// compile the frame waits for then runs at full speed, and one in the background does not slow the game;</item>
/// <item>background threads (<see cref="NativeThread.Role.Background"/>: the texture transcoders) always run on the
/// other cores, idle fast cores or not: their work is never what the frame waits for;</item>
/// <item>the GC pacer's thread (<see cref="NativeThread.Role.Gc"/>) always runs on the fastest cluster, under every
/// policy and while it sleeps (its CPU time over a window is about 0), and is one of the ADPF session's threads beyond
/// the hot-thread slots: a workstation young GC runs on the thread that starts it, so the pacer's collections take the
/// fast cores' time instead of a slow core's (FIFA 13 on the phone: 33 ms p50 per gen0 on the A55s for ~10 ms of work;
/// fila-android 0big-gc);</item>
/// <item>any other thread (the UI thread, the driver's and the runtime's) is left alone.</item>
/// <item>with <see cref="SpareFastCoresForGuests"/> (<c>VITASHARP_ANDROID_HELPERS=spare</c>, A/B) the other guest
/// threads follow the shader workers' rule: every core while the hot threads leave at least half a fast core idle, so
/// a game's job threads the main thread waits for may use the fast cores' idle time (the system scheduler places them,
/// as Skyline and the yuzu forks leave guest threads to it); the slow cores again once the hot threads fill them.</item>
/// <item>with <see cref="GpuSubmitterOnFastCores"/> (<c>VITASHARP_ANDROID_GXM_THREAD=big</c>, the default) the guest thread that
/// began the last GXM scene (the one recording the frame's draws, which the main thread often waits for; a job
/// system hands that work to a different job thread from frame to frame) also runs on the fastest cluster, beyond the
/// hot-thread slots: while it records, the main thread mostly waits for it.</item>
/// </list>
/// Loads are compared in fast-core units: the same work shows 2-3x the CPU time on a slow core, so with raw CPU time the
/// thread just moved to the slow cores looks busier and takes the fast core back at the next step (the kernel's
/// scheduler compares capacity-invariant utilisation for the same reason: docs.kernel.org/scheduler/sched-capacity.html).
/// A thread's CPU time is scaled by the relative capacity of the cores the last plan allowed it on (<c>cpu_capacity</c>,
/// or the maximum frequency when unknown); on a mask with several kinds of cores it counts at the slowest capacity when
/// it challenges the main thread (it surely needs that much) and at the fastest when the planner asks whether it is hot
/// (it may need that much). The main thread changes only when another guest thread is clearly busier for
/// <see cref="ConfirmSteps"/> steps in a row and the current one has had the fast core for <see cref="MinDwellSteps"/>
/// steps, so the pinning does not flap between two similar threads. <see cref="Policy"/> chooses what happens to the hot
/// threads (<see cref="PlacementPolicy"/>). One planner per process; <see cref="Plan"/> is called about once a second.
/// </summary>
public sealed class ThreadPlacementPlanner
{
    /// <summary>A guest thread using at least this much of a fast core is hot.</summary>
    public const double HotLoad = 0.3;

    /// <summary>Steps in a row another guest thread must be clearly busier before it becomes the main thread.</summary>
    public const int ConfirmSteps = 3;

    /// <summary>Steps the main thread keeps its place after a change before another one may take it.</summary>
    public const int MinDwellSteps = 10;

    /// <summary>With <see cref="PromoteMisfits"/>: a guest thread whose work fills at least this much of a slow core
    /// counts as busy (the kernel's misfit rule, see <see cref="PromoteMisfits"/>).</summary>
    public const double MisfitLoad = 0.6;

    /// <summary>Steps kept in <see cref="History"/> (about a minute: covers a capture's pre-roll).</summary>
    public const int HistorySteps = 60;

    private readonly CpuTopology _topology;
    private readonly Dictionary<int, Placement> _previous = new();
    private readonly Dictionary<int, int> _moves = new();
    private int _main;
    private int _challenger;
    private int _challengerSteps;
    private int _stepsSinceMainChange;
    private bool _shadersOnBig;
    private readonly Queue<PlacementStepRecord[]> _history = new();
    private readonly HashSet<int> _misfits = new();
    private int _step;

    public ThreadPlacementPlanner(CpuTopology topology, bool spareFastCoresForGuests = false, bool gpuSubmitterOnFastCores = false,
        PlacementPolicy policy = PlacementPolicy.Fit, bool promoteMisfits = false)
    {
        _topology = topology;
        SpareFastCoresForGuests = spareFastCoresForGuests;
        GpuSubmitterOnFastCores = gpuSubmitterOnFastCores;
        Policy = policy;
        PromoteMisfits = promoteMisfits;
    }

    /// <summary>The guest threads that are not hot may use idle fast-core time (see the class summary).</summary>
    public bool SpareFastCoresForGuests { get; }

    /// <summary>The guest thread recording GXM scenes runs on the fastest cluster (see the class summary).</summary>
    public bool GpuSubmitterOnFastCores { get; }

    /// <summary>What happens to the hot threads (see <see cref="PlacementPolicy"/>).</summary>
    public PlacementPolicy Policy { get; }

    /// <summary>
    /// The misfit rule (<c>VITASHARP_ANDROID_PLACEMENT_MISFIT=1</c>, off by default until the A/B on the phone): a guest
    /// thread the last plan kept off the fast cores whose CPU time there is at least <see cref="MisfitLoad"/> of a slow
    /// core counts as busy, and stays busy while its work would still fill that much of a slow core. Without it, such a
    /// thread is weighed at the slow core's speed (0.34-0.37 of a fast one), so it would need about 88% of a slow core to
    /// reach <see cref="HotLoad"/>, which a thread that also waits for the others never shows (FIFA 13, 07/12: 'main' at
    /// 73% of the A55s, 45.6 fps, the policy's "busy beyond the fast cores: every core" never applied to it). The kernel's
    /// EAS does the same for a task that no longer fits a small CPU (kernel/sched/fair.c: update_misfit_status,
    /// task_fits_cpu/util_fits_cpu with fits_capacity's 80% margin, then misfit load balancing to a bigger CPU), but it
    /// cannot while our affinity keeps the thread off the fast cores, so the planner promotes it itself. The threshold is
    /// below the kernel's 80% because the load here is the CPU time over a one-second window of a thread that also waits
    /// for the frame (PELT counts the runnable time too). <see cref="PlacementPolicy.Raw"/> keeps its own rule.
    /// </summary>
    public bool PromoteMisfits { get; }

    /// <summary>The last <see cref="HistorySteps"/> steps, oldest first: each placed guest thread and the GPU worker
    /// (F8: report.txt "CPU placement" history).</summary>
    public IReadOnlyList<PlacementStepRecord[]> History => _history.ToArray();

    /// <summary>How many times the main guest thread changed to another living thread (F8: report.txt "CPU
    /// placement").</summary>
    public int MainChanges { get; private set; }

    public CpuTopology Topology => _topology;

    /// <summary>False when the phone has a single kind of core (nothing to choose).</summary>
    public bool CanPlace => _topology.Big != null;

    /// <summary>How many times a plan changed the placement of a living thread after its first one (F8).</summary>
    public int MovesOf(int tid) => _moves.GetValueOrDefault(tid);

    /// <summary>The placement the last <see cref="Plan"/> gave a thread (<see cref="Placement.Unchanged"/>: none).</summary>
    public Placement PlacementOf(int tid) => _previous.GetValueOrDefault(tid, Placement.Unchanged);

    /// <summary>The policy of <c>VITASHARP_ANDROID_PLACEMENT</c>: fit, share, raw; anything else (unset included) is
    /// system, the default since 28/11/2026 (the A/B of the four policies on the Redmi Note 14 recommended it).</summary>
    public static PlacementPolicy ParsePolicy(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "fit" => PlacementPolicy.Fit,
        "share" => PlacementPolicy.Share,
        "raw" => PlacementPolicy.Raw,
        _ => PlacementPolicy.System,
    };

    /// <summary>The misfit rule of <c>VITASHARP_ANDROID_PLACEMENT_MISFIT</c>: on for 1 (true, on, yes); anything else
    /// (unset included) is off.</summary>
    public static bool ParseMisfit(string? value) => value?.Trim().ToLowerInvariant() is "1" or "true" or "on" or "yes";

    /// <summary>Whether the thread that records the GXM scenes goes to the fast cores (<c>VITASHARP_ANDROID_GXM_THREAD</c>):
    /// on when unset or big; anything else (load, 0, off) leaves it where its load puts it.</summary>
    public static bool ParseGxmThread(string? value) => value?.Trim().ToLowerInvariant() is null or "" or "big";

    /// <summary>The mask of a placement (0 = unchanged).</summary>
    public ulong MaskOf(Placement p) => p switch
    {
        Placement.Big => _topology.Big?.Mask ?? 0,
        Placement.Mid => _topology.Mid?.Mask ?? _topology.NotBigMask,
        Placement.NotBig => _topology.NotBigMask,
        Placement.All => _topology.AllMask,
        Placement.BigAndMid => (_topology.Big?.Mask ?? 0) | (_topology.Mid?.Mask ?? 0),
        _ => 0,
    };

    /// <summary>Where the guest thread that records the GXM scenes runs with <see cref="GpuSubmitterOnFastCores"/>: the
    /// fast cores; with a single one, which the main thread and the GC pacer have, the next cores too.</summary>
    public Placement GpuSubmitterPlacement(int tid)
    {
        if (tid == _main || _topology.Big is not { Cpus.Length: 1 })
        {
            return Placement.Big;
        }

        return _topology.Mid != null ? Placement.BigAndMid : Placement.All;
    }

    /// <summary>The speed of a cluster relative to the fastest (1.0): its <c>cpu_capacity</c>, or its maximum frequency
    /// when the capacities are unknown.</summary>
    public double SpeedOf(CpuCluster cluster)
    {
        if (_topology.Big is not { } big)
        {
            return 1.0;
        }

        if (cluster.Capacity > 0 && big.Capacity > 0)
        {
            return Math.Min(1.0, cluster.Capacity / (double)big.Capacity);
        }

        return big.MaxFreqKhz > 0 && cluster.MaxFreqKhz > 0 ? Math.Min(1.0, cluster.MaxFreqKhz / (double)big.MaxFreqKhz) : 1.0;
    }

    /// <summary>The slowest and the fastest relative speed of the cores a placement allows.</summary>
    private (double Slowest, double Fastest) SpeedRange(Placement placement)
    {
        if (placement == Placement.Big)
        {
            return (1.0, 1.0);
        }

        ulong mask = placement == Placement.Unchanged ? _topology.AllMask : MaskOf(placement);
        double slowest = 1.0;
        double fastest = 0.0;
        foreach (CpuCluster cluster in _topology.Clusters)
        {
            if ((cluster.Mask & mask) == 0)
            {
                continue;
            }

            double speed = SpeedOf(cluster);
            slowest = Math.Min(slowest, speed);
            fastest = Math.Max(fastest, speed);
        }

        return fastest == 0.0 ? (1.0, 1.0) : (slowest, fastest);
    }

    /// <summary>The fast-core time a thread surely needs: its CPU time at the slowest capacity the last plan allowed it
    /// on (with <see cref="PlacementPolicy.Raw"/>, its CPU time). Call before <see cref="Plan"/> for the window's loads.</summary>
    public double SureDemand(ThreadSample thread) =>
        Policy == PlacementPolicy.Raw ? thread.Load : thread.Load * SpeedRange(PlacementOf(thread.Tid)).Slowest;

    /// <summary>The fast-core time a thread may need: its CPU time at the fastest capacity it was allowed on.</summary>
    private double PossibleDemand(ThreadSample thread) =>
        Policy == PlacementPolicy.Raw ? thread.Load : thread.Load * SpeedRange(PlacementOf(thread.Tid)).Fastest;

    /// <summary>The misfit rule (<see cref="PromoteMisfits"/>): the thread's work, in units of the fastest core off the
    /// fast cluster, fills at least <see cref="MisfitLoad"/> of one, and it ran only off the fast cores (or was promoted
    /// by this rule and its work still fills that much, so it does not flap back at the next step).</summary>
    private bool IsMisfit(ThreadSample thread)
    {
        if (!PromoteMisfits || Policy == PlacementPolicy.Raw)
        {
            return false;
        }

        bool offTheFastCores = PlacementOf(thread.Tid) is Placement.NotBig or Placement.Mid;
        if (!offTheFastCores && !_misfits.Contains(thread.Tid))
        {
            return false;
        }

        double slowSpeed = SpeedRange(Placement.NotBig).Fastest;
        return PossibleDemand(thread) / slowSpeed >= MisfitLoad;
    }

    /// <param name="threads">The registered threads and their loads over the last window.</param>
    /// <param name="gpuSubmitterTid">The guest thread that began the last GXM scene (0: none yet).</param>
    public PlacementPlan Plan(IReadOnlyList<ThreadSample> threads, int gpuSubmitterTid = 0)
    {
        if (_topology.Big is not { } big)
        {
            return PlacementPlan.None;
        }

        int slots = big.Cpus.Length;
        var placements = new Dictionary<int, Placement>();
        var guests = threads.Where(t => t.Kind == ThreadKind.Guest).ToList();
        ChooseMain(guests);
        bool pinHot = Policy != PlacementPolicy.System;
        Placement hotPlacement = pinHot ? Placement.Big : Placement.All;

        int recorder = 0;
        Placement recorderOtherwise = Placement.Unchanged;
        var hot = new List<int>();
        if (_main != 0)
        {
            if (GpuSubmitterOnFastCores && _main == gpuSubmitterTid)
            {
                recorder = _main;
                recorderOtherwise = hotPlacement;
            }

            // the recorder may be the busiest guest thread itself (FIFA 13's RenderThread)
            hot.Add(_main);
            placements[_main] = GpuSubmitterOnFastCores && _main == gpuSubmitterTid ? GpuSubmitterPlacement(_main) : hotPlacement;
        }
        ThreadSample gpu = threads.FirstOrDefault(t => t.Kind == ThreadKind.Gpu);
        if (gpu.Tid != 0)
        {
            hot.Add(gpu.Tid);
            placements[gpu.Tid] = !pinHot ? Placement.All : hot.Count <= slots ? Placement.Big : Placement.Mid;
        }
        var others = new List<int>();
        var misfits = new HashSet<int>();
        foreach (ThreadSample g in guests.Where(g => g.Tid != _main).OrderByDescending(PossibleDemand).ThenBy(g => g.Order))
        {
            bool misfit = IsMisfit(g);
            bool busy = PossibleDemand(g) >= HotLoad || misfit;
            if (misfit)
            {
                misfits.Add(g.Tid);
            }

            if (GpuSubmitterOnFastCores && g.Tid == gpuSubmitterTid)
            {
                // under every policy: with PlacementPolicy.System (the phone's default) the hot placement is every core,
                // which undid the move to the fast cores at the next step, so the switch had no effect
                recorder = g.Tid;
                recorderOtherwise = Placement.NotBig;
                if (busy && hot.Count < slots)
                {
                    recorderOtherwise = hotPlacement;
                }
                else if (busy && Policy is PlacementPolicy.Share or PlacementPolicy.System)
                {
                    recorderOtherwise = Placement.All;
                }

                hot.Add(g.Tid);
                placements[g.Tid] = GpuSubmitterPlacement(g.Tid);
            }
            else if (busy && hot.Count < slots)
            {
                hot.Add(g.Tid);
                placements[g.Tid] = hotPlacement;
            }
            else if (busy && Policy is PlacementPolicy.Share or PlacementPolicy.System)
            {
                // more busy threads than fast cores: the system scheduler may give this one the fast cores' idle time
                placements[g.Tid] = Placement.All;
            }
            else
            {
                placements[g.Tid] = Placement.NotBig;
                others.Add(g.Tid);
            }
        }

        // idle fast-core time over the window decides where the shader workers (and, with SpareFastCoresForGuests, the
        // other guest threads) may run, with hysteresis
        // (unpinned hot threads, PlacementPolicy.System, count as the fast cores' load: the scheduler keeps them there)
        double hotLoad = threads.Where(t => placements.TryGetValue(t.Tid, out Placement p) && (p == Placement.Big || !pinHot && hot.Contains(t.Tid))).Sum(t => t.Load);
        if (_shadersOnBig && hotLoad > slots - 0.25)
        {
            _shadersOnBig = false;
        }
        else if (!_shadersOnBig && hotLoad < slots - 0.5)
        {
            _shadersOnBig = true;
        }

        if (SpareFastCoresForGuests && _shadersOnBig)
        {
            foreach (int tid in others)
            {
                placements[tid] = Placement.All;
            }

            if (recorderOtherwise == Placement.NotBig)
            {
                recorderOtherwise = Placement.All;
            }
        }

        foreach (ThreadSample t in threads)
        {
            if (t.Kind is ThreadKind.JitWorker or ThreadKind.Background)
            {
                placements[t.Tid] = Placement.NotBig;
            }
            else if (t.Kind == ThreadKind.ShaderWorker)
            {
                placements[t.Tid] = _shadersOnBig ? Placement.All : Placement.NotBig;
            }
        }

        // the GC pacer last: its placement and ADPF membership take no hot slot and change no other thread's (the
        // fast cores' idle time above was measured without it)
        ThreadSample gc = threads.FirstOrDefault(t => t.Kind == ThreadKind.Gc);
        if (gc.Tid != 0)
        {
            placements[gc.Tid] = Placement.Big;
            hot.Add(gc.Tid);
        }

        Record(threads, placements, misfits);
        _misfits.Clear();
        _misfits.UnionWith(misfits);
        Remember(placements);
        return new PlacementPlan(placements, hot.ToArray(), _main, gpu.Tid, _shadersOnBig, gc.Tid)
        {
            RecorderTid = recorder,
            RecorderOtherwise = recorderOtherwise,
        };
    }

    /// <summary>The main thread: the busiest guest thread (the first one until there are loads), kept until another one
    /// is clearly busier (see the class summary).</summary>
    private void ChooseMain(List<ThreadSample> guests)
    {
        _stepsSinceMainChange++;
        ThreadSample current = guests.FirstOrDefault(t => t.Tid == _main);
        if (current.Tid == 0)
        {
            // no main thread yet, or it ended: choose now
            ThreadSample busiest = guests.OrderByDescending(SureDemand).ThenBy(t => t.Order).FirstOrDefault();
            int chosen = guests.Count == 0 ? 0 : busiest.Load > 0 ? busiest.Tid : guests.MinBy(t => t.Order).Tid;
            SetMain(chosen, counted: false);
            return;
        }

        ThreadSample challenger = guests.Where(t => t.Tid != _main).OrderByDescending(SureDemand).ThenBy(t => t.Order).FirstOrDefault();
        if (Policy == PlacementPolicy.Raw)
        {
            if (challenger.Tid != 0 && challenger.Load > current.Load * 1.5 + 0.1)
            {
                SetMain(challenger.Tid, counted: true);
            }

            return;
        }

        bool clearlyBusier = challenger.Tid != 0 && SureDemand(challenger) > SureDemand(current) * 1.5 + 0.05;
        if (!clearlyBusier)
        {
            _challenger = 0;
            _challengerSteps = 0;
            return;
        }

        _challengerSteps = challenger.Tid == _challenger ? _challengerSteps + 1 : 1;
        _challenger = challenger.Tid;
        if (_challengerSteps >= ConfirmSteps && _stepsSinceMainChange >= MinDwellSteps)
        {
            SetMain(challenger.Tid, counted: true);
        }
    }

    private void SetMain(int tid, bool counted)
    {
        if (tid == _main)
        {
            return;
        }

        if (counted)
        {
            MainChanges++;
        }

        _main = tid;
        _challenger = 0;
        _challengerSteps = 0;
        _stepsSinceMainChange = 0;
    }

    /// <summary>Adds this step to <see cref="History"/> (before <see cref="Remember"/>: the placement the loads were
    /// measured under is still the previous one).</summary>
    private void Record(IReadOnlyList<ThreadSample> threads, Dictionary<int, Placement> placements, HashSet<int> misfits)
    {
        int step = _step++;
        var records = new List<PlacementStepRecord>();
        foreach (ThreadSample t in threads)
        {
            if (t.Kind is not (ThreadKind.Guest or ThreadKind.Gpu) || !placements.TryGetValue(t.Tid, out Placement after))
            {
                continue;
            }

            records.Add(new PlacementStepRecord(step, t.Tid, t.Name, t.Kind, t.Load, PlacementOf(t.Tid), after, misfits.Contains(t.Tid)));
        }

        _history.Enqueue(records.ToArray());
        while (_history.Count > HistorySteps)
        {
            _history.Dequeue();
        }
    }

    /// <summary>Keeps each thread's placement (the next step's loads were measured under it) and counts the moves; a
    /// thread no longer listed is forgotten.</summary>
    private void Remember(Dictionary<int, Placement> placements)
    {
        foreach ((int tid, Placement placement) in placements)
        {
            if (_previous.TryGetValue(tid, out Placement before) && before != placement)
            {
                _moves[tid] = _moves.GetValueOrDefault(tid) + 1;
            }

            _previous[tid] = placement;
        }

        if (_previous.Count == placements.Count)
        {
            return;
        }

        foreach (int tid in _previous.Keys.ToArray())
        {
            if (!placements.ContainsKey(tid))
            {
                _previous.Remove(tid);
                _moves.Remove(tid);
            }
        }
    }

    /// <summary>The thread kind from the core's registered role and the thread's name (the renderer's shader workers
    /// register a name only).</summary>
    public static ThreadKind Classify(NativeThread.Role role, string name) => role switch
    {
        NativeThread.Role.Guest => ThreadKind.Guest,
        NativeThread.Role.Gpu => ThreadKind.Gpu,
        NativeThread.Role.JitWorker => ThreadKind.JitWorker,
        NativeThread.Role.Background => ThreadKind.Background,
        NativeThread.Role.Gc => ThreadKind.Gc,
        _ => name.StartsWith("Shader worker", StringComparison.Ordinal) || name.StartsWith("Shader prewarm", StringComparison.Ordinal)
             || name.StartsWith("Shader rebuild", StringComparison.Ordinal) ? ThreadKind.ShaderWorker
           : name.StartsWith("JIT worker", StringComparison.Ordinal) ? ThreadKind.JitWorker
           : ThreadKind.Other,
    };
}
