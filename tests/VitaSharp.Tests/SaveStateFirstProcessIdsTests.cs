using VitaSharp.Core;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// The ids of the first process of a "Gravar tudo" state against the ones the boot gives it
/// (<see cref="SaveStates.BootFromState"/>): the state's memory, kernel objects and process list name every process by
/// its pid and application id, so the first process of the boot has to have the state's. A new system gives its first
/// process the same ids whether the session started with the shell or with a game (and the state of an earlier build
/// without a process list too), so nothing moves there. A state whose first process had other ids (a system that
/// had made other objects before it) used to be refused by the load after the whole boot ("the process ids
/// differ"); now the first process takes the state's ids before anything is made, and a state whose ids disagree
/// is refused naming them.
/// </summary>
[Collection("guest")]
public sealed class SaveStateFirstProcessIdsTests
{
    private const uint MarkerAddress = SyntheticTitle.Base + 0xF00;

    private readonly GuestMemoryFixture _fixture;

    public SaveStateFirstProcessIdsTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }
    }

    private static string NewStatePath() => Path.Combine(Path.GetTempPath(), $"vitasharp-firstpid-{Guid.NewGuid():N}.vss");

    private static Emulator StartApplication(HleHarness recorded, Emulator shell, string titleId)
    {
        using var started = new ManualResetEventSlim();
        Emulator app = shell.SpawnProcess(SyntheticTitle.Install(recorded.Root, titleId), "eboot.bin", [], started: _ => started.Set());
        Assert.True(started.Wait(60_000), "the application did not start");
        HleHarness.Until(() => app.MainModule != null && app.Kernel.Threads.Any(), "the application's main thread");
        return app;
    }

    private static void WriteMarker(Emulator process, uint value)
    {
        using (AddressSpace.Use(process.Space))
        {
            GuestMemory.W32(MarkerAddress, value);
        }
    }

    /// <summary>The state in <paramref name="path"/> rewritten with section <paramref name="name"/> changed by
    /// <paramref name="change"/> (null: left out, as a state of an earlier build without it).</summary>
    private static void RewriteSection(string path, string name, Func<byte[], byte[]?> change)
    {
        SaveStateHeader header;
        var sections = new List<(string Name, byte[] Data)>();
        using (FileStream file = File.OpenRead(path))
        using (var reader = new SaveStateReader(file))
        {
            header = reader.Header;
            while (reader.Next(out string sectionName, out _))
            {
                sections.Add((sectionName, reader.ReadAll()));
            }
        }

        Assert.Contains(sections, section => section.Name == name);
        using FileStream output = File.Create(path);
        using var writer = new SaveStateWriter(output, header);
        foreach ((string sectionName, byte[] data) in sections)
        {
            byte[]? written = sectionName == name ? change(data) : data;
            if (written != null)
            {
                writer.Section(sectionName, written);
            }
        }
    }

    /// <summary>A state whose first process (the shell, with an application it opened) had other ids than the ones a
    /// new system gives its first process (a system that had made other objects first: the pid is a uid of the kernel
    /// object table): the boot gives the first process the state's pid and application id before anything is made, the
    /// application keeps its own, both come back with their memory and threads and count on. Without the change the
    /// load refuses the state after the whole boot ("the process ids differ").</summary>
    [Fact]
    public void AStateWhoseFirstProcessHadAnotherPidBootsWithTheStatesIds()
    {
        const int StatePid = 0x40F0_0001;
        const int StateAppId = 0x40F0_0003;
        string statePath = NewStatePath();
        try
        {
            int appPid, appAppId;
            uint shellCounter, appCounter;
            using (var recorded = new HleHarness(_fixture, "firstpid-otherrec"))
            {
                Emulator shell = recorded.Emu;
                Assert.True(shell.TakeStateIds(StatePid, StateAppId));
                shell.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                shell.IsShell = true;
                shell.Start();
                Emulator app = StartApplication(recorded, shell, "VSTS00002");
                shellCounter = SaveStateBootFromStateTests.StartCounter(shell, "VsFirstPidShell");
                appCounter = SaveStateBootFromStateTests.StartCounter(app, "VsFirstPidApp");
                WriteMarker(shell, 0x5E11_0007);
                WriteMarker(app, 0xA990_0007);
                HleHarness.Until(() => SaveStateBootFromStateTests.Read(shell, shellCounter) > 5 && SaveStateBootFromStateTests.Read(app, appCounter) > 5,
                    "the first counts of both processes");
                SaveStates.Save(shell, statePath, timeoutMs: 60_000);
                appPid = app.Pid;
                appAppId = app.AppId;
                app.Stop();
                shell.Stop();
            }

            using var analyst = new HleHarness(_fixture, "firstpid-otherrun");
            Emulator again = analyst.Emu;
            Assert.NotEqual(StatePid, again.Pid);
            SaveStates.BootFromState(again, statePath);
            Assert.Equal(StatePid, again.Pid);
            Assert.Equal(StateAppId, again.AppId);
            Assert.Same(again, again.Vita.ByPid(StatePid));
            Assert.Same(again, again.Vita.ByAppId(StateAppId));
            Assert.True(again.IsShell, "the shell is the shell again (from its boot image)");
            Emulator restoredApp = Assert.Single(again.Vita.Processes, p => !ReferenceEquals(p, again));
            Assert.Equal(appPid, restoredApp.Pid);
            Assert.Equal(appAppId, restoredApp.AppId);

            SaveStates.Load(again, statePath);
            Assert.Equal(0x5E11_0007u, SaveStateBootFromStateTests.Read(again, MarkerAddress));
            Assert.Equal(0xA990_0007u, SaveStateBootFromStateTests.Read(restoredApp, MarkerAddress));
            uint shellLoaded = SaveStateBootFromStateTests.Read(again, shellCounter);
            uint appLoaded = SaveStateBootFromStateTests.Read(restoredApp, appCounter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, shellCounter) > shellLoaded + 5
                && SaveStateBootFromStateTests.Read(restoredApp, appCounter) > appLoaded + 5, "counts of both processes after the boot");
            restoredApp.Stop();
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>A state whose first process and process list name different ids is refused by the boot naming them,
    /// before anything is made: the emulator keeps its ids and has no program.</summary>
    [Fact]
    public void AStateWhoseProcessIdsDisagreeIsRefused()
    {
        string statePath = NewStatePath();
        try
        {
            using (var recorded = new HleHarness(_fixture, "firstpid-badrec"))
            {
                Emulator emu = recorded.Emu;
                emu.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                emu.Start();
                SaveStates.Save(emu, statePath, timeoutMs: 60_000);
                emu.Stop();
            }

            // the process list's first entry (count, then pid) names another pid than the state's first process
            RewriteSection(statePath, "processes", data =>
            {
                byte[] copy = (byte[])data.Clone();
                int listed = BitConverter.ToInt32(copy, 4);
                Assert.True(BitConverter.TryWriteBytes(copy.AsSpan(4), listed + 0x100));
                return copy;
            });
            using var analyst = new HleHarness(_fixture, "firstpid-badrun");
            int pid = analyst.Emu.Pid;
            SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.BootFromState(analyst.Emu, statePath));
            Assert.Contains("process list", refused.Message);
            Assert.Equal(pid, analyst.Emu.Pid);
            Assert.Null(analyst.Emu.MainModule);
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>The first process of a session has the pid and application id the boot gives its first process, in a
    /// session started with the shell (the shell first, with an application it opened) and with a game (the game
    /// alone), and in a state of an earlier build without the process list: the boot keeps its ids and the load
    /// runs the state on.</summary>
    [Theory]
    [InlineData("shell")]
    [InlineData("game")]
    [InlineData("no-process-list")]
    public void TheFirstProcessOfASessionHasTheIdsTheBootGivesIt(string session)
    {
        string statePath = NewStatePath();
        try
        {
            int firstPid, firstAppId;
            uint counter;
            using (var recorded = new HleHarness(_fixture, "firstpid-" + session + "rec"))
            {
                Emulator first = recorded.Emu;
                first.LoadTitle(SyntheticTitle.Install(recorded.Root, "VSTS00001"));
                first.IsShell = session == "shell";
                first.Start();
                Emulator? app = session == "shell" ? StartApplication(recorded, first, "VSTS00002") : null;
                counter = SaveStateBootFromStateTests.StartCounter(first, "VsFirstPidSession");
                HleHarness.Until(() => SaveStateBootFromStateTests.Read(first, counter) > 5, "the first counts");
                SaveStates.Save(first, statePath, timeoutMs: 60_000);
                firstPid = first.Pid;
                firstAppId = first.AppId;
                app?.Stop();
                first.Stop();
            }

            if (session == "no-process-list")
            {
                RewriteSection(statePath, "processes", _ => null);
            }

            using var analyst = new HleHarness(_fixture, "firstpid-" + session + "run");
            Emulator again = analyst.Emu;
            Assert.Equal(firstPid, again.Pid);
            Assert.Equal(firstAppId, again.AppId);
            SaveStates.BootFromState(again, statePath);
            Assert.Equal(firstPid, again.Pid);
            Assert.Equal(firstAppId, again.AppId);
            Assert.Equal(session == "shell" ? 2 : 1, again.Vita.Processes.Count);
            SaveStates.Load(again, statePath);
            uint loaded = SaveStateBootFromStateTests.Read(again, counter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, counter) > loaded + 5, "counts after the boot");
            foreach (Emulator other in again.Vita.Processes.Where(p => !ReferenceEquals(p, again)))
            {
                other.Stop();
            }

            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }
}
