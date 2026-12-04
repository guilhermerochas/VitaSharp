using System.Diagnostics;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The frontend's menu opens while the GPU holds a scene for the display: the buffer it renders into leaves the
/// screen at a vblank that comes only once the frontend calls retro_run again.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    /// <summary>However long the menu is open, and however often, the scene waits: it never renders into the buffer on the
    /// screen.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public void ASceneHeldForTheDisplayWaitsForAsLongAsTheMenuIsOpen(bool threadsStop, int menus)
    {
        (GpuQueue gpu, SceneOrder order) = StartWithHeldScenes();
        int timeouts = Volatile.Read(ref Gxm.SyncTimeouts);
        for (int menu = 0; menu < menus; menu++)
        {
            uint frame = GuestMemory.R32(SyntheticTitle.FrameNumber);
            OpenMenu(order, threadsStop);
            Assert.True(timeouts == Volatile.Read(ref Gxm.SyncTimeouts), "the scene's time limit passed with the menu open");
            Assert.Empty(order.IntoTheScreen);
            // the last call's vblank may still release one buffer
            Assert.InRange(GuestMemory.R32(SyntheticTitle.FrameNumber), frame, frame + 1);
            Call("retro_run");
            WaitForAHeldScene(gpu);
        }

        RunHeldScenes(gpu, 5);
        Assert.Empty(order.IntoTheScreen);
        Assert.Equal(timeouts, Volatile.Read(ref Gxm.SyncTimeouts));
    }

    /// <summary>The player saves from the menu: the save lets the guest's time pass, and the display releases the
    /// buffer.</summary>
    [Fact]
    public void AStateIsSavedWithTheMenuOpenAndASceneHeld()
    {
        (_, SceneOrder order) = StartWithHeldScenes(timeLimit: false); // a save sleeps as long as the host likes
        using var state = new StateBuffer(StateSize());
        OpenMenu(order, threadsStop: true);
        Assert.True(state.Save(), string.Join('\n', s_log));
        Assert.Empty(order.IntoTheScreen);
        RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
        Assert.Empty(order.IntoTheScreen);
        Assert.True(state.Load(), string.Join('\n', s_log));
        RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 10);
    }

    /// <summary>The player closes the game from the menu.</summary>
    [Fact]
    public void AGameIsClosedWithTheMenuOpenAndASceneHeld()
    {
        (_, SceneOrder order) = StartWithHeldScenes();
        int timeouts = Volatile.Read(ref Gxm.SyncTimeouts);
        OpenMenu(order, threadsStop: true);
        Assert.True(timeouts == Volatile.Read(ref Gxm.SyncTimeouts), "the scene's time limit passed with the menu open");
        Call("retro_unload_game");
        Assert.False(EmulationPause.IsPaused);
        string eboot = InstallTitle();
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        RunUntil(SyntheticTitle.Idle);
    }

    /// <summary>A game with one buffer, which no flip ever releases: the time limit still lets its scenes run, before and
    /// after the menu, and it is saved from there.</summary>
    [Fact]
    public void AGameThatNeverReleasesItsBufferGoesOnAfterTheMenu()
    {
        string eboot = Path.Combine(SyntheticTitle.InstallScenes(Path.Combine(_root, "VitaSharp", "fs"), buffers: 1), "eboot.bin");
        using var state = new StateBuffer(StateSize());
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        GpuQueue gpu = VitaSharp.Libretro.RetroCore.Emulator!.Gpu;
        gpu.DisplayHoldTimeoutMs = 20;
        int timeouts = Volatile.Read(ref Gxm.SyncTimeouts);
        RunUntilFrame(5);
        WaitForPause();
        Assert.True(state.Save(), string.Join('\n', s_log));
        RunUntilFrame(GuestMemory.R32(SyntheticTitle.FrameNumber) + 5);
        Assert.InRange(Volatile.Read(ref Gxm.SyncTimeouts), timeouts + 5, int.MaxValue);
        Assert.Contains("ran out of time", gpu.DescribeWorkerWait(Stopwatch.GetTimestamp()), StringComparison.Ordinal);
    }

    /// <param name="timeLimit">false: only the display lets a held scene run</param>
    private (GpuQueue Gpu, SceneOrder Order) StartWithHeldScenes(bool timeLimit = true)
    {
        string eboot = Path.Combine(SyntheticTitle.InstallScenes(Path.Combine(_root, "VitaSharp", "fs")), "eboot.bin");
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        GpuQueue gpu = VitaSharp.Libretro.RetroCore.Emulator!.Gpu;
        int limit = gpu.DisplayHoldTimeoutMs;
        gpu.DisplayHoldTimeoutMs = int.MaxValue; // the game starts: no scene is held at every call yet
        RunUntilFrame(10);
        var order = new SceneOrder(gpu.Backend!);
        gpu.Backend = order;
        RunHeldScenes(gpu, 5);
        if (timeLimit)
        {
            gpu.DisplayHoldTimeoutMs = limit;
            RunHeldScenes(gpu, 5); // a wait keeps the limit it began with
        }

        return (gpu, order);
    }

    /// <summary>Runs as a frontend that waits for the game after each call: a scene is held for one or two periods of the
    /// guest's time, whatever the host does.</summary>
    private static void RunHeldScenes(GpuQueue gpu, int periods)
    {
        for (int i = 0; i < periods; i++)
        {
            Call("retro_run");
            WaitForAHeldScene(gpu);
        }
    }

    private static void WaitForAHeldScene(GpuQueue gpu)
    {
        Assert.True(SpinWait.SpinUntil(() => GuestClock.AtLimit && gpu.WaitsForDisplay, TimeSpan.FromMinutes(1)), gpu.DescribeWorkerWait(Stopwatch.GetTimestamp()));
    }

    /// <summary>The frontend calls no more, for as long as the GPU worker needs to look at its scene several times: a moment
    /// in which the clock alone stands, or until the guest's threads are stopped too.</summary>
    private static void OpenMenu(SceneOrder order, bool threadsStop)
    {
        if (threadsStop)
        {
            WaitForPause();
        }

        int looks = order.Looks;
        Assert.True(SpinWait.SpinUntil(() => order.Looks >= looks + (threadsStop ? 40 : 10), TimeSpan.FromMinutes(1)), "the GPU worker stopped looking");
    }
}
