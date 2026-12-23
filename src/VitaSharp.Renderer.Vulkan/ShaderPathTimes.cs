using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>When a shader was translated (USSE to SPIR-V), in Stopwatch ticks; all zero for a module that came from the shader pack.</summary>
internal readonly record struct ShaderBuildTimes(long Start, long End);

/// <summary>
/// Where the time of a new shader goes: our translation or the driver (pipeline creation), for the session and
/// for the frames that stalled. The session's times are the <see cref="FrameLedger"/>'s since this renderer was made
/// (GPU thread and workers together, not counted again here). A stall only counts the part of the translation
/// that ran while the GPU thread waited, so the shares say what the frame would gain without each step; the
/// rest is the wait for a free worker, the shader pack and the built-in pipelines. The GPU thread calls everything but
/// <see cref="CountShader"/> and the descriptions.
/// </summary>
internal sealed class ShaderPathTimes(double stalledFrameMs)
{
    private readonly record struct Split(long Total, long Translate, long Driver)
    {
        public string Describe()
        {
            long rest = Math.Max(0, Total - Translate - Driver);
            return $"translate {Part(Translate)}, driver {Part(Driver)}, queue and other {Part(rest)}";
        }

        private string Part(long ticks) => string.Create(CultureInfo.InvariantCulture, $"{Ms(ticks):F1} ms ({(Total == 0 ? 0 : ticks * 100.0 / Total):F0}%)");
    }

    private readonly long _translateBefore = TranslateTicks();
    private readonly long _driverBefore = DriverTicks();
    private int _shaders;

    // each translation's time (p50, p90, worst), and the translations the GPU thread ran itself while the frame waited
    private readonly List<long> _translateTicks = [];
    private int _gpuThreadShaders;

    // the shaders with a module, and why the others have none
    private int _direct;
    private long _directTicks;
    private readonly ConcurrentDictionary<string, int> _refusals = new(StringComparer.Ordinal);

    // the current frame
    private int _frameShaders;
    private long _frameTranslate;
    private long _frameDriver;

    // the frames a new shader stalled for stalledFrameMs or more
    private int _stalledFrames;
    private Split _stalled;

    /// <summary>Shaders translated this session, on any thread.</summary>
    public int Shaders => Volatile.Read(ref _shaders);

    /// <summary>Frames a new shader stalled for the limit or more.</summary>
    public int StalledFrames => _stalledFrames;

    /// <summary>A shader was translated (any thread) in <paramref name="translateTicks"/>; <paramref name="gpuThread"/>: the GPU
    /// thread translated it itself, during the game, instead of a shader worker.</summary>
    public void CountShader(GeneratedShader shader, long translateTicks = 0, bool gpuThread = false)
    {
        Interlocked.Increment(ref _shaders);
        if (gpuThread)
        {
            Interlocked.Increment(ref _gpuThreadShaders);
        }

        // once per new shader, never per draw: the lock costs nothing next to the translation
        lock (_translateTicks)
        {
            _translateTicks.Add(translateTicks);
        }

        if (shader.Spirv != null)
        {
            Interlocked.Increment(ref _direct);
            Interlocked.Add(ref _directTicks, shader.SpirvTicks);
        }
        else
        {
            _refusals.AddOrUpdate(shader.NoModuleReason ?? "no reason given", 1, (_, count) => count + 1);
        }
    }

    /// <summary>How many shaders have the translator's module and how many have none, by reason.</summary>
    private string DescribePath()
    {
        KeyValuePair<string, int>[] reasons = [.. _refusals.OrderByDescending(reason => reason.Value).ThenBy(reason => reason.Key, StringComparer.Ordinal)];
        string refused = reasons.Length == 0 ? "" : ": " + string.Join(", ", reasons.Select(reason => $"{reason.Key} {reason.Value}"));
        double emit = Ms(Interlocked.Read(ref _directTicks));
        return string.Create(CultureInfo.InvariantCulture,
            $"direct ({_direct} direct, {reasons.Sum(reason => reason.Value)} not translated{refused}), direct emit {emit:F2} ms ({emit / Math.Max(1, _direct):F2}/shader, in translate)");
    }

    /// <summary>The GPU thread waited for a shader (or built it itself) from <paramref name="waitStart"/> to
    /// <paramref name="waitEnd"/>.</summary>
    public void WaitedForShader(in ShaderBuildTimes built, long waitStart, long waitEnd)
    {
        if (built.End <= waitStart)
        {
            return; // from the shader pack, or ready before the wait
        }

        _frameShaders++;
        _frameTranslate += Overlap(built.Start, built.End, waitStart, waitEnd);
    }

    /// <summary>The GPU thread created a pipeline, or waited for the worker creating it.</summary>
    public void WaitedForDriver(long ticks) => _frameDriver += ticks;

    /// <summary>The frame's stall by step, for its log line (before <see cref="EndFrame"/>).</summary>
    public string DescribeFrame(long stallTicks) =>
        $"new shaders {_frameShaders}, {new Split(stallTicks, _frameTranslate, _frameDriver).Describe()}";

    /// <summary>The frame ended after <paramref name="stallTicks"/> of shader and pipeline work on the GPU thread.</summary>
    public void EndFrame(long stallTicks)
    {
        if (_frameShaders > 0 && Ms(stallTicks) >= stalledFrameMs)
        {
            _stalledFrames++;
            _stalled = new Split(_stalled.Total + stallTicks, _stalled.Translate + _frameTranslate, _stalled.Driver + _frameDriver);
        }

        _frameShaders = 0;
        _frameTranslate = 0;
        _frameDriver = 0;
    }

    /// <summary>The session line's and the F8 renderer description's text.</summary>
    public string Describe()
    {
        int shaders = Shaders;
        double translate = Ms(TranslateTicks() - _translateBefore);
        double driver = Ms(DriverTicks() - _driverBefore);
        int each = Math.Max(1, shaders);
        string session = string.Create(CultureInfo.InvariantCulture,
            $"shader path: {DescribePath()}; translate {translate:F2} ms ({translate / each:F2}/shader), {shaders} shaders, driver pipelines {driver:F1} ms (all threads)"
            + $"; {DescribeEachTranslation()}");
        string stalls = string.Create(CultureInfo.InvariantCulture, $"; frames stalled >= {stalledFrameMs} ms by a new shader: {_stalledFrames}");
        return _stalledFrames == 0 ? session + stalls : session + stalls + string.Create(CultureInfo.InvariantCulture, $", {Ms(_stalled.Total):F0} ms: ") + _stalled.Describe();
    }

    /// <summary>The translator's time per shader (nearest-rank p50 and p90, and the worst) and where the translations ran:
    /// one translated on the GPU thread held its frame (the stutter of translating during play).</summary>
    private string DescribeEachTranslation()
    {
        long[] sorted;
        lock (_translateTicks)
        {
            sorted = [.. _translateTicks];
        }

        Array.Sort(sorted);
        int gpuThread = Volatile.Read(ref _gpuThreadShaders);
        return string.Create(CultureInfo.InvariantCulture,
            $"translator per shader p50 {Ms(Rank(sorted, 50)):F2} ms, p90 {Ms(Rank(sorted, 90)):F2} ms, worst {Ms(Rank(sorted, 100)):F2} ms; {gpuThread} translated on the GPU thread, {sorted.Length - gpuThread} by the shader workers");
    }

    private static long Rank(long[] sorted, int percent) => sorted.Length == 0 ? 0 : sorted[Math.Max(0, ((sorted.Length * percent) + 99) / 100 - 1)];

    private static long Overlap(long start, long end, long waitStart, long waitEnd) => Math.Max(0, Math.Min(end, waitEnd) - Math.Max(start, waitStart));

    private static long TranslateTicks() => FrameLedger.Total(FrameLedger.Cat.ShaderTranslate) + FrameLedger.Total(FrameLedger.Cat.BgShaderTranslate);

    private static long DriverTicks() => FrameLedger.Total(FrameLedger.Cat.PipelineCreate) + FrameLedger.Total(FrameLedger.Cat.BgPipeline);

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
