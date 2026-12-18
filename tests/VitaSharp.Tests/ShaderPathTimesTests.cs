using System.Diagnostics;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The split of a stalled frame between our translation, shaderc and the driver (<see cref="ShaderPathTimes"/>): only
/// what ran while the GPU thread waited counts. The times are given in ticks, not measured: nothing depends on the host
/// clock.
/// </summary>
public sealed class ShaderPathTimesTests
{
    private static long Ticks(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    private static ShaderBuildTimes Built(double translateStart, double compileStart, double compileEnd) =>
        new(Ticks(translateStart), Ticks(compileStart), Ticks(compileEnd));

    [Fact]
    public void AStallIsSplitByTheStepsThatRanDuringTheWait()
    {
        var times = new ShaderPathTimes(16.7);
        // the wait starts at 1000 ms; the worker picks the job up 10 ms later, translates 5 ms and compiles 25 ms
        times.WaitedForShader(Built(1010, 1015, 1040), Ticks(1000), Ticks(1040));
        times.WaitedForDriver(Ticks(60));

        Assert.Equal("new shaders 1, translate 5.0 ms (5%), shaderc 25.0 ms (25%), driver 60.0 ms (60%), queue and other 10.0 ms (10%)", times.DescribeFrame(Ticks(100)));
        times.EndFrame(Ticks(100));
        Assert.EndsWith("; frames stalled >= 16.7 ms by a new shader: 1, 100 ms: translate 5.0 ms (5%), shaderc 25.0 ms (25%), driver 60.0 ms (60%), queue and other 10.0 ms (10%)", times.Describe());
    }

    [Fact]
    public void OnlyThePartOfTheCompileInsideTheWaitCounts()
    {
        var times = new ShaderPathTimes(16.7);
        // translated and partly compiled before the draw needed it
        times.WaitedForShader(Built(980, 985, 1020), Ticks(1000), Ticks(1020));

        Assert.StartsWith("new shaders 1, translate 0.0 ms (0%), shaderc 20.0 ms (100%)", times.DescribeFrame(Ticks(20)));
    }

    [Fact]
    public void PackedOrReadyShadersAndShortStallsAreNotNewShaderStalls()
    {
        var times = new ShaderPathTimes(16.7);
        times.WaitedForShader(default, Ticks(1000), Ticks(1030)); // from the shader pack
        times.WaitedForShader(Built(900, 905, 930), Ticks(1030), Ticks(1031)); // ready before the wait
        times.WaitedForDriver(Ticks(50));
        times.EndFrame(Ticks(81));
        times.WaitedForShader(Built(2000, 2001, 2005), Ticks(2000), Ticks(2005)); // new, but the frame is not lost
        times.EndFrame(Ticks(5));

        Assert.Equal(0, times.StalledFrames);
        Assert.EndsWith("by a new shader: 0", times.Describe());
    }

    [Fact]
    public void EachFrameStartsFromZeroAndTheSessionAddsThem()
    {
        var times = new ShaderPathTimes(16.7);
        times.WaitedForShader(Built(1000, 1010, 1030), Ticks(1000), Ticks(1030));
        times.EndFrame(Ticks(30));
        Assert.StartsWith("new shaders 0, translate 0.0 ms", times.DescribeFrame(Ticks(1)));
        times.WaitedForShader(Built(2000, 2010, 2070), Ticks(2000), Ticks(2070));
        times.EndFrame(Ticks(70));

        Assert.Equal(2, times.StalledFrames);
        Assert.EndsWith("by a new shader: 2, 100 ms: translate 20.0 ms (20%), shaderc 80.0 ms (80%), driver 0.0 ms (0%), queue and other 0.0 ms (0%)", times.Describe());
    }

    /// <summary>The log's and the F8 description's line counts each shader once, under everything that keeps it GLSL.</summary>
    [Fact]
    public void AShaderIsCountedUnderAllItsReasons()
    {
        var times = new ShaderPathTimes(16.7);
        times.CountShader(new GeneratedShader { IsVertex = false, Glsl = "", Spirv = [] });
        times.CountShader(new GeneratedShader { IsVertex = false, Glsl = "", GlslReason = "texture read" });
        times.CountShader(new GeneratedShader { IsVertex = false, Glsl = "", GlslReason = "instruction VLDST + texture read" });
        times.CountShader(new GeneratedShader { IsVertex = false, Glsl = "", GlslReason = "instruction VLDST + texture read" });

        Assert.StartsWith("shader path: direct (1 direct, 3 by GLSL: instruction VLDST + texture read 2, texture read 1), ", times.Describe());
    }
}
