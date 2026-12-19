using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The Wi-Fi driver's two callback slots (<see cref="WlanState"/>) in a save state: a process that registered its
/// callback before the save hears of airplane mode after a load in a new session, as Settings and the shell's quick menu
/// wait for (up to 20 s). The Wi-Fi switch and airplane mode themselves stay the console's own. Also the states of other
/// builds: the slots each process's module kept before they were the system's come back, a state with none opens with
/// both free, and a slot of a process that is not in the state is left free.
/// </summary>
[Collection("guest")]
public sealed class SaveStateWlanCallbackTests
{
    private const int AlreadyRegistered = unchecked((int)0x80418002);
    private const int AirplaneOn = 3;
    private const string ShellThread = "VsWlanShell", ApplicationThread = "VsWlanApp";
    private const string ModuleKey = "VitaSharp.Core.Hle.Modules.SystemServicesVsh", ModuleSection = "hle:SystemServicesVsh";
    private const string WlanSection = "wlan", LayoutsSection = "layouts";

    private readonly GuestMemoryFixture _fixture;

    public SaveStateWlanCallbackTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
    }

    /// <summary>What a recorded state holds: the two processes and the callback each made.</summary>
    private sealed record Recorded(int ShellPid, int ShellCallback, int ApplicationPid, int ApplicationCallback);

    private static string NewStatePath() => Path.Combine(Path.GetTempPath(), $"vitasharp-wlanstate-{Guid.NewGuid():N}.vss");

    private static SystemServicesVsh Wlan(Emulator process) => process.Hle.Modules.OfType<SystemServicesVsh>().Single();

    private static int CallAs(Emulator process, string name, params object?[] args)
    {
        using (ProcessScope.Enter(process))
        {
            return Call(Wlan(process), name, args);
        }
    }

    private static Callback CallbackOf(Emulator emulator, int uid)
    {
        return Assert.IsType<Callback>(emulator.Vita.Objects.Get<Callback>(uid));
    }

    /// <summary>The slots' line of the F8 capture.</summary>
    private static string SlotsLine(Emulator emulator)
    {
        return Assert.Single(
            Core.Capture.CaptureContext.Describe(emulator, "start").Split('\n').Select(line => line.TrimEnd('\r')),
            line => line.StartsWith("wifi callbacks:", StringComparison.Ordinal));
    }

    /// <summary>A callback of a thread of <paramref name="process"/> that waits without running callbacks, so a
    /// notification stays counted.</summary>
    private static int MakeCallback(Emulator process, string threadName)
    {
        uint counter = SaveStateBootFromStateTests.StartCounter(process, threadName);
        Until(() => SaveStateBootFromStateTests.Read(process, counter) > 2, "the first counts of " + threadName);
        using (ProcessScope.Enter(process))
        {
            GuestThread owner = process.Kernel.Threads.Single(thread => thread.Name == threadName);
            var callback = new Callback { Name = "wlan", Function = 0x81000001, Owner = owner };
            int uid = process.Kernel.Objects.Register(callback);
            owner.AddCallback(callback);
            return uid;
        }
    }

    /// <summary>A state of a shell and an application, each with a callback; both register it when
    /// <paramref name="register"/>. Airplane mode is on when it is taken.</summary>
    private Recorded Record(string statePath, bool register)
    {
        using var harness = new HleHarness(_fixture, "wlanstate-rec");
        Emulator shell = harness.Emu;
        shell.LoadTitle(SyntheticTitle.Install(harness.Root, "VSTS00001"));
        shell.IsShell = true;
        shell.Start();
        using var started = new ManualResetEventSlim();
        Emulator application = shell.SpawnProcess(SyntheticTitle.Install(harness.Root, "VSTS00002"), "eboot.bin", [], started: _ => started.Set());
        Assert.True(started.Wait(60_000), "the application did not start");
        Until(() => application.MainModule != null && application.Kernel.Threads.Any(), "the application's main thread");
        var recorded = new Recorded(shell.Pid, MakeCallback(shell, ShellThread), application.Pid, MakeCallback(application, ApplicationThread));
        if (register)
        {
            Assert.Equal(0, CallAs(shell, "sceWlanRegisterCallback", recorded.ShellCallback));
            Assert.Equal(0, CallAs(application, "sceWlanRegisterCallback", recorded.ApplicationCallback));
        }

        shell.Vita.Wlan.Apply(harness.Root, AirplaneOn, shell.Pid);
        SaveStates.Save(shell, statePath, timeoutMs: 60_000);
        application.Stop();
        shell.Stop();
        return recorded;
    }

    /// <summary>The state in <paramref name="path"/> with each section as <paramref name="change"/> returns it; null
    /// leaves the section out.</summary>
    private static void Rewrite(string path, Func<string, byte[], byte[]?> change)
    {
        SaveStateHeader header;
        var sections = new List<(string Name, byte[] Data)>();
        using (FileStream file = File.OpenRead(path))
        using (var reader = new SaveStateReader(file))
        {
            header = reader.Header;
            while (reader.Next(out string name, out _))
            {
                sections.Add((name, reader.ReadAll()));
            }
        }

        using FileStream output = File.Create(path);
        using var writer = new SaveStateWriter(output, header);
        foreach ((string name, byte[] data) in sections)
        {
            if (change(name, data) is { } changed)
            {
                writer.Section(name, changed);
            }
        }
    }

    /// <summary>The layout table of a build that kept the slots in each process's module: the module's layout ends with
    /// the three fields it had.</summary>
    private static byte[] WithTheModulesSlotFields(byte[] table)
    {
        Dictionary<string, SnapshotLayout> layouts = SnapshotLayouts.Read(new SnapshotReader(table));
        SnapshotLayout module = layouts[ModuleKey];
        layouts[ModuleKey] = new SnapshotLayout(module.Key, module.Owner, module.HookSignature,
        [
            .. module.Fields,
            new SnapshotField("_wlanCallbacks", "Int32"),
            new SnapshotField("_wlanCallbackOwner", "arr(Int32)"),
            new SnapshotField("_wlanCallbackUid", "arr(Int32)"),
        ]);
        var writer = new SnapshotWriter();
        writer.Write(layouts.Count);
        foreach (SnapshotLayout layout in layouts.Values)
        {
            layout.Write(writer);
        }

        return writer.Data.ToArray();
    }

    /// <summary>The module's data of that build: the three fields' blocks after the others, with one slot taken by the
    /// module's own process.</summary>
    private static byte[] WithOneSlot(byte[] module, int pid, int callback)
    {
        var writer = new SnapshotWriter();
        writer.WriteRaw(module);
        int block = writer.BeginBlock();
        writer.Write(1);
        writer.EndBlock(block);
        block = writer.BeginBlock();
        writer.WriteArray(new[] { pid + 1, 0 });
        writer.EndBlock(block);
        block = writer.BeginBlock();
        writer.WriteArray(new[] { callback, 0 });
        writer.EndBlock(block);
        return writer.Data.ToArray();
    }

    /// <summary>The shell turns airplane mode on and both callbacks hear of it, once, with the state word.</summary>
    private static void AssertBothAreTold(Emulator shell, Recorded recorded)
    {
        Assert.Equal(0, CallAs(shell, "sceWlanSetConfiguration", AirplaneOn));
        int word = CallAs(shell, "sceWlanGetConfiguration");
        foreach (int uid in new[] { recorded.ShellCallback, recorded.ApplicationCallback })
        {
            Callback callback = CallbackOf(shell, uid);
            Assert.Equal(1, callback.NotifyCount);
            Assert.Equal(word, callback.NotifyArg);
        }
    }

    [Fact]
    public void ARegisteredCallbackIsToldOfAirplaneModeAfterALoadInANewSession()
    {
        string statePath = NewStatePath();
        try
        {
            Recorded recorded = Record(statePath, register: true);
            using var harness = new HleHarness(_fixture, "wlanstate-run");
            Emulator shell = harness.Emu;
            SaveStates.BootFromState(shell, statePath);
            SaveStates.Load(shell, statePath);
            // the switch is the console's: the airplane mode of the saved session did not come along
            Assert.Equal(1, shell.Vita.Wlan.Word(harness.Root) & 3);
            AssertBothAreTold(shell, recorded);
            Assert.Equal(AlreadyRegistered, CallAs(shell, "sceWlanRegisterCallback", recorded.ShellCallback));
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>A state of a build that kept the slots in the module of each process (until 19/12/2026).</summary>
    [Fact]
    public void TheSlotsOfAStateThatKeptThemInEachProcessComeBack()
    {
        string statePath = NewStatePath();
        try
        {
            Recorded recorded = Record(statePath, register: false);
            int modules = 0;
            Rewrite(statePath, (name, data) =>
            {
                switch (name)
                {
                    case WlanSection:
                        return null;
                    case LayoutsSection:
                        return WithTheModulesSlotFields(data);
                    case ModuleSection:
                        modules++;
                        return WithOneSlot(data, recorded.ShellPid, recorded.ShellCallback);
                    case "process1/" + ModuleSection:
                        modules++;
                        return WithOneSlot(data, recorded.ApplicationPid, recorded.ApplicationCallback);
                    default:
                        return data;
                }
            });
            Assert.Equal(2, modules);
            using var harness = new HleHarness(_fixture, "wlanstate-old");
            Emulator shell = harness.Emu;
            SaveStates.BootFromState(shell, statePath);
            SaveStates.Load(shell, statePath);
            AssertBothAreTold(shell, recorded);
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>A state without any slot data opens, with both slots free also when the running session had taken one:
    /// the programs of that state had registered nothing.</summary>
    [Fact]
    public void AStateWithoutTheSlotsOpensWithBothFree()
    {
        string statePath = NewStatePath();
        try
        {
            using var harness = new HleHarness(_fixture, "wlanstate-none");
            Emulator shell = harness.Emu;
            shell.LoadTitle(SyntheticTitle.Install(harness.Root, "VSTS00001"));
            shell.Start();
            int callback = MakeCallback(shell, ShellThread);
            SaveStates.Save(shell, statePath, timeoutMs: 60_000);
            Rewrite(statePath, (name, data) => name == WlanSection ? null : data);
            Assert.Equal(0, CallAs(shell, "sceWlanRegisterCallback", callback));
            SaveStates.Load(shell, statePath);
            Assert.Equal(0, CallAs(shell, "sceWlanRegisterCallback", callback));
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>The slot of a process that is not in the loaded state is free, the other one stays.</summary>
    [Fact]
    public void TheSlotOfAProcessThatIsNotInTheStateIsLeftFree()
    {
        const int NoProcess = 0x7FFF_0001;
        string statePath = NewStatePath();
        try
        {
            Recorded recorded = Record(statePath, register: true);
            int replaced = 0;
            Rewrite(statePath, (name, data) =>
            {
                if (name != WlanSection)
                {
                    return data;
                }

                Span<int> words = MemoryMarshal.Cast<byte, int>(data.AsSpan());
                int at = words.IndexOf(recorded.ApplicationPid);
                if (at >= 0)
                {
                    words[at] = NoProcess;
                    replaced++;
                }

                return data;
            });
            Assert.Equal(1, replaced);
            using var harness = new HleHarness(_fixture, "wlanstate-gone");
            Emulator shell = harness.Emu;
            SaveStates.BootFromState(shell, statePath);
            SaveStates.Load(shell, statePath);
            Assert.Equal("wifi callbacks: 1 of 2 slots taken", SlotsLine(shell));
            Assert.Equal(0, CallAs(shell, "sceWlanSetConfiguration", AirplaneOn));
            Assert.Equal(1, CallbackOf(shell, recorded.ShellCallback).NotifyCount);
            Assert.Equal(0, CallbackOf(shell, recorded.ApplicationCallback).NotifyCount);
            Emulator application = Assert.IsType<Emulator>(shell.Vita.ByPid(recorded.ApplicationPid));
            Assert.Equal(0, CallAs(application, "sceWlanRegisterCallback", recorded.ApplicationCallback));
            shell.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>The F8 capture counts the taken slots and names no process.</summary>
    [Fact]
    public void TheCaptureCountsTheTakenCallbackSlots()
    {
        using var harness = new HleHarness(_fixture, "wlanstate-f8");
        WlanState wlan = harness.Emu.Vita.Wlan;
        Assert.Equal("wifi callbacks: 0 of 2 slots taken", SlotsLine(harness.Emu));
        Assert.Equal(0, wlan.Register(harness.Emu.Pid, 1));
        Assert.Equal("wifi callbacks: 1 of 2 slots taken", SlotsLine(harness.Emu));
        Assert.Equal(0, wlan.Register(harness.Emu.Pid + 2, 3));
        Assert.Equal("wifi callbacks: 2 of 2 slots taken", SlotsLine(harness.Emu));
        wlan.Unregister(harness.Emu.Pid);
        Assert.Equal("wifi callbacks: 1 of 2 slots taken", SlotsLine(harness.Emu));
    }
}
