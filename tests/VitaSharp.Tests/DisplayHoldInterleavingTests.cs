using System.Collections.Concurrent;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A scene into a colour buffer the display still shows waits for the flip away from it (the fragment sync object of
/// sceGxmBeginScene). On the Vita only that process's scene waits: the GPU goes on with the other processes' contexts.
/// The GPU worker waited itself, so with the shell's keyboard open over an application each one's frame waited for the
/// other's flip and both ran at 30 fps (Sign-In of the initial setup, 03/12/2026).
/// </summary>
[Collection("guest")]
public sealed class DisplayHoldInterleavingTests(GuestMemoryFixture fixture)
{
    private sealed class LogBackend : IGpuBackend
    {
        public readonly ConcurrentQueue<(int Pid, string Name)> Log = new();

        public long PresentCount => 0;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command) => Log.Enqueue((command.Pid, command.GetType().Name));

        public void Dispose()
        {
        }

        public string[] Of(int pid) => Log.Where(entry => entry.Pid == pid).Select(entry => entry.Name).ToArray();
    }

    /// <summary>Only a guard against a hang: the display's time limit is off in these tests.</summary>
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMinutes(2);

    private const int OverlayPid = 0x7E520001;
    private const int AppPid = 0x7E520002;
    private const int AppScenes = 5;

    private static (Gxm Gxm, uint Sync, GxmSyncObject SyncObject, LogBackend Backend) Setup(HleHarness h, int holdTimeoutMs)
    {
        Gxm gxm = h.Module<Gxm>();
        uint parameters = h.Alloc(0x14), handleOut = h.Word(0);
        GuestMemory.W32(parameters + 4, 2);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(handleOut)));
        uint sync = GuestMemory.R32(handleOut);
        var backend = new LogBackend();
        h.Emu.Gpu.Backend = backend;
        h.Emu.Gpu.SharedByProcesses = true;
        h.Emu.Gpu.DisplayHoldTimeoutMs = holdTimeoutMs;
        h.Emu.Running = true; // an ended session releases every scene at once
        GpuQueue.ResetSceneTimes(OverlayPid);
        GpuQueue.ResetSceneTimes(AppPid);
        return (gxm, sync, gxm.SyncObjectForTests(sync)!, backend);
    }

    /// <summary>The overlay's next frame: its buffer is still on screen, so the scene waits for the display.</summary>
    private static (DisplayHold Hold, long End) BeginHeldScene(GpuQueue gpu, Gxm gxm, uint sync, GxmSyncObject syncObject)
    {
        using ProcessScope.PidScope scope = ProcessScope.Enter(OverlayPid);
        lock (syncObject)
        {
            syncObject.Queued++;
        }

        DisplayHold hold = gxm.WaitForDisplayRelease(sync)!;
        gpu.Submit(new BeginSceneCommand { Width = 960, Height = 544 });
        return (hold, gpu.Submit(new EndSceneCommand()));
    }

    private static void RunAppScenes(GpuQueue gpu)
    {
        using ProcessScope.PidScope scope = ProcessScope.Enter(AppPid);
        for (int i = 0; i < AppScenes; i++)
        {
            gpu.Submit(new BeginSceneCommand { Width = 960, Height = 544 });
            gpu.WaitFor(gpu.Submit(new EndSceneCommand()), GpuQueue.GuestWait.Finish);
        }
    }

    private static void Release(GpuQueue gpu, GxmSyncObject syncObject)
    {
        lock (syncObject)
        {
            syncObject.Released = syncObject.Queued;
            Monitor.PulseAll(syncObject);
        }

        gpu.DisplayReleased();
    }

    [Fact]
    public async Task ASceneWaitingForTheDisplayDoesNotHoldBackAnotherProcess()
    {
        using var h = new HleHarness(fixture, "display-hold-interleave");
        (Gxm gxm, uint sync, GxmSyncObject syncObject, LogBackend backend) = Setup(h, int.MaxValue);
        GpuQueue gpu = h.Emu.Gpu;
        (DisplayHold hold, long end) = BeginHeldScene(gpu, gxm, sync, syncObject);
        try
        {
            await Task.Run(() => RunAppScenes(gpu)).WaitAsync(s_hangGuard);
            Assert.False(hold.Done, "the overlay's scene ran before the display released its buffer");
            Assert.Empty(backend.Of(OverlayPid));
        }
        finally
        {
            Release(gpu, syncObject);
        }

        await Task.Run(() => gpu.WaitFor(end)).WaitAsync(s_hangGuard);
        Assert.True(hold.Done);
        Assert.Equal([nameof(CallbackCommand), nameof(BeginSceneCommand), nameof(EndSceneCommand)], backend.Of(OverlayPid));
        Assert.Contains("scenes waited for the display", GpuQueue.SceneTimesReport(AppScenes)!);
        Assert.Equal(1, Interlocked.Read(ref GpuQueue.SceneTimesOf(OverlayPid).DisplayHolds));
        h.Emu.Running = false;
        Call(gxm, "sceGxmTerminate");
    }

    /// <summary>The flip that releases the buffer comes after the held scene in the process's command stream: it runs
    /// while the scene waits, once, or the scene and the flip would wait for each other.</summary>
    [Fact]
    public async Task TheFlipOfAProcessRunsWhileItsNextSceneWaits()
    {
        using var h = new HleHarness(fixture, "display-hold-interleave");
        (Gxm gxm, uint sync, GxmSyncObject syncObject, LogBackend backend) = Setup(h, int.MaxValue);
        GpuQueue gpu = h.Emu.Gpu;
        (DisplayHold hold, long end) = BeginHeldScene(gpu, gxm, sync, syncObject);
        try
        {
            using (ProcessScope.Enter(OverlayPid))
            {
                gpu.SubmitFlip(new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, default) });
            }

            Assert.True(SpinWait.SpinUntil(() => backend.Of(OverlayPid).Length == 1, s_hangGuard), "the flip waited behind the scene it releases");
            Assert.Equal([nameof(PresentCommand)], backend.Of(OverlayPid));
            Assert.False(hold.Done);
        }
        finally
        {
            Release(gpu, syncObject);
        }

        await Task.Run(() => gpu.WaitIdle()).WaitAsync(s_hangGuard);
        Assert.True(gpu.Completed >= end);
        Assert.Equal([nameof(PresentCommand), nameof(CallbackCommand), nameof(BeginSceneCommand), nameof(EndSceneCommand)], backend.Of(OverlayPid));
        h.Emu.Running = false;
        Call(gxm, "sceGxmTerminate");
    }

    /// <summary>A buffer that never leaves the screen does not hang its process: the scene runs after the time limit.</summary>
    [Fact]
    public async Task ABufferThatStaysOnScreenReleasesItsSceneAfterTheLimit()
    {
        using var h = new HleHarness(fixture, "display-hold-interleave");
        (Gxm gxm, uint sync, GxmSyncObject syncObject, LogBackend backend) = Setup(h, 1);
        int timeouts = Volatile.Read(ref Gxm.SyncTimeouts);
        (DisplayHold hold, long end) = BeginHeldScene(h.Emu.Gpu, gxm, sync, syncObject);
        await Task.Run(() => h.Emu.Gpu.WaitFor(end)).WaitAsync(s_hangGuard);
        Assert.True(hold.Done);
        Assert.Equal(timeouts + 1, Volatile.Read(ref Gxm.SyncTimeouts));
        Assert.Equal([nameof(CallbackCommand), nameof(BeginSceneCommand), nameof(EndSceneCommand)], backend.Of(OverlayPid));
        h.Emu.Running = false;
        Call(gxm, "sceGxmTerminate");
    }
}
