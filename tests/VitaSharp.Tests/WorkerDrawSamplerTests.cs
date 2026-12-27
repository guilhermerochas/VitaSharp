using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The sampled PERF worker draw body (Renderer.Vulkan/WorkerDrawSampler): one executed draw in 17 timed by step, the
/// averages on the base of the timed draws, the draws per frame on the base of all of them, a window per report; off,
/// nothing is timed and there is no line. Known fake clock values, no renderer.
/// </summary>
public sealed class WorkerDrawSamplerTests
{
    private const long TicksPerSecond = 1_000_000; // one tick = 1 us

    /// <summary>A draw as the renderer runs it: the start, the phase marks' start 1 us later, indices 2 us, textures
    /// (hash) <paramref name="hashUs"/> us, the draw call 3 us, and 4 us after the last mark to the end.</summary>
    private static void Draw(WorkerDrawSampler sampler, ref long clock, long hashUs)
    {
        if (!sampler.BeginDraw())
        {
            return;
        }

        long start = clock;
        sampler.Restart(clock);
        clock += 1;
        sampler.Restart(clock);
        clock += 2;
        sampler.Mark(VulkanRenderer.ProfPhase.GeoIndex, clock);
        clock += hashUs;
        sampler.Mark(VulkanRenderer.ProfPhase.TexMemHash, clock);
        clock += 3;
        sampler.Mark(VulkanRenderer.ProfPhase.RecDraw, clock);
        clock += 4;
        sampler.EndDraw(clock - start);
    }

    [Fact]
    public void OneDrawIn17IsTimedAndTheAveragesAreTheTimedDraws()
    {
        var sampler = new WorkerDrawSampler(enabled: true);
        long clock = 1000;
        long[] hashes = [5, 15]; // the 17th and the 34th draws: 10 us of hash on average
        int timed = 0;
        for (int draw = 1; draw <= 34; draw++)
        {
            long hashUs = draw % WorkerDrawSampler.Sample == 0 ? hashes[timed++] : 1_000_000; // an untimed draw charges nothing
            Draw(sampler, ref clock, hashUs);
        }

        string? line = sampler.Line(frames: 2, TicksPerSecond);

        // total 1 + 2 + 10 + 3 + 4 = 20 us; 17 draws/frame x 20 us = 0.340 ms/frame; 6 clock reads per timed draw (2 starts, 3 marks, the end)
        Assert.Equal(2, timed);
        Assert.Equal("PERF worker draw body (GPU worker, last 2 frames, timed 1 in 17, 17 draws/frame, us per draw): total 20.00; "
            + "indices 2.00, textures 10.00 (hash 10.00, dirty check 0.00), descriptors 0.00, pipeline 0.00, recording/driver 3.00, "
            + "uniforms 0.00, geometry 0.00, other 5.00; = 0.340 ms/frame; 6.0 clock reads per timed draw", line);
    }

    [Fact]
    public void EachReportCoversTheFramesSinceThePreviousOne()
    {
        var sampler = new WorkerDrawSampler(enabled: true);
        long clock = 0;
        for (int draw = 0; draw < 17; draw++)
        {
            Draw(sampler, ref clock, 30);
        }

        Assert.Contains("total 40.00", sampler.Line(frames: 1, TicksPerSecond));
        for (int draw = 0; draw < 34; draw++)
        {
            Draw(sampler, ref clock, 6);
        }

        Assert.StartsWith("PERF worker draw body (GPU worker, last 3 frames, timed 1 in 17, 11 draws/frame, us per draw): total 16.00; indices 2.00, textures 6.00",
            sampler.Line(frames: 4, TicksPerSecond));
        Assert.Equal("PERF worker draw body (GPU worker, last 0 frames, timed 1 in 17, 0 draws/frame): none timed", sampler.Line(frames: 4, TicksPerSecond));
    }

    [Fact]
    public void OffTimesNoDrawAndHasNoLine()
    {
        var sampler = new WorkerDrawSampler(enabled: false);
        for (int draw = 0; draw < 100; draw++)
        {
            Assert.False(sampler.BeginDraw());
        }

        Assert.Null(sampler.Line(frames: 10, TicksPerSecond));
    }

    [Fact]
    public void TheSwitchIsInEnvVars()
    {
        Assert.Equal("VITASHARP_WORKER_DRAW_BODY", VitaSharp.Core.Util.EnvVars.WorkerDrawBody);
    }
}
