using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Core.Util;

/// <summary>
/// The statistics a run writes when it stops (the desktop Runner, the Android EmulationSession): JIT and CPU backend
/// report, the busiest HLE functions, guest threads and processes, PERF cycles per thread, held mutexes, the GPU
/// backend's report (PERF texcache / gpu / sync / vram / mobile...), video decoding, the AUDIO summary, debug-mode
/// summaries and the host process (PERF cpu, threads, allocations). <see cref="PeriodicLines"/> is the subset that
/// measures performance, for runs that may be killed before they stop (Android).
/// </summary>
public static class SessionReport
{
    /// <summary>Every end-of-run line, in the order the desktop always wrote them.</summary>
    public static IEnumerable<string> Lines(Emulator emu)
    {
        yield return $"Stopping. {VitaSharp.Core.Cpu.Jit.Describe()}";
        foreach (string l in CpuBackendLines())
        {
            yield return l;
        }

        foreach (HleFunction? f in emu.Hle.Functions.Where(f => f.CallCount > 0).OrderByDescending(f => f.CallCount).Take(40))
        {
            yield return $"  {f.CallCount,8} x {f.Name}{(f.Implemented ? "" : " (unimplemented)")}";
        }

        if (Environment.GetEnvironmentVariable(EnvVars.HleCalls) == "1")
        {
            foreach (Emulator? p in (emu.Vita?.Processes ?? []).Prepend(emu).DistinctBy(p => p.Hle))
            {
                foreach (HleFunction? f in p.Hle.Functions.Where(f => f.CallCount > 0).OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    yield return $"  hle-call {p.TitleId} {f.CallCount} {f.Name}{(f.Implemented ? "" : " (unimplemented)")}";
                }
            }
        }

        foreach (GuestThread t in emu.Kernel.Threads)
        {
            yield return "  thread " + t.Describe();
        }

        foreach (string line in Kernel.WaitGraph.Lines(emu.Kernel.Threads))
        {
            yield return "  " + line;
        }
        // the other processes of the system (applications the shell started)
        foreach (Emulator? p in emu.Vita?.Processes.Where(p => !ReferenceEquals(p, emu)) ?? [])
        {
            yield return $"  process {p.Describe()}{(p.Suspended ? " (suspended)" : "")}:";
            var lines = new List<string>();
            using (VitaSharp.Core.Memory.AddressSpace.Use(p.Space))
            {
                foreach (GuestThread t in p.Kernel.Threads)
                {
                    lines.Add("    thread " + t.Describe());
                }
            }

            foreach (string l in lines)
            {
                yield return l;
            }
        }
        foreach (string l in CycleLines(emu, window: false))
        {
            yield return l;
        }

        foreach (string l in PhaseLines(emu, window: false))
        {
            yield return l;
        }
        // VITASHARP_PEEK_END=ADDR:LEN[,ADDR:LEN...] hex-dumps guest memory when the run stops (state of a hang)
        if (Environment.GetEnvironmentVariable(EnvVars.PeekEnd) is { } peekEnd)
        {
            foreach (string spec in peekEnd.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] pp = spec.Split(':');
                uint pa = Convert.ToUInt32(pp[0], 16), pl = Convert.ToUInt32(pp[1], 16);
                var sb = new System.Text.StringBuilder($"  peek-end {pa:X8}:");
                for (uint i = 0; i < pl; i += 4)
                {
                    if (i % 32 == 0)
                    {
                        sb.Append($"\n   {pa + i:X8}:");
                    }

                    sb.Append($" {VitaSharp.Core.Memory.GuestMemory.R32(pa + i):X8}");
                }
                yield return sb.ToString();
            }
        }
        // held mutexes with waiters: the first thing to look at when threads sit in "wait=[mutex ...]" (deadlocks)
        foreach (Kernel.Mutex m in emu.Kernel.Objects.All<VitaSharp.Core.Kernel.Mutex>())
        {
            if (m.Owner != null && m.Waiters > 0)
            {
                yield return $"  mutex '{m.Name}' held by '{m.Owner.Name}' ({m.Owner.Status}) count {m.LockCount}, {m.Waiters} waiting";
            }
        }

        foreach (string l in IoTiming.SummaryLines())
        {
            yield return "  " + l;
        }

        foreach (string l in GpuLines(emu))
        {
            yield return l;
        }

        foreach (string l in AudioDiagnostics.SummaryLines())
        {
            yield return l; // always: ports, outputs/s, underruns per minute
        }

        foreach (string l in VitaSharp.Core.Hle.Modules.Ngs.PerfLines())
        {
            yield return l;
        }

        foreach (string l in DebugSummaryLines())
        {
            yield return l;
        }

        // since the previous PERF allocators line (the periodic one on Android, the steady-state mark on the desktop)
        if (AllocatorsLine(emu) is { } allocators)
        {
            yield return allocators;
        }

        foreach (string l in CtrlReadLines(emu))
        {
            yield return l;
        }

        foreach (string l in ProcessLines(emu))
        {
            yield return l;
        }

        // the plugin hooks: each one's installer, calls and continuations, "never called" for those no call entered
        foreach (string l in VitaSharp.Core.Hle.Modules.PluginFramework.HookSummaryLines(emu))
        {
            yield return l;
        }
    }

    /// <summary>
    /// The performance lines of a run that is still going (Android writes them every 30 s to its log file: the
    /// system often kills the game process instead of stopping it): CPU backend report, PERF cycles, the GPU report
    /// (PERF gpu, PERF mobile...), video decoding, the AUDIO summary and the host process. Safe to call while the
    /// emulation runs: a part that fails to read is left out.
    /// </summary>
    public static IEnumerable<string> PeriodicLines(Emulator emu)
    {
        var lines = new List<string> { $"PERF periodic summary: frame {VitaSharp.Core.Hle.Modules.Display.FramesPresented}" };
        void Add(Func<IEnumerable<string>> part)
        {
            try
            {
                lines.AddRange(part());
            }
            catch (Exception e)
            {
                lines.Add($"PERF periodic summary: {e.GetType().Name} ({e.Message})");
            }
        }
        Add(() => [MeasureKeys.Line(emu.Gpu.Backend)]);
        Add(CpuBackendLines);
        Add(() => [VitaSharp.Core.Cpu.Native.NativeRuntime.CalloutWindowLine(VitaSharp.Core.Hle.Modules.Display.FramesPresented)]);
        Add(() => CycleLines(emu, window: true));
        Add(() => PhaseLines(emu, window: true));
        Add(() => [HleCallsLine(emu)]);
        Add(() => AllocatorsLine(emu) is { } allocators ? [allocators] : []);
        Add(() => HleTimeReport.Lines(emu));
        Add(() => GpuLines(emu));
        Add(() => s_periodicWindow.Line(VitaSharp.Core.Hle.Modules.Display.FramesPresented) is { } window ? [window] : []);
        Add(AudioDiagnostics.SummaryLines);
        Add(() => IoTiming.SummaryLines().Select(line => "  " + line));
        Add(() => CtrlReadLines(emu));
        Add(() => [GuestClock.LagLine() + GuestClock.LagSinceLast()]);
        Add(() => [VitaSharp.Core.Kernel.WorkClock.Line()]);
        Add(VitaSharp.Core.Hle.Modules.Ngs.PerfLines);
        Add(() => ProcessLines(emu));
        Add(() => StallLines(emu));
        Add(() => ThreadStateSampler.Lines(emu));
        return lines;
    }

    /// <summary>"PERF allocators" since the previous call (null on the first one): the desktop Runner calls it once at
    /// the steady-state mark (VITASHARP_WORKER_PROF_FROM) so the end-of-run line leaves the boot out.</summary>
    public static string? AllocatorsLine(Emulator emu) =>
        AllocLedger.Line(VitaSharp.Core.Hle.Modules.Display.FramesPresented,
            emu.Hle.Functions.Where(f => f.AllocatedBytes > 0).Select(f => ("HLE " + f.Name, f.AllocatedBytes)));

    /// <summary>Starts the PERF gc window and PERF allocators measurements at <paramref name="frame"/> (the desktop's
    /// steady-state mark): their end-of-run lines then cover only the stretch after it.</summary>
    public static void MarkAllocations(Emulator emu, long frame)
    {
        AllocatorsLine(emu);
        GcWindow.Line(frame);
    }

    /// <summary>The periodic summary's PERF window (GPU time and machine load since the previous summary).</summary>
    private static readonly PerfWindow s_periodicWindow = new();
    private static long s_lastPeriodicFrame = -1;
    private static long s_stallReportedAt = -1;

    /// <summary>
    /// "PERF stall": when no frame was presented since the previous summary while the emulation runs, every guest
    /// thread once per stall (status, what it waits on or the HLE call it is in, PC and backtrace): the phone has no
    /// sampler, and a game frozen at 0 fps (Uncharted after a load state at its title screen, 13/11/2026) otherwise
    /// left only "frame N" lines to read.
    /// </summary>
    private static IEnumerable<string> StallLines(Emulator emu)
    {
        long frame = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
        long last = s_lastPeriodicFrame;
        s_lastPeriodicFrame = frame;
        if (frame != last || frame == 0 || EmulationPause.IsPaused || s_stallReportedAt == frame)
        {
            return [];
        }

        s_stallReportedAt = frame;
        var lines = new List<string> { $"PERF stall: no frame presented since frame {frame}; guest threads:" };
        foreach (Kernel.GuestThread t in emu.Kernel.Threads)
        {
            lines.Add("PERF stall:   " + t.Describe());
        }

        foreach (string line in Kernel.WaitGraph.Lines(emu.Kernel.Threads))
        {
            lines.Add("PERF stall:   " + line);
        }

        return lines;
    }

    /// <summary>The busiest HLE functions so far, on one line (the end-of-run report lists 40, one per line).</summary>
    private static string HleCallsLine(Emulator emu)
    {
        long frames = Math.Max(1, VitaSharp.Core.Hle.Modules.Display.FramesPresented);
        IEnumerable<string> top = emu.Hle.Functions.Where(f => f.CallCount > 0).OrderByDescending(f => f.CallCount).Take(12)
            .Select(f => $"{f.Name} {f.CallCount} ({f.CallCount / (double)frames:F0}/frame)");
        return $"PERF hle calls: {string.Join(", ", top)}; GXM uniforms copied {VitaSharp.Core.Hle.Modules.Gxm.UniformBytesCopied / 1024.0 / frames:F0} KB/frame; "
            + BindingSettersText(frames)
            + "; " + ContextSyncText(VitaSharp.Core.Gxm.GxmContext.GuestStateSyncs, VitaSharp.Core.Gxm.GxmContext.GuestGroupsRead, frames)
            + GuestCodePart(VitaSharp.Core.Hle.HleGuestCode.BoundSummary());
    }

    /// <summary>The GXM binding setters per frame: the ones guest code stored (bindings found changed at draws,
    /// Gxm/GxmObjects.cs GxmContext.GuestBindingChanges) and the calls of their C# versions.</summary>
    internal static string BindingSettersText(long frames)
    {
        frames = Math.Max(1, frames);
        long guest = Interlocked.Read(ref VitaSharp.Core.Gxm.GxmContext.GuestBindingChanges);
        long hle = Interlocked.Read(ref VitaSharp.Core.Hle.Modules.Gxm.BindingSetterHleCalls);
        return $"GXM binding setters: in guest code {guest / (double)frames:F0}/frame (bindings changed at draws), HLE calls {hle / (double)frames:F0}/frame";
    }

    /// <summary>The GXM context state syncs per frame (one per draw, plus the C# setters' edits) and the groups of the
    /// context's guest layout each one read again (Gxm/GxmObjects.cs GxmContext.GuestStateSyncs / GuestGroupsRead; 0 when
    /// no setter wrote between two draws).</summary>
    internal static string ContextSyncText(long syncs, long groups, long frames)
    {
        frames = Math.Max(1, frames);
        double perSync = syncs == 0 ? 0 : groups / (double)syncs;
        return FormattableString.Invariant($"GXM context syncs {syncs / (double)frames:F0}/frame, groups re-read {perSync:F2}/sync ({groups / (double)frames:F0}/frame)");
    }

    /// <summary>The functions that run as guest code (Hle/HleGuestCode) never reach the HLE dispatcher, so they are
    /// missing from the call counts: the line names them with the number of imports bound to each.</summary>
    internal static string GuestCodePart(string boundSummary) =>
        boundSummary.Length == 0 ? "" : $"; in guest code, no HLE call (imports bound): {boundSummary}";

    /// <summary>Native JIT verification and the native backend's report.</summary>
    private static IEnumerable<string> CpuBackendLines()
    {
        if (VitaSharp.Core.Cpu.Native.NativeVerifier.Enabled)
        {
            yield return $"CPU backend report: native verify: {VitaSharp.Core.Cpu.Native.NativeVerifier.Verified} block runs verified, {VitaSharp.Core.Cpu.Native.NativeVerifier.Mismatches} mismatches ({VitaSharp.Core.Cpu.Native.NativeVerifier.SimdMismatches} in blocks with NEON/VFP ops), {VitaSharp.Core.Cpu.Native.NativeVerifier.Skipped} interpreted (unloggable stores)";
        }

        if (VitaSharp.Core.Cpu.Jit.Chain.Any(c => c is VitaSharp.Core.Cpu.Backends.NativeX64Compiler or VitaSharp.Core.Cpu.Backends.NativeArm64Compiler))
        {
            yield return $"CPU backend report: {VitaSharp.Core.Cpu.Backends.NativeX64Compiler.Report()}";
        }

        yield return $"CPU backend report: {VitaSharp.Core.Cpu.CpuCore.TierReport()}";
    }

    /// <summary>
    /// Guest cycles and native-code statistics per frame of the six busiest threads. <paramref name="window"/>: since the
    /// previous periodic report (what the periodic lines show; averages since boot are dominated by the JIT warm-up after
    /// a load), else over the whole run (the end-of-run summary).
    /// </summary>
    private static IEnumerable<string> CycleLines(Emulator emu, bool window)
    {
        long frames = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
        var samples = new List<(GuestThread Thread, VitaSharp.Core.Cpu.CpuCore.PerfSample Sample)>();
        foreach (GuestThread t in emu.Kernel.Threads.ToArray())
        {
            samples.Add((t, window ? t.Core.TakePerfWindow(frames) : t.Core.PerfTotals(frames)));
        }

        string span = window ? "since the last report" : "over the run";
        foreach ((GuestThread t, VitaSharp.Core.Cpu.CpuCore.PerfSample d) in samples.Where(x => x.Sample.BlockCycles + x.Sample.ChargedCycles > 0)
            .OrderByDescending(x => x.Sample.BlockCycles + x.Sample.ChargedCycles).Take(6))
        {
            // the uid tells apart the threads that share a name (Dead Space's six 'pthread's)
            string coreWait = t.CoreWaitCount > 0
                ? $"; ready without an emulated core since start {t.CoreWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms in {t.CoreWaitCount} waits, {t.CoreBusyWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms of them with every core taken (longest {t.LongestCoreWaitMicroseconds / 1000.0:F2} ms)"
                : "";
            yield return CycleLine($"{t.Name} 0x{t.Uid:X} prio {t.Priority} affinity 0x{t.Affinity:X}", t.Core, d, span, window ? frames : -1) + coreWait;
        }
    }

    /// <summary>
    /// The PERF phases lines (Cpu/PhaseProfile.cs) of the six threads that ran the most guest cycles: host time per guest
    /// cycle by dispatcher phase, HLE and pacing time, blocks decoded and compiled on the thread, alerts.
    /// <paramref name="window"/>: since the previous periodic report, else over the run.
    /// </summary>
    private static IEnumerable<string> PhaseLines(Emulator emu, bool window)
    {
        if (!VitaSharp.Core.Cpu.PhaseProfile.Enabled)
        {
            yield break;
        }

        var samples = new List<(string Name, long[] Counters)>();
        foreach (GuestThread t in emu.Kernel.Threads.ToArray())
        {
            samples.Add((t.Name, window ? t.Core.Phases.TakeWindow() : t.Core.Phases.Snapshot()));
        }

        foreach ((string name, long[] counters) in samples.Where(x => VitaSharp.Core.Cpu.PhaseProfile.TotalCycles(x.Counters) > 0)
            .OrderByDescending(x => VitaSharp.Core.Cpu.PhaseProfile.TotalCycles(x.Counters)).Take(6))
        {
            yield return VitaSharp.Core.Cpu.PhaseProfile.Format(name, counters, System.Diagnostics.Stopwatch.Frequency) + (window ? " (since the last report)" : " (over the run)");
        }
    }

    /// <summary>Why the thread's code ran in the interpreter, per frame (<paramref name="frames"/>) of the span of
    /// <paramref name="d"/>: below the JIT's threshold in code a record of the code cache covers, outside every record,
    /// queued for the JIT, and the blocks sent to the demand work after their first run (<see cref="Cpu.BlockCache.CoveredDemand"/>);
    /// empty when nothing was interpreted for those reasons.</summary>
    internal static string InterpretedWhy(VitaSharp.Core.Cpu.CpuCore.PerfSample d, double frames)
    {
        if (d.InterpColdCycles + d.InterpOutsideCycles + d.InterpQueuedCycles + d.CoveredDemandBlocks <= 0)
        {
            return "";
        }

        double perFrame = Math.Max(1, frames);
        return $"; interpreted-why per frame: below-threshold {d.InterpColdCycles / 1e3 / perFrame:F1} K cycles, outside-code-cache {d.InterpOutsideCycles / 1e3 / perFrame:F1} K, "
            + $"queued {d.InterpQueuedCycles / 1e3 / perFrame:F1} K, sent-to-demand {d.CoveredDemandBlocks / perFrame:F1} blocks";
    }

    /// <summary>One PERF cycles line: the counters of <paramref name="d"/> per frame of its span. <paramref name="framesNow"/>:
    /// the frames presented so far for a windowed line (the return reasons and busiest targets are then windowed too), -1
    /// for totals.</summary>
    internal static string CycleLine(string name, VitaSharp.Core.Cpu.CpuCore core, VitaSharp.Core.Cpu.CpuCore.PerfSample d, string span, long framesNow)
    {
        double fr = Math.Max(1, d.Frames);
        double msPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        var line = new System.Text.StringBuilder($"PERF cycles {name}: {span} ({d.Frames} frames), guest code {d.BlockCycles / 1e6 / fr:F2} M/frame ({d.BlocksExecuted / 1e3 / fr:F0} K blocks, {d.InstructionsExecuted / 1e3 / fr:F0} K instructions), charged HLE {d.ChargedCycles / 1e6 / fr:F2} M/frame");
        if (d.NativeTicks > 0)
        {
            string returns = framesNow >= 0 ? core.NativeReturnReport(framesNow) : core.NativeReturnTotals((long)fr);
            if (framesNow >= 0 && core.NativeReturnSitesReport(framesNow) is { Length: > 0 } sites)
            {
                returns += "; busiest: " + sites;
            }

            line.Append($"; host time in native code {d.NativeTicks * msPerTick / fr:F2} ms/frame (generated code {(d.NativeTicks - d.NativeHleTicks) * msPerTick / fr:F2}, HLE calls from it {d.NativeHleTicks * msPerTick / fr:F2}, waits included), {d.NativeReturnsUnlinked / fr:F0} returns/frame through an exit with no link or table entry; per frame: {returns}");
            if (VitaSharp.Core.Cpu.Native.NativeRuntime.Arm64ModeText() is { Length: > 0 } mode)
            {
                line.Append("; ").Append(mode);
            }
        }

        if (d.SimdOps + d.CondBranches > 0)
        {
            line.Append($", {d.SimdOps / 1e3 / fr:F0} K VFP/NEON ops/frame, {d.CondBranches / 1e3 / fr:F0} K conditional branches/frame");
        }

        if (d.HostJitTicks > 0)
        {
            line.Append($"; host JIT on the thread {d.HostJitTicks * msPerTick:F1} ms in the span");
        }

        if (d.VectorInterpBlocks + d.VectorCodeBlocks > 0)
        {
            line.Append($"; VFP short-vector mode: interpreted {d.VectorInterpBlocks / fr:F1} blocks/frame ({d.VectorInterpCycles / 1e3 / fr:F1} K cycles/frame), compiled {d.VectorCodeBlocks / fr:F1} blocks/frame ({d.VectorCodeCycles / 1e3 / fr:F1} K cycles/frame)");
        }

        if (d.OutsideDispatchTicks + d.OutsideInterpretTicks > 0)
        {
            line.Append(System.Globalization.CultureInfo.InvariantCulture, $"; outside translated code {(d.OutsideDispatchTicks + d.OutsideInterpretTicks) * msPerTick:F0} ms in the span (dispatch {d.OutsideDispatchTicks * msPerTick:F0}, interpreter {d.OutsideInterpretTicks * msPerTick:F0}; sampled)");
        }

        line.Append(InterpretedWhy(d, fr));

        return line.ToString();
    }

    /// <summary>The GPU backend's report (PERF gpu, PERF mobile...), video decoding and the GPU command counts.</summary>
    private static IEnumerable<string> GpuLines(Emulator emu)
    {
        if (emu.Gpu.Backend?.Report() is { } gpuReport)
        {
            yield return gpuReport;
        }

        yield return VitaSharp.Core.Gpu.GpuQueue.GuestWaitReport(VitaSharp.Core.Hle.Modules.Display.FramesPresented)
            + VitaSharp.Core.Gpu.GpuQueue.GuestWaitSinceLast(VitaSharp.Core.Hle.Modules.Display.FramesPresented);
        // the game's own render width (dynamic resolution): the main scene's viewport per frame, since the last report
        if (emu.Gpu.SceneViewports.Report() is { } viewportLine)
        {
            yield return viewportLine;
        }

        // each process's scenes on the shared GPU: how long they stay open, held draws, waits (Gpu/GpuQueue.SceneTimes.cs)
        if (VitaSharp.Core.Gpu.GpuQueue.SceneTimesReport(emu, VitaSharp.Core.Hle.Modules.Display.FramesPresented) is { } sceneTimes)
        {
            yield return sceneTimes;
        }

        // the pace each process asked of the display: the vcount of its waits, the vblanks between its flips
        foreach (string line in VitaSharp.Core.Hle.Modules.Display.PaceLines(emu, sinceLastLine: true))
        {
            yield return "PERF display pace: " + line[VitaSharp.Core.Hle.Modules.Display.PacePrefix.Length..];
        }

        long hwPics = VitaSharp.Core.Media.FFmpegVideoDecoder.HardwarePictures, swPics = VitaSharp.Core.Media.FFmpegVideoDecoder.SoftwarePictures;
        if (hwPics + swPics > 0)
        {
            yield return $"PERF video decode: {hwPics} pictures in hardware, {swPics} in software, {VitaSharp.Core.Media.FFmpegVideoDecoder.Fallbacks} hardware fallbacks, {VitaSharp.Core.Media.FFmpegVideoDecoder.DecodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F0} ms decoding ({VitaSharp.Core.Media.FFmpegVideoDecoder.DecodeTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / (hwPics + swPics):F2} ms/picture)";
        }

        yield return $"  GPU commands: submitted {emu.Gpu.Submitted}, completed {emu.Gpu.Completed}; frames presented {VitaSharp.Core.Hle.Modules.Display.FramesPresented}";
        if (VitaSharp.Core.Hle.Modules.FrameRate.Mode != VitaSharp.Core.Hle.Modules.FrameRateMode.Native)
        {
            yield return $"  frame rate {VitaSharp.Core.Hle.Modules.FrameRate.Label}: {VitaSharp.Core.Hle.Modules.FrameRate.FlipsHeld} flips held to the fixed interval";
        }

        if (VitaSharp.Core.Hle.Modules.Display.ImmediateFlipsPaced > 0)
        {
            yield return $"  IMMEDIATE flips held to the next vblank (VITASHARP_DISPLAY_IMMEDIATE_PACE): {VitaSharp.Core.Hle.Modules.Display.ImmediateFlipsPaced}";
        }

        if (VitaSharp.Core.Hle.Modules.Display.PresentWaits > 0)
        {
            yield return $"  flips that waited for the previous present (VITASHARP_DISPLAY_PRESENT_WAIT): {VitaSharp.Core.Hle.Modules.Display.PresentWaits}";
        }

        if (VitaSharp.Core.Gpu.GpuQueue.SceneGateReleases > 0)
        {
            yield return $"  scene gates opened early (a guest waited for a held draw, or 250 ms passed): {VitaSharp.Core.Gpu.GpuQueue.SceneGateReleases}";
        }

        if (VitaSharp.Core.Hle.Modules.Gxm.UbAuditReport() is { } audit)
        {
            yield return audit;
        }
    }

    /// <summary>Debug mode: warnings by count and HLE error/unimplemented summaries (nothing otherwise).</summary>
    public static IEnumerable<string> DebugSummaryLines()
    {
        if (!DebugMode.Enabled)
        {
            yield break;
        }

        foreach (string l in Log.WarningSummary())
        {
            yield return l;
        }

        foreach (string l in DebugMode.HleSummary())
        {
            yield return l;
        }
    }

    /// <summary>Presented frame from which the PERF steady lines measure host CPU per thread (VITASHARP_WORKER_PROF_FROM;
    /// none without it): the whole-run PERF thread lines include the boot and the loading screens.</summary>
    public static readonly long ThreadMarkFrom = long.TryParse(Environment.GetEnvironmentVariable(EnvVars.WorkerProfFrom), out long tm) && tm > 0 ? tm : long.MaxValue;
    public static long ThreadMarkFrame { get; private set; } = -1;
    private static Dictionary<int, double>? s_threadMark;
    private static double s_processMark;

    /// <summary>Snapshots every host thread's CPU time (start of the steady-state measurement).</summary>
    public static void MarkThreadCpu(long frame)
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var mark = new Dictionary<int, double>();
        foreach (System.Diagnostics.ProcessThread t in proc.Threads)
        {
            try
            {
                mark[t.Id] = t.TotalProcessorTime.TotalMilliseconds;
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.ComponentModel.Win32Exception) { }
        }
        s_processMark = proc.TotalProcessorTime.TotalMilliseconds;
        s_threadMark = mark;
        ThreadMarkFrame = frame;
    }

    private static IEnumerable<string> SteadyThreadLines(System.Diagnostics.Process proc, long frames)
    {
        if (s_threadMark is not { } mark || frames <= ThreadMarkFrame)
        {
            yield break;
        }

        double n = frames - ThreadMarkFrame;
        yield return $"PERF steady cpu (frames {ThreadMarkFrame}-{frames}): {(proc.TotalProcessorTime.TotalMilliseconds - s_processMark) / n:F2} ms/frame";
        var rows = new List<(string Name, double Ms)>();
        foreach (System.Diagnostics.ProcessThread t in proc.Threads)
        {
            try
            {
                rows.Add((NativeThread.Names.GetValueOrDefault(t.Id, $"host#{t.Id}"), t.TotalProcessorTime.TotalMilliseconds - mark.GetValueOrDefault(t.Id)));
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.ComponentModel.Win32Exception) { }
        }
        foreach ((string? name, double ms) in rows.OrderByDescending(x => x.Ms).Take(14))
        {
            yield return $"PERF steady thread {name}: {ms / n:F2} ms/frame";
        }
    }

    /// <summary>The window of the report's "PERF thread window" line.</summary>
    private static readonly ThreadCpuWindow s_threadWindow = new();

    private static string? ThreadWindowLine(System.Diagnostics.Process proc, long frames) => s_threadWindow.Line(proc, frames);

    /// <summary>The window of the report's "PERF scene recorder" line.</summary>
    private static readonly GpuSubmitterThread.ReportWindow s_recorderWindow = new();

    /// <summary>Host process: CPU time, the busiest host threads, allocations and GC.</summary>
    /// <summary>"ctrl reads": per process and controller port, the n the last Read and Peek asked for and got and the
    /// unread samples Reads skipped (<see cref="VitaSharp.Core.Hle.Modules.Ctrl"/>'s rings), in every periodic summary.</summary>
    private static IEnumerable<string> CtrlReadLines(Emulator emu)
    {
        var lines = new List<string>();
        foreach (Emulator process in emu.Vita?.Processes ?? [emu])
        {
            if (process.Hle.Modules.OfType<VitaSharp.Core.Hle.Modules.Ctrl>().FirstOrDefault() is { } ctrl)
            {
                lines.AddRange(ctrl.ReadStatsLines());
            }
        }

        return lines;
    }

    private static IEnumerable<string> ProcessLines(Emulator emu)
    {
        long frames = Math.Max(1, VitaSharp.Core.Hle.Modules.Display.FramesPresented);
        GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        yield return $"PERF cpu {proc.TotalProcessorTime.TotalSeconds:F1} s ({proc.TotalProcessorTime.TotalMilliseconds / frames:F1} ms/frame, user {proc.UserProcessorTime.TotalSeconds:F1} s, kernel {proc.PrivilegedProcessorTime.TotalSeconds:F1} s), threads {proc.Threads.Count}";
        // the host timer the run's millisecond waits get (Windows 11 drops the 1 ms request of a hidden/minimized window)
        yield return HostTimerResolution.Line();
        var byCpu = new List<(string Name, double Ms)>();
        foreach (System.Diagnostics.ProcessThread t in proc.Threads)
        {
            // a thread that ended meanwhile; Mono on Android may not report per-thread times
            try
            {
                byCpu.Add((NativeThread.Names.GetValueOrDefault(t.Id, $"host#{t.Id}"), t.TotalProcessorTime.TotalMilliseconds));
            }
            catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.ComponentModel.Win32Exception) { }
        }
        foreach ((string? name, double ms) in byCpu.OrderByDescending(x => x.Ms).Take(12))
        {
            yield return $"PERF thread {name}: {ms / 1000:F1} s cpu ({ms / frames:F2} ms/frame)";
        }

        if (HostCosts.WindowLine() is { } host)
        {
            yield return host;
        }

        if (ThreadWindowLine(proc, frames) is { } window)
        {
            yield return window;
        }

        if (HostClusters.Line() is { } clusters)
        {
            yield return clusters;
        }

        if (HostClusters.ClocksLine(capture: false) is { } clocks)
        {
            yield return clocks;
        }

        if (s_recorderWindow.Line(System.Diagnostics.Stopwatch.GetTimestamp()) is { } recorder)
        {
            yield return recorder;
        }

        yield return VitaSharp.Core.Cpu.CodePrecompiler.BackgroundBudget.Shared.Line();
        foreach (string ahead in VitaSharp.Core.Cpu.AheadCounts.Lines())
        {
            yield return ahead;
        }

        yield return VitaSharp.Core.Cpu.Jit.RequestsLine();
        if (VitaSharp.Core.Cpu.StateWarmup.Line is { } stateLoad)
        {
            yield return stateLoad;
        }

        foreach (string l in SteadyThreadLines(proc, frames))
        {
            yield return l;
        }

        yield return VitaSharp.Core.Memory.ThreadSpaces.Line();
        yield return $"PERF uniforms: recycled chunks zeroed {VitaSharp.Core.Gpu.UniformArena.ClearedBytes / 1024.0 / frames:F0} KB/frame in {VitaSharp.Core.Gpu.UniformArena.ClearTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames:F3} ms/frame; copied by the guest {VitaSharp.Core.Hle.Modules.Gxm.UniformBytesCopied / 1024.0 / frames:F0} KB/frame; slot tails zeroed {VitaSharp.Core.Hle.Modules.Gxm.UniformTailBytesZeroed / 1024.0 / frames:F0} KB/frame; read from a copy shared in the scene {VitaSharp.Core.Hle.Modules.Gxm.UniformBytesShared / 1024.0 / frames:F0} KB/frame; managed chunks made {VitaSharp.Core.Gpu.UniformArena.NewManagedChunks} ({VitaSharp.Core.Gpu.UniformArena.NewManagedChunkBytes / 1048576.0:F1} MB)" + VitaSharp.Core.Gpu.UniformArena.LeasesText() + (VitaSharp.Core.Hle.Modules.Gxm.UbZeroCheckDraws > 0 ? $"; check: {VitaSharp.Core.Hle.Modules.Gxm.UbZeroCheckBad} of {VitaSharp.Core.Hle.Modules.Gxm.UbZeroCheckDraws} slices with unwritten words" : "");
        if (VitaSharp.Core.Hle.Modules.Gxm.UbStatReport() is { } ubs)
        {
            yield return ubs;
        }

        // the backend's shader/pipeline prefetch of submitted draws: on the game's threads or on the GPU worker
        yield return VitaSharp.Core.Gpu.GpuQueue.PrefetchText(frames);
        // registered shader programs: a parse copies the program and builds its descriptors (managed garbage); one found
        // already parsed at another address costs only its record
        yield return $"PERF gxm programs: {VitaSharp.Core.Gxm.GxmProgramInfo.ParsedCount} parsed, {VitaSharp.Core.Gxm.GxmProgramInfo.ReusedCount} registered again at another address (parse shared)";
        yield return VitaSharp.Core.Gpu.DrawCopyStats.Line(frames);
        yield return VitaSharp.Core.Gpu.DrawStageStats.Line(frames, withBatches: true);

        yield return VitaSharp.Core.Gpu.IndexRangeStats.Line(frames);
        // scenes into a buffer still displayed: the worker waits for its release, and draws kicked meanwhile read a copy
        // of their geometry; both reuse their objects (a count that keeps growing means something allocates per scene)
        yield return $"PERF held scenes: {VitaSharp.Core.Gpu.GeometrySnapshot.Taken / (double)frames:F2} geometry snapshots/frame ({VitaSharp.Core.Gpu.GeometrySnapshot.CopiedBytes / 1024.0 / frames:F0} KB/frame copied), {VitaSharp.Core.Gpu.GeometrySnapshot.Made} snapshot objects and {VitaSharp.Core.Hle.Modules.Gxm.DisplayWaitsMade} display waits made in all (reused once passed); {VitaSharp.Core.Gpu.GeometrySnapshot.PoolText()}; {VitaSharp.Core.Gpu.GeometrySnapshot.PageText(frames)}";

        yield return "PERF delays (per frame: 0 / <=100us / <=1ms / <=5ms / longer; host sleeps, asked and late on average):" + string.Concat(VitaSharp.Core.Kernel.Wait.Delays.OrderByDescending(kv => kv.Value.Sum()).Take(8).Select(kv => $" {kv.Key} {kv.Value[0] / (double)frames:F1}/{kv.Value[1] / (double)frames:F1}/{kv.Value[2] / (double)frames:F1}/{kv.Value[3] / (double)frames:F1}/{kv.Value[4] / (double)frames:F1} slept {kv.Value[5] / (double)frames:F1} (asked {kv.Value[6] / Math.Max(1.0, kv.Value[5]):F0} us, late {kv.Value[7] / Math.Max(1.0, kv.Value[5]):F0} us);"));
        if (HostClockCaps.Current?.Describe() is { Length: > 0 } clockCaps)
        {
            yield return clockCaps;
        }

        if (VitaSharp.Core.Capture.CaptureContext.HostLimitsInfo?.Invoke() is { Length: > 0 } hostLimits)
        {
            yield return hostLimits;
        }

        yield return $"PERF sched: core acquires that waited {VitaSharp.Core.Kernel.Scheduler.AcquireBlocked / (double)frames:F1}/frame, re-waits after a wake without a core {VitaSharp.Core.Kernel.Scheduler.AcquireRewaits / (double)frames:F1}/frame; blocking syscall host waits {VitaSharp.Core.Kernel.Wait.BlockingWaits / (double)frames:F1}/frame, wake-up latencies {VitaSharp.Core.Kernel.Wait.Latencies / (double)frames:F1}/frame; calls that waited for their waker {VitaSharp.Core.Kernel.GuestThread.WakerWaits / (double)frames:F1}/frame ({VitaSharp.Core.Kernel.GuestThread.WakerWaitTimeouts} hit the limit, {VitaSharp.Core.Kernel.GuestThread.WakerCyclesReleased} rings of threads waiting for each other undone)";
        yield return VitaSharp.Core.Kernel.Scheduler.StarvedLine();
        yield return VitaSharp.Core.Kernel.Scheduler.LongestWaitLine();
        yield return VitaSharp.Core.Kernel.Scheduler.CoreLossLine(shown: 8);
        yield return HostTimeoutTimer.PerfLine(frames);
        yield return GuestClock.LagLine();
        yield return VitaSharp.Core.Kernel.WorkClock.Line();
        yield return MeasureKeys.Line(emu.Gpu.Backend);
        // VITASHARP_GC_REF_COUNT=1: the reference stores per frame and the card windows they touched, also when there
        // is no window line yet (a short headless run reports once, at the end)
        if (GcRefWrites.WithWindow(GcWindow.Line(frames), frames) is { } gcWindow)
        {
            yield return gcWindow;
        }

        // VITASHARP_GC_TRACE=1: where each GC's pause went (suspension, marking by root kind, promotion, who set it off)
        if (GcPhaseTrace.Line() is { } gcPhases)
        {
            yield return gcPhases;
        }

        yield return VitaSharp.Core.Cpu.BlockCache.HeapLine();
        yield return ManagedHeapGrowth.Line();
        // the line the heap line sends its reader to (a host that runs one session after another: Android)
        yield return SessionLifetime.Line();
        yield return FirstChanceExceptions.Line(frames);
        yield return $"PERF allocated {GC.GetTotalAllocatedBytes() / 1048576.0:F0} MB total ({GC.GetTotalAllocatedBytes() / 1024.0 / frames:F0} KB/frame), GC gen0 {GC.CollectionCount(0)} gen1 {GC.CollectionCount(1)} gen2 {GC.CollectionCount(2)}, pause {gcInfo.PauseTimePercentage:F1}%, heap {gcInfo.HeapSizeBytes / 1048576.0:F0} MB, working set {Environment.WorkingSet / 1048576.0:F0} MB; {GcDetail()}";
    }

    /// <summary>The PERF allocated line's GC detail: the total pause and the pause per collection, the young generation
    /// before the last young GC (about the GC's gen0 budget: ~256 KB when the runtime could not read the CPU's cache
    /// size, ~4 MB on a desktop; a phone run showed ~19 gen0 GCs/s at 3.5 MB/s) and the memory load against the GC's
    /// high-load threshold. Cumulative, as the rest of the line: a window is the difference of two reports.</summary>
    public static string GcDetail()
    {
        int collections = GC.CollectionCount(0);
        double pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;
        GCMemoryInfo young = GC.GetGCMemoryInfo(GCKind.Ephemeral);
        long gen0Before = young.Index > 0 && young.GenerationInfo.Length > 0 ? young.GenerationInfo[0].SizeBeforeBytes : 0;
        double loadPercent = young.TotalAvailableMemoryBytes > 0 ? 100.0 * young.MemoryLoadBytes / young.TotalAvailableMemoryBytes : 0;
        double highPercent = young.TotalAvailableMemoryBytes > 0 ? 100.0 * young.HighMemoryLoadThresholdBytes / young.TotalAvailableMemoryBytes : 0;
        return $"GC pause total {pauseMs:F0} ms ({pauseMs / Math.Max(1, collections):F2} ms per GC), gen0 before the last young GC {gen0Before / 1024.0:F0} KB, memory load {loadPercent:F0}% (GC high-load threshold {highPercent:F0}%); {YoungGcDetail(young)}";
    }

    /// <summary>The last young GC: its pause, what survived it and the pinned objects. A pause long for what survived
    /// is the older generations' card scan or the thread suspension, not the young objects (phone: 17-29 ms each).</summary>
    private static string YoungGcDetail(GCMemoryInfo young)
    {
        if (young.Index == 0)
        {
            return "no young GC yet";
        }

        ReadOnlySpan<TimeSpan> pauses = young.PauseDurations;
        double pauseMs = pauses.Length > 0 ? pauses[0].TotalMilliseconds : 0;
        return $"last young GC (#{young.Index}, gen{young.Generation}) paused {pauseMs:F1} ms, promoted {young.PromotedBytes / 1024.0:F0} KB, {young.PinnedObjectsCount} pinned objects, {(young.Compacted ? "compacted" : "swept")}";
    }
}

/// <summary>"PERF thread window": the busiest threads' CPU since the previous report (the PERF thread lines count from
/// the start, so they cannot tell whether, say, the background precompilation ran during the audio underruns of the
/// last seconds or during the loading screen before them).</summary>
internal sealed class ThreadCpuWindow
{
    private readonly object _lock = new();
    private Dictionary<int, double> _cpu = [];
    private long _frame;
    private readonly Func<DateTime> _utcNow;
    private DateTime? _time;

    /// <param name="utcNow">the clock (tests); default the host's UTC time</param>
    public ThreadCpuWindow(Func<DateTime>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The line for the window since the previous call (the first one: since the process started, which is
    /// what the threads' CPU counts from; the window used to start when this object was made, at that first call, and
    /// the phone's first line said "last 0.0 s" and 74284% of a core), at presented frame <paramref name="frames"/>;
    /// null: no thread could be read.</summary>
    public string? Line(System.Diagnostics.Process proc, long frames)
    {
        lock (_lock)
        {
            var now = new Dictionary<int, double>();
            var rows = new List<(string Name, double Ms)>();
            foreach (System.Diagnostics.ProcessThread t in proc.Threads)
            {
                try
                {
                    double ms = t.TotalProcessorTime.TotalMilliseconds;
                    now[t.Id] = ms;
                    rows.Add((NativeThread.Names.GetValueOrDefault(t.Id, $"host#{t.Id}"), ms - _cpu.GetValueOrDefault(t.Id)));
                }
                catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.ComponentModel.Win32Exception) { }
            }

            DateTime time = _utcNow();
            double seconds = (time - (_time ?? StartOf(proc, time))).TotalSeconds;
            long windowFrames = frames - _frame;
            _cpu = now;
            _frame = frames;
            _time = time;
            if (seconds <= 0 || rows.Count == 0)
            {
                return null;
            }

            var line = new System.Text.StringBuilder(FormattableString.Invariant($"PERF thread window (last {seconds:F1} s, {windowFrames} frames; ms of CPU, % of one core):"));
            foreach ((string name, double ms) in rows.OrderByDescending(x => x.Ms).Take(10))
            {
                line.Append(FormattableString.Invariant($" {name} {ms:F0} ({ms / 10 / seconds:F0}%);"));
            }

            return line.ToString();
        }
    }

    private static DateTime StartOf(System.Diagnostics.Process proc, DateTime fallback)
    {
        try
        {
            return proc.StartTime.ToUniversalTime();
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            return fallback;
        }
    }
}
