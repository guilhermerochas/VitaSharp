using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The GPU worker holds a draw of an open scene (its bound uniform buffers are read late) until the scene ends,
/// unless a guest waits for that draw.</summary>
[Collection("guest")]
public sealed class SceneGateTests(GuestMemoryFixture fixture)
{
    private sealed class CountingBackend : IGpuBackend
    {
        public int Draws;
        private int _looks;

        /// <summary>Times the worker had nothing to run, or looked whether a held draw may.</summary>
        public int Looks => Volatile.Read(ref _looks);

        public long PresentCount => 0;
        public int IdleWakeMs => 2;
        public void Idle() => Interlocked.Increment(ref _looks);
        public byte[]? ExportDumpState() => null;
        public void Execute(GpuCommand command)
        {
            if (command is DrawCommand)
            {
                Interlocked.Increment(ref Draws);
            }
        }
        public void Dispose()
        {
        }
    }

    /// <summary>Only a guard against a hang: what releases a draw is the scene's end or a guest's wait, never the
    /// host's clock (the worker's own timeout is off in these tests).</summary>
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMinutes(2);

    private const int GamePid = 0x7E530001;

    [Fact]
    public void DrawWaitsForItsSceneToEnd()
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = Timeout.Infinite };
        var backend = new CountingBackend();
        queue.Backend = backend;
        var gate = new SceneGate();
        long seq = queue.Submit(new DrawCommand { Gate = gate });
        Thread.Sleep(80); // gives a worker that would not wait the time to run the draw (only a false pass is possible)
        Assert.Equal(0, Volatile.Read(ref backend.Draws));
        Assert.True(queue.Completed < seq);
        gate.End();
        queue.WaitIdle();
        Assert.Equal(1, backend.Draws);
    }

    [Fact]
    public async Task GuestWaitingForTheDrawReleasesTheGate()
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = Timeout.Infinite };
        var backend = new CountingBackend();
        queue.Backend = backend;
        var gate = new SceneGate();
        long seq = queue.Submit(new DrawCommand { Gate = gate });
        // e.g. sceGxmFinish inside the scene: with no timeout, only the wait itself can let the draw run
        await Task.Run(() => queue.WaitFor(seq)).WaitAsync(s_hangGuard);
        Assert.Equal(1, backend.Draws);
        Assert.True(gate.Ended);
    }

    /// <summary>The worker's own fallback: a scene nobody ends nor waits for stops holding its draw after the timeout.</summary>
    [Fact]
    public void AnAbandonedSceneReleasesItsDrawAfterTheTimeout()
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = 1 };
        var backend = new CountingBackend();
        queue.Backend = backend;
        var gate = new SceneGate();
        queue.Submit(new DrawCommand { Gate = gate });
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref backend.Draws) == 1, s_hangGuard), "the held draw never ran");
        Assert.True(gate.Ended);
    }

    /// <summary>The game goes on and its scene never ends: the draw is held for the whole limit, no less.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAbandonedSceneHoldsItsDrawForTheWholeLimit(bool severalProcesses)
    {
        _ = fixture;
        using var queue = new GpuQueue { SharedByProcesses = severalProcesses };
        var backend = new CountingBackend();
        queue.Backend = backend;
        long start = Stopwatch.GetTimestamp();
        SceneGate gate = SubmitHeldDraw(queue);
        Assert.True(SpinWait.SpinUntil(() => gate.Ended, s_hangGuard), "the held draw never ran");
        Assert.InRange(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 250, double.MaxValue);
    }

    /// <summary>A game thread that waits for guest time inside its scene (a delay, another thread) ends the scene only once
    /// the clock goes on: the time the host has the game stopped, paused or in a libretro frontend's menu, is not in the
    /// limit.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void TheTimeTheGameIsStoppedDoesNotCount(bool severalProcesses, bool frontendMenu)
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = 1, SharedByProcesses = severalProcesses };
        var backend = new CountingBackend();
        queue.Backend = backend;
        SceneGate gate;
        StopTheClock(frontendMenu);
        try
        {
            gate = SubmitHeldDraw(queue);
            WaitForLooks(backend);
            Assert.False(gate.Ended, "the draw's uniform buffers were read before its scene ended");
            Assert.Equal(0, Volatile.Read(ref backend.Draws));
        }
        finally
        {
            LetTheClockGoOn(frontendMenu);
        }

        // the scene never ends: the limit passes now
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref backend.Draws) == 1, s_hangGuard), "the held draw never ran");
        Assert.True(gate.Ended);
    }

    /// <summary>The player pauses twice during one scene. (The clock stands between the pauses too, so the host's speed does
    /// not matter.)</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoPausesInOneSceneDoNotCount(bool severalProcesses)
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = 1, SharedByProcesses = severalProcesses };
        var backend = new CountingBackend();
        queue.Backend = backend;
        StopTheClock(frontendMenu: true);
        try
        {
            SceneGate gate = SubmitHeldDraw(queue);
            for (int pause = 0; pause < 2; pause++)
            {
                StopTheClock(frontendMenu: false);
                try
                {
                    WaitForLooks(backend);
                }
                finally
                {
                    LetTheClockGoOn(frontendMenu: false);
                }
            }

            Assert.False(gate.Ended, "the draw's uniform buffers were read before its scene ended");
            gate.End();
            queue.WaitIdle();
            Assert.Equal(1, backend.Draws);
        }
        finally
        {
            LetTheClockGoOn(frontendMenu: true);
        }
    }

    /// <summary>A save state waits for the GPU with the game stopped: the held draw runs.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASaveStateWaitsForTheGpuWithTheGamePaused(bool severalProcesses)
    {
        _ = fixture;
        using var queue = new GpuQueue { SceneGateTimeoutMs = Timeout.Infinite, SharedByProcesses = severalProcesses };
        var backend = new CountingBackend();
        queue.Backend = backend;
        StopTheClock(frontendMenu: false);
        try
        {
            SubmitHeldDraw(queue);
            await Task.Run(queue.WaitIdle).WaitAsync(s_hangGuard);
            Assert.Equal(1, backend.Draws);
        }
        finally
        {
            LetTheClockGoOn(frontendMenu: false);
        }
    }

    /// <summary>A GPU recording is ended with the game paused: its thread waits for the worker, not for a command, so the
    /// host's time counts.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGpuRecordingEndsWithTheGamePaused(bool severalProcesses)
    {
        _ = fixture;
        string path = Path.Combine(Path.GetTempPath(), $"vitasharp-scenegate-{Guid.NewGuid():N}.vsgd");
        using var queue = new GpuQueue { SceneGateTimeoutMs = 1, SharedByProcesses = severalProcesses };
        queue.Backend = new CountingBackend();
        GpuDumpRecorder recorder = GpuDumpRecorder.Start(new GpuDumpOptions { Path = path, Queue = queue })!;
        Assert.NotNull(recorder);
        StopTheClock(frontendMenu: false);
        try
        {
            queue.Submit(new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, default) });
            queue.WaitIdle(); // the recording began
            SubmitHeldDraw(queue);
            Assert.NotNull(await Task.Run(() => recorder.StopNow((int)s_hangGuard.TotalMilliseconds)));
        }
        finally
        {
            LetTheClockGoOn(frontendMenu: false);
            recorder.StopNow();
            File.Delete(path);
        }
    }

    /// <summary>The player closes the game while it is paused.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheEmulatorStopsWithTheGamePaused(bool severalProcesses)
    {
        _ = fixture;
        var queue = new GpuQueue { SceneGateTimeoutMs = 1, SharedByProcesses = severalProcesses };
        var backend = new CountingBackend();
        queue.Backend = backend;
        StopTheClock(frontendMenu: false);
        try
        {
            SubmitHeldDraw(queue);
            WaitForLooks(backend);
            await Task.Run(queue.Shutdown).WaitAsync(s_hangGuard);
        }
        finally
        {
            LetTheClockGoOn(frontendMenu: false);
            queue.Dispose();
        }
    }

    private static SceneGate SubmitHeldDraw(GpuQueue queue)
    {
        var gate = new SceneGate();
        using ProcessScope.PidScope scope = ProcessScope.Enter(GamePid);
        queue.Submit(new DrawCommand { Gate = gate });
        return gate;
    }

    /// <summary>The worker looks at the held draw several times, for longer than the tests' limit of 1 ms.</summary>
    private static void WaitForLooks(CountingBackend backend)
    {
        int looks = backend.Looks;
        Assert.True(SpinWait.SpinUntil(() => backend.Looks >= looks + 20, s_hangGuard), "the GPU worker stopped looking");
    }

    private static void StopTheClock(bool frontendMenu)
    {
        if (frontendMenu)
        {
            GuestClock.RunUntil(GuestClock.Ticks);
        }
        else
        {
            Assert.True(EmulationPause.Pause("test", @internal: true));
        }
    }

    private static void LetTheClockGoOn(bool frontendMenu)
    {
        if (frontendMenu)
        {
            GuestClock.RunFreely();
        }
        else
        {
            EmulationPause.Resume("test");
        }
    }
}
