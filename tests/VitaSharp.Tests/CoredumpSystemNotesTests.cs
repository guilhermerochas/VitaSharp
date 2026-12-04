using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The notes of the system's data in a .psp2dmp (SceCoredump 3.74, builders 0x8100fed0, 0x81011210, 0x810104bc,
/// 0x810102b0, 0x81010424 and 0x8100a934): the process is dumped after the test put known data in their source, and the
/// note's bytes are the module's record. Before, the core file had none of them.
/// </summary>
[Collection("guest")]
public sealed class CoredumpSystemNotesTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "coredumpsystem");

    public void Dispose() => _harness.Dispose();

    private List<(string Name, uint Type, byte[] Descriptor)> Notes()
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-system");
        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 4);
        Assert.Equal(0, Call(bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        bridge.WaitForCoredumps();
        return VshBridge.ReadCoreNotes(File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp"))));
    }

    /// <summary>The note's bytes after its version word.</summary>
    private static byte[] Body(List<(string Name, uint Type, byte[] Descriptor)> notes, string name, uint type, uint version)
    {
        (string Name, uint Type, byte[] Descriptor) note = Assert.Single(notes, n => n.Type == type);
        Assert.Equal(name, note.Name);
        Assert.Equal(version, Word(note.Descriptor, 0));
        return note.Descriptor[4..];
    }

    private static uint Word(byte[] data, int offset) => BitConverter.ToUInt32(data, offset);

    [Fact]
    public void ExternalProcessInfo()
    {
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "EXTNL_PROC_INFO", 0x101E, 6);
        byte[] process = Body(notes, "PROCESS_INFO", 0x1002, 1);
        Assert.Equal(1u, Word(body, 0)); // an application's dump leaves the kernel's process out
        Assert.Equal((uint)_harness.Emu.Pid, Word(body, 4 + 4));
        Assert.Equal(0u, Word(body, 4 + 8));
        // the rest of the record is PROCESS_INFO's, one word further; no main module here: no path
        Assert.Equal(process[8..0x58], body[(4 + 0xC)..(4 + 0x5C)]);
        Assert.Equal(1u, Word(process, 8) & 1);
        Assert.NotEqual("", Encoding.ASCII.GetString(process, 0xC, 0x20).TrimEnd('\0'));
        Assert.Equal(4 + 0x5C + 0x10 + 0x114, body.Length);
        Assert.Equal(0x58 + 0x10 + 8, process.Length);
    }

    [Fact]
    public void ScreenshotInfo()
    {
        const int Width = 480, Height = 272, Pitch = 512;
        uint picture = _harness.Alloc(Pitch * Height * 4);
        GuestMemory.W32(picture, 0x11223344);
        GuestMemory.W32(picture + Pitch * 4, 0x55667788); // the second row: after the pitch, not the width
        uint frame = _harness.Alloc(0x18);
        uint[] words = [0x18, picture, Pitch, 0, Width, Height];
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(frame + (uint)i * 4, words[i]);
        }

        _harness.OnGuest(_ => Assert.Equal(0, Call(_harness.Module<Display>(), "sceDisplaySetFrameBuf", frame, 1u)));
        byte[] body = Body(Notes(), "SCREENSHOT_INFO", 0x102B, 8);
        Assert.Equal([0u, 0u, (uint)Width, (uint)Height, 0u], Enumerable.Range(0, 5).Select(i => Word(body, i * 4)));
        Assert.Equal(0x14 + Width * Height * 4, body.Length);
        Assert.Equal(0x11223344u, Word(body, 0x14));
        Assert.Equal(0x55667788u, Word(body, 0x14 + Width * 4));
    }

    [Fact]
    public void AProcessWithoutAPictureHasNoScreenshot() => Assert.DoesNotContain(Notes(), n => n.Type == 0x102B);

    [Fact]
    public void EventLogInfo()
    {
        uint data = _harness.Alloc(4);
        GuestMemory.W32(data, 0xCAFE0001);
        Assert.Equal(0, Call(_harness.Module<SystemServicesVsh>(), "ksceEventLogPut", 7, 8, 0x21, 0x43, 0x99u, data, 4u));
        byte[] body = Body(Notes(), "EVENT_LOG_INFO", 0x102C, 9);
        Assert.Equal(8 + 0x800, body.Length);
        Assert.Equal(0u, Word(body, 0));
        Assert.Equal(1u, Word(body, 4)); // the records
        Assert.Equal(0x00430021u, Word(body, 8 + 0x14));
        Assert.Equal(0x99u, Word(body, 8 + 0x38));
        Assert.Equal(0xCAFE0001u, Word(body, 8 + 0x40));
    }

    [Fact]
    public void GpuActivityInfo()
    {
        byte[] body = Body(Notes(), "GPU_ACT_INFO", 0x2001, 8);
        Assert.Equal(0u, Word(body, 0)); // never locked up
        Assert.Equal(0x810u, Word(body, 4));
        Assert.Equal(8 + 0x810, body.Length);
    }

    [Fact]
    public void TtyInfo2()
    {
        _harness.OnGuest(_ =>
        {
            foreach (char character in "note\n")
            {
                Call(_harness.Module<SysmemKernel>(), "ksceKernelDebugPutchar", (int)character);
            }
        });
        byte[] body = Body(Notes(), "TTY_INFO2", 0x1031, 0x13);
        Assert.Equal(0u, Word(body, 0));
        Assert.Equal(0x1000u, Word(body, 4));
        Assert.Equal(8 + 0x1000, body.Length);
        Assert.Equal("note\n", Encoding.ASCII.GetString(body, body.Length - 5, 5)); // the ring from its write position
    }

    /// <summary>One entry per note of the module's table, the missing ones with size 0.</summary>
    [Fact]
    public void SummaryInfo()
    {
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "SUMMARY_INFO", 0x102E, 0x11);
        Assert.Equal(50u, Word(body, 4));
        Assert.Equal(8 + 50 * 12, body.Length);
        Dictionary<uint, (uint Size, uint Written)> entries = Enumerable.Range(0, 50)
            .ToDictionary(i => Word(body, 8 + i * 12), i => (Word(body, 12 + i * 12), Word(body, 16 + i * 12)));
        foreach ((string _, uint type, byte[] descriptor) in notes.Where(n => entries.ContainsKey(n.Type) && n.Type != 0x102E))
        {
            uint size = (uint)descriptor.Length + 0x1C; // the note's header before its version word
            Assert.Equal((size, size), entries[type]);
        }

        Assert.Equal((0u, 0u), entries[0x1022]);
        Assert.Equal(((uint)body.Length + 0x20, 0u), entries[0x102E]);
    }
}
