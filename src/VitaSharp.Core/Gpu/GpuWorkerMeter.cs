using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Where the GPU worker's busy time goes, in every build: host time per kind of command (draws, scene begins and ends,
/// presents, callbacks, the rest) and in the backend's idle work, each without the fence waits, display holds and GPU
/// dump writer waits inside it (those have their own counters), plus the worker thread's own CPU, read once per present.
/// The libretro speed line, the PERF window line, the <c>[hitch]</c> line and the capture's timeline.tsv split the
/// worker's time by it: a slow frame that is "GPU thread worked 52 ms" is then CPU in one kind of command, or wall time
/// without CPU (a blocking driver call, the thread preempted). The cost is two timestamps and one interlocked add per
/// command; the developer build's VITASHARP_WORKER_PROF split by phase is finer and stays there.
/// </summary>
public static unsafe partial class GpuWorkerMeter
{
    /// <summary>What the worker ran.</summary>
    public enum Kind
    {
        Draw,
        BeginScene,
        EndScene,
        Present,
        Callback,
        /// <summary>Signals, finishes, flushes, process ends.</summary>
        Other,
        /// <summary>The backend's work while the queue is empty (Backend.Idle: retiring frames, deferred work).</summary>
        IdleWork,
        Count,
    }

    /// <summary>The names in the log lines, by <see cref="Kind"/>.</summary>
    public static readonly string[] Names = ["draw", "beginScene", "endScene", "present", "callback", "other", "idleWork"];

    /// <summary><see cref="EnvVars.GpuWorkerSplit"/>=0 turns the meter off: no clock is read and the lines have no split.</summary>
    private static readonly bool s_enabled = Environment.GetEnvironmentVariable(EnvVars.GpuWorkerSplit) != "0";

    private static readonly long[] s_ticks = new long[(int)Kind.Count];
    private static long s_cpuNs;

    [ThreadStatic]
    private static long s_threadLastCpu, s_threadLastThreadTimes, s_threadBaseCpu, s_threadBaseThreadTimes;
    [ThreadStatic]
    private static bool s_threadCpuStarted;

    /// <summary>The kind of <paramref name="command"/>.</summary>
    public static Kind KindOf(GpuCommand command) => command switch
    {
        DrawCommand => Kind.Draw,
        BeginSceneCommand => Kind.BeginScene,
        EndSceneCommand => Kind.EndScene,
        PresentCommand => Kind.Present,
        CallbackCommand => Kind.Callback,
        _ => Kind.Other,
    };

    /// <summary>The waits counted elsewhere so far (fence waits, display holds, dump writer waits): a command's time
    /// is its wall time minus how much these grew during it. (Plain 64-bit reads: Interlocked.Read is a locked
    /// compare-exchange, and three of them twice per command were most of the meter's ~120 ns per command.)</summary>
    public static long WaitsCountedElsewhere() =>
        FrameLedger.TotalRelaxed(FrameLedger.Cat.FenceWait) + FrameLedger.TotalRelaxed(FrameLedger.Cat.DumpWait) + GpuQueue.DisplayHoldTicksRelaxed;

    /// <summary>The start of a metered region (<see cref="Begin"/>).</summary>
    public readonly record struct Region(long Start, long Waits, long Charged);

    /// <summary>Ticks this thread charged so far: a command run inside another (a flip run ahead from a sync object
    /// wait inside a callback) is charged once, to its own kind.</summary>
    [ThreadStatic]
    private static long s_threadCharged;

    /// <summary>Ticks this thread charged so far (tests).</summary>
    internal static long ChargedOnThisThread => s_threadCharged;

    /// <summary>Starts a metered region on this thread.</summary>
    public static Region Begin() => s_enabled ? new(Stopwatch.GetTimestamp(), WaitsCountedElsewhere(), s_threadCharged) : default;

    /// <summary>Charges the time since <paramref name="region"/> began, minus the growth of
    /// <see cref="WaitsCountedElsewhere"/> and minus what regions nested in it charged, to <paramref name="kind"/>.</summary>
    public static void Charge(Kind kind, in Region region)
    {
        if (!s_enabled)
        {
            return;
        }

        long ticks = Stopwatch.GetTimestamp() - region.Start - (WaitsCountedElsewhere() - region.Waits) - (s_threadCharged - region.Charged);
        if (ticks > 0)
        {
            s_threadCharged += ticks;
            Interlocked.Add(ref s_ticks[(int)kind], ticks);
        }
    }

    /// <summary>Adds <paramref name="ticks"/> to <paramref name="kind"/> (tests).</summary>
    internal static void Add(Kind kind, long ticks) => Interlocked.Add(ref s_ticks[(int)kind], ticks);

    /// <summary>All the worker's command and idle-work ticks so far.</summary>
    public static long TotalTicks()
    {
        long total = 0;
        for (int i = 0; i < (int)Kind.Count; i++)
        {
            total += Interlocked.Read(ref s_ticks[i]);
        }

        return total;
    }

    private static int s_workerTid;

    /// <summary>The kernel's id of the GPU worker thread (the last one started), 0 before there is one.</summary>
    internal static int WorkerTid => Volatile.Read(ref s_workerTid);

    /// <summary>Called by the GPU worker as it starts, so that <see cref="GpuWorkerSchedule"/> can ask the system about it.</summary>
    internal static void NoteWorkerThread() => Volatile.Write(ref s_workerTid, NativeThread.CurrentId());

    /// <summary>The worker thread's CPU so far (ns), as of its last present.</summary>
    public static long CpuNanos => Interlocked.Read(ref s_cpuNs);

    /// <summary>
    /// Called by the GPU worker after each present: adds its own CPU since its previous call. Linux, Android and macOS
    /// read the thread's CPU clock; Windows reads the thread's cycles (exact, where its thread times tick at 15.6 ms)
    /// and turns them into time with the ratio of the thread's times to its cycles since the first call, once the
    /// thread has 0.5 s of CPU (before that, the thread times themselves).
    /// </summary>
    public static void SampleWorkerCpu()
    {
        if (!s_enabled)
        {
            return;
        }

        long cpu = HostCosts.ThreadCpu(out _);
        if (cpu < 0)
        {
            return;
        }

        long threadTimes = OperatingSystem.IsWindows() ? ThreadTimes100Ns() : 0;
        if (!s_threadCpuStarted)
        {
            s_threadCpuStarted = true;
            s_threadLastCpu = s_threadBaseCpu = cpu;
            s_threadLastThreadTimes = s_threadBaseThreadTimes = threadTimes;
            return;
        }

        long nanos = OperatingSystem.IsWindows()
            ? WindowsNanos(cpu - s_threadLastCpu, threadTimes - s_threadLastThreadTimes, cpu - s_threadBaseCpu, threadTimes - s_threadBaseThreadTimes)
            : (cpu - s_threadLastCpu) * 1000;
        s_threadLastCpu = cpu;
        s_threadLastThreadTimes = threadTimes;
        if (nanos > 0)
        {
            Interlocked.Add(ref s_cpuNs, nanos);
        }
    }

    /// <summary>Windows: nanoseconds of <paramref name="kiloCycles"/> (the thread's cycles since the last sample) with
    /// the calibration of the whole run so far, or the thread times of the interval before 0.5 s of CPU (pure).</summary>
    internal static long WindowsNanos(long kiloCycles, long threadTimes100Ns, long kiloCyclesSinceStart, long threadTimesSinceStart100Ns)
    {
        if (threadTimesSinceStart100Ns >= 5_000_000 && kiloCyclesSinceStart > 0)
        {
            return (long)(kiloCycles * (threadTimesSinceStart100Ns * 100.0 / kiloCyclesSinceStart));
        }

        return threadTimes100Ns * 100;
    }

    private static long ThreadTimes100Ns()
    {
        try
        {
            long creation;
            long exit;
            long kernel;
            long user;
            return GetThreadTimes(-2, &creation, &exit, &kernel, &user) != 0 ? kernel + user : 0; // -2: the current thread
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return 0;
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetThreadTimes(nint thread, long* creation, long* exit, long* kernel, long* user);

    /// <summary>The counters at one point: Stopwatch ticks per <see cref="Kind"/> and the worker's CPU in ns.</summary>
    public readonly record struct Snapshot(long Draw, long BeginScene, long EndScene, long Present, long Callback, long Other, long IdleWork, long CpuNs)
    {
        public static Snapshot Now() => new(Read(Kind.Draw), Read(Kind.BeginScene), Read(Kind.EndScene), Read(Kind.Present), Read(Kind.Callback),
            Read(Kind.Other), Read(Kind.IdleWork), CpuNanos);

        private static long Read(Kind kind) => Interlocked.Read(ref s_ticks[(int)kind]);

        /// <summary>All the ticks.</summary>
        public long Ticks => Draw + BeginScene + EndScene + Present + Callback + Other + IdleWork;

        /// <summary>True when nothing was counted (a renderer that never ran, or a reading taken before this meter).</summary>
        public bool IsEmpty => Ticks == 0 && CpuNs == 0;

        public Snapshot Since(in Snapshot earlier) => new(Draw - earlier.Draw, BeginScene - earlier.BeginScene, EndScene - earlier.EndScene,
            Present - earlier.Present, Callback - earlier.Callback, Other - earlier.Other, IdleWork - earlier.IdleWork, CpuNs - earlier.CpuNs);

        /// <summary>"GPU worker in commands X ms/frame (draw a, beginScene b, endScene c, present d, callback e, other f,
        /// idleWork g), its CPU Y ms/frame" for <paramref name="frames"/> frames.</summary>
        public string Describe(long frames)
        {
            double perFrame = 1000.0 / Stopwatch.Frequency / Math.Max(1, frames);
            return string.Create(CultureInfo.InvariantCulture,
                $"GPU worker in commands {Ticks * perFrame:F1} ms/frame (draw {Draw * perFrame:F1}, beginScene {BeginScene * perFrame:F1}, endScene {EndScene * perFrame:F1}, present {Present * perFrame:F1}, callback {Callback * perFrame:F1}, other {Other * perFrame:F1}, idleWork {IdleWork * perFrame:F1}), its CPU {CpuNs / 1e6 / Math.Max(1, frames):F1} ms/frame");
        }
    }
}
