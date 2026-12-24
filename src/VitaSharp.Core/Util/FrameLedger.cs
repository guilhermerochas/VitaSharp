using System.Diagnostics;

namespace VitaSharp.Core.Util;

/// <summary>
/// Hitch attribution: host time spent per cause, sampled per presented frame. The sites are coarse (one shader, one
/// pipeline, one texture, one guest wait) so the cost is two timestamps and an interlocked add per event; the per-frame
/// rows are only kept once <see cref="Enabled"/> is set (--profile), the totals always.
/// </summary>
public static class FrameLedger
{
    public enum Cat
    {
        /// <summary>GXP to GLSL translation (GPU thread).</summary>
        ShaderTranslate,
        /// <summary>shaderc GLSL to SPIR-V (GPU thread).</summary>
        ShaderCompile,
        /// <summary>shader pack read + vkCreateShaderModule on the GPU thread.</summary>
        ShaderPackLoad,
        /// <summary>vkCreateGraphicsPipelines on the GPU thread.</summary>
        PipelineCreate,
        /// <summary>texture CPU decode + staging copy (GPU thread).</summary>
        TextureUpload,
        /// <summary>GPU thread waiting for a frame fence (writeback / results publication / finish).</summary>
        FenceWait,
        /// <summary>render-target writeback copies into guest memory (GPU thread, after the fence).</summary>
        Writeback,
        /// <summary>guest threads blocked on the GPU (sceGxmFinish, notification wait, display queue).</summary>
        GuestGpuWait,
        /// <summary>guest file reads (sceIoRead/sceIoPread and friends).</summary>
        FileIo,
        /// <summary>JIT block compilation (background workers: reported for reference).</summary>
        JitCompile,
        /// <summary>GPU worker idle time (waiting for commands): busy = frame interval - idle.</summary>
        GpuIdle,
        /// <summary>CPU pacing sleeps (from CpuCore.SleepStats, filled at the snapshot).</summary>
        PacingSleep,
        /// <summary>GC pause time (GC.GetTotalPauseDuration, filled at the snapshot).</summary>
        GcPause,
        /// <summary>GPU thread waiting for a shader queued to the background workers.</summary>
        ShaderWait,
        /// <summary>pipeline creation on the background workers (reference).</summary>
        BgPipeline,
        /// <summary>GXP to GLSL translation on the background workers (reference).</summary>
        BgShaderTranslate,
        /// <summary>shaderc GLSL to SPIR-V on the background workers (reference).</summary>
        BgShaderCompile,
        /// <summary>GPU worker running commands and the backend's idle work, without its fence waits, display holds and dump
        /// writer waits (Gpu.GpuWorkerMeter, filled at the snapshot); the [hitch] line shows it without the GPU-thread
        /// causes above that run inside it (shTrans, shaderc, shPack, pipeline, texUpload, writeback, shWait).</summary>
        GpuWorker,
        /// <summary>GPU worker held until the display released a buffer (GpuQueue.CountDisplayHold; filled at the snapshot).</summary>
        DisplayHold,
        /// <summary>Not the game's: the frontend (libretro) did not ask for a frame for longer than a vblank period (its
        /// menu, a window drag), before the emulation pauses itself (FramePace).</summary>
        FrontendAway,
        /// <summary>Not the game's: the GPU worker waiting for the GPU dump's compressors and writer (a capture
        /// recording).</summary>
        DumpWait,
        /// <summary>Not the game's: GC pause time while the emulation was paused (outside every present interval).</summary>
        GcWhilePaused,
        Count,
    }

    public static readonly string[] Names = ["shTrans", "shaderc", "shPack", "pipeline", "texUpload", "fence", "writeback", "guestGpuWait", "fileIo", "jit", "gpuIdle", "pacing", "gc", "shWait", "bgPipeline", "bgTranslate", "bgShaderc", "gpuWorker", "displayHold", "frontendAway", "dumpWait", "gcPaused"];

    private static readonly long[] s_totals = new long[(int)Cat.Count];
    private const int Ring = 8192;
    private static long[]? s_rows; // per frame deltas, Ring x Count
    private static readonly long[] s_last = new long[(int)Cat.Count];
    public static bool Enabled { get; private set; }


    public static void Enable()
    {
        s_rows ??= new long[Ring * (int)Cat.Count];
        Enabled = true;
    }

    public static long Now() => Stopwatch.GetTimestamp();

    public static void Add(Cat c, long ticks) => Interlocked.Add(ref s_totals[(int)c], ticks);

    public static void AddSince(Cat c, long t0) => Interlocked.Add(ref s_totals[(int)c], Stopwatch.GetTimestamp() - t0);

    private static readonly IdleMeter s_gpuIdle = new();

    /// <summary>The GPU worker starts to wait for commands; returns the time, for <see cref="GpuIdleEnds"/>.</summary>
    internal static long GpuIdleBegins()
    {
        long now = Stopwatch.GetTimestamp();
        s_gpuIdle.Begin(now);
        return now;
    }

    /// <summary>The GPU worker's wait since <paramref name="since"/> ended (<see cref="Cat.GpuIdle"/>).</summary>
    internal static void GpuIdleEnds(long since)
    {
        long now = Stopwatch.GetTimestamp();
        s_gpuIdle.End(now);
        Interlocked.Add(ref s_totals[(int)Cat.GpuIdle], now - since);
    }

    /// <summary>A timed site. Guest waits on the GPU count only the time the emulation ran: a wait that spans a pause
    /// (pause menu, save state) is not the GPU's, and charged whole it made the capture blame the GPU for the pause.</summary>
    public readonly struct Scope(Cat c) : IDisposable
    {
        private readonly long _start = Stamp(c);
        public void Dispose() => Interlocked.Add(ref s_totals[(int)c], Stamp(c) - _start);
    }

    /// <summary>Host ticks for <paramref name="c"/>: <see cref="EmulationPause.ActiveHostTicks"/> (standing still while
    /// paused) for guest waits, the plain timestamp for the host-side work.</summary>
    private static long Stamp(Cat c) => c == Cat.GuestGpuWait ? EmulationPause.ActiveHostTicks : Stopwatch.GetTimestamp();

    public static Scope Time(Cat c) => new(c);

    public static long Total(Cat c) => Interlocked.Read(ref s_totals[(int)c]);

    /// <summary><see cref="Total"/> without a locked instruction (a plain 64-bit read, atomic on the 64-bit hosts the
    /// emulator runs on): for the GPU worker's per-command meter, which reads it twice per command.</summary>
    internal static long TotalRelaxed(Cat c) => Volatile.Read(ref s_totals[(int)c]);

    /// <summary>VITASHARP_HITCH_MS: a present this long after the previous one (emulation time, pauses excluded) logs a
    /// <c>[hitch]</c> line with the per-cause host time of the interval (default 100 ms; 0 turns it off).</summary>
    private static readonly double s_hitchMs = double.TryParse(Environment.GetEnvironmentVariable(EnvVars.HitchMs), System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out double hitchMs) ? hitchMs : 100;
    private static readonly long[] s_hitchLast = new long[(int)Cat.Count];
    private static long s_hitchPresentTicks, s_hitchGcCount, s_hitchPausedGcCount;
    /// <summary>Texture levels served by the ASTC disk cache from a file read on the caller's (GPU) thread, and from
    /// the title-start read-ahead (TranscodeDiskCache): the [hitch] line counts them next to the texture uploads.</summary>
    public static long AstcDiskFileReads, AstcDiskReadAheadHits;
    /// <summary>Where a texture upload's time goes (the [hitch] line splits texUpload by them): ASTC encodes run by
    /// the caller (levels and ticks, including its wait for the transcoder threads), the ASTC disk cache's file
    /// lookups on the caller's thread, and the levels handed to the cache's background writer (with the writer's own
    /// file time, which is not the GPU thread's).</summary>
    public static long AstcEncodedLevels, AstcEncodeTicks, AstcDiskIoTicks, AstcDiskWritesQueued, AstcDiskWriteTicks;
    /// <summary>Provisional ASTC mode: levels uploaded uncompressed while the transcoder threads encode them (a
    /// counter), and the memory of those uncompressed images and the levels queued for the transcoders now (gauges the
    /// renderer and the transcoder write; the [hitch] line shows them next to texUpload).</summary>
    public static long AstcProvisionalLevels, AstcProvisionalBytesNow, AstcQueuedLevelsNow;
    private static long s_hitchDiskFile, s_hitchDiskAhead;
    private static TexUploadDetail s_hitchTex;
    private static long s_hitchCardReads, s_hitchCardBytes, s_hitchCardTicks, s_hitchGpuIdle, s_hitchGpuNanos;

    /// <summary>The texture-upload counters at one point (<see cref="AstcEncodedLevels"/> and the others).</summary>
    internal readonly record struct TexUploadDetail(long EncodedLevels, long EncodeTicks, long DiskIoTicks, long WritesQueued, long WriteTicks,
        long ProvisionalLevels = 0, long ProvisionalBytes = 0, long QueuedLevels = 0)
    {
        public static TexUploadDetail Now() => new(Interlocked.Read(ref AstcEncodedLevels), Interlocked.Read(ref AstcEncodeTicks),
            Interlocked.Read(ref AstcDiskIoTicks), Interlocked.Read(ref AstcDiskWritesQueued), Interlocked.Read(ref AstcDiskWriteTicks),
            Interlocked.Read(ref AstcProvisionalLevels), Volatile.Read(ref AstcProvisionalBytesNow), Volatile.Read(ref AstcQueuedLevelsNow));

        /// <summary>The counters' change since <paramref name="earlier"/>; the gauges (provisional memory, queue) as now.</summary>
        public TexUploadDetail Since(TexUploadDetail earlier) => new(EncodedLevels - earlier.EncodedLevels, EncodeTicks - earlier.EncodeTicks,
            DiskIoTicks - earlier.DiskIoTicks, WritesQueued - earlier.WritesQueued, WriteTicks - earlier.WriteTicks,
            ProvisionalLevels - earlier.ProvisionalLevels, ProvisionalBytes, QueuedLevels);
    }
    private static int s_hitchLogged;

    private static int s_hitchInterval;
    private static long s_hitchIntervalStart;

    /// <summary>The present interval now (a count): a guest thread's first wait to end in a new one starts its totals
    /// again (GuestThread.HitchWaits.cs).</summary>
    internal static int HitchInterval => Volatile.Read(ref s_hitchInterval);

    /// <summary>The host time the present interval began at.</summary>
    internal static long HitchIntervalStart => Volatile.Read(ref s_hitchIntervalStart);

    /// <summary>A present: the next interval begins.</summary>
    internal static void BeginHitchInterval()
    {
        Volatile.Write(ref s_hitchIntervalStart, GuestClock.HostNow());
        Volatile.Write(ref s_hitchInterval, s_hitchInterval + 1);
    }

    /// <summary>What else the [hitch] line says of the interval: the emulated card's device reads, the GPU worker's idle
    /// time, the GPU time of the command buffers that finished in it (-1: the host GPU has no timestamps) and what each
    /// thread of the presenting process waited.</summary>
    internal readonly record struct HitchDetail(long CardReads, long CardBytes, long CardTicks, long GpuIdleTicks, long GpuNanos,
        Kernel.GuestThread.HitchWaits[]? Threads);

    /// <summary>
    /// Every present (guest thread), whether or not per-frame rows are kept: a present that comes more than
    /// <see cref="s_hitchMs"/> after the previous one logs what the host did in between, by cause (texture uploads,
    /// shader and pipeline work, the GC, JIT compilation, file reads, the guest waiting for the GPU), so a hitch the
    /// player sees is in the log without a capture. Costs one timestamp per present; a line only on a hitch.
    /// </summary>
    private static void NoteHitch(long frame, Kernel.Kernel? kernel)
    {
        if (s_hitchMs <= 0)
        {
            return;
        }

        long now = EmulationPause.ActiveHostTicks;
        long prev = s_hitchPresentTicks;
        s_hitchPresentTicks = now;
        double ms = (now - prev) * 1000.0 / Stopwatch.Frequency;
        if (prev == 0 || ms < s_hitchMs)
        {
            SnapshotHitch();
            return;
        }

        if (Volatile.Read(ref s_hitchLogged) >= MaxHitchLines)
        {
            SnapshotHitch();
            return;
        }

        int gcs = SampleTotals(out int pausedGcs) - (int)s_hitchGcCount;
        string? line = HitchLine(frame, ms, s_totals, s_hitchLast, gcs,
            (int)(Interlocked.Read(ref AstcDiskFileReads) - s_hitchDiskFile), (int)(Interlocked.Read(ref AstcDiskReadAheadHits) - s_hitchDiskAhead),
            TexUploadDetail.Now().Since(s_hitchTex), pausedGcs - (int)s_hitchPausedGcCount, DetailNow(kernel));
        SnapshotHitch();
        if (line != null && Interlocked.Increment(ref s_hitchLogged) <= MaxHitchLines)
        {
            Log.Info(line);
        }
    }

    /// <summary>A long run of hitches (a load) is summarised by the periodic report: the first 200 lines only.</summary>
    private const int MaxHitchLines = 200;

    /// <summary>The interval's <see cref="HitchDetail"/> (only for a line: it allocates).</summary>
    private static HitchDetail DetailNow(Kernel.Kernel? kernel)
    {
        var threads = new List<Kernel.GuestThread.HitchWaits>();
        if (kernel != null)
        {
            Kernel.GuestThread? presenter = Kernel.GuestThread.Current;
            long now = GuestClock.HostNow();
            foreach (Kernel.GuestThread thread in kernel.Threads)
            {
                if (thread.Status is not (Kernel.ThreadStatus.Dormant or Kernel.ThreadStatus.Dead))
                {
                    threads.Add(thread.HitchWaitsNow(thread == presenter, now));
                }
            }
        }

        long gpuNanos = GpuBusy.Nanos;
        return new HitchDetail(Interlocked.Read(ref IoTiming.TimedReads) - s_hitchCardReads, Interlocked.Read(ref IoTiming.TimedBytes) - s_hitchCardBytes,
            Interlocked.Read(ref IoTiming.DeviceTicks) - s_hitchCardTicks, s_gpuIdle.SoFar(Stopwatch.GetTimestamp()) - s_hitchGpuIdle,
            gpuNanos == 0 ? -1 : gpuNanos - s_hitchGpuNanos, [.. threads]);
    }

    private static void SnapshotHitch()
    {
        BeginHitchInterval();
        s_hitchCardReads = Interlocked.Read(ref IoTiming.TimedReads);
        s_hitchCardBytes = Interlocked.Read(ref IoTiming.TimedBytes);
        s_hitchCardTicks = Interlocked.Read(ref IoTiming.DeviceTicks);
        s_hitchGpuIdle = s_gpuIdle.SoFar(Stopwatch.GetTimestamp());
        s_hitchGpuNanos = GpuBusy.Nanos;
        s_hitchGcCount = SampleTotals(out int pausedGcs);
        s_hitchPausedGcCount = pausedGcs;
        for (int i = 0; i < (int)Cat.Count; i++)
        {
            s_hitchLast[i] = Interlocked.Read(ref s_totals[i]);
        }

        s_hitchDiskFile = Interlocked.Read(ref AstcDiskFileReads);
        s_hitchDiskAhead = Interlocked.Read(ref AstcDiskReadAheadHits);
        s_hitchTex = TexUploadDetail.Now();
    }

    /// <summary>The <c>[hitch]</c> line: the interval, then each cause that took at least 1 ms of it, largest first.
    /// Pure, unit-tested (FrameLedgerHitchTests).</summary>
    internal static string? HitchLine(long frame, double intervalMs, ReadOnlySpan<long> totals, ReadOnlySpan<long> last, int gcs, int diskFileReads = 0, int diskReadAhead = 0,
        TexUploadDetail tex = default, int pausedGcs = 0, HitchDetail detail = default)
    {
        if (totals.Length < (int)Cat.Count || last.Length < (int)Cat.Count)
        {
            return null;
        }

        Span<double> ms = stackalloc double[(int)Cat.Count];
        for (int i = 0; i < (int)Cat.Count; i++)
        {
            ms[i] = (totals[i] - last[i]) * 1000.0 / Stopwatch.Frequency;
        }

        // the GPU worker's timeline: idle (with the wait going on now, when the caller measured it), held for the display,
        // fence and dump writer waits, and its commands (which contain its own shader, pipeline, texture and writeback
        // work); the rest of the interval is worker time that none of these counters has
        double workerMs = ms[(int)Cat.GpuWorker];
        double idleMs = detail.Threads != null ? detail.GpuIdleTicks * 1000.0 / Stopwatch.Frequency : ms[(int)Cat.GpuIdle];
        double unattributedMs = intervalMs - idleMs - ms[(int)Cat.DisplayHold] - ms[(int)Cat.FenceWait] - ms[(int)Cat.DumpWait] - workerMs;
        ms[(int)Cat.GpuWorker] = Math.Max(0, workerMs - ms[(int)Cat.ShaderTranslate] - ms[(int)Cat.ShaderCompile] - ms[(int)Cat.ShaderPackLoad]
            - ms[(int)Cat.PipelineCreate] - ms[(int)Cat.TextureUpload] - ms[(int)Cat.Writeback] - ms[(int)Cat.ShaderWait]);

        var sb = new System.Text.StringBuilder(160);
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"[hitch] present {frame}: {intervalMs:F0} ms since the previous one;");
        bool any = false;
        Span<bool> done = stackalloc bool[(int)Cat.Count];
        done.Clear(); // the assembly skips locals init: stackalloc is not zeroed
        for (int n = 0; n < (int)Cat.Count; n++)
        {
            int best = -1;
            for (int i = 0; i < (int)Cat.Count; i++)
            {
                if (!done[i] && !IsNotTheGames(i) && ms[i] >= 1 && (best < 0 || ms[i] > ms[best]))
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                break;
            }

            done[best] = true;
            any = true;
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" {Names[best]} {ms[best]:F0} ms");
            if (best == (int)Cat.GcPause && gcs > 0)
            {
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $" ({gcs} collections)");
            }

            if (best == (int)Cat.TextureUpload)
            {
                AppendTexUploadDetail(sb, ms[best], diskFileReads, diskReadAhead, tex);
            }

            sb.Append(',');
        }

        // the frontend away and the capture's dump writer took time within the interval: not an unexplained one
        bool notTheGamesInInterval = ms[(int)Cat.FrontendAway] >= 1 || ms[(int)Cat.DumpWait] >= 1;
        if (any)
        {
            sb.Length--;
        }
        else if (!notTheGamesInInterval)
        {
            sb.Append(" no measured cause (guest code, GPU, or an unmeasured host wait)");
        }

        AppendNotTheGames(sb, ms, pausedGcs, any || !notTheGamesInInterval);
        if (workerMs > 0 && unattributedMs >= 1)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"; unattributed {unattributedMs:F0} ms (GPU worker time in none of its counters: between commands, or a command still running)");
        }

        if (detail.Threads != null)
        {
            AppendDetail(sb, intervalMs, detail);
        }

        return sb.ToString();
    }

    /// <summary>The most threads a [hitch] line names.</summary>
    private const int MaxHitchThreads = 6;

    /// <summary>"; card: ...; GPU worker busy ...; threads: ...": the emulated card's reads (a read queued behind others
    /// ends later than its device time), the GPU's side, and the presenting thread's waits followed by those of the
    /// threads that waited least. Threads that waited the whole interval (95% of it) are only counted.</summary>
    private static void AppendDetail(System.Text.StringBuilder sb, double intervalMs, in HitchDetail detail)
    {
        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
        double perMs = Stopwatch.Frequency / 1000.0;
        if (detail.CardReads == 0)
        {
            sb.Append("; card: no device read");
        }
        else
        {
            sb.Append(inv, $"; card: {detail.CardReads} device reads, {detail.CardBytes / 1e6:F2} MB, {detail.CardTicks / perMs:F0} ms of device time");
        }

        sb.Append(inv, $"; GPU worker busy {Math.Clamp(intervalMs - (detail.GpuIdleTicks / perMs), 0, intervalMs):F0} ms, ");
        if (detail.GpuNanos < 0)
        {
            sb.Append("GPU not timed");
        }
        else
        {
            sb.Append(inv, $"GPU {detail.GpuNanos / 1e6:F0} ms (work finished in the interval)");
        }

        // a pause of the emulation is in the threads' host time and not in the interval
        double InInterval(long ticks) => Math.Min(ticks / perMs, intervalMs);

        int named = 0;
        int idle = 0;
        int others = 0;
        foreach (Kernel.GuestThread.HitchWaits thread in detail.Threads!.OrderByDescending(t => t.Presenter).ThenBy(t => t.WaitTicks + t.CardTicks))
        {
            if (!thread.Presenter && (thread.WaitTicks + thread.CardTicks) / perMs >= intervalMs * 0.95)
            {
                idle++;
                continue;
            }

            if (named == MaxHitchThreads)
            {
                others++;
                continue;
            }

            sb.Append(named == 0 ? "; threads: " : ", ");
            named++;
            sb.Append(inv, $"{thread.Thread}{(thread.Presenter ? " (presents)" : "")} waited {InInterval(thread.WaitTicks):F0} ms");
            if (thread.LongestTicks >= perMs)
            {
                sb.Append(inv, $" (longest {InInterval(thread.LongestTicks):F0} ms in {thread.Longest})");
            }

            if (thread.CardTicks > 0)
            {
                sb.Append(inv, $" and {InInterval(thread.CardTicks):F0} ms for the card");
            }
        }

        if (others > 0)
        {
            sb.Append(inv, $", {others} more");
        }

        if (idle > 0)
        {
            sb.Append(inv, $"; {idle} threads waited all of it");
        }
    }

    /// <summary>The causes whose time is not the game's (<see cref="Cat.FrontendAway"/> and after): a capture or a
    /// frontend that stops asking for frames, not a frame the game dropped. The [hitch] line names them apart.</summary>
    internal static bool IsNotTheGames(int cat) => cat >= (int)Cat.FrontendAway && cat < (int)Cat.Count;

    /// <summary>"; not the game's: frontendAway 256 ms, dumpWait 3 ms": each such cause of at least 1 ms, largest
    /// first; the GC while paused says it is outside the interval.</summary>
    private static void AppendNotTheGames(System.Text.StringBuilder sb, ReadOnlySpan<double> ms, int pausedGcs, bool separator)
    {
        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
        Span<bool> done = stackalloc bool[(int)Cat.Count];
        done.Clear();
        bool first = true;
        while (true)
        {
            int best = -1;
            for (int i = (int)Cat.FrontendAway; i < (int)Cat.Count; i++)
            {
                if (!done[i] && ms[i] >= 1 && (best < 0 || ms[i] > ms[best]))
                {
                    best = i;
                }
            }

            if (best < 0)
            {
                return;
            }

            done[best] = true;
            if (first)
            {
                sb.Append(separator ? "; not the game's:" : " not the game's:");
                first = false;
            }
            else
            {
                sb.Append(',');
            }

            sb.Append(inv, $" {Names[best]} {ms[best]:F0} ms");
            if (best == (int)Cat.GcWhilePaused)
            {
                sb.Append(pausedGcs > 0
                    ? string.Create(inv, $" ({pausedGcs} collections while the emulation was paused, outside the interval)")
                    : " (while the emulation was paused, outside the interval)");
            }
        }
    }

    /// <summary>texUpload split by stage: ASTC encodes (and waits for the transcoder threads) on the uploading thread,
    /// the ASTC disk cache's file lookups there, the levels read from the disk cache and its read-ahead, the levels
    /// queued for the background writer (with the writer's own file time), and the rest (decode, staging copy).</summary>
    private static void AppendTexUploadDetail(System.Text.StringBuilder sb, double uploadMs, int diskFileReads, int diskReadAhead, TexUploadDetail tex)
    {
        double encodeMs = tex.EncodeTicks * 1000.0 / Stopwatch.Frequency;
        double diskMs = tex.DiskIoTicks * 1000.0 / Stopwatch.Frequency;
        if (diskFileReads + diskReadAhead == 0 && tex.EncodedLevels == 0 && tex.WritesQueued == 0 && tex.ProvisionalLevels == 0 && encodeMs < 1 && diskMs < 1)
        {
            return;
        }

        System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
        sb.Append(inv, $" (ASTC encode {encodeMs:F0} ms for {tex.EncodedLevels} levels, ASTC disk cache file reads {diskMs:F0} ms on the GPU thread");
        sb.Append(inv, $", {diskFileReads} levels read from the ASTC disk cache on the GPU thread, {diskReadAhead} from its read-ahead");
        if (tex.WritesQueued > 0)
        {
            sb.Append(inv, $", {tex.WritesQueued} levels queued for the disk cache writer (its file writes {tex.WriteTicks * 1000.0 / Stopwatch.Frequency:F0} ms, off the GPU thread)");
        }

        if (tex.ProvisionalLevels > 0)
        {
            sb.Append(inv, $", {tex.ProvisionalLevels} levels shown uncompressed while the transcoder threads encode them ({tex.QueuedLevels} levels queued, {tex.ProvisionalBytes >> 20} MB of uncompressed images)");
        }

        sb.Append(inv, $", decode and staging copy {Math.Max(uploadMs - encodeMs - diskMs, 0):F0} ms)");
    }

    /// <summary>Called at each present (guest thread): stores the per-cause deltas of the frame that just ended.</summary>
    public static void OnPresent(long frame, Kernel.Kernel? kernel = null)
    {
        NoteHitch(frame, kernel);
        StateLoadFrames.OnPresent();
        long[]? rows = s_rows;
        if (rows == null)
        {
            return;
        }

        SampleTotals(out _);
        int baseIdx = (int)(frame & (Ring - 1)) * (int)Cat.Count;
        for (int i = 0; i < (int)Cat.Count; i++)
        {
            long t = Interlocked.Read(ref s_totals[i]);
            rows[baseIdx + i] = t - s_last[i];
            s_last[i] = t;
        }
    }

    /// <summary>Milliseconds per cause for frames [from, to] (inclusive; must be within the last 8192 frames).</summary>
    public static double[] Window(long from, long to)
    {
        double[] r = new double[(int)Cat.Count];
        long[]? rows = s_rows;
        if (rows == null)
        {
            return r;
        }

        for (long f = from; f <= to; f++)
        {
            int b = (int)(f & (Ring - 1)) * (int)Cat.Count;
            for (int i = 0; i < r.Length; i++)
            {
                r[i] += rows[b + i] * 1000.0 / Stopwatch.Frequency;
            }
        }
        return r;
    }

    /// <summary>The GC's pause time and collections split into those made while the emulation ran and those made while
    /// it was paused.</summary>
    internal sealed class GcPauseSplit
    {
        private readonly Lock _lock = new();
        private bool _paused;
        private long _pausedTicks, _ticksAtPause;
        private int _pausedCollections, _collectionsAtPause;

        /// <summary>The emulation pauses; <paramref name="gcTicks"/> and <paramref name="collections"/> are the GC's
        /// totals now.</summary>
        public void Pause(long gcTicks, int collections)
        {
            lock (_lock)
            {
                if (_paused)
                {
                    return;
                }

                _paused = true;
                _ticksAtPause = gcTicks;
                _collectionsAtPause = collections;
            }
        }

        /// <summary>The emulation runs again: what the GC did meanwhile was the pause's.</summary>
        public void Resume(long gcTicks, int collections)
        {
            lock (_lock)
            {
                if (!_paused)
                {
                    return;
                }

                _paused = false;
                _pausedTicks += gcTicks - _ticksAtPause;
                _pausedCollections += collections - _collectionsAtPause;
            }
        }

        /// <summary>The GC's totals made while the emulation ran.</summary>
        public (long Ticks, int Collections) Active(long gcTicks, int collections)
        {
            (long pausedTicks, int pausedCollections) = Paused(gcTicks, collections);
            return (gcTicks - pausedTicks, collections - pausedCollections);
        }

        /// <summary>The GC's totals made while the emulation was paused, the current pause included.</summary>
        public (long Ticks, int Collections) Paused(long gcTicks, int collections)
        {
            lock (_lock)
            {
                return _paused
                    ? (_pausedTicks + gcTicks - _ticksAtPause, _pausedCollections + collections - _collectionsAtPause)
                    : (_pausedTicks, _pausedCollections);
            }
        }
    }

    private static readonly GcPauseSplit s_gcSplit = new();

    /// <summary>Called by <see cref="EmulationPause"/> when the emulation pauses or resumes: the GC done while paused
    /// (a capture being saved, the frontend away) is kept out of the game's <c>gc</c> and counted as <c>gcPaused</c>.</summary>
    public static void OnEmulationPause(bool paused)
    {
        long gcTicks = GcTicksNow();
        int collections = GC.CollectionCount(0);
        if (paused)
        {
            s_gcSplit.Pause(gcTicks, collections);
        }
        else
        {
            s_gcSplit.Resume(gcTicks, collections);
        }
    }

    private static long GcTicksNow() => GC.GetTotalPauseDuration().Ticks * Stopwatch.Frequency / TimeSpan.TicksPerSecond;

    /// <summary>Fills the sampled totals (the GC split by pause, the pacing sleeps, the GPU worker's commands and display
    /// holds); returns the collections made while
    /// the emulation ran and, in <paramref name="pausedCollections"/>, those made while it was paused.</summary>
    private static int SampleTotals(out int pausedCollections)
    {
        long gcTicks = GcTicksNow();
        int collections = GC.CollectionCount(0);
        (long pausedTicks, int paused) = s_gcSplit.Paused(gcTicks, collections);
        s_totals[(int)Cat.GcPause] = gcTicks - pausedTicks;
        s_totals[(int)Cat.GcWhilePaused] = pausedTicks;
        s_totals[(int)Cat.PacingSleep] = Cpu.CpuCore.SleepStats[0].Actual + Cpu.CpuCore.SleepStats[1].Actual;
        s_totals[(int)Cat.GpuWorker] = Gpu.GpuWorkerMeter.TotalTicks();
        s_totals[(int)Cat.DisplayHold] = Gpu.GpuQueue.DisplayHoldTicks;
        pausedCollections = paused;
        return collections - paused;
    }

    public static string Format(double[] ms, double minMs = 0.5) =>
        string.Join(" ", Enumerable.Range(0, ms.Length).Where(i => ms[i] >= minMs).Select(i => $"{Names[i]}={ms[i]:F0}"));
}
