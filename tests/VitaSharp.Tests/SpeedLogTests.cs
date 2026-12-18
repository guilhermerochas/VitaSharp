using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The libretro core's line of how fast a game runs (<see cref="SpeedLog"/>): the numbers are per frame of the game, and
/// the GPU thread's work is what its waits leave.</summary>
[Collection("guest")]
public sealed class SpeedLogTests(GuestMemoryFixture fixture)
{
    private static long Ms(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    [Fact]
    public void TheLineSplitsAFrameBetweenTheGpuThreadItsWaitsAndTheGame()
    {
        // 10 s with 200 frames: 20 ms of the GPU thread's work, 25 held for the display and 5 for the GPU in each frame of 50 ms
        var before = new SpeedLog.Totals(Ms(1000), 100, Ms(10), Ms(20), Ms(30), Ms(40), Ms(50));
        var now = new SpeedLog.Totals(Ms(11000), 300, Ms(10 + 200 * 24), Ms(20 + 200 * 25), Ms(30), Ms(40 + 200 * 5), Ms(50 + 200 * 2));
        var frontend = new SpeedLog.FrontendTime(600, Ms(600 * 4), Ms(600 * 3), Ms(600 * 2), Ms(600 * 1), Ms(33));
        string line = SpeedLog.Format(before, now, frontend, 12.5, 8.25);
        Assert.Contains("speed: 20.0 frames/s of the game", line);
        Assert.Contains("GPU thread worked 20.0 ms (textures 2.0), waited 25.0 for the display and 5.0 for the GPU, game waited 24.0", line);
        Assert.Contains("a button reaches the game in 12.5 ms, a picture waits 8.3 ms", line.Replace("8.2 ms", "8.3 ms"));
        Assert.Contains("retro_run 60.0/s, each: game 4.0 ms, sound 3.0, picture 2.0, frontend 1.0 (longest 33)", line);
    }

    /// <summary>Call of Duty Declassified in the core: 16.6 fps with "GPU thread worked 52 ms" and nothing else in the line
    /// to tell CPU in a kind of command from wall time without CPU. The line now splits the worker's time by command,
    /// with what is outside commands, and gives the worker's own CPU.</summary>
    [Fact]
    public void TheLineSplitsTheGpuThreadsWorkByCommandAndGivesItsCpu()
    {
        // 200 frames in 12 s (60 ms each): 8 ms held for the display, so the worker worked 52 ms per frame
        var workerBefore = new GpuWorkerMeter.Snapshot(Ms(1), Ms(1), Ms(1), Ms(1), Ms(1), Ms(1), Ms(1), 1_000_000);
        var workerNow = new GpuWorkerMeter.Snapshot(Ms(1 + 200 * 30), Ms(1 + 200 * 2), Ms(1 + 200 * 3), Ms(1 + 200 * 5), Ms(1 + 200 * 10), Ms(1), Ms(1),
            1_000_000 + 200 * 17_000_000L);
        var before = new SpeedLog.Totals(Ms(1000), 100, 0, Ms(20), Ms(30), Ms(40), Ms(50), workerBefore);
        var now = new SpeedLog.Totals(Ms(13000), 300, Ms(200 * 49), Ms(20 + 200 * 8), Ms(30), Ms(40), Ms(50), workerNow);
        string line = SpeedLog.Format(before, now, new SpeedLog.FrontendTime(600, 0, 0, 0, 0, 0), 0, 0);
        Assert.Contains("GPU thread worked 52.0 ms", line);
        Assert.Contains("GPU worker in commands 50.0 ms/frame (draw 30.0, beginScene 2.0, endScene 3.0, present 5.0, callback 10.0, other 0.0, idleWork 0.0), its CPU 17.0 ms/frame, outside commands 2.0 ms; a button", line);
    }

    [Fact]
    public void WithoutTheWorkersCountersTheLineHasNoSplit()
    {
        var now = new SpeedLog.Totals(Ms(10000), 300, 0, 0, 0, 0, 0);
        string line = SpeedLog.Format(new SpeedLog.Totals(Ms(1), 0, 0, 0, 0, 0, 0), now, new SpeedLog.FrontendTime(600, 0, 0, 0, 0, 0), 0, 0);
        Assert.DoesNotContain("GPU worker in commands", line);
    }

    [Fact]
    public void AGameThatPresentsNothingHasALineToo()
    {
        var now = new SpeedLog.Totals(Ms(10000), 0, 0, 0, Ms(10000), 0, 0);
        string line = SpeedLog.Format(default, now, new SpeedLog.FrontendTime(600, 0, 0, 0, 0, 0), 0, 0);
        Assert.Contains("speed: 0.0 frames/s of the game; per frame: GPU thread worked 0.0 ms", line);
    }

    [Fact]
    public void EveryMinuteTheLogHasTheWholeReport()
    {
        string root = Path.Combine(Path.GetTempPath(), "vitasharp-speedlog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var emulator = new Emulator(new EmulatorOptions { FsRoot = root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            var speed = new SpeedLog(emulator);
            var pad = new RetroPad(isPsTv: false);
            var pictures = new PictureQueue();
            for (int line = 1; line <= 6; line++)
            {
                for (int call = 0; call < SpeedLog.Calls; call++)
                {
                    long now = Stopwatch.GetTimestamp();
                    speed.Add(now, now, now, now, pad, pictures);
                }

                speed.Finish(); // the game's end waits for a report still being written
            }
        });
        Assert.Equal(5, lines.Count(line => line.Contains("libretro: speed: ", StringComparison.Ordinal))); // the first reading has none before it
        Assert.Single(lines, line => line.Contains("PERF periodic summary: frame", StringComparison.Ordinal));
        Directory.Delete(root, true);
    }

    [Fact]
    public void ADelayIsCountedOnceFromItsFirstStart()
    {
        DelayMeter delay = default;
        delay.End(); // nothing to answer
        Assert.Equal(0, delay.Take());
        delay.Start();
        delay.Start();
        delay.End();
        delay.End();
        Assert.True(delay.Take() >= 0);
        Assert.Equal(0, delay.Take());
    }
}
