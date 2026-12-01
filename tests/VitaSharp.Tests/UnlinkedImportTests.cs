using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// An import no loaded module exports and FW 3.74 does not have: the FW 3.74 module manager leaves its stub "not
/// linked" (sub r12, pc, #8; mov pc, #0; only the first two words are written), a call jumps to address 0 with r12 =
/// the stub, and the stub is linked when a module exporting the function loads. VitaSharp links it the same way and
/// names it in the log and in the HLE summary that the F8 capture (hle_errors.txt) and the session report carry. A
/// firmware function the HLE does not implement is not such an import: it keeps its HLE stub, which returns 0.
/// </summary>
[Collection("guest")]
public sealed class UnlinkedImportTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint MissingLibrary = 0x0BADF00D, MissingFunction = 0x0BADC0DE;

    private readonly HleHarness _harness = new(fixture, "unlinked");

    public void Dispose() => _harness.Dispose();

    private LoadedModule Load(string file, byte[] image)
    {
        string dir = Path.Combine(_harness.Root, "ux0", "data");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, file), image);
        return _harness.Emu.LoadModule("ux0:data/" + file);
    }

    /// <summary>The import stub a <see cref="SceModuleBuilder.CallImport"/> function calls: its literal after the
    /// blx (push; ldr r3, [pc, #4]; blx r3; pop; literal).</summary>
    private static uint StubCalledBy(uint functionAddress) => GuestMemory.R32((functionAddress & ~1u) + 8);

    [Fact]
    public void AnImportWithoutAnExporterIsLeftUnlinkedAndNamed()
    {
        Assert.Null(NidDatabase.Lookup(MissingFunction)); // not a function of the firmware
        SceModuleBuilder builder = new SceModuleBuilder("UnlinkedCaller").Import("SceMissingLibrary", MissingLibrary, MissingFunction);
        int caller = builder.CallImport(0, 0);
        LoadedModule module = Load("unlinked.suprx", builder.Build());
        uint call = SceModuleBuilder.FunctionAddress(module.Segments[0].Address, caller);
        uint stub = StubCalledBy(call);

        Assert.Equal(Linker.UnlinkedStubWord0, GuestMemory.R32(stub)); // sub r12, pc, #8
        Assert.Equal(Linker.UnlinkedStubWord1, GuestMemory.R32(stub + 4)); // mov pc, #0
        Assert.Equal("SceMissingLibrary", DebugMode.UnlinkedImports[MissingFunction]);
        string line = Assert.Single(DebugMode.HleSummary(), l => l.Contains("UNLINKED import: NID 0x0BADC0DE", StringComparison.Ordinal));
        Assert.Contains("library SceMissingLibrary", line);
        Assert.Contains("sub r12, pc, #8; mov pc, #0", line);
        Assert.Contains("jumps to 0", line);
        Assert.False(DebugMode.UnlinkedImport(MissingFunction, "SceMissingLibrary", stub)); // once per NID

        // a call jumps to 0 (r12 = the stub), and the fault names the import
        _harness.OnGuest(t =>
        {
            GuestFaultException fault = Assert.Throws<GuestFaultException>(() => t.CallGuest(call));
            Assert.Contains("jump to unmapped address 0x00000000", fault.Message);
            Assert.Contains($"unlinked import stub 0x{stub:X8} (NID 0x0BADC0DE, library SceMissingLibrary)", fault.Message);
        });
    }

    [Fact]
    public void AModuleExportingTheFunctionLinksTheUnlinkedStub()
    {
        SceModuleBuilder builder = new SceModuleBuilder("UnlinkedCaller").Import("SceMissingLibrary", MissingLibrary, MissingFunction);
        int caller = builder.CallImport(0, 0);
        LoadedModule module = Load("unlinked.suprx", builder.Build());
        uint call = SceModuleBuilder.FunctionAddress(module.Segments[0].Address, caller);
        uint stub = StubCalledBy(call);
        Assert.Equal(Linker.UnlinkedStubWord0, GuestMemory.R32(stub));

        SceModuleBuilder provider = new SceModuleBuilder("MissingProvider");
        int function = provider.ReturnConstant(42);
        Load("provider.suprx", provider.Start(0).Export("SceMissingLibrary", MissingLibrary, 0x0001, (MissingFunction, function)).Build());

        Assert.NotEqual(Linker.UnlinkedStubWord0, GuestMemory.R32(stub));
        _harness.OnGuest(t => Assert.Equal(42u, t.CallGuest(call)));
    }

    [Fact]
    public void AFirmwareFunctionTheHleDoesNotImplementKeepsItsHleStubAndReturnsZero()
    {
        // a function of the firmware's NID table without an HLE implementation: the firmware has it, so the HLE answers
        NidInfo firmware = FirstUnimplementedFirmwareFunction();
        SceModuleBuilder builder = new SceModuleBuilder("FirmwareCaller").Import(firmware.Library, 0x0BADF00E, firmware.Nid);
        int caller = builder.CallImport(0, 0);
        LoadedModule module = Load("firmware.suprx", builder.Build());
        uint call = SceModuleBuilder.FunctionAddress(module.Segments[0].Address, caller);
        uint stub = StubCalledBy(call);

        Assert.Equal(0xEF000000u, GuestMemory.R32(stub) & 0xFF000000); // svc #index
        Assert.Equal(firmware.Nid, GuestMemory.R32(stub + 8));
        _harness.OnGuest(t => Assert.Equal(0u, t.CallGuest(call)));
        Assert.False(DebugMode.UnlinkedImports.ContainsKey(firmware.Nid));
    }

    private NidInfo FirstUnimplementedFirmwareFunction()
    {
        foreach (NidInfo info in NidDatabase.All)
        {
            if (!_harness.Emu.Hle.Implements(info.Nid))
            {
                return info;
            }
        }

        throw new InvalidOperationException("no unimplemented firmware function found");
    }
}
