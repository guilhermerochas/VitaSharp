using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// sceGxmBeginScene into a colour buffer the display still shows holds the GPU worker until the flip away from it
/// (the scene's fragment sync object). A steady stream of held scenes allocates nothing on the guest thread: the wait
/// (its hold, its callback command and their delegates) is reused once the worker passed it. Each held scene made a
/// new hold, a new command and two closures, and even a scene that was not held paid the closure's class, which C#
/// allocates at the method's entry (God of War, 29/11/2026). A reused hold keeps the generation of each use, so a
/// scene queued behind an earlier use still sees that use passed.
/// </summary>
[Collection("guest")]
public sealed class DisplayReleaseAllocationTests(GuestMemoryFixture fixture)
{
    private const int WarmScenes = 8, MeasuredScenes = 50;

    private static (Gxm Gxm, uint Sync, GxmSyncObject SyncObject) Setup(HleHarness h)
    {
        Gxm gxm = h.Module<Gxm>();
        uint parameters = h.Alloc(0x14), handleOut = h.Word(0);
        GuestMemory.W32(parameters + 4, 2);
        Assert.Equal(0, Call(gxm, "sceGxmInitialize", parameters));
        Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(handleOut)));
        uint sync = GuestMemory.R32(handleOut);
        return (gxm, sync, gxm.SyncObjectForTests(sync)!);
    }

    /// <summary>One held scene's wait: the buffer is queued for display, the hold is submitted (measured), then the
    /// display releases the buffer and the worker passes the hold.</summary>
    private static long HeldScene(HleHarness h, Gxm gxm, uint sync, GxmSyncObject syncObject, out DisplayHold hold, out int generation)
    {
        lock (syncObject)
        {
            syncObject.Queued++;
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        DisplayHold? submitted = gxm.WaitForDisplayRelease(sync);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotNull(submitted);
        hold = submitted;
        generation = hold.Generation;
        lock (syncObject)
        {
            syncObject.Released = syncObject.Queued;
            Monitor.PulseAll(syncObject);
        }

        h.Emu.Gpu.WaitIdle();
        Assert.True(hold.Done, "the worker did not pass the hold");
        return allocated;
    }

    [Fact]
    public void HeldScenesReuseTheirDisplayWait()
    {
        using var h = new HleHarness(fixture, "display-release-alloc");
        (Gxm gxm, uint sync, GxmSyncObject syncObject) = Setup(h);
        for (int i = 0; i < WarmScenes; i++)
        {
            HeldScene(h, gxm, sync, syncObject, out _, out _);
        }

        long allocated = 0, made = Gxm.DisplayWaitsMade;
        for (int i = 0; i < MeasuredScenes; i++)
        {
            allocated += HeldScene(h, gxm, sync, syncObject, out _, out _);
        }

        Assert.True(allocated == 0, $"{MeasuredScenes} held scenes allocated {allocated} bytes waiting for the display");
        Assert.Equal(made, Gxm.DisplayWaitsMade); // the PERF held scenes line's count
        Call(gxm, "sceGxmTerminate");
    }

    [Fact]
    public void AScenePastItsDisplayAllocatesNothing()
    {
        using var h = new HleHarness(fixture, "display-release-alloc");
        (Gxm gxm, uint sync, _) = Setup(h);
        gxm.WaitForDisplayRelease(sync); // nothing queued: no hold
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < MeasuredScenes; i++)
        {
            Assert.Null(gxm.WaitForDisplayRelease(sync));
            Assert.Null(gxm.WaitForDisplayRelease(0));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated == 0, $"{MeasuredScenes} scenes that were not held allocated {allocated} bytes");
        Call(gxm, "sceGxmTerminate");
    }

    /// <summary>The contract the reuse must keep: a hold passed in one use stays passed for whoever kept that use (a
    /// scene gate queued behind it), also while the same object holds a later scene that the worker has not passed.</summary>
    [Fact]
    public void AReusedHoldKeepsEarlierUsesPassed()
    {
        using var h = new HleHarness(fixture, "display-release-alloc");
        (Gxm gxm, uint sync, GxmSyncObject syncObject) = Setup(h);
        HeldScene(h, gxm, sync, syncObject, out DisplayHold first, out int firstUse);
        lock (syncObject)
        {
            syncObject.Queued++;
        }

        // the display keeps the buffer: the worker waits in this use (up to its 250 ms limit, the test releases first)
        DisplayHold second = gxm.WaitForDisplayRelease(sync)!;
        Assert.Same(first, second); // the passed wait is reused
        Assert.True(second.Passed(firstUse), "the earlier use must stay passed");
        Assert.NotEqual(firstUse, second.Generation);
        lock (syncObject)
        {
            syncObject.Released = syncObject.Queued;
            Monitor.PulseAll(syncObject);
        }

        h.Emu.Gpu.WaitIdle();
        Assert.True(second.Passed(second.Generation));
        Call(gxm, "sceGxmTerminate");
    }
}
