using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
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

    private List<(string Name, uint Type, byte[] Descriptor)> Notes(uint waitWord = 0)
    {
        VshBridge bridge = _harness.Module<VshBridge>();
        string folder = Path.Combine(_harness.Root, "cores-system");
        bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        GuestMemory.W32(request, 0x34);
        GuestMemory.W32(request + 0x28, waitWord);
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

    /// <summary>The main module's path (padded to 4) and fingerprint follow the record, then the budget word.</summary>
    [Fact]
    public void ProcessInfoNamesTheMainModule()
    {
        System.Reflection.PropertyInfo main = typeof(Emulator).GetProperty(nameof(Emulator.MainModule))!;
        main.SetValue(_harness.Emu, new LoadedModule { Name = "synthetic", Path = "app0:eboot.bin", ModuleNid = 0xCAFE1234, ImageHash = 0x1122334455667788 });
        try
        {
            byte[] process = Body(Notes(), "PROCESS_INFO", 0x1002, 1);
            Assert.Equal(0x58 + 0x10 + 0x10 + 8, process.Length);
            Assert.Equal(0xCAFE1234u, Word(process, 0x38));
            Assert.Equal("app0:eboot.bin\0\0", Encoding.ASCII.GetString(process, 0x58, 0x10));
            Assert.Equal(0x1122334455667788ul, BitConverter.ToUInt64(process, 0x68));
            Assert.Equal(0xFFul, BitConverter.ToUInt64(process, 0x78));
        }
        finally
        {
            main.SetValue(_harness.Emu, null);
        }
    }

    /// <summary>The metadata segment (program header 0x6FFFFF00) of each module, padded to 4; a module without one has
    /// only its uid and a size of 0, as the module manager's answer 0x8002D01C.</summary>
    [Fact]
    public void MetaDataInfo()
    {
        Assert.DoesNotContain(Notes(), n => n.Type == 0x1019); // no module
        Directory.Delete(Path.Combine(_harness.Root, "cores-system"), true);
        LoadedModule with = Load([1, 2, 3, 4, 5]);
        var without = new LoadedModule { Name = "plain" };
        without.Uid = _harness.Emu.Kernel.Objects.Register(new ModuleObject(without));
        _harness.Emu.Kernel.Modules[without.Uid] = without;

        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "META_DATA_INFO", 0x1019, 2);
        Assert.Equal(4 + 8 + 8 + 8 + 0x400, body.Length);
        Assert.Equal((2u, (uint)with.Uid, 5u), (Word(body, 0), Word(body, 4), Word(body, 8)));
        Assert.Equal([1, 2, 3, 4, 5, 0, 0, 0], body[12..20]);
        Assert.Equal(((uint)without.Uid, 0u), (Word(body, 20), Word(body, 24)));
        int index = notes.FindIndex(n => n.Type == 0x1019);
        Assert.Equal((0x1006u, 0x1007u), (notes[index - 1].Type, notes[index + 1].Type));

        uint answer = _harness.Alloc(8);
        ModulemgrKernel modulemgr = _harness.Module<ModulemgrKernel>();
        Assert.Equal(0, Call(modulemgr, "ksceKernelGetMetaDataForDebugger", _harness.Emu.Pid, with.Uid, answer, answer + 4));
        Assert.Equal([1, 2, 3, 4, 5], GuestMemory.ReadSpan(GuestMemory.R32(answer), (int)GuestMemory.R32(answer + 4)).ToArray());
        Assert.Equal(unchecked((int)0x8002D01C), Call(modulemgr, "ksceKernelGetMetaDataForDebugger", _harness.Emu.Pid, without.Uid, answer, answer + 4));
        Assert.Equal((0u, 0u), (GuestMemory.R32(answer), GuestMemory.R32(answer + 4)));
    }

    /// <summary>A relocatable module without exports and imports, with a metadata segment, loaded into the process.</summary>
    private LoadedModule Load(byte[] metaData)
    {
        const int Segment = 0x100, SegmentSize = 0x100;
        byte[] elf = [.. new byte[Segment + SegmentSize], .. metaData];
        uint[] load = [1, Segment, 0, 0, SegmentSize, SegmentSize, 5, 0x1000];
        uint[] data = [0x6FFFFF00, Segment + SegmentSize, 0, 0, (uint)metaData.Length, 0, 0, 0x10];
        BinaryPrimitives.WriteUInt32LittleEndian(elf, 0x464C457F);
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(16), 0xFE04); // ET_SCE_RELEXEC
        BinaryPrimitives.WriteInt32LittleEndian(elf.AsSpan(28), 0x34); // the program headers
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(44), 2);
        Buffer.BlockCopy(load, 0, elf, 0x34, 32);
        Buffer.BlockCopy(data, 0, elf, 0x34 + 32, 32);
        "metadata"u8.CopyTo(elf.AsSpan(Segment + 4)); // module_info's name
        LoadedModule module = ModuleLoader.Load(elf, "app0:metadata.suprx", _harness.Emu.Memory, _harness.Emu.Linker, 0);
        module.Uid = _harness.Emu.Kernel.Objects.Register(new ModuleObject(module));
        _harness.Emu.Kernel.Modules[module.Uid] = module;
        return module;
    }

    private uint Code(params uint[] words)
    {
        uint code = _harness.Alloc((uint)words.Length * 4);
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(code + (uint)i * 4, words[i]);
        }

        return code;
    }

    /// <summary>The handler the process registered runs while the process is suspended, with its argument, and what it
    /// writes is in the note; a request whose word 10 is -1 or -2, or a process without a handler, has no note.</summary>
    [Fact]
    public void UserInfoHasWhatTheHandlerWrites()
    {
        SystemSoftware software = _harness.Module<SystemSoftware>();
        uint data = _harness.Str("synthetic user data");
        uint stub = _harness.Alloc(0x10);
        Linker.WriteHleStub(stub, _harness.Emu.Hle.GetHleFunctionIndex(0xDF335DCF, 0x2646E9D8, "SceCoredumpNounlink"), 0xDF335DCF);
        // mov r1, #19; ldr r12, [pc]; bx r12: sceCoredumpWriteUserData(the handler's argument, 19)
        uint handler = Code(0xE3A01013, 0xE59FC000, 0xE12FFF1C, stub);
        _harness.OnGuest(_ =>
        {
            Assert.Equal(unchecked((int)0x800A0000), Call(software, "sceCoredumpRegisterCoredumpHandler", 0u, 0x1000u, data));
            Assert.Equal(unchecked((int)0x800A0000), Call(software, "sceCoredumpRegisterCoredumpHandler", handler, 0x800u, data));
            Assert.Equal(0, Call(software, "sceCoredumpRegisterCoredumpHandler", handler, 0x1000u, data));
            Assert.Equal(unchecked((int)0x800A0002), Call(software, "sceCoredumpRegisterCoredumpHandler", handler, 0x1000u, data));
            Assert.Equal(unchecked((int)0x800A0003), Call(software, "sceCoredumpWriteUserData", data, 4u)); // no dump
        });
        List<(string Name, uint Type, byte[] Descriptor)> notes = Notes();
        byte[] body = Body(notes, "USER_INFO", 0x1022, 6);
        Assert.Equal(8 + 0x4000, body.Length);
        Assert.Equal(0u, Word(body, 0));
        Assert.Equal(19u, Word(body, 4));
        Assert.Equal("synthetic user data\0", Encoding.ASCII.GetString(body, 8, 20));
        int index = notes.FindIndex(n => n.Type == 0x1022);
        Assert.Equal((0x101Eu, 0x102Au), (notes[index - 1].Type, notes[index + 1].Type));

        Directory.Delete(Path.Combine(_harness.Root, "cores-system"), true);
        Assert.DoesNotContain(Notes(0xFFFFFFFF), n => n.Type == 0x1022);
        Directory.Delete(Path.Combine(_harness.Root, "cores-system"), true);
        _harness.OnGuest(_ => Assert.Equal(0, Call(software, "sceCoredumpUnregisterCoredumpHandler")));
        Assert.DoesNotContain(Notes(), n => n.Type == 0x1022);
    }

    /// <summary>A retail unit keeps no TTY text of a process (SceTty2uart is not resident): zeros. With the handler at
    /// sysroot +0x388 the note has what it gives for (pid, buffer, 0x1000).</summary>
    [Fact]
    public void TtyInfo()
    {
        byte[] body = Body(Notes(), "TTY_INFO", 0x102A, 8);
        Assert.Equal((0u, 0x1000u), (Word(body, 0), Word(body, 4)));
        Assert.Equal(new byte[0x1000], body[8..]);

        Directory.Delete(Path.Combine(_harness.Root, "cores-system"), true);
        // str r0, [r1]; str r2, [r1, #4]; bx lr, in kernel memory as a kernel module's
        uint handler = _harness.Emu.Memory.Alloc(0x1000, "kernel:test-tty", MemoryRegion.Kernel);
        GuestMemory.W32(handler, 0xE5810000);
        GuestMemory.W32(handler + 4, 0xE5812004);
        GuestMemory.W32(handler + 8, 0xE12FFF1E);
        Invoke(_harness.Emu.KernelHost.Hle.Modules.OfType<SysmemKernel>().Single(), "SetSysrootWord", 0x388u, handler);
        body = Body(Notes(), "TTY_INFO", 0x102A, 8);
        Assert.Equal((uint)_harness.Emu.Pid, Word(body, 8));
        Assert.Equal(0x1000u, Word(body, 12));
    }

    /// <summary>libult's runtime and its ulthread, as libult leaves them in the table SceUlobjMgr gives it.</summary>
    [Fact]
    public void UltInfo()
    {
        uint thread = _harness.Alloc(0xB8);
        GuestMemory.WriteCString(thread, "worker");
        GuestMemory.Write<ushort>(thread + 0xA0, 2); // the debugger's state 4
        GuestMemory.W32(thread + 0xA8, 0x81000101);
        GuestMemory.W32(thread + 0xAC, 0x1111);
        GuestMemory.W32(thread + 0xB0, 0x2222);
        uint runtime = _harness.Alloc(0x38);
        GuestMemory.WriteCString(runtime, "runtime");
        GuestMemory.W32(runtime + 0x20, 3);
        GuestMemory.W32(runtime + 0x2C, 1);
        GuestMemory.W32(runtime + 0x30, _harness.Word(thread));
        uint result = _harness.Alloc(4);
        Assert.Equal(0, Call(_harness.Module<DebugPerf>(), "_sceUlobjMgrStartSupportingUserlevelObject", 0x10u, 0x3600011u, result));
        GuestMemory.W32(GuestMemory.R32(result) + 0x10, runtime | 4 | 1);

        byte[] body = Body(Notes(), "ULT_INFO", 0x1018, 2);
        Assert.Equal(4 + 0x34 + 0x44, body.Length);
        Assert.Equal(1u, Word(body, 0));
        Assert.Equal(runtime, Word(body, 4 + 4));
        Assert.Equal("runtime", Encoding.ASCII.GetString(body, 4 + 8, 0x20).TrimEnd('\0'));
        Assert.Equal([3u, 1u, 1u], Enumerable.Range(0, 3).Select(i => Word(body, 4 + 0x28 + i * 4)));
        const int Thread = 4 + 0x34;
        Assert.Equal(thread, Word(body, Thread + 4));
        Assert.Equal("worker", Encoding.ASCII.GetString(body, Thread + 8, 0x20).TrimEnd('\0'));
        Assert.Equal([4u, 0x81000101u, 0x1111u, 0u, 0x2222u, thread + 0x20, 0u], Enumerable.Range(0, 7).Select(i => Word(body, Thread + 0x28 + i * 4)));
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
