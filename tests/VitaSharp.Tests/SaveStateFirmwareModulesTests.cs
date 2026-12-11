using VitaSharp.Core;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.SaveState;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Save states and the firmware's own kernel modules (<see cref="FirmwareKernelModules"/>, shown in the kernel process
/// when the first other kernel module loads since 14/11/2026). A state of a build before them, or of a moment before
/// they were shown, has none of their records: it loads into a session that shows them, which shows them again when
/// the next kernel module loads, as at the saved moment. Before, every such state was refused after the game had
/// stopped ("module SceClockgen was loaded in this session after the state was saved"; the Killzone: Mercenary states
/// of 09-15/11 on the phone). Any other module that differs refuses the state before anything stops, naming every
/// difference. Synthetic firmware (a SceSysmem in os0:kd exporting SceCpuForDriver), plugin and title.
/// </summary>
[Collection("guest")]
public sealed class SaveStateFirmwareModulesTests : IDisposable
{
    private const uint CpuForDriver = 0x40ECDB0E, AtomicAddAndGet32 = 0x5F6A8743;
    private readonly HleHarness _harness;
    private readonly Emulator _emu;

    public SaveStateFirmwareModulesTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        _harness = new HleHarness(fixture, "ssfwmod", kernelPlugins: true);
        SceModuleBuilder sysmem = new SceModuleBuilder("SceSysmem").SegmentSizes(0x3000, 0x604);
        int body = sysmem.ReturnConstant(0);
        sysmem.Export("SceCpuForDriver", CpuForDriver, 0x0001, (AtomicAddAndGet32, body));
        string kd = Path.Combine(_harness.Root, "os0", "kd");
        Directory.CreateDirectory(kd);
        File.WriteAllBytes(Path.Combine(kd, "sysmem.skprx"), sysmem.Build());
        FirmwareKernelImage.Forget(_harness.Root);
        _emu = _harness.Emu;
        _emu.LoadTitle(SyntheticTitle.Install(_harness.Root));
        _emu.Start();
    }

    public void Dispose()
    {
        _emu.Stop();
        FirmwareKernelImage.Forget(_harness.Root);
        _harness.Dispose();
    }

    private string StatePath => Path.Combine(_harness.Root, "state.vss");

    private Emulator Kernel => _emu.Vita.KernelProcessFor(_emu);

    private FirmwareKernelModules Firmware => Kernel.FirmwareKernel;

    private bool SysmemInKernelList => KernelModules(_emu).Values.Any(m => m.Name == "SceSysmem");

    /// <summary>A kernel plugin that imports ksceKernelAtomicAddAndGet32 (bound to the firmware's export entry when the
    /// firmware's modules are shown); loading it shows them first.</summary>
    private LoadedModule LoadPlugin(string name)
    {
        SceModuleBuilder plugin = new SceModuleBuilder(name).Import("SceCpuForDriver", CpuForDriver, AtomicAddAndGet32);
        plugin.CallImport(0, 0);
        string dir = Path.Combine(_harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, name + ".skprx"), plugin.Build());
        return _emu.LoadModule("ur0:tai/" + name + ".skprx", kernel: true);
    }

    /// <summary>
    /// A state saved before the firmware's kernel modules were shown (as every state of a build before them) loads
    /// into a session that shows them: they leave the kernel's module list and symbol table, and the next kernel module
    /// shows them again and links to their entries. Without the fix the load was refused after the game stopped.
    /// </summary>
    [Fact]
    public void AStateWithoutTheFirmwaresKernelModulesLoadsIntoASessionThatShowsThem()
    {
        Assert.Empty(Firmware.Modules);
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);
        Assert.Equal(1, Firmware.Load());
        Assert.True(SysmemInKernelList);

        SaveStates.Load(_emu, StatePath);

        Assert.Empty(Firmware.Modules);
        Assert.False(SysmemInKernelList);
        Assert.False(KernelLinker(_emu).TryGetFunctionExport(CpuForDriver, AtomicAddAndGet32, out _));

        LoadedModule plugin = LoadPlugin("SsFwLater");
        Assert.Single(Firmware.Modules);
        Assert.True(SysmemInKernelList);
        Assert.True(KernelLinker(_emu).TryGetFunctionExport(CpuForDriver, AtomicAddAndGet32, out uint entry));
        Assert.Equal(Firmware.Modules[0].ExportLibraries.Single(l => l.LibNid == CpuForDriver).Entries[0], entry);
        Assert.NotNull(plugin);
    }

    /// <summary>The state and the session both show them (a state of this build): matched like any module.</summary>
    [Fact]
    public void AStateWithTheFirmwaresKernelModulesLoadsAsSaved()
    {
        LoadPlugin("SsFwBefore");
        Assert.Single(Firmware.Modules);
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);

        SaveStates.Load(_emu, StatePath);

        Assert.Single(Firmware.Modules);
        Assert.True(SysmemInKernelList);
        Assert.True(KernelLinker(_emu).TryGetFunctionExport(CpuForDriver, AtomicAddAndGet32, out _));
    }

    /// <summary>
    /// A module other than the firmware's own, loaded after the save, still refuses the state, now before anything
    /// stops (the game goes on) and naming that module, not the firmware's ones it brought. The kernel process exists at
    /// the save: a state without one is of another kernel setup, and its load ends this session's kernel process with
    /// its modules (<see cref="SaveStateKernelSetupTests"/>).
    /// </summary>
    [Fact]
    public void AnotherModuleLoadedAfterTheSaveRefusesTheStateBeforeAnythingStops()
    {
        Assert.NotNull(Kernel);
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);
        LoadPlugin("SsFwAfter");

        SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Load(_emu, StatePath));

        Assert.Contains("SsFwAfter", refused.Message);
        Assert.Contains("were loaded here and are not in the state", refused.Message);
        Assert.DoesNotContain("SceSysmem", refused.Message);
        Assert.EndsWith("load the state again", refused.Message);
        Assert.Single(Firmware.Modules);
        Assert.True(_emu.Running);
    }

    /// <summary>A module the state has and this session does not (unloaded after the save) refuses it before anything
    /// stops, naming it by its place in the state's list and a short hash of its path, with the state's address: it
    /// may be a plugin, and a plugin's name or path is never shown.</summary>
    [Fact]
    public void AModuleOfTheStateThisSessionDoesNotHaveRefusesItBeforeAnythingStops()
    {
        LoadedModule plugin = LoadPlugin("SsFwGone");
        uint stateAddress = plugin.Segments[0].Address;
        string pathHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(plugin.Path)))[..8].ToLowerInvariant();
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);
        ModulemgrKernel modulemgr = Kernel.Hle.Modules.OfType<ModulemgrKernel>().Single();
        using (ProcessScope.Enter(Kernel))
        {
            Assert.Equal(0, Call(modulemgr, "ksceKernelUnloadModule", plugin.Uid, 0, 0u));
        }

        SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Load(_emu, StatePath));

        Assert.True(refused.Message.Contains("are not loaded the same way here: module ", StringComparison.Ordinal), refused.Message);
        Assert.True(refused.Message.Contains($" of the state ({pathHash}): state at 0x{stateAddress:X8}, not loaded here", StringComparison.Ordinal), refused.Message);
        Assert.DoesNotContain("SsFwGone", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith("load the state again", refused.Message);
        Assert.True(_emu.Running);
    }

    /// <summary>A state of a later format is refused by its header, with both formats in the message.</summary>
    [Fact]
    public void AStateOfALaterFormatIsRefusedByItsHeader()
    {
        var header = new SaveStateHeader { FormatVersion = SaveStateFile.FormatVersion + 1, Schema = SnapshotSchema.Hash, TitleId = "VSTS00001", EmulatorVersion = "1.0.0+fedcba9" };

        string? why = SaveStateFile.Incompatibility(header, "VSTS00001");

        Assert.Equal(Core.Localization.Loc.Format("StateOtherFormat", "1.0.0+fedcba9", SaveStateFile.FormatVersion + 1, SaveStateFile.FormatVersion), why);
    }
}
