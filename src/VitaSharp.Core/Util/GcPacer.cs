namespace VitaSharp.Core.Util;

/// <summary>
/// Frame-boundary young collections (A/B, <c>VITASHARP_GC_PACE=&lt;KB&gt;</c>, off by default): once that much managed
/// memory was allocated since the last gen0 collection, the next present wakes a thread of its own that runs the gen0
/// collection (<see cref="GC.Collect(int, GCCollectionMode, bool)"/>, forced, blocking) right after the frame was handed
/// to the GPU, before the gen0 budget runs out on whatever thread allocates next.
/// Why: a workstation collection runs entirely on the thread whose allocation crossed the budget, while every other
/// managed thread waits (docs "Fundamentals of garbage collection", workstation GC; gc.cpp release/10.0
/// <c>garbage_collect</c> on the allocating thread). On the phone the threads that allocate during a match are the
/// speculative JIT precompile threads (nice 10, CodePrecompiler / HostThreads.LowerCurrent) and guest threads held on
/// the slow cores, so the same young collection took 44-55 ms per GC in FIFA 13's match, 160 ms with background
/// shader compiles busy, and 8.8 ms when a nice-0 thread had crossed the budget (capture PCSE00093 11/12/2026:
/// log "PERF gc window" lines; 07/12: 90 ms per GC with the precompile threads at 34% of the allocations, 15-38 ms at
/// 1-6%). Game engines on a managed runtime collect at the frame boundary for the same reason (Unity
/// <c>GarbageCollector.GCMode = Manual</c> + <c>GarbageCollector.CollectIncremental</c> at the end of the frame;
/// the .NET docs advise <c>GC.Collect</c> at points where a pause is least visible).
/// The value is in KB and stays below the gen0 budget (Android: GCgen0size 4 MB, cap 6 MB; VitaSharp.Android.csproj),
/// e.g. 3072. The PERF gc window line splits the pauses of these collections from the others.
/// The count includes large objects, which do not use up the gen0 budget: while a title loads, hundreds of MB of them
/// would ask for a collection at every present, so two requests are at least <see cref="MinIntervalMs"/> apart.
/// </summary>
public static class GcPacer
{
    /// <summary>The pacer thread's name (host thread names, PERF lines).</summary>
    public const string ThreadName = "GC pacer";

    private static readonly object s_gate = new();
    private static long s_thresholdBytes = -1;
    private static int s_lastGen0 = -1;
    private static long s_allocatedAtLastGen0;
    private static int s_pending;
    private static AutoResetEvent? s_wake;
    private static Thread? s_thread;
    private static int s_pacedCollections;
    private static long s_pacedPauseTicks;
    private static int s_lastPacedThreadId;
    private static long s_lastRequestMs = long.MinValue / 2;

    /// <summary>The shortest time between two requests (tests change it).</summary>
    internal static long MinIntervalMs { get; set; } = 500;

    /// <summary>Collections this pacer ran since the process started.</summary>
    public static int PacedCollections => Volatile.Read(ref s_pacedCollections);

    /// <summary>The runtime pause time of those collections.</summary>
    public static TimeSpan PacedPause => TimeSpan.FromTicks(Interlocked.Read(ref s_pacedPauseTicks));

    /// <summary>The managed thread id that ran the last paced collection (0: none yet).</summary>
    public static int LastPacedThreadId => Volatile.Read(ref s_lastPacedThreadId);

    /// <summary>True when the pacer is on (<c>VITASHARP_GC_PACE</c> above 0, or <see cref="Configure"/>).</summary>
    public static bool Enabled => Threshold() > 0;

    /// <summary>Sets the threshold in KB (0 turns the pacer off), instead of the environment variable (tests, front ends).</summary>
    public static void Configure(long thresholdKb)
    {
        Interlocked.Exchange(ref s_thresholdBytes, Math.Max(0, thresholdKb) * 1024);
        Volatile.Write(ref s_lastGen0, -1);
        Interlocked.Exchange(ref s_lastRequestMs, long.MinValue / 2);
    }

    /// <summary>The policy (pure): collect once at least the threshold was allocated since the last gen0 collection.</summary>
    internal static bool ShouldCollect(long allocatedSinceLastGen0, long thresholdBytes) =>
        thresholdBytes > 0 && allocatedSinceLastGen0 >= thresholdBytes;

    /// <summary>Once per presented frame (Display), after the frame was handed to the GPU. Reads two runtime counters,
    /// allocates nothing; off: one read of a field.</summary>
    public static void OnPresent()
    {
        long threshold = Threshold();
        if (threshold <= 0)
        {
            return;
        }

        int gen0 = GC.CollectionCount(0);
        long allocated = GC.GetTotalAllocatedBytes(false);
        if (gen0 != Volatile.Read(ref s_lastGen0))
        {
            // a collection ran since the previous present (this pacer's or the budget's): count from here
            Volatile.Write(ref s_lastGen0, gen0);
            Interlocked.Exchange(ref s_allocatedAtLastGen0, allocated);
            return;
        }

        if (!ShouldCollect(allocated - Interlocked.Read(ref s_allocatedAtLastGen0), threshold))
        {
            return;
        }

        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref s_lastRequestMs) < MinIntervalMs)
        {
            return; // too soon: the gen0 budget decides until then
        }

        if (Interlocked.CompareExchange(ref s_pending, 1, 0) != 0)
        {
            return; // the previous request is still running
        }

        Interlocked.Exchange(ref s_lastRequestMs, now);
        EnsureThread().Set();
    }

    private static long Threshold()
    {
        long threshold = Interlocked.Read(ref s_thresholdBytes);
        if (threshold >= 0)
        {
            return threshold;
        }

        long kb = long.TryParse(Environment.GetEnvironmentVariable(EnvVars.GcPace), out long value) ? Math.Max(0, value) : 0;
        Interlocked.CompareExchange(ref s_thresholdBytes, kb * 1024, -1);
        return Interlocked.Read(ref s_thresholdBytes);
    }

    private static AutoResetEvent EnsureThread()
    {
        AutoResetEvent? wake = Volatile.Read(ref s_wake);
        if (wake != null)
        {
            return wake;
        }

        lock (s_gate)
        {
            if (s_wake == null)
            {
                var created = new AutoResetEvent(false);
                s_thread = new Thread(Loop) { IsBackground = true, Name = ThreadName };
                Volatile.Write(ref s_wake, created);
                s_thread.Start();
            }

            return s_wake;
        }
    }

    private static void Loop()
    {
        // the same host priority as the guest and GPU threads (Windows/macOS; nice 0 on Linux and Android), never the
        // background threads' nice 5-10; the GC role puts it on a phone's fast cores and in the ADPF session even while it
        // sleeps (Mobile.Core ThreadPlacementPlanner): the collection runs on this thread, at this thread's core speed
        HostThreads.Apply(HostThreads.Role.Gpu);
        NativeThread.Register(ThreadName, NativeThread.Role.Gc);
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.GcPaceNice), out int nice))
        {
            Log.Info($"{ThreadName}: nice {HostThreads.SetCurrentNice(nice)} ({EnvVars.GcPaceNice}={nice})");
        }

        AutoResetEvent wake = Volatile.Read(ref s_wake)!;
        while (true)
        {
            wake.WaitOne();
            long pauseBefore = GC.GetTotalPauseDuration().Ticks;
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            Interlocked.Add(ref s_pacedPauseTicks, GC.GetTotalPauseDuration().Ticks - pauseBefore);
            Volatile.Write(ref s_lastPacedThreadId, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref s_pacedCollections);
            Volatile.Write(ref s_pending, 0);
        }
    }

    /// <summary>For the PERF gc window line: the pacer's counters as of now.</summary>
    internal static (int Collections, double PauseMs) Sample() => (PacedCollections, PacedPause.TotalMilliseconds);
}
