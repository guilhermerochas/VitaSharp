using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "The Deer God", PCSB01070): a Unity game whose Mono
/// runtime turns data aborts into managed exceptions. The sequence, from the game's F8 capture (05/12/2026): the
/// libc memcpy of a Thumb thread ('UnityPreload') prefetches past the end of its block (PLD [r1, #0xC0] to an unmapped
/// address); the kernel plugin's data abort handler (the kernel plugin) is registered and passes aborts on; the process's
/// exception thread waits in sceKernelWaitExceptionForMono (mask 0x101). A preload never accesses memory nor aborts
/// (ARMv7: PLD/PLDW/PLI and the other byte/halfword loads to r15 are hints), so on the console the copy goes on and the
/// runtime gets nothing. Had the runtime got it, it would have done what the capture shows: pc = its handler (ARM code,
/// an even address), lr = the faulting pc, r0 = 0, the CPSR as read (T still set: the kernel takes T from the context's
/// CPSR, threadmgr 3.74), so the ARM handler runs as Thumb, aborts again, and the game spins (7,455 aborts, no frame).
/// The neighbour that must not change: a real load from an unmapped address still goes to the runtime (the path
/// PlayStation Mobile and Unity null checks need). Synthetic code and runtime (no game data), each CPU backend.
/// </summary>
[Collection("guest")]
public sealed class UnityMonoAbortRedirectTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint NullField = 0x8;
    private const uint InfoSize = 0x18, ContextSize = 0x58;
    private const uint ContextRegisters = 8;
    private const uint Copied = 0x55, Handled = 0x77, Bailed = 0xDEAD;

    /// <summary>The Thumb preload hints of the copy: PLD, PLDW and PLI [r1, #0xC0] (first halfword; the second is
    /// F0C0: Rt = 15, imm12 = 0xC0).</summary>
    public static TheoryData<string, uint> Preloads()
    {
        var cases = new TheoryData<string, uint>();
        foreach (string backend in new[] { "interp", "il", "native" })
        {
            cases.Add(backend, 0xF891); // PLD
            cases.Add(backend, 0xF8B1); // PLDW
            cases.Add(backend, 0xF991); // PLI
        }

        return cases;
    }

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    public void Dispose()
    {
        ResetUnmappedPage(0);
        ResetUnmappedPage(NullField);
    }

    private static uint Words(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        return at;
    }

    /// <summary>A kernel data abort handler that passes every abort on to the next one (a kernel plugin's, for an abort that is
    /// not its own): jumps to its next handler's code (+8) with the registers restored.</summary>
    private static uint PassingKernelHandler(HleHarness harness) => Words(harness, 0, 0,
        0xE92D0003,  // push {r0, r1}
        0xE51F0014,  // ldr r0, [pc, #-0x14]   (the record's next word)
        0xE2800008,  // add r0, r0, #8
        0xE52D0004,  // str r0, [sp, #-4]!
        0xE59D0004,  // ldr r0, [sp, #4]
        0xE59D1008,  // ldr r1, [sp, #8]
        0xE49DF00C); // ldr pc, [sp], #12

    /// <summary>The end of the game's Thumb memcpy: a preload 0xC0 bytes ahead of r1 = 0 (page 0, unmapped), then
    /// r0 = 0x55 and return. Returns the address to call (bit 0 set).</summary>
    private static uint ThumbCopyTail(HleHarness harness, uint preload) => Words(harness,
        (preload << 16) | 0x2100,  // movs r1, #0 / (preload) [r1,
        0x2055_F0C0,               //   #0xC0] / movs r0, #0x55
        0xBF00_4770) | 1;          // bx lr / nop

    /// <summary>Thumb game code reading a field of a null object (a real access: it aborts). Bit 0 set.</summary>
    private static uint ThumbNullRead(HleHarness harness) => Words(harness,
        0x2005_2408,  // movs r4, #8 / movs r0, #5
        0x4770_6820) | 1; // ldr r0, [r4] (aborts) / bx lr

    /// <summary>ARM code reading a field of a null object (the thread that ends the runtime's loop).</summary>
    private static uint ArmNullRead(HleHarness harness) => Words(harness,
        0xE3A04000 | NullField, // mov r4, #8
        0xE5940000,  // ldr r0, [r4]   (aborts)
        0xE12FFF1E); // bx lr

    /// <summary>Mono's handler as ARM code: r0 = 0x77, back to r1. Its first word does nothing as ARM (mov r6, #0) and
    /// is "ldr r0, [r0]" as Thumb, so run as Thumb (the CPSR's T kept) it aborts at once with r0 = 0, as the game's did.</summary>
    private static uint ArmHandler(HleHarness harness) => Words(harness,
        0xE3A06800,  // mov r6, #0   (Thumb: ldr r0, [r0])
        0xE3A00000 | Handled, // mov r0, #0x77
        0xE12FFF11); // bx r1

    /// <summary>Mono's handler as Thumb code: r0 = 0x77, back to r1 (an even address: the CPSR's T selects Thumb).</summary>
    private static uint ThumbHandler(HleHarness harness) => Words(harness, 0x4708_2077); // movs r0, #0x77 / bx r1

    /// <summary>Thumb code the runtime sends a thread that faulted again to: back to r1 with r0 as set.</summary>
    private static uint BailOut(HleHarness harness) => Words(harness, 0x4708_4708); // bx r1 / bx r1

    /// <summary>What the runtime saw: the game thread's exceptions, and whether the closing thread's came.</summary>
    private sealed class RuntimeLog
    {
        public volatile int GameExceptions;
        public volatile int CloserUid;
    }

    /// <summary>
    /// The process's exception thread (Mono's), until the closing thread's abort: an exception of any other thread is
    /// a game thread's; the first goes to <paramref name="handler"/> the way the game's runtime does it (pc = handler,
    /// lr = the faulting pc, r0 = 0, r1 = the return address, the CPSR as it was read), a later one to the bail-out
    /// with r0 = 0xDEAD, so a thread that faults again ends instead of looping. The closing thread goes on after its
    /// load with r0 = 0x77.
    /// </summary>
    private static GuestRun StartRuntime(HleHarness harness, uint handler, RuntimeLog log)
    {
        VmThreads vm = harness.Module<VmThreads>();
        uint info = harness.Alloc(InfoSize);
        uint context = harness.Alloc(ContextSize);
        uint bail = BailOut(harness);
        GuestRun runtime = harness.Start(_ =>
        {
            while (true)
            {
                GuestMemory.W32(info, InfoSize);
                Assert.Equal(0, Call(vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort | VmThreads.KindPrefetchAbort, info, new Ptr<uint>(0)));
                int uid = (int)GuestMemory.R32(info + 4);
                GuestMemory.W32(context, ContextSize);
                Assert.Equal(0, Call(vm, "sceKernelGetThreadContextForMono", uid, context, 0u));
                uint faultPc = GuestMemory.R32(context + ContextRegisters + 15 * 4);
                bool closing = uid == log.CloserUid;
                if (closing)
                {
                    GuestMemory.W32(context + ContextRegisters, Handled);
                    GuestMemory.W32(context + ContextRegisters + 15 * 4, faultPc + 4);
                }
                else if (++log.GameExceptions == 1)
                {
                    uint returnAddress = GuestMemory.R32(context + ContextRegisters + 14 * 4);
                    GuestMemory.W32(context + ContextRegisters, 0);
                    GuestMemory.W32(context + ContextRegisters + 4, returnAddress);
                    GuestMemory.W32(context + ContextRegisters + 14 * 4, faultPc);
                    GuestMemory.W32(context + ContextRegisters + 15 * 4, handler);
                }
                else
                {
                    // the return address is still in r1 from the first redirection
                    GuestMemory.W32(context + ContextRegisters, Bailed);
                    GuestMemory.W32(context + ContextRegisters + 15 * 4, bail);
                }

                // the CPSR goes back as it was read, as the game's runtime leaves it
                Assert.Equal(0, Call(vm, "sceKernelSetThreadContextForMono", uid, context, 0u));
                Assert.Equal(0, Call(vm, "sceKernelResumeThreadForMono", uid));
                if (closing)
                {
                    return;
                }
            }
        }, "Mono-exceptions");
        Until(() => runtime.Thread.Status == ThreadStatus.Waiting && vm.ExceptionDeliveryArmed, "the exception wait");
        return runtime;
    }

    /// <summary>Sets up the game's process: page 0 unmapped, the kernel plugin's handler, Mono's exception thread.</summary>
    private static GuestRun StartGame(HleHarness harness, uint handler, RuntimeLog log)
    {
        ResetUnmappedPage(0);
        ResetUnmappedPage(NullField);
        Assert.Equal(0, Call(harness.Module<ProcessmgrKernel>(), "sceKernelRegisterExceptionHandler", GuestThread.ExceptionDataAbort, 0u, PassingKernelHandler(harness)));
        return StartRuntime(harness, handler, log);
    }

    /// <summary>Ends the runtime's loop with another thread's abort and waits for it.</summary>
    private static void CloseRuntime(HleHarness harness, GuestRun runtime, RuntimeLog log)
    {
        uint closer = ArmNullRead(harness);
        harness.OnGuest(thread =>
        {
            log.CloserUid = thread.Uid;
            Assert.Equal(Handled, thread.CallGuest(closer));
        }, "closer");
        harness.Join(runtime);
    }

    [Theory]
    [MemberData(nameof(Preloads))]
    public void TheCopysPreloadPastItsBlockNeverReachesTheRuntimeAndTheThreadGoesOn(string backend, uint preload)
    {
        using var harness = new HleHarness(fixture, "gsdg", cpuBackend: backend);
        var log = new RuntimeLog();
        GuestRun runtime = StartGame(harness, ArmHandler(harness), log);
        uint copy = ThumbCopyTail(harness, preload);
        uint result = 0;
        harness.OnGuest(thread => result = thread.CallGuest(copy), "UnityPreload");
        CloseRuntime(harness, runtime, log);

        Assert.True(result == Copied && log.GameExceptions == 0,
            $"the copy returned 0x{result:X} after {log.GameExceptions} exception(s) went to the runtime (want 0x{Copied:X} and none: a preload "
            + $"never aborts; 0x{Bailed:X} = the thread aborted again in the runtime's ARM handler, the loop of the Deer God)");
        Assert.DoesNotContain(harness.Emu.Vita.CpuExceptions.Records(), record => record.Thread.Contains("UnityPreload", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ARealLoadOfAnUnmappedAddressStillGoesToTheRuntimeWhichResumesTheThreadInItsHandler(string backend)
    {
        using var harness = new HleHarness(fixture, "gsdg", cpuBackend: backend);
        var log = new RuntimeLog();
        GuestRun runtime = StartGame(harness, ThumbHandler(harness), log);
        uint read = ThumbNullRead(harness);
        uint result = 0;
        harness.OnGuest(thread =>
        {
            result = thread.CallGuest(read);
            Assert.Equal(0, thread.SuspendCount);
        }, "UnityPreload");
        CloseRuntime(harness, runtime, log);

        Assert.Equal(Handled, result);
        Assert.Equal(1, log.GameExceptions);
    }
}
