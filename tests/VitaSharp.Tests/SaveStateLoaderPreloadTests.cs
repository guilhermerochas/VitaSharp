using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Loader;
using VitaSharp.Core.SaveState;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Save states and the module manager's preloads a game gets from the firmware (libSceFt2 when the HLE knows none of
/// its libraries, libshellsvc when the game imports a function the HLE lacks; since 14/11/2026). A state of a build
/// before them has no record of the preload: the process at that moment did not have it, its memory has no module
/// there and nothing in it ever called it. Before the fix every such state was refused ("1 module(s) were loaded here
/// and are not in the state: SceLibft2 (vs0:sys/external/libSceFt2.suprx at 0x81D00000)", the Killzone: Mercenary
/// states of 09/11 on the phone). Now the load unloads the preload, as at the saved moment, and says so (log and F8). A
/// module the program loaded itself still refuses the state. Synthetic firmware module and title.
/// </summary>
[Collection("guest")]
public sealed class SaveStateLoaderPreloadTests : IDisposable
{
    private const uint Ft2Library = 0x5A11F7E2, Ft2Function = 0x2C7D0E15;
    private const string PreloadPath = "vs0:sys/external/libSceFt2.suprx";
    private readonly HleHarness _harness;
    private readonly Emulator _emu;

    public SaveStateLoaderPreloadTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        _harness = new HleHarness(fixture, "sspreload");
        _emu = _harness.Emu;
        _emu.LoadTitle(SyntheticTitle.Install(_harness.Root));
        _emu.Start();
    }

    public void Dispose()
    {
        _emu.Stop();
        FirmwareLibraries.Forget(_harness.Root);
        _harness.Dispose();
    }

    private string StatePath => Path.Combine(_harness.Root, "state.vss");

    private LoadedModule? Ft2Module => _emu.Kernel.Modules.Values.FirstOrDefault(m => m.Path == PreloadPath);

    /// <summary>Installs a firmware libSceFt2 exporting a library the HLE knows nothing of (as SceFt2).</summary>
    private void InstallFirmwareFt2()
    {
        var ft2 = new SceModuleBuilder("SceLibft2");
        int body = ft2.ReturnConstant(0);
        ft2.Export("SceFt2Synthetic", Ft2Library, 0x0001, (Ft2Function, body));
        string external = Path.Combine(_harness.Root, "vs0", "sys", "external");
        Directory.CreateDirectory(external);
        File.WriteAllBytes(Path.Combine(external, "libSceFt2.suprx"), ft2.Build());
        FirmwareLibraries.Forget(_harness.Root);
    }

    /// <summary>The game's preloads as this build's boot makes them (Emulator.PreloadFirmwareModulesForGame).</summary>
    private void PreloadForGame()
    {
        MethodInfo method = typeof(Emulator).GetMethod("PreloadFirmwareModulesForGame", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(nameof(Emulator), "PreloadFirmwareModulesForGame");
        method.Invoke(_emu, [0u]);
    }

    /// <summary>
    /// A state saved by a build that did not preload libSceFt2 loads into a session of this build, which did: the
    /// preload is unloaded (module list, library database), as at the saved moment, and the F8 line names it with both
    /// module lists. Without the fix the load was refused.
    /// </summary>
    [Fact]
    public void AStateWithoutAPreloadOfThisBuildLoadsAndTheLoadUnloadsThePreload()
    {
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);
        InstallFirmwareFt2();
        PreloadForGame();
        LoadedModule preload = Ft2Module ?? throw new InvalidOperationException("libSceFt2 was not preloaded");
        Assert.True(preload.LoaderPreload);
        Assert.True(_emu.Linker.TryGetFunctionExport(Ft2Library, Ft2Function, out _));

        SaveStates.Load(_emu, StatePath);

        Assert.Null(Ft2Module);
        Assert.DoesNotContain(_emu.Kernel.Objects.Snapshot().OfType<ModuleObject>(), mo => mo.Module.Path == PreloadPath);
        Assert.False(_emu.Linker.TryGetFunctionExport(Ft2Library, Ft2Function, out _));
        string check = _emu.StateModuleCheck ?? "";
        Assert.StartsWith("loaded", check, StringComparison.Ordinal);
        Assert.Contains("unloaded 1 preload(s) of this build the state does not have: SceLibft2 (vs0:sys/external/libSceFt2.suprx at 0x", check, StringComparison.Ordinal);
        Assert.Contains("state modules:", check, StringComparison.Ordinal);
        Assert.Contains("session modules:", check, StringComparison.Ordinal);
        Assert.Contains(Core.Capture.CaptureContext.StateModuleCheckPrefix + check, Core.Capture.CaptureContext.Describe(_emu, "stop of the recording"), StringComparison.Ordinal);
    }

    /// <summary>The way back: a state of this build, saved with the preload, loads with it, matched like any module.</summary>
    [Fact]
    public void AStateWithThePreloadLoadsWithIt()
    {
        InstallFirmwareFt2();
        PreloadForGame();
        Assert.NotNull(Ft2Module);
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);

        SaveStates.Load(_emu, StatePath);

        Assert.NotNull(Ft2Module);
        Assert.True(Ft2Module!.LoaderPreload);
        Assert.True(_emu.Linker.TryGetFunctionExport(Ft2Library, Ft2Function, out _));
        string check = _emu.StateModuleCheck ?? "";
        Assert.StartsWith("loaded", check, StringComparison.Ordinal);
        Assert.DoesNotContain("unloaded", check, StringComparison.Ordinal);
    }

    /// <summary>The same module loaded by the program after the save (not a preload) still refuses the state before
    /// anything stops, and the F8 line has the reason and both module lists.</summary>
    [Fact]
    public void TheSameModuleLoadedByTheProgramStillRefusesTheState()
    {
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);
        InstallFirmwareFt2();
        LoadedModule loaded = _emu.LoadModule(PreloadPath);
        Assert.False(loaded.LoaderPreload);

        SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Load(_emu, StatePath));

        Assert.Contains("were loaded here and are not in the state: SceLibft2", refused.Message, StringComparison.Ordinal);
        Assert.True(_emu.Running);
        Assert.NotNull(Ft2Module);
        string check = _emu.StateModuleCheck ?? "";
        Assert.StartsWith("refused", check, StringComparison.Ordinal);
        Assert.Contains("SceLibft2", check, StringComparison.Ordinal);
        Assert.Contains("state modules:", check, StringComparison.Ordinal);
        Assert.Contains("session modules:", check, StringComparison.Ordinal);
    }
}
