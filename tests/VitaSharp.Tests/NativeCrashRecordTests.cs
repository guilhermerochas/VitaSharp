using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The native crash record of Linux, Android and macOS (<see cref="NativeCrashRecord"/>): the page the signal handler
/// fills is read back at the next start into a FATAL line, which the F8 capture carries (context.txt, report.txt
/// "Previous session"). The handlers themselves run in <see cref="NativeJitTests"/> on hand-made signal frames; the
/// child-process test crashes the front-end with a real SIGSEGV (Linux/macOS hosts, WSL on a Windows machine).
/// </summary>
public sealed unsafe class NativeCrashRecordTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-crashrecord-" + Guid.NewGuid().ToString("N"));

    public NativeCrashRecordTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_root);
    }

    private static NativeCrashRecord.CrashRecord InArena(uint state = NativeCrashRecord.StateFatal) => new(
        State: state, Signal: 11, Pc: 0x7F00012340, Address: 0xDEA0, Reg1: 0x1616, Reg2: 0x7F00010000, InArena: true,
        ArenaOffset: 0x12340, StatePointer: 0x7E00001000, GuestR15: 0x81001250, GuestThumb: 1, BlockKey: 0x81001235,
        BlockOffset: 0x12300, ThreadId: 4321, ThreadName: "killzone_vita", Arch: NativeCrashRecord.ArchArm64,
        Os: NativeCrashRecord.OsAndroid, Pid: 1234, StartMs: 1_795_000_000_000);

    [Fact]
    public void TheLineNamesTheSignalTheGuestBlockTheRegistersAndTheThread()
    {
        Assert.Equal(
            "native exception SIGSEGV (segmentation fault) at 0x7F00012340 (generated code +0x12340, guest block 0x81001234 thumb +0x40) on thread 4321 'killzone_vita': address 0xDEA0, x16=0x1616 x30=0x7F00010000, guest R15=0x81001250 thumb (state x19=0x7E00001000), block unknown (guest code not compared)",
            NativeCrashRecord.FormatLine(InArena()));
        NativeCrashRecord.CrashRecord native = InArena() with
        {
            Signal = 4,
            InArena = false,
            BlockKey = uint.MaxValue,
            ThreadName = "",
            Arch = NativeCrashRecord.ArchX64,
            Os = NativeCrashRecord.OsLinux,
        };
        Assert.Equal("native exception SIGILL (illegal instruction) at 0x7F00012340 (outside the generated code) on thread 4321: address 0xDEA0, rsp=0x1616 rbp=0x7F00010000",
            NativeCrashRecord.FormatLine(native));
        Assert.Contains("guest block unknown)", NativeCrashRecord.FormatLine(InArena() with { BlockKey = uint.MaxValue }));
        Assert.Contains(" arm +0x40", NativeCrashRecord.FormatLine(InArena() with { BlockKey = 0x81001234 }));
        Assert.Equal("SIGBUS", NativeCrashRecord.SignalName(7, NativeCrashRecord.OsLinux));
        Assert.Equal("SIGBUS", NativeCrashRecord.SignalName(10, NativeCrashRecord.OsMac));
        Assert.Equal("signal 10", NativeCrashRecord.SignalName(10, NativeCrashRecord.OsLinux));
    }

    /// <summary>
    /// The handler copies the crashing block's guest code word and reads its guest bytes back into the page
    /// (process_vm_readv, Linux/Android); the next start hashes those bytes like the decoder did: the same is
    /// "block clean", a rewritten byte "block dirty", nothing read (macOS, or a failed read) "block unknown".
    /// </summary>
    [Fact]
    public void TheRecordSaysWhetherTheBlocksGuestCodeChanged()
    {
        byte[] code = [0x01, 0x20, 0x4F, 0xF0, 0x00, 0x01, 0x70, 0x47];
        uint atCompile = NativeCrashRecord.GuestCodeOf(code);
        byte[] page = new byte[NativeCrashRecord.PageBytes];
        fixed (byte* p = page)
        {
            *(uint*)(p + NativeCrashRecord.OffMagic) = NativeCrashRecord.RecordMagic;
            *(uint*)(p + NativeCrashRecord.OffVersion) = NativeCrashRecord.RecordVersion;
            *(uint*)(p + NativeCrashRecord.OffState) = NativeCrashRecord.StateFatal;
            *(uint*)(p + NativeCrashRecord.OffInArena) = 1;
            *(uint*)(p + NativeCrashRecord.OffBlockKey) = 0x81000101;
            *(uint*)(p + NativeCrashRecord.OffGuestCode) = atCompile;
        }

        // nothing read back: unknown
        Assert.True(NativeCrashRecord.TryParse(page, out NativeCrashRecord.CrashRecord record));
        Assert.EndsWith(", block unknown (guest code not compared)", NativeCrashRecord.FormatLine(record));

        code.CopyTo(page, NativeCrashRecord.OffGuestBytes);
        BitConverter.GetBytes((uint)code.Length).CopyTo(page, NativeCrashRecord.OffGuestCodeRead);
        Assert.True(NativeCrashRecord.TryParse(page, out record));
        Assert.Equal(atCompile, record.GuestCodeNow);
        Assert.EndsWith(", block clean", NativeCrashRecord.FormatLine(record));

        page[NativeCrashRecord.OffGuestBytes] = 0x02;
        Assert.True(NativeCrashRecord.TryParse(page, out record));
        Assert.Contains(", block dirty (guest code hash 0x", NativeCrashRecord.FormatLine(record));

        // a short read (part of the block unmapped): not compared
        BitConverter.GetBytes((uint)code.Length - 2).CopyTo(page, NativeCrashRecord.OffGuestCodeRead);
        Assert.True(NativeCrashRecord.TryParse(page, out record));
        Assert.Equal(0u, record.GuestCodeNow);
    }

    /// <summary>
    /// The log ring in the record file: each line's UTF-8 in a slot of 128 bytes (a longer line is cut), the last 64
    /// kept; the next start reads them back oldest first. Writing a line allocates nothing (it runs for every log line).
    /// </summary>
    [Fact]
    public void TheRecordFileKeepsTheLastLogLines()
    {
        byte[] file = new byte[NativeCrashRecord.FileBytes];
        fixed (byte* p = file)
        {
            byte* ring = p + NativeCrashRecord.PageBytes;
            string[] lines = new string[NativeCrashRecord.RingSlots + 6];
            for (int i = 0; i < lines.Length; i++)
            {
                lines[i] = $"[12:00:00.000] [Info ] [main] line {i} é";
            }

            NativeCrashRecord.AppendRingLine(ring, lines[0]);
            long before = ThreadAllocations.Start();
            for (int i = 1; i < lines.Length; i++)
            {
                NativeCrashRecord.AppendRingLine(ring, lines[i]);
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            NativeCrashRecord.AppendRingLine(ring, new string('x', 300));
        }

        string[] back = NativeCrashRecord.RingLines(file, 16);
        Assert.Equal(16, back.Length);
        Assert.Equal($"[12:00:00.000] [Info ] [main] line {NativeCrashRecord.RingSlots - 9} é", back[0]);
        Assert.Equal($"[12:00:00.000] [Info ] [main] line {NativeCrashRecord.RingSlots + 5} é", back[14]);
        Assert.Equal(new string('x', NativeCrashRecord.RingSlotBytes - 2), back[15]);
        Assert.Empty(NativeCrashRecord.RingLines(file.AsSpan(0, NativeCrashRecord.PageBytes), 16));
        Assert.Empty(NativeCrashRecord.RingLines(new byte[NativeCrashRecord.FileBytes], 16));
    }

    /// <summary>The 4th word of a block's table entries carries its guest code; the handler's three words are
    /// unchanged (the machine-code lookup reads offset, size and key only).</summary>
    [Fact]
    public void TheBlockTableKeepsTheGuestCodeInTheFourthWord()
    {
        const long Entries = 4;
        byte* table = (byte*)NativeMemory.AllocZeroed((nuint)(Entries * 16));
        try
        {
            NativeCrashRecord.WriteEntries(table, Entries, 0x80, 0x100, 0x81000101, 0x1234000C);
            for (int g = 0; g < 2; g++)
            {
                uint* entry = (uint*)(table + g * 16);
                Assert.Equal(0x80u, entry[0]);
                Assert.Equal(0x100u, entry[1]);
                Assert.Equal(0x81000101u, entry[2]);
                Assert.Equal(0x1234000Cu, entry[3]);
            }

            Assert.Equal((0x81000101u, 0x80u), NativeCrashRecord.Lookup(table, Entries, 0x17F));
        }
        finally
        {
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void AFatalRecordIsThePreviousSessionsCrashAndAPendingOneOnlyItsLastFault()
    {
        Assert.Equal("previous session crashed: " + NativeCrashRecord.FormatLine(InArena()) + " (pid 1234, Android, started 2026-11-18 11:06:40 UTC)",
            NativeCrashRecord.PreviousSessionLine(InArena()));
        Assert.StartsWith("previous session ended without a clean exit; its last native fault, which the runtime may have handled",
            NativeCrashRecord.PreviousSessionLine(InArena(NativeCrashRecord.StatePending)));
        Assert.Null(NativeCrashRecord.PreviousSessionLine(InArena(NativeCrashRecord.StateEmpty)));
    }

    [Fact]
    public void ThePageReadsBackAsTheRecord()
    {
        byte[] page = new byte[NativeCrashRecord.PageBytes];
        fixed (byte* p = page)
        {
            *(uint*)(p + NativeCrashRecord.OffMagic) = NativeCrashRecord.RecordMagic;
            *(uint*)(p + NativeCrashRecord.OffVersion) = NativeCrashRecord.RecordVersion;
            *(uint*)(p + NativeCrashRecord.OffState) = NativeCrashRecord.StateFatal;
            *(uint*)(p + NativeCrashRecord.OffSignal) = 11;
            *(ulong*)(p + NativeCrashRecord.OffPc) = 0x7F00012340;
            *(ulong*)(p + NativeCrashRecord.OffAddress) = 0xDEA0;
            *(ulong*)(p + NativeCrashRecord.OffReg1) = 0x1616;
            *(ulong*)(p + NativeCrashRecord.OffReg2) = 0x7F00010000;
            *(ulong*)(p + NativeCrashRecord.OffArenaOffset) = 0x12340;
            *(ulong*)(p + NativeCrashRecord.OffStatePointer) = 0x7E00001000;
            *(uint*)(p + NativeCrashRecord.OffGuestR15) = 0x81001250;
            *(uint*)(p + NativeCrashRecord.OffGuestThumb) = 1;
            *(uint*)(p + NativeCrashRecord.OffBlockKey) = 0x81001235;
            *(uint*)(p + NativeCrashRecord.OffBlockOffset) = 0x12300;
            *(uint*)(p + NativeCrashRecord.OffThreadId) = 4321;
            "killzone_vita\0"u8.CopyTo(new Span<byte>(p + NativeCrashRecord.OffThreadName, 16));
            *(uint*)(p + NativeCrashRecord.OffArch) = NativeCrashRecord.ArchArm64;
            *(uint*)(p + NativeCrashRecord.OffOs) = NativeCrashRecord.OsAndroid;
            *(uint*)(p + NativeCrashRecord.OffPid) = 1234;
            *(long*)(p + NativeCrashRecord.OffStartMs) = 1_795_000_000_000;
            *(uint*)(p + NativeCrashRecord.OffInArena) = 1;
            for (int i = 0; i < NativeCrashRecord.GuestRegisterCount; i++)
            {
                *(uint*)(p + NativeCrashRecord.OffGuestRegisters + i * 4) = 0x100u + (uint)i;
            }
        }

        Assert.True(NativeCrashRecord.TryParse(page, out NativeCrashRecord.CrashRecord record));
        // the guest r0-r14 the handler copied from the state (a fault in the arena with a valid state register)
        Assert.Equal(Enumerable.Range(0, 15).Select(i => 0x100u + (uint)i), record.GuestRegisters!);
        Assert.Equal(InArena(), record with { GuestRegisters = null });
        Assert.Contains("(state x19=0x7E00001000), guest r0=0x100 r1=0x101", NativeCrashRecord.FormatLine(record));
        Assert.Contains(" r12=0x10C sp=0x0000010D lr=0x0000010E, block unknown", NativeCrashRecord.FormatLine(record));

        // a header without a fault (the session ran and ended), another file, a short one: no record
        page[NativeCrashRecord.OffState] = (byte)NativeCrashRecord.StateEmpty;
        Assert.False(NativeCrashRecord.TryParse(page, out _));
        page[NativeCrashRecord.OffState] = (byte)NativeCrashRecord.StateFatal;
        page[NativeCrashRecord.OffMagic] ^= 0xFF;
        Assert.False(NativeCrashRecord.TryParse(page, out _));
        Assert.False(NativeCrashRecord.TryParse(page.AsSpan(0, 64), out _));
    }

    /// <summary>The granule table the handler searches: a pc in a block is found from its granule or the one before;
    /// two blocks sharing a granule keep the later one there; a released block is forgotten; never a wrong block.</summary>
    [Fact]
    public void TheBlockTableFindsTheBlockOfAnOffsetOrNone()
    {
        const long Entries = 64;
        byte* table = (byte*)NativeMemory.AllocZeroed((nuint)(Entries * 16));
        try
        {
            NativeCrashRecord.WriteEntries(table, Entries, 0x000, 0x180, 0x81000000);   // granules 0-1
            NativeCrashRecord.WriteEntries(table, Entries, 0x180, 0x200, 0x81000101);   // shares granule 1, covers 2-3
            NativeCrashRecord.WriteEntries(table, Entries, 0x400, 0x10, 0x81000200);    // small blocks in granule 4
            NativeCrashRecord.WriteEntries(table, Entries, 0x410, 0x10, 0x81000300);
            Assert.Equal((0x81000000u, 0u), NativeCrashRecord.Lookup(table, Entries, 0x0FC));
            Assert.Equal((0x81000000u, 0u), NativeCrashRecord.Lookup(table, Entries, 0x17C)); // granule 1 holds the later block
            Assert.Equal((0x81000101u, 0x180u), NativeCrashRecord.Lookup(table, Entries, 0x180));
            Assert.Equal((0x81000101u, 0x180u), NativeCrashRecord.Lookup(table, Entries, 0x37C));
            Assert.Null(NativeCrashRecord.Lookup(table, Entries, 0x380));                    // past every block
            Assert.Equal((0x81000300u, 0x410u), NativeCrashRecord.Lookup(table, Entries, 0x414));
            Assert.Null(NativeCrashRecord.Lookup(table, Entries, 0x404));                    // overwritten: unknown, not wrong
            Assert.Null(NativeCrashRecord.Lookup(table, Entries, 0x2000));                   // past the table
        }
        finally
        {
            NativeMemory.Free(table);
        }
    }

    [Fact]
    public void TheReportCarriesThePreviousSessionLine()
    {
        string line = NativeCrashRecord.PreviousSessionLine(InArena())!;
        List<string> section = CaptureAnalyzer.PreviousSessionSection(["where: x", CaptureContext.PreviousSessionPrefix + line, "screen: y"]);
        Assert.Equal(["Previous session (its record, read at this start):", "  " + line], section);
        Assert.Empty(CaptureAnalyzer.PreviousSessionSection(["where: x"]));
    }

    /// <summary>
    /// The front-end ends with no handler run (Windows: a fast fail, 0xC0000409, as when the system refuses a thread's new
    /// address; elsewhere SIGKILL): the next start says that session had no "Process exit", with its last log lines (no
    /// user folder in them) and its host fault data aborts, the last of which never went on. The start after that, whose
    /// previous session exited in order, has nothing to say.
    /// </summary>
    [Fact]
    public void ASessionThatDiesWithNoHandlerRunIsReportedByTheNextStart()
    {
        string log = Path.Combine(_root, "dead.log");
        var env = new Dictionary<string, string> { [EnvVars.DebugNativeCrash] = "fastfail" };
        DesktopProcess.Result dead = DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={log}"], env: env, softwareVulkan: false);
        Assert.NotEqual(0, dead.ExitCode);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(unchecked((int)0xC0000409), dead.ExitCode);
        }

        Assert.DoesNotContain("Process exit at", File.ReadAllText(log));
        Assert.Contains("Data aborts through host faults: 1 in this session; this one: guest pc 0x81000104, read of 0x0000DEA0, thread 'crash self-test'", dead.Output);

        string nextLog = Path.Combine(_root, "next.log");
        DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={nextLog}"], softwareVulkan: false);
        string next = File.ReadAllText(nextLog);
        Assert.Contains("previous session ended without \"Process exit\" and without a crash record", next);
        Assert.Contains("previous session's last log lines (oldest first):", next);
        Assert.Matches(@"  \| .*=fastfail: the last line before the end, in <", next);
        Assert.Contains("previous session's data aborts through host faults (the thread resumed at another address): 2; the last ones, oldest first:", next);
        Assert.Matches(@"#1 guest pc 0x81000104, read of 0x0000DEA0, thread 'crash self-test' \(host thread \d+\)\r?\n", next);
        Assert.Matches(@"#2 guest pc 0x00000000, write to 0x0000DEA4, thread 'crash self-test' \(host thread \d+\) \(the block's pc: the thread had NOT gone on yet\)", next);

        string thirdLog = Path.Combine(_root, "third.log");
        DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={thirdLog}"], softwareVulkan: false);
        Assert.DoesNotContain("previous session", File.ReadAllText(thirdLog));
    }

    /// <summary>A second emulator on the same folder takes a record of its own: the first one still runs, it did not die.</summary>
    [Fact]
    public void ARunningSessionsRecordIsNotTaken()
    {
        using FileStream first = NativeCrashRecord.TakeFile(_root)!;
        first.Write(RunningRecord());
        first.Flush();
        using FileStream second = NativeCrashRecord.TakeFile(_root)!;
        Assert.Equal(Path.Combine(_root, NativeCrashRecord.FileName), first.Name);
        Assert.Equal(Path.Combine(_root, "native-crash-2.bin"), second.Name);
        Assert.Equal(0, second.Length);
    }

    private static byte[] RunningRecord()
    {
        byte[] file = new byte[NativeCrashRecord.FileBytes];
        BitConverter.GetBytes(NativeCrashRecord.RecordMagic).CopyTo(file, NativeCrashRecord.OffMagic);
        BitConverter.GetBytes(NativeCrashRecord.RecordVersion).CopyTo(file, NativeCrashRecord.OffVersion);
        BitConverter.GetBytes(1u).CopyTo(file, NativeCrashRecord.OffRunning);
        return file;
    }

    /// <summary>The report of a file: running = died, anything else (an orderly exit, an older version's file, a file cut
    /// short) = nothing to say.</summary>
    [Fact]
    public void OnlyARecordLeftRunningIsADeadSession()
    {
        byte[] file = RunningRecord();
        List<string> lines = NativeCrashRecord.PreviousSessionReport(file, out bool fatal);
        Assert.False(fatal);
        Assert.StartsWith("previous session ended without \"Process exit\"", lines[0]);
        Assert.Equal("previous session's data aborts through host faults (the thread resumed at another address): none", lines[^1]);
        Assert.Equal(1 + lines.Count, CaptureAnalyzer.PreviousSessionSection(lines.ConvertAll(line => CaptureContext.PreviousSessionPrefix + line)).Count);

        Assert.Empty(NativeCrashRecord.PreviousSessionReport(file[..100], out _));
        Assert.Empty(NativeCrashRecord.PreviousSessionReport([], out _));
        file[NativeCrashRecord.OffRunning] = 0;
        Assert.Empty(NativeCrashRecord.PreviousSessionReport(file, out _));
    }

    /// <summary>
    /// The ledger under many threads: every change is counted, the last 16 are kept, and the handler's part allocates
    /// nothing. The F8 report carries its lines.
    /// </summary>
    [Fact]
    public void TheHostFaultLedgerCountsEveryThreadAndAllocatesNothing()
    {
        const int Threads = 8, PerThread = 2000;
        byte* memory = (byte*)NativeMemory.AllocZeroed(HostFaultLedger.Bytes);
        long[] allocated = new long[Threads];
        try
        {
            using var start = new Barrier(Threads);
            var threads = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int index = t;
                threads[t] = new Thread(() =>
                {
                    CpuState* state = CpuState.Allocate();
                    CpuState.SetThread(state, $"thread {index}", (uint)index);
                    HostFaultLedger.Enter(memory, state, 0, 0, 0);
                    start.SignalAndWait();
                    long before = ThreadAllocations.Start();
                    for (int i = 1; i < PerThread; i++)
                    {
                        HostFaultLedger.Enter(memory, state, 0, (uint)i, 0);
                    }

                    allocated[index] = GC.GetAllocatedBytesForCurrentThread() - before;
                    CpuState.Free(state);
                });
                threads[t].Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Assert.All(allocated, bytes => Assert.Equal(0, bytes));
            List<string> lines = HostFaultLedger.Lines(new ReadOnlySpan<byte>(memory, HostFaultLedger.Bytes));
            Assert.Contains($": {Threads * PerThread}; the last ones", lines[0]);
            Assert.Equal(1 + HostFaultLedger.EntryCount, lines.Count);
            Assert.Equal(1 + lines.Count, CaptureAnalyzer.HostFaultSection(lines.ConvertAll(line => CaptureContext.HostFaultPrefix + line)).Count);
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }

    /// <summary>
    /// A thread stalled between counting its change and writing it while 16 others wrote theirs (the ring went round):
    /// its late write must not replace the newer entry of the same slot, or the F8 lines lose the newest change and the
    /// next start reads the wrong "last change never went on" (the CI Coverage run saw 16 lines instead of 17).
    /// </summary>
    [Fact]
    public void AStalledWriterNeverOverwritesANewerEntry()
    {
        byte* memory = (byte*)NativeMemory.AllocZeroed(HostFaultLedger.Bytes);
        CpuState* state = CpuState.Allocate();
        try
        {
            CpuState.SetThread(state, "stalled", 1);
            uint stalled = HostFaultLedger.Claim(memory);
            for (int i = 0; i < HostFaultLedger.EntryCount; i++)
            {
                HostFaultLedger.Enter(memory, state, 0, 0x1000u + (uint)i, 0);
            }

            HostFaultLedger.Fill(memory, stalled, state, 0xBAD0, 0xBAD4, 0, wentOn: true);

            ReadOnlySpan<byte> ledger = new(memory, HostFaultLedger.Bytes);
            List<string> lines = HostFaultLedger.Lines(ledger);
            Assert.Equal(1 + HostFaultLedger.EntryCount, lines.Count);
            Assert.StartsWith($"  #{1 + HostFaultLedger.EntryCount} ", lines[^1]);
            Assert.Contains("0x0000100F", lines[^1]);
            Assert.DoesNotContain(lines, line => line.Contains("0x0000BAD4"));
            Assert.True(HostFaultLedger.LastNeverWentOn(ledger));
        }
        finally
        {
            CpuState.Free(state);
            NativeMemory.Free(memory);
        }
    }

    /// <summary>
    /// The same stall when the thread completes its entry once it went on (<see cref="HostFaultLedger.Taken"/>): the
    /// guest pc and "went on" of an older change must not land on the newer entry that took the slot.
    /// </summary>
    [Fact]
    public void AStalledCompletionNeverChangesANewerEntry()
    {
        byte* memory = (byte*)NativeMemory.AllocZeroed(HostFaultLedger.Bytes);
        CpuState* state = CpuState.Allocate();
        try
        {
            CpuState.SetThread(state, "stalled", 1);
            HostFaultLedger.Enter(memory, state, 0, 0xBAD4, 0);
            uint stalled = state->AbortFault;
            Assert.True(HostFaultLedger.Reopen(memory, stalled));
            for (int i = 0; i < HostFaultLedger.EntryCount; i++)
            {
                HostFaultLedger.Enter(memory, state, 0, 0x1000u + (uint)i, 0);
            }

            HostFaultLedger.Complete(memory, stalled, 0xBAD0);

            ReadOnlySpan<byte> ledger = new(memory, HostFaultLedger.Bytes);
            List<string> lines = HostFaultLedger.Lines(ledger);
            Assert.Equal(1 + HostFaultLedger.EntryCount, lines.Count);
            Assert.StartsWith($"  #{1 + HostFaultLedger.EntryCount} ", lines[^1]);
            Assert.DoesNotContain("0x0000BAD0", lines[^1]);
            Assert.EndsWith("(the block's pc: the thread had NOT gone on yet)", lines[^1]);
            Assert.True(HostFaultLedger.LastNeverWentOn(ledger));
        }
        finally
        {
            CpuState.Free(state);
            NativeMemory.Free(memory);
        }
    }

    /// <summary>
    /// The handler writes the ledger inside the exception, where nothing may be compiled: after
    /// <see cref="HostFaultLedger.Prepare"/> no change compiles a method, not even the first one that takes a slot used
    /// before (the 17th). A copy of the assembly of its own, as another test may have run the code already.
    /// </summary>
    [Fact]
    public void PrepareCompilesEverythingTheHandlerRunsWhenTheRingGoesRound()
    {
        const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var context = new AssemblyLoadContext("ledger", isCollectible: false);
        Type ledger = context.LoadFromAssemblyPath(typeof(HostFaultLedger).Assembly.Location).GetType(typeof(HostFaultLedger).FullName!)!;
        Assert.NotEqual(typeof(HostFaultLedger), ledger);
        MethodInfo enterMethod = ledger.GetMethods(Any).Single(method => method.Name == "Enter" && method.GetParameters().Length == 5);
        var enter = (delegate*<byte*, CpuState*, ulong, uint, uint, void>)enterMethod.MethodHandle.GetFunctionPointer();
        byte* memory = (byte*)NativeMemory.AllocZeroed(HostFaultLedger.Bytes);
        CpuState* state = CpuState.Allocate();
        try
        {
            ledger.GetMethod("Prepare", Any)!.Invoke(null, null);
            long before = JitInfo.GetCompiledMethodCount(currentThread: true);
            before = JitInfo.GetCompiledMethodCount(currentThread: true);
            for (int i = 0; i < 2 * HostFaultLedger.EntryCount; i++)
            {
                enter(memory, state, 0, 0x1000u + (uint)i, 0);
            }

            Assert.Equal(before, JitInfo.GetCompiledMethodCount(currentThread: true));
            Assert.Equal(2u * HostFaultLedger.EntryCount, state->AbortFault);
        }
        finally
        {
            CpuState.Free(state);
            NativeMemory.Free(memory);
        }
    }

    [Fact]
    public void TheLedgerLogsTheFirstTheTenthTheHundredth()
    {
        Assert.Equal([1u, 10u, 100u, 1000u], Enumerable.Range(1, 2000).Select(n => (uint)n).Where(HostFaultLedger.IsMilestone));
    }

    /// <summary>Windows: no signal handler (its crash log is <see cref="NativeCrashLog"/>, written by the crashing process).</summary>
    [Fact]
    public void WindowsKeepsTheNativeCrashLog()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(NativeCrashRecord.Installed);
    }

    /// <summary>
    /// A real SIGSEGV in a page standing in for the generated code (<see cref="EnvVars.DebugNativeCrash"/>=jit) kills
    /// the front-end with the record in its log folder; the next start logs it as the previous session's crash, with
    /// the guest block and R15 of the self-test and the crashing thread's name. Runs on Linux and macOS (on a Windows
    /// machine through WSL: docs/notes/debug-mode.md).
    /// </summary>
    [UnixFact]
    public void ASegfaultInGeneratedCodeIsTheNextSessionsFatalLine()
    {
        string crashLog = Path.Combine(_root, "crash.log");
        var env = new Dictionary<string, string> { [EnvVars.DebugNativeCrash] = "jit", ["DOTNET_DbgEnableMiniDump"] = "0" };
        DesktopProcess.Result crashed = DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={crashLog}"], timeoutMs: 120_000, env: env, softwareVulkan: false);
        string first = File.ReadAllText(crashLog);
        Assert.Contains("ending the process with a SIGSEGV in generated code", first);
        Assert.DoesNotContain("did not crash", first);
        Assert.NotEqual(0, crashed.ExitCode);
        Assert.True(File.Exists(Path.Combine(_root, NativeCrashRecord.FileName)));
        // the handler's own line on stderr (write(2)), for a process with no next start (a test host)
        Assert.Matches(@"FATAL native exception \(crash record\): signal 0x0B at pc 0x[0-9A-F]{16} address 0x000000000000DEA0 generated code \+0x[0-9A-F]{8} guest block 0x81000101 thread 0x[0-9A-F]{8} guest R15=0x81000120 thumb=1 r0=0x00000000 ", crashed.Output);

        string nextLog = Path.Combine(_root, "next.log");
        DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={nextLog}"], timeoutMs: 120_000, softwareVulkan: false);
        string next = File.ReadAllText(nextLog);
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "x16=0xDEA0 x30=0x" : "rsp=0x";
        Assert.Matches(@"FATAL previous session crashed: native exception SIGSEGV \(segmentation fault\) at 0x[0-9A-F]+ \(generated code \+0x[0-9A-F]+, guest block 0x81000100 thumb \+0x[0-9A-F]+\) on thread \d+", next);
        Assert.Contains(": address 0xDEA0, " + arch, next);
        Assert.Contains("guest R15=0x81000120 thumb", next);
        if (OperatingSystem.IsLinux())
        {
            Assert.Contains("'crash self-test'", next);
        }

        // the guest r0-r14 of the state (the self-test's are zero) and the block's guest code read back by the
        // handler (process_vm_readv on Linux, mach_vm_read_overwrite on macOS): untouched
        Assert.Contains("(state " + (RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "x19" : "rbx") + "=0x", next);
        Assert.Matches(@"guest R15=0x81000120 thumb \(state (x19|rbx)=0x[0-9A-F]+\), guest r0=0x0 r1=0x0 [^,]* sp=0x00000000 lr=0x00000000, block clean \(pid", next);

        // the crashed session's last log lines, from the ring in the record file, with its last line before the crash
        Assert.Contains("FATAL previous session's last log lines (oldest first):", next);
        Assert.Matches(@"  \| \[[0-9:.]+\] \[Info \] \[[^\]]+\] VITASHARP_DEBUG_NATIVE_CRASH=jit: the last line before the crash", next);

        // reported once: the start after that has nothing to say
        string thirdLog = Path.Combine(_root, "third.log");
        DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={thirdLog}"], timeoutMs: 120_000, softwareVulkan: false);
        Assert.DoesNotContain("previous session", File.ReadAllText(thirdLog));
    }

    /// <summary>The guest rewrote a byte of the crashing block's code without the block being invalidated
    /// (=jit-dirty): the next start says "block dirty" (Linux and macOS).</summary>
    [UnixFact]
    public void ASegfaultInABlockWhoseGuestCodeChangedSaysTheBlockIsDirtyAtTheNextStart()
    {
        string crashLog = Path.Combine(_root, "crash.log");
        var env = new Dictionary<string, string> { [EnvVars.DebugNativeCrash] = "jit-dirty", ["DOTNET_DbgEnableMiniDump"] = "0" };
        DesktopProcess.Result crashed = DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={crashLog}"], timeoutMs: 120_000, env: env, softwareVulkan: false);
        Assert.NotEqual(0, crashed.ExitCode);
        string nextLog = Path.Combine(_root, "next.log");
        DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={nextLog}"], timeoutMs: 120_000, softwareVulkan: false);
        string next = File.ReadAllText(nextLog);
        Assert.Contains("FATAL previous session crashed:", next);
        Assert.Matches(@"block dirty \(guest code hash 0x[0-9A-F]{4} at compile, 0x[0-9A-F]{4} now: the guest code changed without the block being invalidated\) \(pid", next);
    }

    /// <summary>The value of <see cref="EnvVars.DebugNativeCrash"/> that makes <see cref="TheTestHostCrashSelfTest"/>
    /// end its test host (only the child host of <see cref="ATestHostThatCrashesInGeneratedCodePrintsTheFatalLine"/>).</summary>
    private const string TestHostCrashValue = "testhost";

    /// <summary>The test host installs the record too (<see cref="TestHostCrashLog"/>) and leaves no file behind.</summary>
    [UnixFact]
    public void TheTestHostInstallsTheCrashRecordAndLeavesNoFile()
    {
        Assert.True(NativeCrashRecord.Installed);
        Assert.False(Directory.Exists(TestHostCrashLog.RecordFolder));
    }

    /// <summary>Ends its test host with the self-test's SIGSEGV in generated code, only when asked
    /// (<see cref="TestHostCrashValue"/>); otherwise it does nothing.</summary>
    [UnixFact]
    public void TheTestHostCrashSelfTest()
    {
        if (Environment.GetEnvironmentVariable(EnvVars.DebugNativeCrash) != TestHostCrashValue)
        {
            return;
        }

        NativeCrashRecord.CrashForTest("jit");
    }

    /// <summary>
    /// A test host that dies in generated code (a child <c>dotnet test</c> of this assembly running
    /// <see cref="TheTestHostCrashSelfTest"/>): the runner's output carries the handler's own stderr line, with the
    /// signal, the arena offset and the guest block, where it used to say only "Test host process crashed".
    /// </summary>
    [UnixFact]
    public void ATestHostThatCrashesInGeneratedCodePrintsTheFatalLine()
    {
        string dotnet = Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet"
            ? host
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var psi = new System.Diagnostics.ProcessStartInfo(dotnet)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = _root,
        };
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(typeof(NativeCrashRecordTests).Assembly.Location);
        psi.ArgumentList.Add("--filter");
        psi.ArgumentList.Add($"FullyQualifiedName={typeof(NativeCrashRecordTests).FullName}.{nameof(TheTestHostCrashSelfTest)}");
        psi.Environment[EnvVars.DebugNativeCrash] = TestHostCrashValue;
        psi.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        using System.Diagnostics.Process child = System.Diagnostics.Process.Start(psi)!;
        Task<string> standardError = child.StandardError.ReadToEndAsync();
        string output = child.StandardOutput.ReadToEnd();
        Assert.True(child.WaitForExit(120_000), "the child test run did not end in 120 s");
        output += standardError.Result;
        Assert.NotEqual(0, child.ExitCode);
        Assert.Matches(@"FATAL native exception \(crash record\): signal 0x0B at pc 0x[0-9A-F]{16} address 0x000000000000DEA0 generated code \+0x[0-9A-F]{8} guest block 0x81000101 thread 0x[0-9A-F]{8} guest R15=0x81000120 thumb=1 ", output);
    }
}

/// <summary>[Fact] for Linux and macOS hosts (POSIX signals).</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "POSIX signals: Linux and macOS hosts (WSL on Windows)";
        }
    }
}
