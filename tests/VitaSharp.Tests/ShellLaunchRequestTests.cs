using VitaSharp.Core;
using VitaSharp.Core.Kernel;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>Launch requests handed to the shell (sceAppMgrLaunchAppByName / ByUri from an application, and the host's
/// --launch-app / --launch-uri): the application's entry waits for the shell's second stage and the shell gets event 6;
/// the shell's system screen (lock screen) state and the shell-up signal the host waits for.</summary>
[Collection("guest")]
public sealed class ShellLaunchRequestTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-shell-launch-" + Guid.NewGuid().ToString("N"));
    private Emulator? _emu;

    private Emulator Emu()
    {
        if (_emu != null)
        {
            return _emu;
        }

        Directory.CreateDirectory(_root);
        return _emu = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
    }

    public void Dispose()
    {
        _emu?.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException) { }
    }

    private static (int Type, int W1, int W2) Event(byte[] e) =>
        (BitConverter.ToInt32(e, 0), BitConverter.ToInt32(e, 4), BitConverter.ToInt32(e, 8));

    /// <summary>The kernel's BGM routing: with no BGM priority the BGM goes to the process in front; a positive priority
    /// is a candidate only while the process is not suspended (FW 3.74 appmgr 0x81005EF8).</summary>
    [Fact]
    public void BgmGoesToTheProcessInFrontUnlessAnActiveOneHasAPriority()
    {
        Emulator emu = Emu();
        Assert.Same(emu, emu.Vita.BgmHolder(out int prio));
        Assert.Equal(VitaSystem.BgmNoPriority, prio);
        Assert.False(emu.Vita.BgmMuted(emu));
        emu.BgmPriority = 0x100;
        Assert.Same(emu, emu.Vita.BgmHolder(out prio));
        Assert.Equal(0x100, prio);
        emu.Suspended = true;
        emu.Vita.BgmHolder(out prio);
        Assert.Equal(VitaSystem.BgmNoPriority, prio); // a suspended application's priority does not count
        emu.Suspended = false;
        emu.BgmPriority = 0;
    }

    /// <summary>The BGM routing runs on every output of a BGM port (sceAudioOutOutput): it walks the processes without
    /// copying them, so a call allocates nothing.</summary>
    [Fact]
    public void BgmRoutingAllocatesNothingPerCall()
    {
        Emulator emu = Emu();
        Assert.False(emu.Vita.BgmMuted(emu));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            emu.Vita.BgmMuted(emu);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ByNameReservesTheApplicationAndPostsEvent6()
    {
        Emulator emu = Emu();
        while (emu.Vita.TakeShellEvent() != null)
        {
        }
        PendingLaunch pl = emu.Vita.RequestLaunchByName(emu, "NPXS10015", "dir", 0x20000, "param");
        Assert.Same(pl, emu.Vita.GetPendingLaunch(pl.App.Uid));
        Assert.Equal(("NPXS10015", "dir", 0x20000, "param"), (pl.TitleId, pl.Dir, pl.Flags, pl.Param));
        Assert.Equal((ShellEvents.LaunchRequest, pl.App.Uid, pl.App.Uid), Event(emu.Vita.TakeShellEvent()!));
        Assert.Same(pl, emu.Vita.TakePendingLaunch(pl.App.Uid));
        Assert.Null(emu.Vita.GetPendingLaunch(pl.App.Uid));
    }

    [Fact]
    public void ByUriIsARequestWithoutAnApplication()
    {
        Emulator emu = Emu();
        while (emu.Vita.TakeShellEvent() != null)
        {
        }
        PendingLaunch pl = emu.Vita.RequestLaunchByUri(emu, "psgm:play?titleid=NPXS10015", 0xFFFFF);
        Assert.Equal(("", "", 0xFFFFF | 0x100000, "psgm:play?titleid=NPXS10015"), (pl.TitleId, pl.Dir, pl.Flags, pl.Param));
        Assert.Equal((ShellEvents.LaunchRequest, pl.App.Uid, pl.App.Uid), Event(emu.Vita.TakeShellEvent()!));
    }

    [Fact]
    public void SystemImposeState2IsTheShellsSystemScreen()
    {
        Emulator emu = Emu();
        Assert.False(emu.Vita.ShellImposesSystemUi);
        lock (emu.Vita.AppMgrState)
        {
            BitConverter.TryWriteBytes(emu.Vita.AppMgrState.AsSpan(0x14), 1);
        }

        Assert.True(emu.Vita.ShellImposesSystemUi);
        lock (emu.Vita.AppMgrState)
        {
            BitConverter.TryWriteBytes(emu.Vita.AppMgrState.AsSpan(0x14), 0);
        }

        Assert.False(emu.Vita.ShellImposesSystemUi);
    }

    [Fact]
    public void ShellUpIsSetOnceTheShellStartsItsFirstService()
    {
        Emulator emu = Emu();
        Assert.False(emu.Vita.WaitShellUp(0));
        emu.Vita.MarkShellUp();
        Assert.True(emu.Vita.ShellUp);
        Assert.True(emu.Vita.WaitShellUp(0));
    }
}
