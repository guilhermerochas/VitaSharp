using VitaSharp.Core.Gpu;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Tests;

/// <summary>
/// Two processes share the GPU (the shell's on-screen keyboard over an application): on the Vita each has its own GXM
/// context and the GPU interleaves their scenes, so one process keeping a scene open never holds back the other's
/// scenes. The PERF scenes per process line (F8 context.txt, periodic report) counts, per process, how long its scenes
/// stay open, how long its draws are held for their scene's end and what released them, and its waits for the GPU.
/// </summary>
[Collection("guest")]
public sealed class GpuSceneTimesTests(GuestMemoryFixture fixture)
{
    private sealed class NullBackend : IGpuBackend
    {
        public long PresentCount => 0;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Only a guard against a hang: the worker's own gate timeout is off, so nothing here depends on the host's
    /// clock.</summary>
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMinutes(2);

    private const int OverlayPid = 0x7E510001;
    private const int AppPid = 0x7E510002;
    private const int TimedOutPid = 0x7E510003;
    private const int AppScenes = 5;

    /// <summary>One scene of the current process: BeginScene, a draw whose uniforms are read at the scene's end, then the
    /// end (the guest ends the gate as sceGxmEndScene does) and a wait for the scene, as a frame's fence wait.</summary>
    private static void RunScene(GpuQueue queue)
    {
        queue.Submit(new BeginSceneCommand { Width = 960, Height = 544 });
        var gate = new SceneGate();
        queue.Submit(new DrawCommand { Gate = gate });
        gate.End();
        long end = queue.Submit(new EndSceneCommand());
        queue.WaitFor(end, GpuQueue.GuestWait.Finish);
    }

    [Fact]
    public async Task AProcessWithAnOpenSceneDoesNotHoldBackAnotherProcessesScenes()
    {
        _ = fixture;
        GpuQueue.ResetSceneTimes(OverlayPid);
        GpuQueue.ResetSceneTimes(AppPid);
        using var queue = new GpuQueue { SceneGateTimeoutMs = Timeout.Infinite, SharedByProcesses = true };
        queue.Backend = new NullBackend();

        // the overlay opens a scene and draws, then keeps it open (the shell waits for the vblank with its scene open)
        var overlayGate = new SceneGate();
        await Task.Run(() =>
        {
            using ProcessScope.PidScope scope = ProcessScope.Enter(OverlayPid);
            queue.Submit(new BeginSceneCommand { Width = 960, Height = 544 });
            queue.Submit(new DrawCommand { Gate = overlayGate });
        }).WaitAsync(s_hangGuard);

        // the application's scenes complete meanwhile: no wait for the overlay's scene, no gate timeout (it is off)
        await Task.Run(() =>
        {
            using ProcessScope.PidScope scope = ProcessScope.Enter(AppPid);
            for (int i = 0; i < AppScenes; i++)
            {
                RunScene(queue);
            }
        }).WaitAsync(s_hangGuard);

        Assert.False(overlayGate.Ended, "the overlay's held draw ran before its scene ended");
        GpuQueue.ProcessSceneTimes app = GpuQueue.SceneTimesOf(AppPid);
        Assert.Equal(AppScenes, Interlocked.Read(ref app.Scenes));
        Assert.Equal(AppScenes, Interlocked.Read(ref app.WorkerScenes));
        Assert.Equal(0, Interlocked.Read(ref app.GateTimeouts));
        Assert.Equal(AppScenes, Interlocked.Read(ref app.GpuWaits));

        // the overlay ends its scene: its held draw and end run, its lane is counted as held once, released by the end
        long overlayEnd = 0;
        await Task.Run(() =>
        {
            using ProcessScope.PidScope scope = ProcessScope.Enter(OverlayPid);
            overlayGate.End();
            overlayEnd = queue.Submit(new EndSceneCommand());
            queue.WaitFor(overlayEnd, GpuQueue.GuestWait.Finish);
        }).WaitAsync(s_hangGuard);

        GpuQueue.ProcessSceneTimes overlay = GpuQueue.SceneTimesOf(OverlayPid);
        Assert.Equal(1, Interlocked.Read(ref overlay.Scenes));
        Assert.Equal(1, Interlocked.Read(ref overlay.WorkerScenes));
        Assert.Equal(1, Interlocked.Read(ref overlay.HeldLanes));
        Assert.Equal(0, Interlocked.Read(ref overlay.GateTimeouts));
        Assert.Equal(0, Interlocked.Read(ref overlay.GateWaitedReleases));
        // the overlay's scene stayed open on the worker for the whole of the application's scenes
        Assert.True(Interlocked.Read(ref overlay.WorkerOpenTicks) >= Interlocked.Read(ref app.WorkerOpenTicks));

        GpuQueue.CountDisplayPending(AppPid, 2, 1);
        GpuQueue.CountDisplayPending(AppPid, 1, 1);
        string line = GpuQueue.SceneTimesReport(AppScenes, pid => pid == OverlayPid ? "SHELL" : pid == AppPid ? "APP" : null)!;
        Assert.StartsWith(GpuQueue.SceneTimesPrefix, line);
        Assert.Contains($"pid 0x{OverlayPid:X} SHELL: 1 scenes", line);
        Assert.Contains($"pid 0x{AppPid:X} APP: {AppScenes} scenes (1.00/frame)", line);
        Assert.Contains("(1 times, 0 released by the gate timeout, 0 by a guest wait)", line);
        Assert.Contains("at most 2 pending of 1;", line);
    }

    /// <summary>The worker's own fallback releasing a held draw is told apart from the guest's wait: a process whose
    /// scenes only close through the timeout shows it in the line.</summary>
    [Fact]
    public void AHeldDrawReleasedByTheTimeoutIsCountedForItsProcess()
    {
        _ = fixture;
        GpuQueue.ResetSceneTimes(TimedOutPid);
        using var queue = new GpuQueue { SceneGateTimeoutMs = 1, SharedByProcesses = true };
        queue.Backend = new NullBackend();
        var gate = new SceneGate();
        using (ProcessScope.Enter(TimedOutPid))
        {
            queue.Submit(new BeginSceneCommand { Width = 960, Height = 544 });
            queue.Submit(new DrawCommand { Gate = gate });
        }

        Assert.True(SpinWait.SpinUntil(() => gate.Ended, s_hangGuard), "the held draw never ran");
        Assert.True(SpinWait.SpinUntil(() => Interlocked.Read(ref GpuQueue.SceneTimesOf(TimedOutPid).HeldLanes) == 1, s_hangGuard), "the lane never drained");
        GpuQueue.ProcessSceneTimes times = GpuQueue.SceneTimesOf(TimedOutPid);
        Assert.Equal(1, Interlocked.Read(ref times.GateTimeouts));
        Assert.Equal(0, Interlocked.Read(ref times.GateWaitedReleases));
    }
}
