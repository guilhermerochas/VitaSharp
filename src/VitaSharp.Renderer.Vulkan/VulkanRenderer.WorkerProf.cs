using System.Diagnostics;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Developer builds, VITASHARP_WORKER_PROF=1: CPU time of the GPU worker inside the renderer per presented frame, the
/// draws split by phase (PERF worker line). In every build the same phase marks also time one draw in 17 for the
/// sampled PERF worker draw body line (<see cref="WorkerDrawSampler"/>); off that draw a mark is one field test.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    internal enum ProfPhase
    {
        Shader, TexSets, Texture, Pipeline, Geometry, Uniform, Begin, Record,
        // inside TexSets (BuildTextureSet): before the lookup, a reused set, resolving the units, allocating and writing
        TexPre, TexHit, TexResolve, TexAlloc,
        // inside TexResolve: one unit resolved to guest memory / a colour target / anything else, then its sampler
        TexUnitMem, TexUnitRt, TexUnitOther, TexSampler, TexUnitMemo,
        // inside a guest-memory unit that is not this frame's first check: lookups, layout + dirty check, hash, upload
        TexMemLookup, TexMemCheck, TexMemHash, TexMemUpload,
        // inside Present: frame begin + rendering end, the rest before the present, swapchain acquire, blit, submit, retire
        PresBegin, PresPrep, PresAcquire, PresBlit, PresSubmit, PresRetire,
        // inside BeginScene: retire poll, frame begin, rendering end, colour target lookup, depth target lookup
        BsPoll, BsFrame, BsEnd, BsTarget, BsDepth,
        // inside Geometry: index min/max scan, index upload, vertex streams; inside Record: pipeline bind, descriptor
        // sets, vertex/index buffer binds, dynamic state + push constants, the draw call
        GeoMinMax, GeoIndex, GeoStreams, RecPipeline, RecSets, RecBuffers, RecDynamic, RecDraw,
        Count,
    }

#if VITASHARP_DEVELOPER
    private static readonly bool s_workerProf = Environment.GetEnvironmentVariable("VITASHARP_WORKER_PROF") == "1";
#else
    private static readonly bool s_workerProf = false;
#endif
    private readonly long[] _profTicks = new long[(int)ProfPhase.Count];
    /// <summary>Managed bytes allocated per phase (same marks as <see cref="_profTicks"/>).</summary>
    private readonly long[] _profPhaseAlloc = new long[(int)ProfPhase.Count];
    private long _profA;
    /// <summary>Texture units resolved: memory, colour target, other.</summary>
    private readonly long[] _profUnits = new long[4];

    [Conditional("VITASHARP_DEVELOPER")]
    private void ProfUnit(TexSource src)
    {
        if (!s_workerProf)
        {
            return;
        }

        TexSource kind = src & TexSource.KindMask;
        int i = (src & TexSource.Memo) != 0 ? 3 : kind is TexSource.Memory or TexSource.MemoryCube or TexSource.MemoryOverTarget ? 0 : kind is TexSource.RenderTarget or TexSource.Region or TexSource.Reinterpret or TexSource.RtMipmapped ? 1 : 2;
        _profUnits[i]++;
        ProfMark(i == 3 ? ProfPhase.TexUnitMemo : i == 0 ? ProfPhase.TexUnitMem : i == 1 ? ProfPhase.TexUnitRt : ProfPhase.TexUnitOther);
    }
    private long _profT, _profExecTicks, _profDrawTicks;
    private readonly Dictionary<Type, long> _profByType = new();
    private long _profQueueSubmitTicks, _profQueuePresentTicks;
    /// <summary>Frames before the measurement starts (VITASHARP_WORKER_PROF_FROM, default 30): a later start leaves the
    /// loading screens' texture uploads out of a gameplay measurement.</summary>
    private static readonly int s_profWarmup = int.TryParse(Environment.GetEnvironmentVariable(Core.Util.EnvVars.WorkerProfFrom), out int pf) && pf > 0 ? pf : 30;

    /// <summary>PERF worker draw body of every build: one executed draw in <see cref="WorkerDrawSampler.Sample"/> is timed
    /// by the same phase marks (off with VITASHARP_WORKER_DRAW_BODY=0; the developer line replaces it with
    /// VITASHARP_WORKER_PROF=1, which times every draw).</summary>
    private readonly WorkerDrawSampler _drawSampler = new(!s_workerProf && WorkerDrawSampler.EnabledByEnvironment());

    /// <summary>True while the draw being executed is one of <see cref="_drawSampler"/>'s timed ones.</summary>
    private bool _drawTimed;

    /// <summary>The sampled division of the worker's draws (tests switch it on and off).</summary>
    internal WorkerDrawSampler DrawSampler => _drawSampler;

    /// <summary>The start of a draw command on the worker: false (one field test, no clock read) unless it is timed.</summary>
    private bool BeginSampledDraw(out long start, out long fence0)
    {
        _drawTimed = _drawSampler.BeginDraw();
        if (!_drawTimed)
        {
            start = 0;
            fence0 = 0;
            return false;
        }

        fence0 = Core.Util.FrameLedger.Total(Core.Util.FrameLedger.Cat.FenceWait);
        start = Stopwatch.GetTimestamp();
        _drawSampler.Restart(start);
        return true;
    }

    /// <summary>The end of a timed draw: its whole time on the worker, the fence waits left out (as the developer line).</summary>
    private void EndSampledDraw(long start, long fence0)
    {
        long end = Stopwatch.GetTimestamp();
        _drawTimed = false;
        _drawSampler.EndDraw(end - start - (Core.Util.FrameLedger.Total(Core.Util.FrameLedger.Cat.FenceWait) - fence0));
    }

    private void ProfStart()
    {
        if (_drawTimed)
        {
            _drawSampler.Restart(Stopwatch.GetTimestamp());
        }

        if (s_workerProf)
        {
            _profT = Stopwatch.GetTimestamp();
            _profA = GC.GetAllocatedBytesForCurrentThread();
        }
    }

    /// <summary>Charges the time since the last mark to <paramref name="profPhase"/>.</summary>
    private void ProfMark(ProfPhase profPhase)
    {
        if (_drawTimed)
        {
            _drawSampler.Mark(profPhase, Stopwatch.GetTimestamp());
        }

        if (!s_workerProf)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        _profTicks[(int)profPhase] += now - _profT;
        _profT = now;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        _profPhaseAlloc[(int)profPhase] += allocated - _profA;
        _profA = allocated;
    }

    private void ExecuteProfiled(GpuCommand command)
    {
        long t0 = Stopwatch.GetTimestamp();
        long cpu0 = ThreadCpu();
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        long fence0 = Core.Util.FrameLedger.Total(Core.Util.FrameLedger.Cat.FenceWait);
        ExecuteCommand(command);
        _profCpu += ThreadCpu() - cpu0;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - alloc0;
        _profAlloc += allocated;
        if (command is DrawCommand)
        {
            _profDrawAlloc += allocated;
        }
        long dt = Stopwatch.GetTimestamp() - t0 - (Core.Util.FrameLedger.Total(Core.Util.FrameLedger.Cat.FenceWait) - fence0);
        _profExecTicks += dt;
        if (command is DrawCommand)
        {
            _profDrawTicks += dt;
            _profDraws++;
        }
        else
        {
            Type type = command.GetType();
            _profByType[type] = _profByType.GetValueOrDefault(type) + dt;
        }
        // the first frames compile shaders and pipelines: the steady state is measured after them
        if (command is PresentCommand)
        {
            _profThreadCpuAtPresent = ThreadCpu();
        }

        if (command is PresentCommand && _workFrames == s_profWarmup)
        {
            _profThreadCpuStart = _profThreadCpuAtPresent;
            _profCpu = 0;
            _profAlloc = _profDrawAlloc = 0;
            _profExecTicks = _profDrawTicks = 0;
            _profDraws = 0;
            Array.Clear(_profTicks);
            Array.Clear(_profPhaseAlloc);
            Array.Clear(_profUnits);
            _profByType.Clear();
            _profQueueSubmitTicks = _profQueuePresentTicks = 0;
        }
    }

    /// <summary>The worker thread's own CPU spent in Execute since the warmup (<see cref="ThreadCpu"/> units): unlike the
    /// Execute ticks it leaves out the time the thread was preempted (a busy desktop) and the blocking waits.</summary>
    private long _profCpu;
    /// <summary>The worker thread's whole CPU (<see cref="ThreadCpu"/>) at the warmup's present and at the last present:
    /// their difference less <see cref="_profCpu"/> is the CPU it spent outside Execute (its wait loop, flips, prefetch,
    /// kicks, the texture cache's background work run on it), ~6 ms a frame on the phone with no owner in the line.</summary>
    private long _profThreadCpuStart, _profThreadCpuAtPresent;

    /// <summary>The worker's CPU outside Execute since the warmup, in <see cref="ThreadCpu"/> units (never negative).</summary>
    internal static long CpuOutsideExecute(long threadCpuStart, long threadCpuNow, long cpuInExecute) => Math.Max(0, threadCpuNow - threadCpuStart - cpuInExecute);
    /// <summary>Draw commands executed since the warmup (the base of the PERF worker draw body line).</summary>
    private long _profDraws;

    /// <summary>Managed bytes the worker allocated in Execute since the warmup, all commands and draws only.</summary>
    private long _profAlloc, _profDrawAlloc;

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern nint GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32")]
    private static extern int QueryThreadCycleTime(nint thread, out ulong cycles);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clock, out TimeSpec time);

    private struct TimeSpec
    {
        public nint Seconds;
        public nint Nanoseconds;
    }

    private static bool s_threadCpuMissing;

    /// <summary>The calling thread's own CPU so far: Windows CPU cycles (QueryThreadCycleTime: precise, unlike its 15.6 ms
    /// thread times), elsewhere ns (CLOCK_THREAD_CPUTIME_ID); 0 when neither is available.</summary>
    private static long ThreadCpu()
    {
        if (s_threadCpuMissing)
        {
            return 0;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) != 0 ? (long)cycles : 0;
            }

            int clock = OperatingSystem.IsMacOS() || OperatingSystem.IsIOS() ? 16 : 3;
            return ClockGetTime(clock, out TimeSpec time) == 0 ? (long)time.Seconds * 1_000_000_000 + time.Nanoseconds : 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_threadCpuMissing = true;
            return 0;
        }
    }

    /// <summary>The sampled PERF worker draw body line for the frames since the previous report ("" when off).</summary>
    private string WorkerDrawSampleReport() => _drawSampler.Line(_workFrames, Stopwatch.Frequency) is { } line ? "\n" + line : "";

    private string WorkerProfReport()
    {
        if (!s_workerProf)
        {
            return "";
        }

        double f = Math.Max(1, _workFrames - s_profWarmup);
        long outside = CpuOutsideExecute(_profThreadCpuStart, _profThreadCpuAtPresent, _profCpu);
        string unit = OperatingSystem.IsWindows() ? "M cycles" : "ms";
        string cpu = $"{_profCpu / 1e6 / f:F3} {unit} in Execute, {outside / 1e6 / f:F3} {unit} outside it";
        var sb = new System.Text.StringBuilder($"\nPERF worker: {Ms(_profExecTicks) / f:F3} ms/frame in Execute without fence waits (after {s_profWarmup} frames), thread CPU {cpu}/frame, allocated {_profAlloc / 1024.0 / f:F1} KB/frame (draws {_profDrawAlloc / 1024.0 / f:F1}), draws {Ms(_profDrawTicks) / f:F3} (");
        for (int i = 0; i < (int)ProfPhase.Record + 1; i++)
        {
            sb.Append($"{(i > 0 ? " " : "")}{(ProfPhase)i} {Ms(_profTicks[i]) / f:F3}");
        }

        sb.Append("); other commands:");
        foreach ((Type? t, long ticks) in _profByType.OrderByDescending(kv => kv.Value))
        {
            sb.Append($" {t.Name.Replace("Command", "")} {Ms(ticks) / f:F3}");
        }

        sb.Append("; sub-phases:");
        for (int i = (int)ProfPhase.Record + 1; i < (int)ProfPhase.Count; i++)
        {
            sb.Append($" {(ProfPhase)i} {Ms(_profTicks[i]) / f:F3}");
        }

        sb.Append($" vkQueueSubmit {Ms(_profQueueSubmitTicks) / f:F3} vkQueuePresent {Ms(_profQueuePresentTicks) / f:F3}");
        sb.Append("; KB allocated/frame by phase:");
        for (int i = 0; i < (int)ProfPhase.Count; i++)
        {
            if (_profPhaseAlloc[i] / f >= 102.4)
            {
                sb.Append($" {(ProfPhase)i} {_profPhaseAlloc[i] / 1024.0 / f:F1}");
            }
        }

        sb.Append($"; units/frame mem {_profUnits[0] / f:F0} rt {_profUnits[1] / f:F0} other {_profUnits[2] / f:F0} memo {_profUnits[3] / f:F0}");
        sb.Append('\n').Append(WorkerDrawBodyLine(_profTicks, _profDraws, _profDrawTicks, f, Stopwatch.Frequency));
        return sb.ToString();
    }

    /// <summary>
    /// PERF worker draw body: the GPU worker's time per executed draw, split into the steps a draw takes there (us per
    /// draw, the same draws for every step): indices (lowest/highest index scan + index upload), textures (resolving the
    /// units: lookups, dirty checks, hashes, uploads, samplers), descriptors (texture set allocation/writes and their
    /// binds), pipeline (shader and pipeline lookup + bind), recording/driver (render pass begin, buffer binds, dynamic
    /// state, the draw call), uniforms, geometry (vertex stream uploads); other is the draw time no step covers.
    /// The base is the draws themselves, not the presented frames (draws per frame shown next to it). Pure (tested).
    /// </summary>
    internal static string WorkerDrawBodyLine(ReadOnlySpan<long> phaseTicks, long draws, long drawTicks, double frames, long ticksPerSecond)
    {
        if (draws <= 0 || phaseTicks.Length < (int)ProfPhase.Count)
        {
            return "PERF worker draw body: no draws measured";
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"PERF worker draw body ({draws / Math.Max(1, frames):F0} draws/frame, us per draw): {DrawBodySteps(phaseTicks, draws, drawTicks, ticksPerSecond)}");
    }

    /// <summary>The steps of <see cref="WorkerDrawBodyLine"/> in us per draw of <paramref name="draws"/> ("total ...; indices
    /// ..., other ..."), shared with the sampled line of every build (<see cref="WorkerDrawSampler"/>). Pure.</summary>
    internal static string DrawBodySteps(ReadOnlySpan<long> phaseTicks, long draws, long drawTicks, long ticksPerSecond)
    {
        double usPerTick = 1e6 / ticksPerSecond;
        double PerDraw(long ticks)
        {
            return ticks * usPerTick / draws;
        }

        long indices = phaseTicks[(int)ProfPhase.GeoMinMax] + phaseTicks[(int)ProfPhase.GeoIndex];
        long textures = phaseTicks[(int)ProfPhase.Texture] + phaseTicks[(int)ProfPhase.TexPre] + phaseTicks[(int)ProfPhase.TexHit]
            + phaseTicks[(int)ProfPhase.TexResolve] + phaseTicks[(int)ProfPhase.TexUnitMem] + phaseTicks[(int)ProfPhase.TexUnitRt]
            + phaseTicks[(int)ProfPhase.TexUnitOther] + phaseTicks[(int)ProfPhase.TexSampler] + phaseTicks[(int)ProfPhase.TexUnitMemo]
            + phaseTicks[(int)ProfPhase.TexMemLookup] + phaseTicks[(int)ProfPhase.TexMemCheck] + phaseTicks[(int)ProfPhase.TexMemHash]
            + phaseTicks[(int)ProfPhase.TexMemUpload];
        long descriptors = phaseTicks[(int)ProfPhase.TexSets] + phaseTicks[(int)ProfPhase.TexAlloc] + phaseTicks[(int)ProfPhase.RecSets];
        long pipeline = phaseTicks[(int)ProfPhase.Shader] + phaseTicks[(int)ProfPhase.Pipeline] + phaseTicks[(int)ProfPhase.RecPipeline];
        long recording = phaseTicks[(int)ProfPhase.Begin] + phaseTicks[(int)ProfPhase.Record] + phaseTicks[(int)ProfPhase.RecBuffers]
            + phaseTicks[(int)ProfPhase.RecDynamic] + phaseTicks[(int)ProfPhase.RecDraw];
        long uniforms = phaseTicks[(int)ProfPhase.Uniform];
        long geometry = phaseTicks[(int)ProfPhase.Geometry] + phaseTicks[(int)ProfPhase.GeoStreams];
        long other = Math.Max(0, drawTicks - indices - textures - descriptors - pipeline - recording - uniforms - geometry);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"total {PerDraw(drawTicks):F2}; indices {PerDraw(indices):F2}, textures {PerDraw(textures):F2} (hash {PerDraw(phaseTicks[(int)ProfPhase.TexMemHash]):F2}, dirty check {PerDraw(phaseTicks[(int)ProfPhase.TexMemCheck]):F2}), descriptors {PerDraw(descriptors):F2}, pipeline {PerDraw(pipeline):F2}, recording/driver {PerDraw(recording):F2}, uniforms {PerDraw(uniforms):F2}, geometry {PerDraw(geometry):F2}, other {PerDraw(other):F2}");
    }
}
