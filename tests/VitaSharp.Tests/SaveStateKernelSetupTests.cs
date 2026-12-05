using VitaSharp.Core;
using VitaSharp.Core.Loader;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// A save state loads into the running game of another computer whose sessions start with another setup: the kernel
/// process and its modules (the user's kernel plugins, the firmware kernel modules shown to them) are part of the
/// console the state holds, not of the option "Enable Kernel Plugins" of the session it is loaded into. Before, a
/// state saved on the phone with the option on (God of War Collection's capture, PCSA00126) was refused by the PC with
/// it off ("the process record 0x10005 differs from this session's"), and a state saved with it off was refused by a
/// session with it on ("module ... was loaded in this session after the state was saved"). Synthetic: a
/// <see cref="SyntheticTitle"/> with a counting thread, a synthetic kernel plugin (SceModuleBuilder); the "phone"
/// session has the option on and the plugin loaded, the "PC" session has it off (and the reverse).
/// </summary>
[Collection("guest")]
public sealed class SaveStateKernelSetupTests
{
    private const uint PluginLib = 0x0BAD7A64, PluginNid = 0x2468ACE4;
    private const string TitleId = "VSTS00002";

    private readonly GuestMemoryFixture _fixture;

    public SaveStateKernelSetupTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        FreeTitleSegment();
    }

    /// <summary>The title's segment is fixed at the start of user memory: blocks other tests (or the recording session
    /// of the shared memory) left there go.</summary>
    private void FreeTitleSegment()
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (_fixture.Memory.FindBlock(address) is { } leftover)
            {
                _fixture.Memory.Free(leftover.Address);
            }
        }
    }

    /// <summary>The session of the title with a synthetic kernel plugin loaded (the kernel process exists).</summary>
    private static LoadedModule LoadPlugin(HleHarness harness)
    {
        var builder = new SceModuleBuilder("KernelSetupPlugin");
        int returns7 = builder.ReturnConstant(7);
        builder.Export("KernelSetupPluginLib", PluginLib, 0x0001, (PluginNid, returns7));
        string dir = Path.Combine(harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "setupplugin.skprx"), builder.Build());
        return harness.Emu.LoadModule("ur0:tai/setupplugin.skprx", kernel: true);
    }

    /// <summary>Saves a state of the title running with the counter (and, with <paramref name="plugin"/>, the kernel
    /// plugin loaded); returns the counter's address and its value before and after the save.</summary>
    private (uint Counter, uint Before, uint Saved, uint PluginSegment) Record(string statePath, bool plugin)
    {
        uint counter, before, saved, pluginSegment;
        using (var recorded = new HleHarness(_fixture, plugin ? "kset-phone" : "kset-pc", kernelPlugins: plugin))
        {
            Emulator emu = recorded.Emu;
            emu.LoadTitle(SyntheticTitle.Install(recorded.Root, TitleId));
            emu.Start();
            pluginSegment = plugin ? LoadPlugin(recorded).Segments[0].Address : 0;
            counter = SaveStateBootFromStateTests.StartCounter(emu, "VsKernelSetupCounter");
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(emu, counter) > 5, "the first counts");
            before = SaveStateBootFromStateTests.StopCounting(emu, counter);
            SaveStates.Save(emu, statePath, timeoutMs: 60_000);
            saved = SaveStateBootFromStateTests.Read(emu, counter);
            emu.Stop();
        }

        // the recording session leaves its blocks in the shared memory: the other session maps the title there
        FreeTitleSegment();
        return (counter, before, saved, pluginSegment);
    }

    /// <summary>Loads the state into <paramref name="again"/> and returns the counter as the load put it back, read
    /// before the game ran again (<see cref="SaveStates.Restored"/>: the emulation still paused). Read after the load
    /// returned, the counting thread had already counted on (22 with 21 read just after the save: 2 in 5 runs).</summary>
    private static uint LoadAndReadCounter(Emulator again, string statePath, uint counter)
    {
        uint? atRestore = null;
        void OnRestored(Emulator emu)
        {
            if (ReferenceEquals(emu, again))
            {
                atRestore = SaveStateBootFromStateTests.Read(again, counter);
            }
        }

        SaveStates.Restored += OnRestored;
        try
        {
            SaveStates.Load(again, statePath);
        }
        finally
        {
            SaveStates.Restored -= OnRestored;
        }

        return atRestore ?? throw new InvalidOperationException("the load did not put the state back");
    }

    /// <summary>The loaded state (its counter <paramref name="loaded"/> as the load put it back) counts on from the
    /// saved value in <paramref name="again"/>.</summary>
    private static void AssertCountsOn(Emulator again, uint counter, uint loaded, uint before, uint saved)
    {
        Assert.True(loaded >= before && loaded <= saved, $"the counter is the saved one ({loaded}; {before} before the save, {saved} after it)");
        Assert.Single(again.Kernel.Threads, t => t.Name == "VsKernelSetupCounter");
        SaveStateBootFromStateTests.CountOn(again, counter);
        HleHarness.Until(() => SaveStateBootFromStateTests.Read(again, counter) > loaded + 5, "counts after the load");
    }

    /// <summary>
    /// Saved on the "phone" (kernel plugins on, a kernel plugin loaded: the system has a kernel process), loaded into
    /// the running title on the "PC" (kernel plugins off: no kernel process): the load makes the kernel process, the
    /// plugin comes back from the state's memory at the address it had (its export in the kernel's library
    /// database), and the title counts on from the saved value.
    /// </summary>
    [Fact]
    public void AStateWithKernelPluginsLoadsIntoASessionWithoutThem()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"vitasharp-kset-{Guid.NewGuid():N}.vss");
        try
        {
            (uint counter, uint before, uint saved, uint pluginSegment) = Record(statePath, plugin: true);

            using var pc = new HleHarness(_fixture, "kset-pc-run", kernelPlugins: false);
            Emulator again = pc.Emu;
            again.LoadTitle(SyntheticTitle.Install(pc.Root, TitleId));
            again.Start();
            Assert.Null(again.Vita.KernelProcess);
            uint loaded = LoadAndReadCounter(again, statePath, counter);

            Emulator kernel = Assert.IsType<Emulator>(again.Vita.KernelProcess);
            LoadedModule restored = Assert.Single(kernel.Kernel.Modules.Values, m => m.Name == "KernelSetupPlugin");
            Assert.True(restored.IsKernel);
            Assert.Equal(pluginSegment, restored.Segments[0].Address);
            Assert.True(kernel.Linker.TryGetFunctionExport(PluginLib, PluginNid, out uint entry), "the plugin's export is in the kernel's library database");
            Assert.NotEqual(0u, entry);
            AssertCountsOn(again, counter, loaded, before, saved);
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>
    /// Saved on the "PC" (kernel plugins off: no kernel process), loaded into the running title on the "phone" (kernel
    /// plugins on, a kernel plugin loaded): the session's kernel process ends with the load (the state's console had
    /// none), and the title counts on from the saved value.
    /// </summary>
    [Fact]
    public void AStateWithoutKernelPluginsLoadsIntoASessionWithThem()
    {
        string statePath = Path.Combine(Path.GetTempPath(), $"vitasharp-kset-{Guid.NewGuid():N}.vss");
        try
        {
            (uint counter, uint before, uint saved, _) = Record(statePath, plugin: false);

            using var phone = new HleHarness(_fixture, "kset-phone-run", kernelPlugins: true);
            Emulator again = phone.Emu;
            again.LoadTitle(SyntheticTitle.Install(phone.Root, TitleId));
            again.Start();
            LoadPlugin(phone);
            Assert.NotNull(again.Vita.KernelProcess);
            uint loaded = LoadAndReadCounter(again, statePath, counter);

            Assert.Null(again.Vita.KernelProcess);
            Assert.DoesNotContain(again.Kernel.Modules.Values, m => m.Name == "KernelSetupPlugin");
            AssertCountsOn(again, counter, loaded, before, saved);
            again.Stop();
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    /// <summary>context.txt names what a state of the capture was saved with: the build, the host and the kernel setup
    /// (the option and the kernel process with its modules), so a state that does not load elsewhere is explained from
    /// the capture alone.</summary>
    [Fact]
    public void TheCapturesContextNamesTheStatesSetup()
    {
        using var phone = new HleHarness(_fixture, "kset-context", kernelPlugins: true);
        Emulator emu = phone.Emu;
        emu.LoadTitle(SyntheticTitle.Install(phone.Root, TitleId));
        emu.Start();
        string without = Core.Capture.CaptureContext.StateSetupLine(emu);
        Assert.StartsWith(Core.Capture.CaptureContext.StateSetupPrefix + "VitaSharp " + SaveStateFile.EmulatorVersion + ", host ", without);
        Assert.Contains("kernel plugins on, kernel process none", without);
        LoadPlugin(phone);
        string with = Core.Capture.CaptureContext.StateSetupLine(emu);
        Assert.Contains("kernel process pid 0x10005 with ", with);
        Assert.Contains(Core.Capture.CaptureContext.StateSetupPrefix, Core.Capture.CaptureContext.Describe(emu, "start of the recording"));
        emu.Stop();
    }
}
