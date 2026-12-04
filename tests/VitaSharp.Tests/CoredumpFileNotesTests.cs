using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The notes of a .psp2dmp about the dump, the application, the console and the fibers (SceCoredump 3.74, 0x8100173c,
/// 0x81007ae4, 0x81001a2c, 0x81006d24 and 0x81004fcc), byte by byte. The fibers' data goes from libfiber's object in the game's
/// memory through SceUlobjMgr's table: before, VitaSharp kept it in the host and the dump had no fibers.
/// </summary>
[Collection("guest")]
public sealed class CoredumpFileNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint EntryA = 0x82000001, EntryB = 0x83000001;

    private readonly HleHarness _harness = new(fixture, "coredumpfile");

    public void Dispose() => _harness.Dispose();

    private Fiber Fibers => _harness.Module<Fiber>();

    private DebugPerf Objects => _harness.Module<DebugPerf>();

    private void MakeSystemProgram() => _harness.Emu.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);

    private List<(string Name, uint Type, byte[] Descriptor)> Notes(Action<uint>? fill = null)
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-file");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }

        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 0x34);
        fill?.Invoke(request);
        Assert.Equal(0, Call(bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        bridge.WaitForCoredumps();
        return VshBridge.ReadCoreNotes(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp"))));
    }

    /// <summary>The note's bytes after its version word.</summary>
    private static byte[] Body(List<(string Name, uint Type, byte[] Descriptor)> notes, string name, uint type, uint version)
    {
        (string Name, uint Type, byte[] Descriptor) note = Assert.Single(notes, n => n.Type == type);
        Assert.Equal((name, version), (note.Name, BitConverter.ToUInt32(note.Descriptor)));
        return note.Descriptor[4..];
    }

    private static byte[] Text(string text, int size)
    {
        byte[] bytes = new byte[size];
        Encoding.ASCII.GetBytes(text).CopyTo(bytes, 0);
        return bytes;
    }

    private static byte[] Words(params uint[] words) => words.SelectMany(BitConverter.GetBytes).ToArray();

    private uint String(string text)
    {
        uint address = _harness.Alloc(0x100);
        GuestMemory.WriteCString(address, text);
        return address;
    }

    private uint NewFiber(string name, uint entry, uint context, uint size)
    {
        uint fiber = _harness.Alloc(0x80);
        Assert.Equal(0, Call(Fibers, "_sceFiberInitializeImpl", fiber, String(name), entry, 0x11u, context, size, 0u, 0u));
        return fiber;
    }

    [Fact]
    public void AnApplicationsDump()
    {
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes(request =>
        {
            GuestMemory.W32(request + 0x14, 10);
            GuestMemory.W32(request + 0x18, String("PCSX00001"));
            GuestMemory.W32(request + 0x1C, 9);
            GuestMemory.W32(request + 0x20, String("Synthetic"));
            GuestMemory.W32(request + 0x24, 1203);
        });
        Assert.Equal(0x1000u, notes[0].Type);
        Assert.Equal([.. Words(0, 0x13, 1), .. new byte[0x18]], Body(notes, "COREFILE_INFO", 0x1000, 1));
        Assert.Equal(
            [.. Words(0), .. Text("PCSX00001", 10), .. Text("Synthetic", 0x80), .. Text("12.03", 6), .. new byte[0x100 - 0x94]],
            Body(notes, "APP_INFO", 0x101C, 6));
        Assert.DoesNotContain(notes, n => n.Type is 0x101A or 0x101D or 0x102F or 0x2000 or 0x1017);
    }

    /// <summary>A request that says nothing of the application: empty names and version 0.</summary>
    [Fact]
    public void AShortRequest()
    {
        byte[] body = Body(Notes(request => GuestMemory.W32(request, 0x14)), "APP_INFO", 0x101C, 6);
        Assert.Equal([.. new byte[0x8E], .. Text("00.00", 6), .. new byte[0x100 - 0x94]], body);
    }

    [Fact]
    public void ASystemProgramsDump()
    {
        MakeSystemProgram();
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        Assert.Equal([.. Words(0, 0x13, 2), .. new byte[0x18]], Body(notes, "COREFILE_INFO", 0x1000, 1));

        SystemServicesVsh system = _harness.Module<SystemServicesVsh>();
        uint product = (uint)Call(system, "ksceSblAimgrGetProductCode");
        uint sub = (uint)Call(system, "ksceSblAimgrGetProductSubCode");
        Assert.Equal([.. Words(0, product, sub), .. new byte[0x7C - 0xC]], Body(notes, "HW_INFO", 0x101A, 4));
        Assert.Equal(new byte[0x200], Body(notes, "BUILD_VER_INFO", 0x101D, 6));

        uint card = _harness.Alloc(0x3C);
        Assert.Equal(0, Call(system, "ksceMsifGetMediaInfo", card));
        byte[] expected =
        [
            .. Words(0x40, 0x24), .. Text("System Device VITA Card Info.", 0x20), .. Words(0x10014, 0), .. new byte[0x10], // no game card
            .. Words(0x70, 0x24), .. Text("System Device Memory Card Info.", 0x20), .. Words(0x10044, 1),
            .. GuestMemory.ReadSpan(card, 0x3C), .. Words(0),
        ];
        Assert.Equal(expected, Body(notes, "SYS_DEVICE_INFO", 0x102F, 0x11));
        uint[] types = notes.Select(n => n.Type).ToArray();
        int first = Array.IndexOf(types, 0x1001u);
        Assert.Equal([0x101Cu, 0x101Au, 0x101Du], types[(first + 1)..(first + 4)]);
    }

    /// <summary>A fiber that switched out (with its registers), the one the thread runs and one that never ran.</summary>
    [Fact]
    public unsafe void FiberInfo()
    {
        uint context = _harness.Alloc(0x1000);
        uint other = _harness.Alloc(0x1000);
        uint first = NewFiber("first", EntryA, context, 0x1000);
        uint second = NewFiber("second", EntryB, other, 0x1000);
        uint idle = NewFiber("a name of more than thirty-one characters", EntryA, 0, 0);
        uint thread = 0;
        _harness.OnGuest(t =>
        {
            thread = (uint)t.Uid;
            VitaSharp.Core.Cpu.CpuState* state = t.Core.State;
            Call(Fibers, "sceFiberRun", first, 0u, 0u);
            for (int register = 4; register <= 11; register++)
            {
                state->R[register] = 0x100u + (uint)register;
            }

            for (int register = 8; register <= 15; register++)
            {
                state->D[register] = 0x200u + (uint)register;
            }

            state->R[13] = context + 0xF00;
            state->R[14] = 0x82000205;
            state->Fpscr = 0x03000000;
            Call(Fibers, "sceFiberSwitch", second, 0u, 0u);
        });

        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] expected =
        [
            .. Words(3),
            .. Words(0, first), .. Text("first", 0x20), .. Words(2, context, 0x1000, EntryA, 0),
            .. Words(0x03000000, 0x104, 0x105, 0x106, 0x107, 0x108, 0x109, 0x10A, 0x10B, context + 0xF00, 0x82000205),
            .. Enumerable.Range(0x208, 8).SelectMany(d => BitConverter.GetBytes((ulong)d)),
            .. Words(0, second), .. Text("second", 0x20), .. Words(1, other, 0x1000, EntryB, thread), .. new byte[0xA8 - 0x3C],
            .. Words(0, idle), .. Text("a name of more than thirty-one ", 0x20), .. Words(0, 0, 0, EntryA, 0), .. new byte[0xA8 - 0x3C],
        ];
        Assert.Equal(expected, Body(notes, "FIBER_INFO", 0x1017, 2));
        uint[] types = notes.Select(n => n.Type).ToArray();
        Assert.Equal(0x1009u, types[Array.IndexOf(types, 0x1017u) - 1]);

        // the capture says the same without a dump
        List<string> lines = Fiber.CaptureLines(_harness.Emu);
        Assert.Contains($"(0x{thread:X}) runs 'second' at 0x{second:X8}, entry 0x{EntryB:X8}", lines[0]);
        Assert.Equal("fiber: 3 fibers, 1 switched out", lines[1]);
    }

    /// <summary>A finalized fiber leaves the list and its place goes to the next one; with none left there is no note.</summary>
    [Fact]
    public void AFinalizedFiberHasNoRecord()
    {
        Assert.Empty(Fiber.CaptureLines(_harness.Emu));
        uint first = NewFiber("first", EntryA, 0, 0);
        uint second = NewFiber("second", EntryA, 0, 0);
        Assert.Equal(0, Call(Fibers, "sceFiberFinalize", first));
        uint third = NewFiber("third", EntryA, 0, 0);
        byte[] body = Body(Notes(), "FIBER_INFO", 0x1017, 2);
        Assert.Equal((2u, third, second), (BitConverter.ToUInt32(body), BitConverter.ToUInt32(body, 8), BitConverter.ToUInt32(body, 8 + 0xA8)));

        Assert.Equal(0, Call(Fibers, "sceFiberFinalize", second));
        Assert.Equal(0, Call(Fibers, "sceFiberFinalize", third));
        Assert.DoesNotContain(Notes(), n => n.Type == 0x1017);
    }

    /// <summary>A fiber of a save state of a build without libfiber's layout has no index: ending it leaves the table as it
    /// is.</summary>
    [Fact]
    public void AnObjectWithoutTheLayout()
    {
        uint old = NewFiber("old", EntryA, 0, 0);
        uint kept = NewFiber("kept", EntryA, 0, 0);
        GuestMemory.Fill(old, 0, 0x80);
        Assert.Equal(0, Call(Fibers, "sceFiberFinalize", old));
        byte[] body = Body(Notes(), "FIBER_INFO", 0x1017, 2);
        Assert.Equal(2u, BitConverter.ToUInt32(body));
        Assert.Equal(new byte[0xA8], body[4..(4 + 0xA8)]); // the module's record of an object it cannot read
        Assert.Equal(kept, BitConverter.ToUInt32(body, 8 + 0xA8));
    }

    /// <summary>SceUlobjDbg, with which libult puts its objects in the same table (before, 0 without an index).</summary>
    [Fact]
    public void TheTableOfUserObjects()
    {
        uint index = _harness.Alloc(4);
        uint item = _harness.Alloc(0x80);
        Assert.Equal(unchecked((int)0x8001000E), Call(Objects, "SceUlobjDbg_D7F0F610", item, 0u, 0u));
        Assert.Equal(unchecked((int)0x80010016), Call(Objects, "SceUlobjDbg_D7F0F610", item + 4, 0u, index));
        Assert.Equal(unchecked((int)0x80010016), Call(Objects, "SceUlobjDbg_D7F0F610", item, 4u, index));
        Assert.Equal(0, Call(Objects, "SceUlobjDbg_D7F0F610", item, 2u, index));
        Assert.Equal(0u, GuestMemory.R32(index));
        Assert.Equal(0, Call(Objects, "SceUlobjDbg_D7F0F610", item, 0u, index));
        Assert.Equal(1u, GuestMemory.R32(index));
        Assert.Equal(0, Call(Objects, "SceUlobjDbg_F9C0F5DA", 0u));
        Assert.Equal(0, Call(Objects, "SceUlobjDbg_D7F0F610", item, 0u, index));
        Assert.Equal(0u, GuestMemory.R32(index));
        Assert.Equal(unchecked((int)0x80010016), Call(Objects, "SceUlobjDbg_F9C0F5DA", 0x1FFFFFFFu));
    }
}
