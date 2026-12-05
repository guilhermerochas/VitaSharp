using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The order an abort of a user thread goes through, as on the console (excpmgr and threadmgr 3.74): the kernel
/// modules' handlers first; when they all pass it on, the process's exceptions (the thread waiting in
/// sceKernelWaitException); then the default handler. With a kernel plugin's data abort handler registered, a null
/// access of a PlayStation Mobile app once read zeros instead of reaching Mono. Synthetic handlers, each CPU backend.
/// </summary>
[Collection("guest")]
public sealed class AbortChainProcessExceptionTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint NullField = 0x8;
    private const uint UnmappedCode = 0xFFD2_0000;
    private const uint InfoSize = 0x18, ContextSize = 0x58;
    private const uint ContextRegisters = 8;

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    public void Dispose() => ResetUnmappedPage(NullField); // the next run sees page 0 unmapped again

    private static uint Code(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        return at;
    }

    /// <summary>A handler that refuses every exception: it jumps to its next handler's code (+8), registers restored.</summary>
    private static uint RefusingHandler(HleHarness harness) => Code(harness, 0, 0,
        0xE92D0003,  // push {r0, r1}
        0xE51F0014,  // ldr r0, [pc, #-0x14]   (the record's next word)
        0xE2800008,  // add r0, r0, #8
        0xE52D0004,  // str r0, [sp, #-4]!
        0xE59D0004,  // ldr r0, [sp, #4]
        0xE59D1008,  // ldr r1, [sp, #8]
        0xE49DF00C); // ldr pc, [sp], #12

    /// <summary>User code that reads a field of a null object and returns it.</summary>
    private static uint NullRead(HleHarness harness) => Code(harness,
        0xE3A04000 | NullField, // mov r4, #8
        0xE3A00005,  // mov r0, #5
        0xE5940000,  // ldr r0, [r4]   (aborts, at +8)
        0xE12FFF1E); // bx lr

    /// <summary>User code that calls an unmapped address and returns what comes back in r0.</summary>
    private static uint JumpToUnmapped(HleHarness harness) => Code(harness,
        0xE92D4000,  // push {lr}
        0xE59F3004,  // ldr r3, [pc, #4]
        0xE12FFF33,  // blx r3   (the jump aborts)
        0xE8BD8000,  // pop {pc}
        UnmappedCode);

    private static void Register(HleHarness harness, uint kind, uint handler) =>
        Assert.Equal(0, Call(harness.Module<ProcessmgrKernel>(), "sceKernelRegisterExceptionHandler", kind, 0u, handler));

    /// <summary>The runtime's exception thread: takes one exception, sets r0 = 0x77 and the pc (<paramref name="resumeAtLink"/>:
    /// the link register, else the next instruction) of the suspended thread and resumes it.</summary>
    private static GuestRun StartRuntime(HleHarness harness, uint info, uint context, bool resumeAtLink)
    {
        VmThreads vm = harness.Module<VmThreads>();
        GuestMemory.W32(info, InfoSize);
        GuestRun runtime = harness.Start(_ =>
        {
            Assert.Equal(0, Call(vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort | VmThreads.KindPrefetchAbort, info, new Ptr<uint>(0)));
            int uid = (int)GuestMemory.R32(info + 4);
            GuestMemory.W32(context, ContextSize);
            Assert.Equal(0, Call(vm, "sceKernelGetThreadContextForMono", uid, context, 0u));
            uint resume = resumeAtLink ? GuestMemory.R32(context + ContextRegisters + 14 * 4) : GuestMemory.R32(context + ContextRegisters + 15 * 4) + 4;
            GuestMemory.W32(context + ContextRegisters + 15 * 4, resume);
            GuestMemory.W32(context + ContextRegisters, 0x77);
            Assert.Equal(0, Call(vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0, Call(vm, "sceKernelResumeThreadForMono", uid));
        }, "chain-runtime");
        Until(() => runtime.Thread.Status == ThreadStatus.Waiting && vm.ExceptionDeliveryArmed, "the exception wait");
        return runtime;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ADataAbortTheKernelHandlerRefusesGoesToTheProcess(string backend)
    {
        using var harness = new HleHarness(fixture, "abch", cpuBackend: backend);
        uint handler = RefusingHandler(harness);
        Register(harness, GuestThread.ExceptionDataAbort, handler);
        uint info = harness.Alloc(InfoSize);
        GuestRun runtime = StartRuntime(harness, info, harness.Alloc(ContextSize), resumeAtLink: false);
        uint user = NullRead(harness);
        harness.OnGuest(thread =>
        {
            Assert.Equal(0x77u, thread.CallGuest(user)); // 0: the page was let through and read zeros
            Assert.Equal(0, thread.SuspendCount);
        }, "chain-faulting");
        harness.Join(runtime);
        Assert.Equal(VmThreads.KindDataAbort, GuestMemory.R32(info + 8));
        Assert.Equal(NullField, GuestMemory.R32(info + 0x10));

        CpuExceptionLedger.Record record = Assert.Single(harness.Emu.Vita.CpuExceptions.Records());
        Assert.Equal(handler + 8, record.Handler);
        Assert.Equal(user + 8, record.FaultPc);
        Assert.Equal(CpuExceptionLedger.Outcome.ToProcess, record.Outcome);
        string capture = CaptureContext.Describe(harness.Emu, "stop");
        Assert.Contains("no kernel handler took it; process exceptions: delivered to 'chain-runtime'", capture);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void APrefetchAbortTheKernelHandlerRefusesGoesToTheProcess(string backend)
    {
        using var harness = new HleHarness(fixture, "abch", cpuBackend: backend);
        Register(harness, GuestThread.ExceptionPrefetchAbort, RefusingHandler(harness));
        uint info = harness.Alloc(InfoSize);
        GuestRun runtime = StartRuntime(harness, info, harness.Alloc(ContextSize), resumeAtLink: true);
        uint user = JumpToUnmapped(harness);
        harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "chain-faulting");
        harness.Join(runtime);
        Assert.Equal(VmThreads.KindPrefetchAbort, GuestMemory.R32(info + 8));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ADataAbortTheKernelHandlerTakesNeverReachesTheProcess(string backend)
    {
        using var harness = new HleHarness(fixture, "abch", cpuBackend: backend);
        uint taking = Code(harness, 0, 0, 0xE3A00055, 0xE25EF004); // mov r0, #0x55; subs pc, lr, #4
        Register(harness, GuestThread.ExceptionDataAbort, taking);
        uint info = harness.Alloc(InfoSize);
        GuestRun runtime = StartRuntime(harness, info, harness.Alloc(ContextSize), resumeAtLink: true);
        uint user = NullRead(harness);
        harness.OnGuest(thread => Assert.Equal(0x55u, thread.CallGuest(user)), "chain-faulting");
        Assert.Empty(harness.Module<VmThreads>().PendingExceptions());
        CpuExceptionLedger.Record record = Assert.Single(harness.Emu.Vita.CpuExceptions.Records());
        Assert.Equal(CpuExceptionLedger.Outcome.Returned, record.Outcome);
        Assert.Null(record.ProcessAnswer);

        // the first exception the runtime gets is the next one, a prefetch abort (no kernel handler for that kind)
        uint jump = JumpToUnmapped(harness);
        harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(jump)), "chain-jumping");
        harness.Join(runtime);
        Assert.Equal(VmThreads.KindPrefetchAbort, GuestMemory.R32(info + 8));
    }

    /// <summary><paramref name="writtenBefore"/>: another test of the process wrote page 0 earlier (the JIT's wrap test
    /// left A0 A1 A2... there).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADataAbortNobodyTakesReadsZerosAndTheCaptureSaysWhyEachStepPassed(bool writtenBefore)
    {
        ResetUnmappedPage(NullField);
        if (writtenBefore)
        {
            GuestMemory.W32(NullField, 0xABAA_A9A8);
            ResetUnmappedPage(NullField);
        }

        using var harness = new HleHarness(fixture, "abch");
        Register(harness, GuestThread.ExceptionDataAbort, RefusingHandler(harness));
        uint user = NullRead(harness);
        harness.OnGuest(thread => Assert.Equal(0u, thread.CallGuest(user)), "chain-faulting");
        Assert.Contains("no kernel handler took it; process exceptions: not delivered (no thread of the process waits for them); default handler: the page reads zeros", CaptureContext.Describe(harness.Emu, "stop"));
    }

    /// <summary>
    /// Thumb memory hints at an unmapped address (page 0), then r0 = 5 returned: PLD imm12, PLD imm8 negative, PLD
    /// register, PLI and PLDW (byte and halfword loads into the pc).
    /// </summary>
    private static uint ThumbPreloads(HleHarness harness) => Code(harness,
        0x2005_2100, // movs r1, #0; movs r0, #5
        0xF008_F891, // pld [r1, #8]
        0xF811_2110, // movs r1, #0x10; pld [r1, #-8] (first half)
        0x2100_FC08, // (second half); movs r1, #0
        0xF811_2208, // movs r2, #8; pld [r1, r2] (first half)
        0xF991_F002, // (second half); pli [r1, #8] (first half)
        0xF8B1_F008, // (second half); pldw [r1, #8] (first half)
        0x4770_F008); // (second half); bx lr

    /// <summary>
    /// A memory hint never aborts (ARMv7: PLD, PLDW and PLI make no access the program sees). With a kernel plugin's
    /// refusing handler and Mono waiting for the process's exceptions, a Thumb PLD past the end of a buffer (libc's
    /// memcpy) went to Mono, whose handler resumed the thread in the wrong instruction set: The Deer God aborted
    /// thousands of times without a frame. The neighbour that must not change: a real load still reaches the runtime.
    /// </summary>
    [Theory]
    [MemberData(nameof(Backends))]
    public void AThumbPreloadOfAnUnmappedAddressNeverAbortsButALoadStillGoesToTheProcess(string backend)
    {
        using var harness = new HleHarness(fixture, "abch", cpuBackend: backend);
        Register(harness, GuestThread.ExceptionDataAbort, RefusingHandler(harness));
        uint info = harness.Alloc(InfoSize);
        GuestRun runtime = StartRuntime(harness, info, harness.Alloc(ContextSize), resumeAtLink: false);
        uint preloads = ThumbPreloads(harness);
        harness.OnGuest(thread => Assert.Equal(5u, thread.CallGuest(preloads | 1)), "chain-preloading"); // 0x77: Mono got it
        Assert.Empty(harness.Emu.Vita.CpuExceptions.Records());
        Assert.Empty(harness.Module<VmThreads>().PendingExceptions());

        uint user = NullRead(harness);
        harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "chain-faulting");
        harness.Join(runtime);
        Assert.Equal(VmThreads.KindDataAbort, GuestMemory.R32(info + 8));
        Assert.Equal(CpuExceptionLedger.Outcome.ToProcess, Assert.Single(harness.Emu.Vita.CpuExceptions.Records()).Outcome);
    }

    [Fact]
    public void ADataAbortWithNoKernelHandlerIsInTheCaptureToo()
    {
        using var harness = new HleHarness(fixture, "abch");
        GuestRun runtime = StartRuntime(harness, harness.Alloc(InfoSize), harness.Alloc(ContextSize), resumeAtLink: false);
        uint user = NullRead(harness);
        harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "chain-faulting");
        harness.Join(runtime);
        string capture = CaptureContext.Describe(harness.Emu, "stop");
        Assert.Contains("CPU exceptions delivered to guest handlers: 0", capture);
        Assert.Contains("handler none registered: no kernel handler took it; process exceptions: delivered to 'chain-runtime'", capture);
    }
}
