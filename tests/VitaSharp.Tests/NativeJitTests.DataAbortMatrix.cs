using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Data aborts across the load/store forms, every backend against the interpreter (<see cref="DataAborts"/>): with the
/// guards armed each case must leave exactly the interpreter's state (registers, flags, exit, SvcPc, memory, fault
/// address and status; for the aborting instruction's own SIMD loads and stores only what the ARM ARM defines). The forms the frontend translates in its own ways: single and dual words, halfwords, bytes,
/// LDM/STM (also crossing from a mapped page into an unmapped one, with the words before the fault stored), PUSH/POP,
/// exclusives, VLDR/VLDM/VLD1, conditional accesses that run or are skipped, Thumb 16- and 32-bit forms.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>Where a case points r0 or sp: an unmapped page, the end of the mapped data (the next page is unmapped)
    /// or mapped data.</summary>
    public enum AbortBase
    {
        Unmapped,
        DataEnd,
        Mapped,
    }

    /// <summary>Cases: Thumb, instruction words (Thumb halfwords as 4 hex digits), r0 and sp (base and offset), and the
    /// offset of the instruction that aborts (-1: none).</summary>
    public static TheoryData<bool, string, AbortBase, int, AbortBase, int, int> AbortMatrixCases => new()
    {
        { false, "E5901000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // ldr r1, [r0]
        { false, "E4901004,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // ldr r1, [r0], #4
        { false, "E5A01004,EAFFFFFE", AbortBase.Unmapped, -4, AbortBase.Mapped, 0x100, 0 },    // str r1, [r0, #4]!
        { false, "E5D01003,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // ldrb r1, [r0, #3]
        { false, "E1D010B2,EAFFFFFE", AbortBase.DataEnd, -2, AbortBase.Mapped, 0x100, 0 },     // ldrh r1, [r0, #2]
        { false, "E1C020D0,EAFFFFFE", AbortBase.DataEnd, -4, AbortBase.Mapped, 0x100, 0 },     // ldrd r2, r3, [r0]
        { false, "E1C020F0,EAFFFFFE", AbortBase.DataEnd, -4, AbortBase.Mapped, 0x100, 0 },     // strd r2, r3, [r0]
        { false, "E8B0001E,EAFFFFFE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, 0 },     // ldmia r0!, {r1-r4}
        { false, "E8A0001E,EAFFFFFE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, 0 },     // stmia r0!, {r1-r4}
        { false, "E92D4010,EAFFFFFE", AbortBase.Mapped, 0x100, AbortBase.Unmapped, 8, 0 },     // push {r4, lr}
        { false, "E8BD8010", AbortBase.Mapped, 0x100, AbortBase.Unmapped, 0, 0 },              // pop {r4, pc}
        { false, "E2811001,E5902000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 4 }, // add; ldr r2, [r0]
        { false, "E1550005,05901000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 4 }, // cmp r5, r5; ldreq
        { false, "E1550005,15901000,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, -1 }, // ldrne: skipped
        { false, "E1901F9F,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // ldrex r1, [r0]
        { false, "ED900B00,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // vldr d0, [r0]
        { false, "ECB00B08,EAFFFFFE", AbortBase.DataEnd, -16, AbortBase.Mapped, 0x100, 0 },    // vldmia r0!, {d0-d3}
        { false, "F420070F,EAFFFFFE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },     // vld1.8 {d0}, [r0]
        // a D register with its first word at the end of the mapped page and its second one in the unmapped page
        { false, "ED900B00,EAFFFFFE", AbortBase.DataEnd, -4, AbortBase.Mapped, 0x100, 0 },     // vldr d0, [r0]
        { false, "ED800B00,EAFFFFFE", AbortBase.DataEnd, -4, AbortBase.Mapped, 0x100, 0 },     // vstr d0, [r0]
        { false, "ECB00B08,EAFFFFFE", AbortBase.DataEnd, -12, AbortBase.Mapped, 0x100, 0 },    // vldmia r0!, {d0-d3}
        { false, "ECA00B08,EAFFFFFE", AbortBase.DataEnd, -12, AbortBase.Mapped, 0x100, 0 },    // vstmia r0!, {d0-d3}
        { false, "ECA00B08,EAFFFFFE", AbortBase.DataEnd, -28, AbortBase.Mapped, 0x100, 0 },    // the last D is the one that crosses
        { false, "ED800B00,EAFFFFFE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, -1 },    // the last D of the page: no abort
        { false, "E5901000,EAFFFFFE", AbortBase.Mapped, 0x100, AbortBase.Mapped, 0x200, -1 },  // mapped: no abort
        { true, "6801,E7FE", AbortBase.Unmapped, 0, AbortBase.Mapped, 0x100, 0 },              // ldr r1, [r0]
        { true, "3001,6802,E7FE", AbortBase.Unmapped, -1, AbortBase.Mapped, 0x100, 2 },        // adds r0, #1; ldr r2, [r0]
        { true, "B410,E7FE", AbortBase.Mapped, 0x100, AbortBase.Unmapped, 4, 0 },              // push {r4}
        { true, "E8B0001E,E7FE", AbortBase.DataEnd, -8, AbortBase.Mapped, 0x100, 0 },          // ldmia.w r0!, {r1-r4}
    };

    private static uint AbortAddress(AbortBase kind, int offset) => kind switch
    {
        AbortBase.Unmapped => AbortTestAddress + (uint)offset,
        AbortBase.DataEnd => DataBase + DataSize + (uint)offset,
        _ => DataBase + (uint)offset,
    };

    private static Block AbortMatrixBlock(bool thumb, string words, bool guards = false)
    {
        var bytes = new List<byte>();
        foreach (string w in words.Split(','))
        {
            uint v = Convert.ToUInt32(w, 16);
            if (!thumb)
            {
                bytes.AddRange(BitConverter.GetBytes(v));
            }
            else if (w.Length > 4)
            {
                bytes.AddRange([(byte)(v >> 16), (byte)(v >> 24), (byte)v, (byte)(v >> 8)]);
            }
            else
            {
                bytes.AddRange([(byte)v, (byte)(v >> 8)]);
            }
        }

        GuestMemory.Span(CodeBase, 0x1000).Clear();
        bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        var cache = new BlockCache();
        cache.ArmDataAborts();
        if (guards)
        {
            cache.UseGuardsForTests();
        }

        return cache.Get(CodeBase, thumb);
    }

    private static void AbortMatrixState(CpuState* s, bool thumb, uint r0, uint sp)
    {
        new RandomState(new Random(11)).Apply(s, thumb);
        s->R[0] = r0;
        s->R[13] = sp;
        s->R[5] = 0x55;
        s->AbortGuard = 1;
    }

    private void CheckAbortMatrix(string backend, BlockRunner run, bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt, bool guards = false, uint statusBits = ~0u)
    {
        EnsureGuestPages();
        Assert.Equal(0, GuestMemory.MappedTable(GuestMemory.Base)[AbortTestAddress >> 12]);
        if (GuestMemory.MappedTable(GuestMemory.Base)[(DataBase + DataSize) >> 12] != 0)
        {
            return; // another test mapped the page after the test data: no page to cross into
        }

        uint baseAddress = AbortAddress(r0, r0Offset), stack = AbortAddress(sp, spOffset);
        CpuState* s = CpuState.Allocate();
        try
        {
            AbortMatrixState(s, thumb, baseAddress, stack);
            Block reference = AbortMatrixBlock(thumb, words);
            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, reference)));
            (uint Addr, uint Status) interpFault = (s->AbortAddr, s->AbortStatus);
            if (abortAt < 0)
            {
                Assert.NotEqual(ExitReason.DataAbort, s->Exit);
            }
            else
            {
                Assert.Equal(ExitReason.DataAbort, s->Exit);
                Assert.Equal(CodeBase + (uint)abortAt, s->SvcPc);
            }

            AbortMatrixState(s, thumb, baseAddress, stack);
            Block b = AbortMatrixBlock(thumb, words, guards);
            Snapshot other = Take(s, GuardMessage(() => run(s, b)));
            if (abortAt >= 0)
            {
                // an aborted instruction's own loads into SIMD registers and stores to memory are UNKNOWN in the ARM ARM
                // (the interpreter makes the accesses before the faulting one, native code checks them all first): only
                // the core registers (base restored), flags, exit and fault are defined
                other.D = interp.D;
                other.Mem = interp.Mem;
            }

            string diff = Diff(interp, other);
            if (abortAt >= 0 && (interpFault.Addr != s->AbortAddr || ((interpFault.Status ^ s->AbortStatus) & statusBits) != 0))
            {
                diff += $" fault: {interpFault.Addr:X8}/{interpFault.Status:X} vs {s->AbortAddr:X8}/{s->AbortStatus:X}";
            }

            Assert.True(diff == "", $"{backend}:{diff}");
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [Theory]
    [MemberData(nameof(AbortMatrixCases))]
    public void IlBackendDataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        if (!IlJitCompiler.Instance.IsSupported)
        {
            return; // no dynamic code (Native AOT): there is no IL backend to check
        }

        CheckAbortMatrix("il", static (s, b) => IlJitCompiler.Instance.Compile(b)!.Managed!(s), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
    }

    [NativeTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void NativeX64DataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt) =>
        CheckAbortMatrix("x64", static (s, b) => RunNative(s, NativeX64Compiler.Instance.Compile(b)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);

    /// <summary>The x64 guards (the path where host faults are not used: Linux, macOS, VITASHARP_DATA_ABORT_FAULTS=0).</summary>
    [NativeTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void NativeX64GuardedDataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt) =>
        CheckAbortMatrix("x64 guards", static (s, b) => RunNative(s, NativeX64Compiler.Instance.Compile(b)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt, guards: true);

    /// <summary>Windows x64: the aborts of the fault exits come from host faults (the handler's counter moves), and
    /// the code has no guard at all.</summary>
    [NativeTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void NativeX64HostFaultDataAbortsEnterThroughTheFaultHandler(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        if (!HostFaultAborts.Supported)
        {
            return; // the guards serve this host (NativeX64GuardedDataAbortsMatchTheInterpreter)
        }

        EnsureGuestPages();
        Block b = AbortMatrixBlock(thumb, words);
        Assert.True(b.Owner!.HostFaultAborts);
        Assert.DoesNotContain(new ArmFrontend { HostFaultExits = true }.Translate(b).Insts, x => x.Op == IrOp.PageMapped);
        long before = HostFaultAborts.EnteredTotal;
        CheckAbortMatrix("x64 host faults", static (s, b) => RunNative(s, NativeX64Compiler.Instance.Compile(b)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
        if (abortAt >= 0)
        {
            Assert.True(HostFaultAborts.EnteredTotal > before, "the abort did not come through a host fault");
        }
    }
    [Arm64SandboxTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void NativeArm64DataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        using IArm64Runner sb = Arm64Runner.Create();
        CheckAbortMatrix("arm64", (s, b) => RunArm64(sb, s, NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt, statusBits: ComparedStatusBits);
    }

    /// <summary>
    /// The ARM64 backend's fault exits (Linux and Android with 4 KB pages, HostFaultAborts): the sandbox protects the
    /// unmapped test pages as the device's mprotect does and runs the signal handler's logic on the faulting access.
    /// Every case must leave the interpreter's state, and the aborts must come through the handler.
    /// </summary>
    [Arm64SandboxTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void NativeArm64HostFaultDataAbortsMatchTheInterpreter(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        if (!HostFaultAborts.Supported || Arm64Runner.Native)
        {
            return; // the sandbox needs a host that arms guest windows for host faults; a device runs the real handler
        }

        using var sandbox = new Arm64Sandbox();
        sandbox.ProtectGuestPage(AbortTestAddress);
        sandbox.ProtectGuestPage(DataBase + DataSize);
        CheckHostFaultAborts(sandbox, thumb, words, r0, r0Offset, sp, spOffset, abortAt);
    }

    /// <summary>The pages the tests protect are in small regions of the emulator (cutting a page out of a 4 GB one takes
    /// 0.7 s), and the regions leave no address of the guest out.</summary>
    [Arm64SandboxFact]
    public void TheSandboxProtectsPagesOfSmallRegions()
    {
        if (Arm64Runner.Native)
        {
            return; // no emulator
        }

        using var sandbox = new Arm64Sandbox();
        // the first and the last page of each kind: Arm64FaultMarks, Arm64StaticRegs
        uint[] pages = [DataBase + 0x3000, DataBase + DataSize, DataBase + DataSize + 3 * GuestMemory.PageSize, AbortTestAddress, AbortTestAddress + 15 * 0x8000];
        List<(ulong Start, ulong End)> regions = sandbox.GuestRegions();
        foreach (uint page in pages)
        {
            (ulong start, ulong end) = regions.Single(region => page >= region.Start && page < region.End);
            Assert.True(end - start <= Arm64Sandbox.ProtectedWindowSize, $"{page:X8} is in a region of {end - start:X} bytes");
        }

        AssertWhole(regions);
        foreach (uint page in pages)
        {
            sandbox.ProtectGuestPage(page);
        }

        AssertWhole(sandbox.GuestRegions());

        static void AssertWhole(List<(ulong Start, ulong End)> regions)
        {
            ulong next = 0;
            foreach ((ulong start, ulong end) in regions)
            {
                Assert.Equal(next, start);
                next = end;
            }

            Assert.Equal(0x1_0001_0000UL, next);
        }
    }

    /// <summary>One case of <see cref="NativeArm64HostFaultDataAbortsMatchTheInterpreter"/> in a sandbox whose unmapped test
    /// pages are protected.</summary>
    private void CheckHostFaultAborts(Arm64Sandbox sandbox, bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        bool was = HostFaultAborts.Arm64FaultExits;
        HostFaultAborts.Arm64FaultExits = true;
        try
        {
            EnsureGuestPages();
            Block probe = AbortMatrixBlock(thumb, words);
            IrBlock faultIr = WithFaultExits(NativeArm64Compiler.NewFrontend()).Translate(probe);
            Assert.DoesNotContain(faultIr.Insts, x => x.Op == IrOp.PageMapped);
            long before = HostFaultAborts.EnteredTotal;
            CheckAbortMatrix("arm64 host faults", (s, b) => RunArm64(sandbox, s, NativeArm64Compiler.Instance.Compile(b, sandbox.Stubs)!.NativeEntry), thumb, words, r0, r0Offset, sp, spOffset, abortAt);
            if (abortAt >= 0)
            {
                Assert.True(HostFaultAborts.EnteredTotal > before, "the abort did not come through the fault handler");
            }
        }
        finally
        {
            HostFaultAborts.Arm64FaultExits = was;
        }
    }

    private static string? GuardMessage(Action a)
    {
        try
        {
            a();
            return null;
        }
        catch (Exception e)
        {
            return e.GetType().Name + ": " + e.Message;
        }
    }

    private static ArmFrontend WithFaultExits(ArmFrontend frontend)
    {
        frontend.HostFaultExits = true;
        return frontend;
    }

    /// <summary>
    /// A data abort entered through a host fault is in the ledger with its address, guest pc and thread, and before the
    /// thread took it, as not gone on (Windows, where the system can end the process at the address change). A guard's
    /// abort and a block without one leave it as it is: nothing is written on the path with no fault.
    /// </summary>
    [NativeFact]
    public void AHostFaultIsInTheLedgerAndAGuardsAbortIsNot()
    {
        if (!HostFaultAborts.Supported)
        {
            return; // no address change on this host
        }

        EnsureGuestPages();
        byte* memory = stackalloc byte[HostFaultLedger.Bytes];
        new Span<byte>(memory, HostFaultLedger.Bytes).Clear();
        CpuState* s = CpuState.Allocate();
        Block faulting = AbortMatrixBlock(thumb: false, "E2811001,E5902000,EAFFFFFE"); // add r1, r1, #1; ldr r2, [r0]
        nint faultingEntry = NativeX64Compiler.Instance.Compile(faulting)!.NativeEntry;
        Assert.True(faulting.Owner!.HostFaultAborts);
        byte* before = HostFaultLedger.Use(memory);
        try
        {
            AbortMatrixState(s, thumb: false, DataBase, DataBase + 0x100);
            s->AbortFault = 0;
            RunNative(s, faultingEntry);
            HostFaultLedger.Taken(s);
            Assert.Equal(0, *(long*)memory); // a mapped address: no fault

            AbortMatrixState(s, thumb: false, AbortTestAddress, DataBase + 0x100);
            CpuState.SetThread(s, "ledger test", 77);
            RunNative(s, faultingEntry);
            Assert.Equal(ExitReason.DataAbort, s->Exit);
            if (OperatingSystem.IsWindows())
            {
                Assert.Contains($"0x{AbortTestAddress:X8}, thread 'ledger test' (host thread 77) (the block's pc: the thread had NOT gone on yet)", HostFaultLedger.Lines()[1]);
            }

            HostFaultLedger.Taken(s);
            string[] expected =
            [
                "data aborts through host faults (the thread resumed at another address): 1; the last ones, oldest first:",
                $"  #1 guest pc 0x{CodeBase + 4:X8}, read of 0x{AbortTestAddress:X8}, thread 'ledger test' (host thread 77)",
            ];
            Assert.Equal(expected, HostFaultLedger.Lines());

            Block guarded = AbortMatrixBlock(thumb: false, "E5901000,EAFFFFFE", guards: true);
            AbortMatrixState(s, thumb: false, AbortTestAddress, DataBase + 0x100);
            RunNative(s, NativeX64Compiler.Instance.Compile(guarded)!.NativeEntry);
            Assert.Equal(ExitReason.DataAbort, s->Exit);
            HostFaultLedger.Taken(s);
            Assert.Equal(1, *(long*)memory);
        }
        finally
        {
            HostFaultLedger.Use(before);
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// A freed page of a shared region (kernel memory here; CDRAM is the same) aborts like a private one, with the guards
    /// and with host faults: its view cannot be decommitted, so it is made inaccessible when freed. A stray host access
    /// to it afterwards still works as before (the lazy commit handler gives the page back).
    /// </summary>
    [NativeFact]
    public void AFreedSharedPageAbortsWithGuardsAndWithHostFaults()
    {
        EnsureGuestPages();
        uint shared = fx.Memory.Alloc(GuestMemory.PageSize, "dabt:shared", MemoryRegion.Kernel);
        GuestMemory.W32(shared, 0x1234);
        fx.Memory.Free(shared);
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (bool guards in new[] { true, false })
            {
                Block b = AbortMatrixBlock(thumb: false, "E5901000,EAFFFFFE", guards); // ldr r1, [r0]
                AbortMatrixState(s, thumb: false, shared, DataBase + 0x100);
                RunNative(s, NativeX64Compiler.Instance.Compile(b)!.NativeEntry);
                Assert.True(ExitReason.DataAbort == s->Exit, $"guards {guards}: exit {s->Exit}");
                Assert.Equal(CodeBase, s->SvcPc);
                Assert.Equal(shared, s->AbortAddr);
            }

            _ = GuestMemory.R32(shared); // a stray host read: no crash
        }
        finally
        {
            CpuState.Free(s);
        }
    }
}
