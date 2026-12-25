using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>sceAppMgrSuspendUntilActivated and sceAppMgrEnableCoredumpForTest as the SceAppMgr module of FW 3.74
/// answers them (who may call, what happens to the caller's application).</summary>
[Collection("guest")]
public sealed class AppMgrSuspendTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int NotSystemProgram = unchecked((int)0x8080201F);
    private const ulong GameAuthorityId = 0x210000101CC404D8UL;

    private readonly HleHarness _harness = new(fixture, "appmgr-suspend");
    private Emulator? _other;

    public void Dispose()
    {
        _other?.Dispose();
        _harness.Dispose();
    }

    private void RunAsSystemProgram()
    {
        byte[] capability = new byte[ProgramAccess.CapabilitySize];
        capability[0] = 0x40;
        _harness.Emu.Access = new ProgramAccess(0x2800000000000025UL, capability, false);
        Assert.True(_harness.Emu.Access.IsSystemProgram);
    }

    private void RunAsGame()
    {
        _harness.Emu.Access = new ProgramAccess(GameAuthorityId, new byte[ProgramAccess.CapabilitySize], false);
        Assert.False(_harness.Emu.Access.IsSystemProgram);
    }

    /// <summary>A second process of the same system (the one the shell brought to the front instead).</summary>
    private Emulator OtherProcess()
    {
        ConstructorInfo constructor = typeof(Emulator).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(c => c.GetParameters().Length == 2 && c.GetParameters()[0].ParameterType == typeof(Emulator));
        _other = (Emulator)constructor.Invoke([_harness.Emu, null]);
        return _other;
    }

    private static bool CoredumpForTestEnabled(AppMgr appMgr) =>
        (bool)(typeof(AppMgr).GetProperty("CoredumpForTestEnabled", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMemberException(nameof(AppMgr), "CoredumpForTestEnabled")).GetValue(appMgr)!;

    [Fact]
    public void SuspendUntilActivatedRefusesAProgramThatIsNotASystemProgram()
    {
        AppMgr appMgr = _harness.Module<AppMgr>();
        RunAsGame();
        Emulator other = OtherProcess();
        _harness.Emu.Vita.SetForeground(other);
        Assert.Equal(NotSystemProgram, Call(appMgr, "sceAppMgrSuspendUntilActivated"));
        Assert.False(_harness.Emu.Suspended); // refused before anything is changed
    }

    [Fact]
    public void SuspendUntilActivatedLeavesTheActiveApplicationRunning()
    {
        AppMgr appMgr = _harness.Module<AppMgr>();
        RunAsSystemProgram();
        Assert.True(_harness.Emu.IsForeground);
        Assert.Equal(0, Call(appMgr, "sceAppMgrSuspendUntilActivated"));
        Assert.False(_harness.Emu.Suspended);
    }

    [Fact]
    public void SuspendUntilActivatedSuspendsABackgroundApplicationUntilItIsActivated()
    {
        AppMgr appMgr = _harness.Module<AppMgr>();
        RunAsSystemProgram();
        Emulator other = OtherProcess();
        _harness.Emu.Vita.SetForeground(other);
        Assert.False(_harness.Emu.IsForeground);

        Assert.Equal(0, Call(appMgr, "sceAppMgrSuspendUntilActivated"));
        Assert.True(_harness.Emu.Suspended);

        // the shell activates it: it runs again and is in front
        Assert.Equal(0, Call(_harness.Module<AppMgrShell>(), "sceAppMgrActivateApp", _harness.Emu.AppId));
        Assert.False(_harness.Emu.Suspended);
        Assert.True(_harness.Emu.IsForeground);
    }

    /// <summary>The shell asks who it is (-2) and who is in front (-4) before it takes a sceShellUtilLock: with no answer
    /// it refused every first lock, and Settings could not apply a theme (C2-8805-1 = 0x80101807).</summary>
    [Fact]
    public void ProcessIdOfThePseudoApplicationIds()
    {
        AppMgrShell shell = _harness.Module<AppMgrShell>();
        Emulator other = OtherProcess();
        _harness.Emu.Vita.SetForeground(other);
        Assert.Equal(_harness.Emu.Pid, Call(shell, "sceAppMgrGetProcessIdByAppIdForShell", -2));
        Assert.Equal(other.Pid, Call(shell, "sceAppMgrGetProcessIdByAppIdForShell", -4));
        _harness.Emu.Vita.SetForeground(_harness.Emu);
        Assert.Equal(_harness.Emu.Pid, Call(shell, "sceAppMgrGetProcessIdByAppIdForShell", -4));
        Assert.Equal(unchecked((int)0x80802012), Call(shell, "sceAppMgrGetProcessIdByAppIdForShell", -1));
    }

    /// <summary>"Destroy other app by ..." spares the application it names and ends the others. The Content Manager takes a
    /// shell lock when a backup starts, the shell answers with this call and the application's own process id, and the
    /// backup closed itself.</summary>
    [Theory]
    [InlineData("sceAppMgrDestroyOtherAppByPidForShell", false)]
    [InlineData("sceAppMgrDestroyOtherAppByAppIdForShell", true)]
    public void TheApplicationTheShellNamesIsTheOneThatStays(string call, bool byApplication)
    {
        AppMgrShell shell = _harness.Module<AppMgrShell>();
        Emulator other = OtherProcess();
        other.Running = true;
        Assert.Equal(unchecked((int)0x8080201C), Call(shell, call, byApplication ? other.AppId : other.Pid));
        Assert.Equal(0, Call(shell, "sceAppMgrDeclareShellProcess2", _harness.Str("NPXS19999")));
        while (_harness.Emu.Vita.TakeShellEvent() is not null)
        {
        }

        Assert.Equal(unchecked((int)0x80802012), Call(shell, call, 0x7FFF0001));
        Assert.Equal(0, _harness.Emu.Vita.ShellEventCount);

        Assert.Equal(0, Call(shell, call, byApplication ? other.AppId : other.Pid));
        Assert.True(other.Running);
        byte[]? told = _harness.Emu.Vita.TakeShellEvent();
        Assert.NotNull(told);
        Assert.Equal((8, other.Pid, other.AppId), (BitConverter.ToInt32(told, 0), BitConverter.ToInt32(told, 4), BitConverter.ToInt32(told, 8)));
        Assert.Equal(0, _harness.Emu.Vita.ShellEventCount);

        // the shell names itself: the application goes
        Assert.Equal(0, Call(shell, call, byApplication ? _harness.Emu.AppId : _harness.Emu.Pid));
        Assert.False(other.Running);
    }

    /// <summary>The screen shows only the short code of an error: the log (and the F8 capture) names the error itself.</summary>
    [Fact]
    public void TheErrorBehindAShownCodeIsLogged()
    {
        uint buffer = _harness.Alloc(0x10);
        List<string> lines = LogCapture.Lines(LogLevel.Info,
            () => Call(_harness.Module<SystemServicesVsh>(), "sceErrorGetExternalString", buffer, unchecked((int)0x80101807)));
        Assert.Contains(lines, line => line.Contains(GuestMemory.ReadCString(buffer, 0x10) + " = 0x80101807", StringComparison.Ordinal));
    }

    [Fact]
    public void EnableCoredumpForTestIsTheShellsOnly()
    {
        AppMgr appMgr = _harness.Module<AppMgr>();

        // a system application that is not the shell is refused
        RunAsSystemProgram();
        Assert.False(_harness.Emu.IsShell);
        Assert.Equal(NotSystemProgram, Call(appMgr, "sceAppMgrEnableCoredumpForTest"));
        Assert.False(CoredumpForTestEnabled(appMgr));

        _harness.Emu.IsShell = true;
        Assert.Equal(0, Call(appMgr, "sceAppMgrEnableCoredumpForTest"));
        Assert.True(CoredumpForTestEnabled(appMgr));
        // a second call answers the same
        Assert.Equal(0, Call(appMgr, "sceAppMgrEnableCoredumpForTest"));
    }
}
