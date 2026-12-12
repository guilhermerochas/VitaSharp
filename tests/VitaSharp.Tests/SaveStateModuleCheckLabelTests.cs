using VitaSharp.Core;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// The save state load's module check (the refusal, the log and the F8 line "state load modules:") names a plugin by
/// its index and file hash only, never by its module name or path, and says for each module of the state that is not
/// loaded the same way where the state has it and where this session has it. A phone refused one boot in five with
/// "1 module(s) of the state are not loaded the same way here", the plugin's path and the state's address only: where
/// the session had it loaded came from reading two logs side by side. Synthetic kernel module (SceModuleBuilder) and
/// <see cref="SyntheticTitle"/>.
/// </summary>
[Collection("guest")]
public sealed class SaveStateModuleCheckLabelTests : IDisposable
{
    private const string ModuleName = "VsCheckLabelModule";
    private const string FileName = "vschecklabel.skprx";
    private const string Label = "plugin 2 (kernel, 0123abcd)";
    private readonly HleHarness _harness;
    private readonly Emulator _emu;

    public SaveStateModuleCheckLabelTests(GuestMemoryFixture fixture)
    {
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        _harness = new HleHarness(fixture, "sslabel", kernelPlugins: true);
        _emu = _harness.Emu;
        _emu.LoadTitle(SyntheticTitle.Install(_harness.Root));
        _emu.Start();
    }

    public void Dispose()
    {
        _emu.Stop();
        _harness.Dispose();
    }

    private string StatePath => Path.Combine(_harness.Root, "state.vss");

    private LoadedModule LoadPlugin()
    {
        string dir = Path.Combine(_harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        var builder = new SceModuleBuilder(ModuleName);
        builder.ReturnConstant(7);
        string host = Path.Combine(dir, FileName);
        File.WriteAllBytes(host, builder.Build());
        return _emu.LoadModule("ur0:tai/" + FileName, kernel: true, host, Label);
    }

    private static uint FirstSegment(LoadedModule module) => module.Segments[0].Address;

    /// <summary>A plugin saved at one address and loaded at another in this session: the state is refused (its
    /// memory holds the old addresses), and the refusal and the F8 line say "plugin 2 (kernel, hash): state at X, here
    /// at Y" without the module's name or path anywhere.</summary>
    [Fact]
    public void APluginLoadedElsewhereIsNamedByItsLabelWithBothAddresses()
    {
        LoadedModule saved = LoadPlugin();
        uint stateAddress = FirstSegment(saved);
        SaveStates.Save(_emu, StatePath, timeoutMs: 60_000);

        // the same plugin loaded again elsewhere: its old place is taken
        _emu.UnloadModule(saved);
        uint blocker;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            blocker = _emu.Memory.TryAllocAt(stateAddress, 0x1000, "test:old place");
        }

        Assert.Equal(stateAddress, blocker);
        LoadedModule again = LoadPlugin();
        uint hereAddress = FirstSegment(again);
        Assert.NotEqual(stateAddress, hereAddress);

        SnapshotException refused = Assert.ThrowsAny<SnapshotException>(() => SaveStates.Load(_emu, StatePath));

        string check = _emu.StateModuleCheck ?? "";
        Assert.StartsWith("refused", check, StringComparison.Ordinal);
        Assert.Contains($"{Label}: state at 0x{stateAddress:X8}, here at 0x{hereAddress:X8}", check, StringComparison.Ordinal);
        Assert.Contains($"{Label}: state at 0x{stateAddress:X8}, here at 0x{hereAddress:X8}", refused.Message, StringComparison.Ordinal);
        foreach (string text in new[] { check, refused.Message })
        {
            Assert.DoesNotContain(ModuleName, text, StringComparison.Ordinal);
            Assert.DoesNotContain(FileName, text, StringComparison.Ordinal);
            Assert.DoesNotContain("ur0:tai", text, StringComparison.Ordinal);
        }

        Assert.Contains(Core.Capture.CaptureContext.StateModuleCheckPrefix + check, Core.Capture.CaptureContext.Describe(_emu, "stop of the recording"), StringComparison.Ordinal);
    }
}
