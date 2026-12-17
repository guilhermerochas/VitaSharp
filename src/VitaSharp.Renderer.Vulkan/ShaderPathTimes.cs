using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>When a shader was translated (USSE to GLSL) and compiled (shaderc, GLSL to SPIR-V), in Stopwatch ticks;
/// all zero for a module that came from the shader pack.</summary>
internal readonly record struct ShaderBuildTimes(long TranslateStart, long CompileStart, long CompileEnd);

/// <summary>
/// Where the time of a new shader goes: our translation, shaderc or the driver (pipeline creation), for the session and
/// for the frames that stalled. The session's times are the <see cref="FrameLedger"/>'s since this renderer was made
/// (GPU thread and workers together, not counted again here). A stall only counts the part of the translation and of
/// shaderc that ran while the GPU thread waited, so the shares say what the frame would gain without each step; the
/// rest is the wait for a free worker, the shader pack and the built-in pipelines. The GPU thread calls everything but
/// <see cref="CountShader"/> and the descriptions.
/// </summary>
internal sealed class ShaderPathTimes(double stalledFrameMs)
{
    private readonly record struct Split(long Total, long Translate, long Shaderc, long Driver)
    {
        public string Describe()
        {
            long rest = Math.Max(0, Total - Translate - Shaderc - Driver);
            return $"translate {Part(Translate)}, shaderc {Part(Shaderc)}, driver {Part(Driver)}, queue and other {Part(rest)}";
        }

        private string Part(long ticks) => string.Create(CultureInfo.InvariantCulture, $"{Ms(ticks):F1} ms ({(Total == 0 ? 0 : ticks * 100.0 / Total):F0}%)");
    }

    private readonly long _translateBefore = TranslateTicks();
    private readonly long _shadercBefore = ShadercTicks();
    private readonly long _driverBefore = DriverTicks();
    private int _shaders;

    // the current frame
    private int _frameShaders;
    private long _frameTranslate;
    private long _frameShaderc;
    private long _frameDriver;

    // the frames a new shader stalled for stalledFrameMs or more
    private int _stalledFrames;
    private Split _stalled;

    /// <summary>Shaders translated this session, on any thread.</summary>
    public int Shaders => Volatile.Read(ref _shaders);

    /// <summary>Frames a new shader stalled for the limit or more.</summary>
    public int StalledFrames => _stalledFrames;

    /// <summary>A shader was translated and compiled (any thread).</summary>
    public void CountShader() => Interlocked.Increment(ref _shaders);

    /// <summary>The GPU thread waited for a shader (or built it itself) from <paramref name="waitStart"/> to
    /// <paramref name="waitEnd"/>.</summary>
    public void WaitedForShader(in ShaderBuildTimes built, long waitStart, long waitEnd)
    {
        if (built.CompileEnd <= waitStart)
        {
            return; // from the shader pack, or ready before the wait
        }

        _frameShaders++;
        _frameTranslate += Overlap(built.TranslateStart, built.CompileStart, waitStart, waitEnd);
        _frameShaderc += Overlap(built.CompileStart, built.CompileEnd, waitStart, waitEnd);
    }

    /// <summary>The GPU thread created a pipeline, or waited for the worker creating it.</summary>
    public void WaitedForDriver(long ticks) => _frameDriver += ticks;

    /// <summary>The frame's stall by step, for its log line (before <see cref="EndFrame"/>).</summary>
    public string DescribeFrame(long stallTicks) =>
        $"new shaders {_frameShaders}, {new Split(stallTicks, _frameTranslate, _frameShaderc, _frameDriver).Describe()}";

    /// <summary>The frame ended after <paramref name="stallTicks"/> of shader and pipeline work on the GPU thread.</summary>
    public void EndFrame(long stallTicks)
    {
        if (_frameShaders > 0 && Ms(stallTicks) >= stalledFrameMs)
        {
            _stalledFrames++;
            _stalled = new Split(_stalled.Total + stallTicks, _stalled.Translate + _frameTranslate, _stalled.Shaderc + _frameShaderc, _stalled.Driver + _frameDriver);
        }

        _frameShaders = 0;
        _frameTranslate = 0;
        _frameShaderc = 0;
        _frameDriver = 0;
    }

    /// <summary>The session line's and the F8 renderer description's text.</summary>
    public string Describe()
    {
        int shaders = Shaders;
        double translate = Ms(TranslateTicks() - _translateBefore);
        double shaderc = Ms(ShadercTicks() - _shadercBefore);
        double driver = Ms(DriverTicks() - _driverBefore);
        int each = Math.Max(1, shaders);
        string session = string.Create(CultureInfo.InvariantCulture,
            $"shader path: glsl; translate {translate:F2} ms ({translate / each:F2}/shader), shaderc {shaderc:F2} ms ({shaderc / each:F2}/shader), {shaders} shaders, driver pipelines {driver:F1} ms (all threads)");
        string stalls = string.Create(CultureInfo.InvariantCulture, $"; frames stalled >= {stalledFrameMs} ms by a new shader: {_stalledFrames}");
        return _stalledFrames == 0 ? session + stalls : session + stalls + string.Create(CultureInfo.InvariantCulture, $", {Ms(_stalled.Total):F0} ms: ") + _stalled.Describe();
    }

    private static long Overlap(long start, long end, long waitStart, long waitEnd) => Math.Max(0, Math.Min(end, waitEnd) - Math.Max(start, waitStart));

    private static long TranslateTicks() => FrameLedger.Total(FrameLedger.Cat.ShaderTranslate) + FrameLedger.Total(FrameLedger.Cat.BgShaderTranslate);

    private static long ShadercTicks() => FrameLedger.Total(FrameLedger.Cat.ShaderCompile) + FrameLedger.Total(FrameLedger.Cat.BgShaderCompile);

    private static long DriverTicks() => FrameLedger.Total(FrameLedger.Cat.PipelineCreate) + FrameLedger.Total(FrameLedger.Cat.BgPipeline);

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
