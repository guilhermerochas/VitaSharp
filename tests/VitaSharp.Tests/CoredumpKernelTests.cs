using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceCoredumpForDriver (SceCoredump 3.74): the CAF contexts are the VSH bridge's (one table, sizes as arguments), the
/// IV comes from the random generator (16 bytes only), the crash report is ux0:data/crash_report.caf (removed by the
/// delete), and dump requests are refused without the QA flag (0x80020008).
/// </summary>
[Collection("guest")]
public sealed class CoredumpKernelTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "coredumpk");

    public void Dispose() => _harness.Dispose();

    private VshBridge Bridge => _harness.Module<VshBridge>();

    [Fact]
    public void EveryExportHasAnEntry()
    {
        var bindings = HleBindings.Modules.SelectMany(m => m.Bindings()).Where(b => b.Library == "SceCoredumpForDriver").ToList();
        Assert.Equal(21, bindings.Count);
        Assert.Equal(21, bindings.Select(b => b.Nid).Distinct().Count());
    }

    [Fact]
    public void KernelAndBridgeShareTheContexts()
    {
        int ctx = Call(Bridge, "ksceCoredumpCafContextCreate");
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderInit", ctx, 1u));
        uint data = _harness.Alloc(0x40);
        GuestMemory.Fill(data, 0x5A, 0x40);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderTransform", ctx, data, 0x40u));
        uint kernelDigest = _harness.Alloc(0x20);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafHeaderFinal", ctx, kernelDigest, 0x20u));

        // the bridge's calls on the same context give the same HMAC for the same bytes
        Assert.Equal(0, Call(Bridge, "vshCoredumpCafHeaderInit", ctx, 1u));
        Assert.Equal(0, Call(Bridge, "_vshCoredumpCafHeaderTransform", ctx, data, _harness.Word(0x40)));
        uint bridgeDigest = _harness.Alloc(0x20);
        Assert.Equal(0, Call(Bridge, "_vshCoredumpCafHeaderFinal", ctx, bridgeDigest, _harness.Word(0x20)));
        Assert.Equal(GuestMemory.ReadSpan(kernelDigest, 0x20).ToArray(), GuestMemory.ReadSpan(bridgeDigest, 0x20).ToArray());

        uint iv = _harness.Alloc(0x10);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentInit", ctx, 2u, 1, 3u, iv, 0x10u));
        uint output = _harness.Alloc(0x40);
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentTransform", ctx, data, output, 0x40u));
        Assert.NotEqual(GuestMemory.ReadSpan(data, 0x40).ToArray(), GuestMemory.ReadSpan(output, 0x40).ToArray());
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafSegmentFinal", ctx, kernelDigest, 0x20u));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafContextDestroy", ctx));
        Assert.Equal(SceError.UNKNOWN_UID, Call(Bridge, "ksceCoredumpCafContextDestroy", ctx));
        Assert.Equal(SceError.UNKNOWN_UID, Call(Bridge, "ksceCoredumpCafHeaderTransform", ctx, data, 0x10u));
    }

    [Fact]
    public void TheIvIsSixteenRandomBytes()
    {
        uint iv = _harness.Alloc(0x10);
        GuestMemory.Fill(iv, 0, 0x10);
        Assert.Equal(unchecked((int)0x80010016), Call(Bridge, "ksceCoredumpCafCreateIv", iv, 8u));
        Assert.Equal(unchecked((int)0x80010016), Call(Bridge, "ksceCoredumpCafCreateIv", 0u, 0x10u));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafCreateIv", iv, 0x10u));
        Assert.Contains(GuestMemory.ReadSpan(iv, 0x10).ToArray(), b => b != 0);
    }

    [Fact]
    public void TheCrashReportIsRemovedByBothCalls()
    {
        string? host = _harness.Emu.Vfs.Resolve("ux0:data/crash_report.caf", true);
        Assert.NotNull(host);
        Directory.CreateDirectory(Path.GetDirectoryName(host!)!);
        File.WriteAllText(host!, "caf");
        Assert.Equal(0, Call(Bridge, "ksceCoredumpDeleteCrashReportCaf"));
        Assert.False(File.Exists(host));
        Assert.Equal(SceError.IO_ENOENT, Call(Bridge, "ksceCoredumpDeleteCrashReportCaf"));
        File.WriteAllText(host!, "caf");
        Assert.Equal(0, Call(Bridge, "vshCoredumpDeleteCrashReportCaf"));
        Assert.False(File.Exists(host));
    }

    [Fact]
    public void DumpsAreRefusedAndTheSessionIsKept()
    {
        Assert.Equal(SceError.ILLEGAL_PERMISSION, Call(Bridge, "ksceCoredumpCreateDump", 0, 0u, 0u, 0u, 0u));
        Assert.Equal(unchecked((int)0x80010016), Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, 0u, 0u)); // no request
        Assert.Equal(1, Call(Bridge, "ksceCoredump_097AA37D"));
        int session = Call(Bridge, "ksceCoredump_13EF8516", 0u);
        Assert.True(session > 0);
        Assert.Equal(0, Call(Bridge, "ksceCoredump_12392973", session, 0u, 0u, 0u));
        Assert.Equal(0, Call(Bridge, "ksceCoredump_10863B61", session));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafInit"));
        Assert.Equal(0, Call(Bridge, "ksceCoredumpCafFinal"));
    }

    /// <summary>FW 3.74 SceCoredump checks a dump request before it queues it (size word, the name and data buffers of
    /// a 0x34-byte request, the dump level 0/1/2/10 and its buffer, then the target): an invalid one is 0x80010016,
    /// a valid one is refused because no core file is kept (0x80020008). Before, every request was 0x80020008.</summary>
    [Theory]
    [InlineData("ksceCoredump_A7D214A7")]
    [InlineData("ksceCoredump_D064F6DC")]
    public void DumpRequestsAreCheckedAsTheFirmware(string name)
    {
        const int Invalid = unchecked((int)0x80010016);
        uint request = _harness.Alloc(0x40);
        uint buffer = _harness.Alloc(0x10);
        void Request(uint size, uint level = 0, params (int Word, uint Value)[] words)
        {
            GuestMemory.Fill(request, 0, 0x40);
            GuestMemory.W32(request, size);
            GuestMemory.W32(request + 8, level);
            foreach ((int word, uint value) in words)
            {
                GuestMemory.W32(request + (uint)word * 4, value);
            }
        }

        Request(3);
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));
        Request(4);
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, 0u, request));             // no target
        Assert.Equal(SceError.ILLEGAL_PERMISSION, Call(Bridge, name, 0, 0u, buffer, request));
        Request(0x14, 3);
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // level 3
        Request(0x10, 3);
        Assert.Equal(SceError.ILLEGAL_PERMISSION, Call(Bridge, name, 0, 0u, buffer, request)); // too short to carry a level
        Request(0x14, 10, (3, 0x401), (4, buffer));
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // level 10, more than 0x400
        Request(0x14, 10, (3, 0x10));
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // level 10 without its buffer
        Request(0x14, 10, (3, 0x10), (4, buffer));
        Assert.Equal(SceError.ILLEGAL_PERMISSION, Call(Bridge, name, 0, 0u, buffer, request));
        Request(0x34, 2, (5, 0xB), (6, buffer));
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // 11 names
        Request(0x34, 2, (5, 1));
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // names without their buffer
        Request(0x34, 2, (7, 0x81), (8, buffer));
        Assert.Equal(Invalid, Call(Bridge, name, 0, 0u, buffer, request));         // more than 0x80 bytes of data
        Request(0x34, 2, (5, 1), (6, buffer), (7, 0x80), (8, buffer));
        Assert.Equal(SceError.ILLEGAL_PERMISSION, Call(Bridge, name, 0, 0u, buffer, request));
    }

    /// <summary>
    /// FW 3.74 SceCoredump's queue: a checked request takes one of the two request slots and goes to the dump thread,
    /// which writes the process's core file (psp2core-*.psp2dmp, written as .tmp and renamed) and frees the slot; with
    /// both slots taken the request is 0x8001000C. Here the files go to the folder the user names
    /// (VITASHARP_COREDUMP_DIR); the file is an ELF core (ET_CORE, EM_ARM) with the process's memory blocks. Before,
    /// every request was refused.
    /// </summary>
    [Fact]
    public void DumpRequestsTakeTheTwoSlotsAndWriteTheCoreFile()
    {
        string folder = Path.Combine(_harness.Root, "cores");
        Bridge.CoredumpDirectory = folder;
        using var gate = new ManualResetEventSlim(false);
        Bridge.CoredumpGate = gate;
        uint request = _harness.Alloc(0x40);
        uint target = _harness.Alloc(0x10);
        GuestMemory.W32(request, 8);
        GuestMemory.W32(request + 4, VshBridge.DumpMaskBlocks);

        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, target, request));
        Assert.Equal(0, Call(Bridge, "ksceCoredump_D064F6DC", 0, 0u, target, request));
        Assert.Equal(unchecked((int)0x8001000C), Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, target, request)); // both slots taken

        gate.Set();
        Bridge.WaitForCoredumps();
        Bridge.CoredumpGate = null;
        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, target, request));          // a slot is free again
        Bridge.WaitForCoredumps();

        string[] cores = Directory.GetFiles(folder, "psp2core-*.psp2dmp");
        Assert.Equal(3, cores.Length);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
        byte[] core = File.ReadAllBytes(cores[0]);
        Assert.Equal(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 1 }, core[..6]);
        Assert.Equal(4, BitConverter.ToUInt16(core, 0x10));      // ET_CORE
        Assert.Equal(40, BitConverter.ToUInt16(core, 0x12));     // EM_ARM
        int programHeaders = BitConverter.ToUInt16(core, 0x2C);
        Assert.True(programHeaders >= 2, $"{programHeaders} program headers");
        Assert.Equal(4u, BitConverter.ToUInt32(core, 0x34));      // the first is the note
        Assert.Equal(1u, BitConverter.ToUInt32(core, 0x54));      // then the memory blocks
        Assert.Matches(@"psp2core-\d{10}-0x[0-9a-f]{10}-.+\.psp2dmp$", Path.GetFileName(cores[0]));
    }

    /// <summary>Writes one dump of the harness's process (a free slot, a core folder) and returns the core file.</summary>
    private byte[] DumpOnce(string folderName)
    {
        string folder = Path.Combine(_harness.Root, folderName);
        Bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        uint target = _harness.Alloc(0x10);
        GuestMemory.W32(request, 8);
        GuestMemory.W32(request + 4, VshBridge.DumpMaskBlocks);
        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, target, request));
        Bridge.WaitForCoredumps();
        return File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp")));
    }

    /// <summary>
    /// FW 3.74 SceCoredump writes its notes into the .psp2dmp (the note header 0x81011774: namesz 0x10, descsz = size -
    /// 0x1C, the type, the name, the version word first in the descriptor), in the order of the module's table:
    /// THREAD_INFO 0x1003 v0x12, the synchronization objects (CoredumpSyncNotesTests), THREAD_REG_INFO 0x1004 v0x11,
    /// PROCESS_INFO 0x1002 v1, SYSTEM_INFO 0x1001 v4, STACK_INFO 0x101B v4, MODULE_INFO 0x1005 v1,
    /// LIBRARY_INFO 0x1006 v6, MEM_BLK_INFO 0x1007 v1, FILE_INFO 0x1009 v5, the system's data (CoredumpSystemNotesTests)
    /// and KERNEL_INFO 0x3000 v8. Read back from the file: each record carries the process's data (pid, a thread's 200-byte
    /// record and its 0x178-byte registers, the memory blocks, an open file). Before, the file had only the VITASHARP text
    /// note.
    /// </summary>
    [Fact]
    public unsafe void TheCoreFileCarriesTheFirmwareNotes()
    {
        GuestThread thread = _harness.Emu.Kernel.CreateThread("dumped", 0x81000000, 0x10000100, 0x4000, 0, 0);
        thread.Core.State->R[0] = 0x11223344;
        thread.Core.State->R[15] = 0x81000010;
        thread.Core.State->D[31] = 0x0123456789ABCDEF;
        IoFileMgr io = _harness.Module<IoFileMgr>();
        int fd = Call(io, "sceIoOpen", "ux0:data/coredump-open.bin", 0x0602, 0x1B6);
        Assert.True(fd >= 0, $"open: 0x{fd:X8}");

        byte[] core = DumpOnce("cores-notes");
        Call(io, "sceIoClose", fd);
        List<(string Name, uint Type, byte[] Descriptor)> notes = VshBridge.ReadCoreNotes(core);
        (string Name, uint Type, uint Version)[] expected =
        [
            ("COREFILE_INFO", 0x1000u, 1u), ("THREAD_INFO", 0x1003u, 0x12u), ("THREAD_REG_INFO", 0x1004u, 0x11u), ("PROCESS_INFO", 0x1002u, 1u),
            ("SYSTEM_INFO", 0x1001u, 4u), ("APP_INFO", 0x101Cu, 6u), ("STACK_INFO", 0x101Bu, 4u), ("MODULE_INFO", 0x1005u, 1u), ("LIBRARY_INFO", 0x1006u, 6u),
            ("MEM_BLK_INFO", 0x1007u, 1u), ("FILE_INFO", 0x1009u, 5u),
            ("EXTNL_PROC_INFO", 0x101Eu, 6u), ("TTY_INFO", 0x102Au, 8u), ("EVENT_LOG_INFO", 0x102Cu, 9u), ("GPU_ACT_INFO", 0x2001u, 8u),
            ("TTY_INFO2", 0x1031u, 0x13u), ("SUMMARY_INFO", 0x102Eu, 0x11u), ("KERNEL_INFO", 0x3000u, 8u),
        ];
        Assert.Equal(expected.Length + 1, notes.Count); // and the VITASHARP text note last
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Name, notes[i].Name);
            Assert.Equal(expected[i].Type, notes[i].Type);
            Assert.Equal(expected[i].Version, BitConverter.ToUInt32(notes[i].Descriptor, 0));
        }

        Assert.Equal("VITASHARP", notes[^1].Name);

        byte[] system = notes[4].Descriptor;
        Assert.Equal(4 + 0x5C, system.Length);
        Assert.Equal(0x03740011u, BitConverter.ToUInt32(system, 4 + 4));

        byte[] process = notes[3].Descriptor;
        Assert.Equal(_harness.Emu.Pid, BitConverter.ToInt32(process, 4 + 4));

        byte[] threads = notes[1].Descriptor;
        int count = BitConverter.ToInt32(threads, 4);
        Assert.Equal(4 + 4 + (count * 200), threads.Length);
        int index = Enumerable.Range(0, count).Single(i => BitConverter.ToInt32(threads, 8 + (i * 200) + 4) == thread.Uid);
        int record = 8 + (index * 200);
        Assert.Equal(200, threads[record]);
        Assert.Equal("dumped", System.Text.Encoding.ASCII.GetString(threads, record + 8, 32).TrimEnd('\0'));
        Assert.Equal(0x81000000u, BitConverter.ToUInt32(threads, record + 0x30));
        Assert.Equal(0x81000010u, BitConverter.ToUInt32(threads, record + 0x9C));

        byte[] registers = notes[2].Descriptor;
        Assert.Equal(count, BitConverter.ToInt32(registers, 4));
        int registerRecord = 8 + (index * 0x178);
        Assert.Equal(0x178u, BitConverter.ToUInt32(registers, registerRecord));
        Assert.Equal(thread.Uid, BitConverter.ToInt32(registers, registerRecord + 4));
        Assert.Equal(0x11223344u, BitConverter.ToUInt32(registers, registerRecord + 8));
        Assert.Equal(0x81000010u, BitConverter.ToUInt32(registers, registerRecord + 8 + (15 * 4)));
        Assert.Equal(0x0123456789ABCDEFul, BitConverter.ToUInt64(registers, registerRecord + 0x54 + (31 * 8)));

        byte[] blocks = notes[9].Descriptor;
        int loads = BitConverter.ToUInt16(core, 0x2C) - 1;
        Assert.Equal(loads, BitConverter.ToInt32(blocks, 4));
        Assert.Equal(4 + 4 + (loads * 0x48), blocks.Length);
        uint firstLoadAddress = BitConverter.ToUInt32(core, 0x34 + 0x20 + 8);
        Assert.Equal(firstLoadAddress, BitConverter.ToUInt32(blocks, 8 + 0x2C));

        byte[] files = notes[10].Descriptor;
        Assert.True(BitConverter.ToInt32(files, 4) >= 1);
        Assert.Equal(fd, BitConverter.ToInt32(files, 8 + 4));
        int pathLength = BitConverter.ToInt32(files, 8 + 0x48);
        Assert.Equal("ux0:data/coredump-open.bin", System.Text.Encoding.UTF8.GetString(files, 8 + 0x48 + 4, pathLength - 1));

        byte[] kernel = notes[17].Descriptor;
        int textLength = BitConverter.ToInt32(kernel, 4 + 4);
        Assert.True(textLength > 0);
        Assert.True(kernel.Length >= 4 + 8 + textLength);
    }

    /// <summary>FW 3.74's crash path suspends the process (ksceKernelSuspendProcess(pid, 0x11)) before its dump is
    /// queued and resumes it when the file is written; a process that was suspended already stays suspended. Before,
    /// the process ran on while its memory and registers were copied.</summary>
    [Fact]
    public void TheProcessIsSuspendedWhileItIsDumped()
    {
        Bridge.CoredumpDirectory = Path.Combine(_harness.Root, "cores-suspend");
        using var gate = new ManualResetEventSlim(false);
        Bridge.CoredumpGate = gate;
        uint request = _harness.Alloc(0x40);
        uint target = _harness.Alloc(0x10);
        GuestMemory.W32(request, 4);
        Assert.False(_harness.Emu.Suspended);

        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, target, request));
        Assert.True(_harness.Emu.Suspended); // held while the dump is pending
        gate.Set();
        Bridge.WaitForCoredumps();
        Assert.False(_harness.Emu.Suspended); // resumed once it is written

        Bridge.CoredumpGate = null;
        _harness.Emu.Suspend();
        Assert.Equal(0, Call(Bridge, "ksceCoredump_D064F6DC", 0, 0u, target, request));
        Bridge.WaitForCoredumps();
        Assert.True(_harness.Emu.Suspended); // it was suspended before: it stays so
        _harness.Emu.Resume();
    }

    /// <summary>FW 3.74 NID_EF20949F keeps a crashed thread's 200-byte record (its info: +4 the thread uid, +8 the pid)
    /// in a ring of 0xC0 slots, and the dump's THREAD_INFO uses that record for the thread: the record handed in while
    /// the thread was at one pc is the one in the core file after it ran on. NULL is 0x80010069. Before, every call
    /// was refused (0x80020008).</summary>
    [Fact]
    public unsafe void TheCrashThreadRecordIsTheOneTheDumpUses()
    {
        Assert.Equal(unchecked((int)0x80010069), Call(Bridge, "ksceCoredump_EF20949F", 0u));
        GuestThread thread = _harness.Emu.Kernel.CreateThread("crashed", 0x81000000, 0x10000100, 0x4000, 0, 0);
        thread.Core.State->R[15] = 0x81000100; // the pc at the crash
        uint info = _harness.Alloc(0x128);
        GuestMemory.W32(info, 0x128);
        GuestMemory.W32(info + 4, (uint)thread.Uid);
        GuestMemory.W32(info + 8, (uint)_harness.Emu.Pid);
        Assert.Equal(0, Call(Bridge, "ksceCoredump_EF20949F", info));
        thread.Core.State->R[15] = 0x81000200; // it ran on

        byte[] core = DumpOnce("cores-crash");
        byte[] threads = VshBridge.ReadCoreNotes(core).Single(n => n.Type == 0x1003).Descriptor;
        int count = BitConverter.ToInt32(threads, 4);
        int index = Enumerable.Range(0, count).Single(i => BitConverter.ToInt32(threads, 8 + (i * 200) + 4) == thread.Uid);
        Assert.Equal(0x81000100u, BitConverter.ToUInt32(threads, 8 + (index * 200) + 0x9C));
    }
}
