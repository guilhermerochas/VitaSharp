using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Util;

/// <summary>
/// Frame-boundary young collections (<c>VITASHARP_GC_PACE=&lt;KB&gt;</c>; <see cref="PhoneKb"/> is the
/// value measured on a phone; off by default): once that much managed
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
/// With <see cref="EnvVars.GcPaceGen0"/> (on by default on the phone) only the part of the count that went to gen0
/// counts: each paced collection measures it (gen0 size before / bytes counted since the previous young collection), and
/// a young collection the gen0 budget set off before the pacer (its estimate too low) gives the whole count back. In
/// FIFA 13's match (26/12/2026) 24 paced GCs per 30 s paused 17-20 ms each, one of them with 345 KB of gen0 for 3 MB
/// counted: the rest were large objects, which a young collection does not free.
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
    private static int s_gen0AtRequest;
    private static long s_countedAtRequest;
    private static int s_gen2AtLastGen0 = -1;
    private static int s_gen0AfterPaced = -1;
    private static int s_gen0SharePermille = FullShare;
    private static int s_gen0OnlyState = -1;

    // since the previous PERF gc window line
    private static int s_windowCollections;
    private static long s_windowPromotedBytes;
    private static long s_windowLongestTicks;
    private static ulong s_windowCores;

    /// <summary>All the counted bytes are gen0's (per mille): the share before any measure, and with the switch off.</summary>
    internal const int FullShare = 1000;

    /// <summary>The least share kept (per mille): the count still asks for a collection once the gen0 part alone would
    /// have filled the threshold twenty times over.</summary>
    internal const int LeastShare = 50;

    /// <summary>The share of the counted bytes that went to gen0 in effect (per mille; <see cref="FullShare"/> with
    /// <see cref="EnvVars.GcPaceGen0"/> off).</summary>
    public static int Gen0SharePermille => FullShare; // old behaviour: the whole count (the fix reads the share)

    /// <summary>Whether the count keeps only the gen0 part (<see cref="EnvVars.GcPaceGen0"/>; tests set it).</summary>
    internal static bool Gen0Only
    {
        get
        {
            int state = Volatile.Read(ref s_gen0OnlyState);
            if (state < 0)
            {
                state = PhoneDefaults.On(EnvVars.GcPaceGen0) ? 1 : 0;
                Volatile.Write(ref s_gen0OnlyState, state);
            }

            return state == 1;
        }
        set => Volatile.Write(ref s_gen0OnlyState, value ? 1 : 0);
    }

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

    /// <summary>The threshold in effect in KB, 0 when the pacer is off (PERF measure keys line).</summary>
    internal static long ThresholdInEffectKb => Threshold() / 1024;

    /// <summary>Sets the threshold in KB (0 turns the pacer off), instead of the environment variable (tests, front ends).</summary>
    public static void Configure(long thresholdKb)
    {
        Interlocked.Exchange(ref s_thresholdBytes, Math.Max(0, thresholdKb) * 1024);
        Volatile.Write(ref s_lastGen0, -1);
        Interlocked.Exchange(ref s_lastRequestMs, long.MinValue / 2);
        Volatile.Write(ref s_gen0SharePermille, FullShare);
    }

    /// <summary>The bytes of the count that went to gen0, by the share measured (pure).</summary>
    internal static long Gen0Part(long allocatedSinceLastGen0, int sharePermille) =>
        allocatedSinceLastGen0 / FullShare * sharePermille + allocatedSinceLastGen0 % FullShare * sharePermille / FullShare;

    /// <summary>The share a paced collection measured (pure): its gen0 size before over the bytes counted for it, per
    /// mille, kept within <see cref="LeastShare"/> and <see cref="FullShare"/>; nothing counted keeps the full share.</summary>
    internal static int MeasuredShare(long gen0BeforeBytes, long countedBytes)
    {
        if (countedBytes <= 0)
        {
            return FullShare;
        }

        long permille = Math.Min(gen0BeforeBytes, countedBytes) * FullShare / countedBytes;
        return (int)Math.Clamp(permille, LeastShare, FullShare);
    }

    /// <summary>A young collection that was not the pacer's and not a full one ran (pure): the gen0 budget ran out
    /// before the estimate asked, so the share was too low.</summary>
    internal static bool BudgetRanOutFirst(int gen0Now, int gen0AfterPaced, int gen2Before, int gen2Now) =>
        gen0Now != gen0AfterPaced && gen2Now == gen2Before;

    /// <summary>The policy (pure): collect once at least the threshold was allocated since the last gen0 collection.</summary>
    internal static bool ShouldCollect(long allocatedSinceLastGen0, long thresholdBytes) =>
        thresholdBytes > 0 && allocatedSinceLastGen0 >= thresholdBytes;

    /// <summary>The request still stands when the pacer's thread gets its core (pure): no collection ran meanwhile.</summary>
    internal static bool StillNeeded(int gen0AtRequest, int gen0Now)
    {
        return gen0AtRequest == gen0Now;
    }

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
        int lastGen0 = Volatile.Read(ref s_lastGen0);
        if (gen0 != lastGen0)
        {
            // a collection ran since the previous present (this pacer's or the budget's): count from here
            int gen2 = GC.CollectionCount(2);
            if (lastGen0 >= 0 && BudgetRanOutFirst(gen0, Volatile.Read(ref s_gen0AfterPaced), Volatile.Read(ref s_gen2AtLastGen0), gen2))
            {
                Volatile.Write(ref s_gen0SharePermille, FullShare);
            }

            Volatile.Write(ref s_gen2AtLastGen0, gen2);
            Volatile.Write(ref s_lastGen0, gen0);
            Interlocked.Exchange(ref s_allocatedAtLastGen0, allocated);
            return;
        }

        long counted = allocated - Interlocked.Read(ref s_allocatedAtLastGen0);
        if (!ShouldCollect(Gen0Part(counted, Gen0SharePermille), threshold))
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
        Volatile.Write(ref s_gen0AtRequest, gen0);
        Interlocked.Exchange(ref s_countedAtRequest, counted);
        EnsureThread().Set();
    }

    /// <summary>The value measured for Android, below its gen0 budget (GCgen0size 4 MB). Measured on a phone with two fast cores
    /// (up to 13/12/2026, the same title starting, same heap size): 63 ms per collection in 105 sessions without it, 26 ms
    /// in 35 with it; the longest pause of a window, median, 105 to 49 ms. Not measured with a single fast core.</summary>
    internal const long PhoneKb = 3072;

    /// <summary>The threshold in KB for a value of <see cref="EnvVars.GcPace"/>: unset is <see cref="PhoneKb"/> on the phone.</summary>
    internal static long ThresholdKb(string? value, bool phone) => phone && string.IsNullOrWhiteSpace(value) ? PhoneKb : ThresholdKb(value);

    /// <summary>The threshold in KB for a value that is set (null or not a number: 0, off).</summary>
    internal static long ThresholdKb(string? value) => long.TryParse(value, out long kb) ? Math.Max(0, kb) : 0;

    /// <summary>What the frame-boundary collections of a window did (pure, unit-tested); empty without any.</summary>
    internal static string Detail(int collections, long promotedBytes, long longestPauseTicks, ulong cores, Func<int, long> coreMaxKhz)
    {
        if (collections <= 0)
        {
            return "";
        }

        CultureInfo inv = CultureInfo.InvariantCulture;
        var detail = new StringBuilder();
        detail.Append(inv, $"; frame-boundary GCs promoted {promotedBytes / 1024 / collections} KB each on average, the longest {longestPauseTicks / (double)TimeSpan.TicksPerMillisecond:F1} ms");
        if (cores == 0)
        {
            return detail.ToString();
        }

        detail.Append(", on cores");
        for (int core = 0; core < 64; core++)
        {
            if ((cores & (1ul << core)) == 0)
            {
                continue;
            }

            detail.Append(inv, $" {core}");
            long khz = coreMaxKhz(core);
            if (khz > 0)
            {
                detail.Append(inv, $" (max {khz / 1000} MHz)");
            }
        }

        return detail.ToString();
    }

    /// <summary>For the PERF gc window line: <see cref="Detail"/> since the previous call.</summary>
    internal static string TakeDetail()
    {
        int collections = Interlocked.Exchange(ref s_windowCollections, 0);
        long promoted = Interlocked.Exchange(ref s_windowPromotedBytes, 0);
        long longest = Interlocked.Exchange(ref s_windowLongestTicks, 0);
        ulong cores = Interlocked.Exchange(ref s_windowCores, 0);
        string detail = Detail(collections, promoted, longest, cores, HostThreadPlacement.MaxClockKhz);
        return detail.Length == 0 ? detail : detail + ShareDetail(Gen0Only, Gen0SharePermille);
    }

    /// <summary>What part of the count went to gen0 (pure; empty with <see cref="EnvVars.GcPaceGen0"/> off).</summary>
    internal static string ShareDetail(bool gen0Only, int sharePermille) => gen0Only
        ? string.Format(CultureInfo.InvariantCulture, ", {0:F1}% of the bytes counted went to gen0 ({1})", sharePermille / 10.0, EnvVars.GcPaceGen0)
        : "";

    /// <summary>On the pacer's thread, right after its collection: what it promoted, how long it paused and the core it
    /// ran on (the thread's last core: it has not slept since).</summary>
    private static void Note(long pauseTicks)
    {
        GCMemoryInfo young = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        ReadOnlySpan<GCGenerationInfo> generations = young.GenerationInfo;
        if (generations.Length > 0)
        {
            int measured = MeasuredShare(generations[0].SizeBeforeBytes, Interlocked.Read(ref s_countedAtRequest));
            Volatile.Write(ref s_gen0SharePermille, measured);
        }

        int core = HostThreadPlacement.Core(NativeThread.CurrentId());
        Interlocked.Add(ref s_windowPromotedBytes, young.PromotedBytes);
        if (pauseTicks > Interlocked.Read(ref s_windowLongestTicks))
        {
            Interlocked.Exchange(ref s_windowLongestTicks, pauseTicks);
        }

        if (core is >= 0 and < 64)
        {
            Interlocked.Or(ref s_windowCores, 1ul << core);
        }

        Interlocked.Increment(ref s_windowCollections);
    }

    private static long Threshold()
    {
        long threshold = Interlocked.Read(ref s_thresholdBytes);
        if (threshold >= 0)
        {
            return threshold;
        }

        long kb = ThresholdKb(Environment.GetEnvironmentVariable(EnvVars.GcPace), OperatingSystem.IsAndroid());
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
                HostThreads.StartProcessWide(s_thread);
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
        AutoResetEvent wake = Volatile.Read(ref s_wake)!;
        while (true)
        {
            wake.WaitOne();
            if (!StillNeeded(Volatile.Read(ref s_gen0AtRequest), GC.CollectionCount(0)))
            {
                Volatile.Write(ref s_pending, 0);
                continue; // the gen0 budget ran out on another thread before this one got a core
            }

            long pauseBefore = GC.GetTotalPauseDuration().Ticks;
            GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            Volatile.Write(ref s_gen0AfterPaced, GC.CollectionCount(0));
            long pause = GC.GetTotalPauseDuration().Ticks - pauseBefore;
            Interlocked.Add(ref s_pacedPauseTicks, pause);
            Note(pause);
            Volatile.Write(ref s_lastPacedThreadId, Environment.CurrentManagedThreadId);
            Interlocked.Increment(ref s_pacedCollections);
            Volatile.Write(ref s_pending, 0);
        }
    }

    /// <summary>For the PERF gc window line: the pacer's counters as of now.</summary>
    internal static (int Collections, double PauseMs) Sample() => (PacedCollections, PacedPause.TotalMilliseconds);
}
