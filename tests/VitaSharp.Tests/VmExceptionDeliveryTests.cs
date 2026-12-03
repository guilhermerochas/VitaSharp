using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// CPU exceptions handed to a process's managed runtime, as the threadmgr 3.74 does (<see cref="VmThreads"/>): once a
/// thread waits in sceKernelWaitException(ForMono), a user thread's read of an unmapped address (a null object's
/// field), its BKPT or its jump to an unmapped address suspends that thread at the faulting instruction and hands the
/// waiter the record {+4 uid, +8 kind, +0x10 the fault address of a data abort}; the runtime reads and edits the
/// suspended thread's context and resumes it. Without a waiter nothing changes: the read gives zeros. PlayStation
/// Mobile: Mono's implicit null checks are such data aborts; with none delivered a null 'this' reached shared generic
/// code and the next managed exception hit "mini-exceptions.c:458, condition 'generic_info' not met".
/// </summary>
[Collection("guest")]
public sealed class VmExceptionDeliveryTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint NullField = 0x8; // a field of a null object: page 0
    private const uint InfoSize = 0x18;

    private readonly HleHarness _harness = new(fixture, "vmexc");

    public void Dispose()
    {
        _harness.Dispose();
        ResetUnmappedPage(NullField); // the next run sees page 0 unmapped again
    }

    private VmThreads Vm => _harness.Module<VmThreads>();

    private uint Code(params uint[] words)
    {
        uint at = _harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        return at;
    }

    /// <summary>User code: r4 = <paramref name="address"/>, r0 = 5, <paramref name="instruction"/> (at +8), return r0.</summary>
    private uint UserCode(uint instruction, uint address) => Code(
        0xE59F4008,  // ldr r4, [pc, #8]
        0xE3A00005,  // mov r0, #5
        instruction, // at +8
        0xE12FFF1E,  // bx lr
        address);

    private const uint LoadField = 0xE5940000; // ldr r0, [r4]
    private const uint Breakpoint = 0xE1200070; // bkpt #0

    private uint NewInfo()
    {
        uint info = _harness.Alloc(InfoSize);
        GuestMemory.W32(info, InfoSize);
        return info;
    }

    /// <summary>Starts the runtime's exception thread: it waits with <paramref name="mask"/>, then reads the faulting
    /// thread's context, sets r0 = 0x77 and pc past the instruction, and resumes it (Mono's NullReferenceException path,
    /// in short).</summary>
    private GuestRun StartHandler(uint mask, uint info, uint context)
    {
        GuestRun handler = _harness.Start(_ =>
        {
            Assert.Equal(0, Call(Vm, "sceKernelWaitExceptionForMono", mask, info, new Ptr<uint>(0)));
            int uid = (int)GuestMemory.R32(info + 4);
            GuestMemory.W32(context, 0x58);
            Assert.Equal(0, Call(Vm, "sceKernelGetThreadContextForMono", uid, context, 0u));
            uint pc = GuestMemory.R32(context + 8 + 15 * 4);
            GuestMemory.W32(context + 8 + 15 * 4, pc + 4);
            GuestMemory.W32(context + 8, 0x77);
            Assert.Equal(0, Call(Vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0, Call(Vm, "sceKernelResumeThreadForMono", uid));
        }, "vm-exception-handler");
        Until(() => handler.Thread.Status == ThreadStatus.Waiting && Vm.ExceptionDeliveryArmed, "the exception wait");
        return handler;
    }

    [Fact]
    public void ANullFieldReadIsDeliveredToTheWaiterWithTheThreadSuspendedAtTheInstruction()
    {
        uint info = NewInfo();
        uint context = _harness.Alloc(0x58);
        GuestRun handler = StartHandler(VmThreads.KindDataAbort | VmThreads.KindDebug, info, context);
        Assert.True(_harness.Emu.Code.DataAbortGuards);
        uint user = UserCode(LoadField, NullField);
        _harness.OnGuest(thread =>
        {
            Assert.Equal(0x77u, thread.CallGuest(user));
            Assert.Equal(0, thread.SuspendCount);
        }, "vm-faulting");
        _harness.Join(handler);
        Assert.NotEqual(0u, GuestMemory.R32(info + 4));        // the faulting thread's uid
        Assert.Equal(VmThreads.KindDataAbort, GuestMemory.R32(info + 8));
        Assert.Equal(NullField, GuestMemory.R32(info + 0x10)); // the address read
        Assert.Equal(user + 8, GuestMemory.R32(context + 8 + 15 * 4) - 4); // the context's pc: the faulting load
        Assert.Empty(Vm.PendingExceptions());

        // the log (and the F8 capture's detailed log) names each delivered exception: thread, kind, pc and address
        string?[] lines = new string?[VitaSharp.Core.Util.Log.RecentLineCount];
        int count = VitaSharp.Core.Util.Log.CopyRecentLines(lines);
        Assert.Contains(lines.Take(count), line => line != null
            && line.Contains("[vm-exception] data abort of thread 'vm-faulting'", StringComparison.Ordinal)
            && line.Contains($"at pc 0x{user + 8:X8} (ARM, code {LoadField:X8} E12FFF1E) address 0x{NullField:X8}", StringComparison.Ordinal));
    }

    /// <summary>
    /// The adverse order, forced: the waiter reads the context, redirects the thread (pc past the load, r0 = 0x77,
    /// r4 = a readable word) and resumes it before the faulting thread's host thread gets past the delivery. The
    /// thread goes on where the runtime put it; it once wrote its faulting pc back after the delivery, so it ran the
    /// load again with the runtime's registers (PSM: Mono's redirect to its throw trampoline lost now and then, a
    /// second data abort, then Mono's assertion BKPT and no frame).
    /// </summary>
    [Fact]
    public void TheContextTheRuntimeSetsBeforeTheFaultingThreadParksIsTheOneItResumesWith()
    {
        uint info = NewInfo();
        uint context = _harness.Alloc(0x58);
        uint readable = _harness.Alloc(4);
        GuestMemory.W32(readable, 0x55);
        using ManualResetEventSlim redirected = new();
        GuestRun handler = _harness.Start(_ =>
        {
            Assert.Equal(0, Call(Vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            int uid = (int)GuestMemory.R32(info + 4);
            GuestMemory.W32(context, 0x58);
            Assert.Equal(0, Call(Vm, "sceKernelGetThreadContextForMono", uid, context, 0u));
            uint pc = GuestMemory.R32(context + 8 + 15 * 4);
            GuestMemory.W32(context + 8 + 15 * 4, pc + 4);
            GuestMemory.W32(context + 8, 0x77);
            GuestMemory.W32(context + 8 + 4 * 4, readable);
            Assert.Equal(0, Call(Vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0, Call(Vm, "sceKernelResumeThreadForMono", uid));
            redirected.Set();
        }, "vm-exception-handler");
        Until(() => handler.Thread.Status == ThreadStatus.Waiting && Vm.ExceptionDeliveryArmed, "the exception wait");
        uint user = UserCode(LoadField, NullField);
        GuestThread.DeliveredToRuntime = thread =>
        {
            if (thread.Name == "vm-redirected")
            {
                Assert.True(redirected.Wait(TimeSpan.FromMinutes(2)), "the handler never resumed the thread");
            }
        };
        try
        {
            _harness.OnGuest(thread =>
            {
                Assert.Equal(0x77u, thread.CallGuest(user)); // 0x55: the load ran again with the runtime's r4
                Assert.Equal(0, thread.SuspendCount);
            }, "vm-redirected");
        }
        finally
        {
            GuestThread.DeliveredToRuntime = null;
        }

        _harness.Join(handler);
        Assert.Equal(user + 8, GuestMemory.R32(context + 8 + 15 * 4) - 4); // the context read had the faulting pc
        Assert.Empty(Vm.PendingExceptions());

        // the F8 log: the context the runtime set and where the thread went on
        string?[] lines = new string?[VitaSharp.Core.Util.Log.RecentLineCount];
        int count = VitaSharp.Core.Util.Log.CopyRecentLines(lines);
        Assert.Contains(lines.Take(count), line => line != null
            && line.Contains("[vm-exception] context set for 'vm-redirected'", StringComparison.Ordinal)
            && line.Contains($"pc 0x{user + 12:X8} (ARM, code", StringComparison.Ordinal)
            && line.Contains("r0 0x00000077", StringComparison.Ordinal));
        Assert.Contains(lines.Take(count), line => line != null
            && line.Contains("[vm-exception] 'vm-redirected'", StringComparison.Ordinal)
            && line.Contains($"goes on at pc 0x{user + 12:X8} (ARM)", StringComparison.Ordinal));
    }

    /// <summary>
    /// Mono's redirect as the PSM runtime makes it (seen in the log of Nebula Sentinel's env.nullref): ARM JIT code
    /// faults, the handler sets the pc to a Thumb function of the runtime with CPSR.T set (0x30) and resumes the thread
    /// before it parks. The thread runs that Thumb function; it once got its ARM faulting pc back with T still set and
    /// ran ARM code as Thumb (a second data abort somewhere else, then Mono's assertion BKPT).
    /// </summary>
    [Fact]
    public void ARedirectToAThumbFunctionWithTheTBitIsWhereTheThreadGoesOnEvenBeforeItParks()
    {
        uint info = NewInfo();
        uint context = _harness.Alloc(0x58);
        uint thumbHandler = _harness.Alloc(8);
        GuestMemory.W32(thumbHandler, 0x4770_2077); // movs r0, #0x77; bx lr
        using ManualResetEventSlim redirected = new();
        GuestRun handler = _harness.Start(_ =>
        {
            Assert.Equal(0, Call(Vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            int uid = (int)GuestMemory.R32(info + 4);
            GuestMemory.W32(context, 0x58);
            Assert.Equal(0, Call(Vm, "sceKernelGetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0u, GuestMemory.R32(context + 4) & 0x20); // the fault was in ARM code
            GuestMemory.W32(context + 4, GuestMemory.R32(context + 4) | 0x20);
            GuestMemory.W32(context + 8 + 15 * 4, thumbHandler);
            Assert.Equal(0, Call(Vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0, Call(Vm, "sceKernelResumeThreadForMono", uid));
            redirected.Set();
        }, "vm-exception-handler");
        Until(() => handler.Thread.Status == ThreadStatus.Waiting && Vm.ExceptionDeliveryArmed, "the exception wait");
        uint user = UserCode(LoadField, NullField);
        GuestThread.DeliveredToRuntime = thread =>
        {
            if (thread.Name == "vm-thumb-redirect")
            {
                Assert.True(redirected.Wait(TimeSpan.FromMinutes(2)), "the handler never resumed the thread");
            }
        };
        try
        {
            _harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "vm-thumb-redirect");
        }
        finally
        {
            GuestThread.DeliveredToRuntime = null;
        }

        _harness.Join(handler);
        Assert.Empty(Vm.PendingExceptions());
    }

    /// <summary>A thread the runtime resumes without setting its context runs the faulting instruction again and takes
    /// a second exception: the log says the resume came with no context, and the queue at each delivery.</summary>
    [Fact]
    public void AResumeWithNoContextSetIsNamedInTheLogAndTheInstructionFaultsAgain()
    {
        uint info = NewInfo();
        uint context = _harness.Alloc(0x58);
        GuestRun handler = _harness.Start(_ =>
        {
            Assert.Equal(0, Call(Vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            int uid = (int)GuestMemory.R32(info + 4);
            GuestMemory.W32(context, 0x58);
            Assert.Equal(0, Call(Vm, "sceKernelGetThreadContextForMono", uid, context, 0u));

            // a resume with no context set: the thread runs the load again and faults again
            Assert.Equal(0, Call(Vm, "sceKernelResumeThreadForVM", uid));
            Assert.Equal(0, Call(Vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            GuestThread target = _harness.Emu.Kernel.GetThread(uid)!;
            Assert.Equal(1, target.SuspendCount);
            uint pc = GuestMemory.R32(context + 8 + 15 * 4);
            GuestMemory.W32(context + 8 + 15 * 4, pc + 4);
            GuestMemory.W32(context + 8, 0x77);
            Assert.Equal(0, Call(Vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
            Assert.Equal(0, Call(Vm, "sceKernelResumeThreadForMono", uid));
        }, "vm-exception-handler");
        Until(() => handler.Thread.Status == ThreadStatus.Waiting && Vm.ExceptionDeliveryArmed, "the exception wait");
        uint user = UserCode(LoadField, NullField);
        _harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "vm-twice");
        _harness.Join(handler);

        string?[] lines = new string?[VitaSharp.Core.Util.Log.RecentLineCount];
        int count = VitaSharp.Core.Util.Log.CopyRecentLines(lines);
        Assert.Contains(lines.Take(count), line => line != null
            && line.Contains("[vm-exception] 'vm-twice'", StringComparison.Ordinal)
            && line.Contains("context not set", StringComparison.Ordinal));
        Assert.Contains(lines.Take(count), line => line != null
            && line.Contains("[vm-exception] data abort of thread 'vm-twice'", StringComparison.Ordinal)
            && line.Contains("queue 1 pending, 1 waiting", StringComparison.Ordinal));
    }

    [Fact]
    public void ABreakpointIsDeliveredAsADebugEvent()
    {
        uint info = NewInfo();
        uint context = _harness.Alloc(0x58);
        GuestRun handler = StartHandler(VmThreads.KindDebug, info, context);
        uint user = UserCode(Breakpoint, 0);
        _harness.OnGuest(thread => Assert.Equal(0x77u, thread.CallGuest(user)), "vm-bkpt");
        _harness.Join(handler);
        Assert.Equal(VmThreads.KindDebug, GuestMemory.R32(info + 8));
        Assert.Equal(0u, GuestMemory.R32(info + 0x10)); // only a data abort carries an address
    }

    [Fact]
    public void WithoutAWaiterANullFieldReadsZerosAsBefore()
    {
        ResetUnmappedPage(NullField);
        uint user = UserCode(LoadField, NullField);
        _harness.OnGuest(thread =>
        {
            Assert.Equal(0u, thread.CallGuest(user));
            Assert.Equal(0, thread.SuspendCount);
        });
        Assert.False(_harness.Emu.Code.DataAbortGuards);
        Assert.False(Vm.ExceptionDeliveryArmed);
    }

    [Fact]
    public void TheWaitChecksItsMaskAndInfoSizeAndTimesOut()
    {
        _harness.OnGuest(_ =>
        {
            Assert.Equal(SceError.ILLEGAL_TYPE, Call(Vm, "sceKernelWaitException", 0x2u, 0u, new Ptr<uint>(0)));
            uint info = _harness.Alloc(0x20);
            GuestMemory.W32(info, 0x1C);
            Assert.Equal(SceError.ILLEGAL_SIZE, Call(Vm, "sceKernelWaitException", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            uint timeout = _harness.Alloc(4);
            GuestMemory.W32(timeout, 0);
            Assert.Equal(SceError.WAIT_TIMEOUT, Call(Vm, "sceKernelWaitException", VmThreads.KindDataAbort, NewInfo(), new Ptr<uint>(timeout)));
        });
    }
}
