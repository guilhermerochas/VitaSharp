using System.Diagnostics;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The split of a stalled frame between our translation and the driver (<see cref="ShaderPathTimes"/>): only
/// what ran while the GPU thread waited counts. The times are given in ticks, not measured: nothing depends on the host
/// clock.
/// </summary>
public sealed class ShaderPathTimesTests
{
    private static long Ticks(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000.0);

    private static ShaderBuildTimes Built(double start, double end) => new(Ticks(start), Ticks(end));

    [Fact]
    public void AStallIsSplitByTheStepsThatRanDuringTheWait()
    {
        var times = new ShaderPathTimes(16.7);
        // the wait starts at 1000 ms; the worker picks the job up 10 ms later, translates for 30 ms
        times.WaitedForShader(Built(1010, 1040), Ticks(1000), Ticks(1040));
        times.WaitedForDriver(Ticks(60));

        Assert.Equal("new shaders 1, translate 30.0 ms (30%), driver 60.0 ms (60%), queue and other 10.0 ms (10%)", times.DescribeFrame(Ticks(100)));
        times.EndFrame(Ticks(100));
        Assert.EndsWith("; frames stalled >= 16.7 ms by a new shader: 1, 100 ms: translate 30.0 ms (30%), driver 60.0 ms (60%), queue and other 10.0 ms (10%)", times.Describe());
    }

    [Fact]
    public void OnlyThePartOfTheTranslationInsideTheWaitCounts()
    {
        var times = new ShaderPathTimes(16.7);
        // partly translated before the draw needed it
        times.WaitedForShader(Built(980, 1020), Ticks(1000), Ticks(1020));

        Assert.StartsWith("new shaders 1, translate 20.0 ms (100%)", times.DescribeFrame(Ticks(20)));
    }

    [Fact]
    public void PackedOrReadyShadersAndShortStallsAreNotNewShaderStalls()
    {
        var times = new ShaderPathTimes(16.7);
        times.WaitedForShader(default, Ticks(1000), Ticks(1030)); // from the shader pack
        times.WaitedForShader(Built(900, 930), Ticks(1030), Ticks(1031)); // ready before the wait
        times.WaitedForDriver(Ticks(50));
        times.EndFrame(Ticks(81));
        times.WaitedForShader(Built(2000, 2005), Ticks(2000), Ticks(2005)); // new, but the frame is not lost
        times.EndFrame(Ticks(5));

        Assert.Equal(0, times.StalledFrames);
        Assert.EndsWith("by a new shader: 0", times.Describe());
    }

    [Fact]
    public void EachFrameStartsFromZeroAndTheSessionAddsThem()
    {
        var times = new ShaderPathTimes(16.7);
        times.WaitedForShader(Built(1000, 1030), Ticks(1000), Ticks(1030));
        times.EndFrame(Ticks(30));
        Assert.StartsWith("new shaders 0, translate 0.0 ms", times.DescribeFrame(Ticks(1)));
        times.WaitedForShader(Built(2000, 2070), Ticks(2000), Ticks(2070));
        times.EndFrame(Ticks(70));

        Assert.Equal(2, times.StalledFrames);
        Assert.EndsWith("by a new shader: 2, 100 ms: translate 100.0 ms (100%), driver 0.0 ms (0%), queue and other 0.0 ms (0%)", times.Describe());
    }

    /// <summary>The log's and the F8 description's line counts each shader once, under everything that leaves it without a module.</summary>
    [Fact]
    public void AShaderIsCountedUnderAllItsReasons()
    {
        var times = new ShaderPathTimes(16.7);
        times.CountShader(new GeneratedShader { IsVertex = false, Spirv = [] });
        times.CountShader(new GeneratedShader { IsVertex = false, NoModuleReason = "texture read" });
        times.CountShader(new GeneratedShader { IsVertex = false, NoModuleReason = "instruction VLDST + texture read" });
        times.CountShader(new GeneratedShader { IsVertex = false, NoModuleReason = "instruction VLDST + texture read" });

        Assert.StartsWith("shader path: direct (1 direct, 3 not translated: instruction VLDST + texture read 2, texture read 1), ", times.Describe());
    }

    /// <summary>The F8 description says how many shaders the GPU thread translated itself during the game (the frame waited
    /// for each one) and how long the slowest translation took, wherever it ran: an Android stutter from translating during
    /// play shows up here.</summary>
    [Fact]
    public void TheSlowestTranslationAndTheOnesOnTheGpuThreadAreDescribed()
    {
        var times = new ShaderPathTimes(16.7);
        times.CountShader(new GeneratedShader { IsVertex = false, Spirv = [] }, Ticks(2), gpuThread: false);
        times.CountShader(new GeneratedShader { IsVertex = true, Spirv = [] }, Ticks(7.5), gpuThread: true);
        times.CountShader(new GeneratedShader { IsVertex = false, Spirv = [] }, Ticks(1), gpuThread: true);

        Assert.Contains("; translator per shader p50 2.00 ms, p90 7.50 ms, worst 7.50 ms; 2 translated on the GPU thread, 1 by the shader workers;", times.Describe());
    }

    [Fact]
    public void ASessionWithoutTranslationsHasNoWorstOne()
    {
        var times = new ShaderPathTimes(16.7);

        Assert.Contains("; translator per shader p50 0.00 ms, p90 0.00 ms, worst 0.00 ms; 0 translated on the GPU thread, 0 by the shader workers;", times.Describe());
    }
}
