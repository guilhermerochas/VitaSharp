using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Every CPU exception delivered to a guest handler of the SceExcpmgr chain is in the system's
/// <see cref="CpuExceptionLedger"/> (the F8 capture's context and the log): the kind, the faulting pc, the fault
/// address, the handler the vector entered and the outcome — the handler returned (RFE, SUBS PC, LR, MOVS PC, LR) to a
/// pc and mode, or the chain reached the default handler and the fault was reported (undefined instruction, prefetch
/// abort) or let through (data abort). Synthetic handlers in the firmware's record shape, on each CPU backend.
/// </summary>
[Collection("guest")]
public sealed class CpuExceptionLedgerTests(GuestMemoryFixture fixture)
{
    /// <summary>A page no block maps (let-through pages stay readable, so each test that lets one through uses its own).</summary>
    private const uint Unmapped = 0xFFD0_0000, UnmappedThrough = 0xFFD1_0000;

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    private static uint Code(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        return at;
    }

    /// <summary>A handler that passes the exception on to its next handler's code (+8), the way kubridge chains.</summary>
    private static uint PassingHandler(HleHarness harness) => Code(harness, 0, 0,
        0xE92D0003,  // push {r0, r1}
        0xE51F0014,  // ldr r0, [pc, #-0x14]   (the record's next word)
        0xE2800008,  // add r0, r0, #8
        0xE52D0004,  // str r0, [sp, #-4]!
        0xE59D0004,  // ldr r0, [sp, #4]
        0xE59D1008,  // ldr r1, [sp, #8]
        0xE49DF00C); // ldr pc, [sp], #12

    private static CpuExceptionLedger.Record Single(HleHarness harness)
    {
        CpuExceptionLedger ledger = harness.Emu.Vita.CpuExceptions;
        Assert.Equal(1, ledger.Delivered);
        return Assert.Single(ledger.Records());
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnUndefinedInstructionAHandlerTakesIsRecordedWithItsReturn(string backend)
    {
        using var harness = new HleHarness(fixture, "excl", cpuBackend: backend);
        ProcessmgrKernel procmgr = harness.Module<ProcessmgrKernel>();
        uint handler = Code(harness, 0, 0, 0xE3A00077, 0xE1B0F00E); // mov r0, #0x77; movs pc, lr
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionUndefined, 0u, handler));
        uint user = Code(harness, 0xE3A00005, 0xE7F000F0, 0xE12FFF1E); // mov r0, #5; udf; bx lr
        harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)));

        CpuExceptionLedger.Record record = Single(harness);
        Assert.Equal(GuestThread.ExceptionUndefined, record.Kind);
        Assert.Equal(user + 4, record.FaultPc);
        Assert.False(record.Thumb);
        Assert.Equal(handler + 8, record.Handler);
        Assert.Equal(CpuExceptionLedger.Outcome.Returned, record.Outcome);
        Assert.Equal(user + 8, record.ResumePc);
        Assert.Equal(Core.Cpu.ExceptionModes.User, record.ResumeMode);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ADataAbortAHandlerTakesIsRecordedWithTheAddressAndTheReturn(string backend)
    {
        using var harness = new HleHarness(fixture, "excl", cpuBackend: backend);
        ProcessmgrKernel procmgr = harness.Module<ProcessmgrKernel>();
        uint handler = Code(harness, 0, 0, 0xE3A00055, 0xE25EF004); // mov r0, #0x55; subs pc, lr, #4
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionDataAbort, 0u, handler));
        uint user = Code(harness,
            0xE59F4008,  // ldr r4, [pc, #8]
            0xE3A00005,  // mov r0, #5
            0xE5840000,  // str r0, [r4]   (aborts)
            0xE12FFF1E,  // bx lr
            Unmapped);
        harness.OnGuest(thread => Assert.Equal(0x55u, thread.CallGuest(user)));

        CpuExceptionLedger.Record record = Single(harness);
        Assert.Equal(GuestThread.ExceptionDataAbort, record.Kind);
        Assert.Equal(user + 8, record.FaultPc);
        Assert.Equal(Unmapped, record.FaultAddress);
        Assert.Equal(handler + 8, record.Handler);
        Assert.Equal(CpuExceptionLedger.Outcome.Returned, record.Outcome);
        Assert.Equal(user + 12, record.ResumePc);
    }

    [Fact]
    public void ADataAbortNoHandlerTakesIsRecordedAsLetThrough()
    {
        using var harness = new HleHarness(fixture, "excl");
        ProcessmgrKernel procmgr = harness.Module<ProcessmgrKernel>();
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionDataAbort, 0u, PassingHandler(harness)));
        uint user = Code(harness,
            0xE59F4004,  // ldr r4, [pc, #4]
            0xE5940000,  // ldr r0, [r4]   (aborts, then reads zeros)
            0xE12FFF1E,  // bx lr
            UnmappedThrough);
        try
        {
            harness.OnGuest(thread => Assert.Equal(0u, thread.CallGuest(user)));
        }
        finally
        {
            unsafe
            {
                GuestMemory.MappedTable(GuestMemory.Base)[UnmappedThrough >> 12] = 0;
            }
        }

        CpuExceptionLedger.Record record = Single(harness);
        Assert.Equal(user + 4, record.FaultPc);
        Assert.Equal(UnmappedThrough, record.FaultAddress);
        Assert.Equal(CpuExceptionLedger.Outcome.LetThrough, record.Outcome);
    }

    [Fact]
    public void AnUndefinedInstructionNoHandlerTakesIsRecordedAsReported()
    {
        using var harness = new HleHarness(fixture, "excl");
        ProcessmgrKernel procmgr = harness.Module<ProcessmgrKernel>();
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionUndefined, 0u, PassingHandler(harness)));
        uint user = Code(harness, 0xE3A00005, 0xE7F000F0, 0xE12FFF1E);
        harness.OnGuest(thread => Assert.Throws<GuestFaultException>(() => thread.CallGuest(user)));

        CpuExceptionLedger.Record record = Single(harness);
        Assert.Equal(user + 4, record.FaultPc);
        Assert.Equal(CpuExceptionLedger.Outcome.Reported, record.Outcome);
    }

    /// <summary>The kubridge protocol (abort handler RFEs to a user-mode handler, which returns through UDF + RFE) is
    /// two deliveries: the prefetch abort returned into the user handler, the undefined instruction back to the code
    /// that faulted; the F8 context lists both.</summary>
    [Fact]
    public void AUserModeHandlerRoundTripIsTwoRecordsInTheCaptureContext()
    {
        using var harness = new HleHarness(fixture, "excl");
        ProcessmgrKernel procmgr = harness.Module<ProcessmgrKernel>();
        uint userHandler = Code(harness,
            0xE3A00099,  // mov r0, #0x99
            0xE7F000F0); // udf #0
        uint abortHandler = Code(harness, 0, 0,
            0xE59F1008,  // ldr r1, [pc, #8]   the user handler
            0xE3A02010,  // mov r2, #0x10      user mode, ARM
            0xE92D0006,  // push {r1, r2}
            0xF8BD0A00,  // rfeia sp!
            userHandler);
        uint undefinedHandler = Code(harness, 0, 0,
            0xE59F1008,  // ldr r1, [pc, #8]   where the faulting code resumes
            0xE3A02010,  // mov r2, #0x10
            0xE92D0006,  // push {r1, r2}
            0xF8BD0A00,  // rfeia sp!
            0);
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionPrefetchAbort, 0u, abortHandler));
        Assert.Equal(0, Call(procmgr, "sceKernelRegisterExceptionHandler", GuestThread.ExceptionUndefined, 0u, undefinedHandler));
        uint user = Code(harness,
            0xE92D4000,  // push {lr}
            0xE59F3004,  // ldr r3, [pc, #4]
            0xE12FFF33,  // blx r3             (the jump aborts)
            0xE8BD8000,  // pop {pc}           resumed here
            Unmapped);
        GuestMemory.W32(undefinedHandler + 8 + 16, user + 12);
        harness.OnGuest(thread => Assert.Equal(0x99u, thread.CallGuest(user)));

        List<CpuExceptionLedger.Record> records = harness.Emu.Vita.CpuExceptions.Records();
        Assert.Equal(2, records.Count);
        Assert.Equal(GuestThread.ExceptionPrefetchAbort, records[0].Kind);
        Assert.Equal(Unmapped, records[0].FaultPc);
        Assert.Equal(userHandler, records[0].ResumePc);
        Assert.Equal(GuestThread.ExceptionUndefined, records[1].Kind);
        Assert.Equal(userHandler + 4, records[1].FaultPc);
        Assert.Equal(user + 12, records[1].ResumePc);

        string context = CaptureContext.Describe(harness.Emu, "stop");
        Assert.Contains("CPU exceptions delivered to guest handlers: 2 (undefined instruction 1, prefetch abort 1, data abort 0); returned by a handler 2", context);
        Assert.Contains($"cpu-exception #1 prefetch abort at 0x{Unmapped:X8}", context);
        Assert.Contains($"handler returned to 0x{user + 12:X8} in user mode", context);
    }

    [Fact]
    public void WithoutDeliveriesTheContextSaysNone()
    {
        using var harness = new HleHarness(fixture, "excl");
        Assert.Contains("CPU exceptions delivered to guest handlers: 0", CaptureContext.Describe(harness.Emu, "stop"));
    }
}
