using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Merum", NPPA00120, PlayStation Mobile Runtime 2.01): the
/// PSM runtime's Mono turns a null access of its ARM JIT code into a NullReferenceException. On the console: a kernel
/// plugin (NoPsmDrm) is loaded; the kernel handlers pass a data abort that is not theirs on, and the thread manager's own
/// handler (excpmgr chain, priority 4, threadmgr 3.74) suspends the user thread and hands the record {uid, kind, address}
/// to the process's thread waiting in sceKernelWaitExceptionForMono. Mono's exception thread then goes through its
/// platform layer, libmono_bridge's pss_get_thread_context / pss_set_thread_context / pss_resume_thread (thin wrappers
/// over SceKernelForMono), and sends the thread to a Thumb function of the runtime: CPSR.T set, sp - 0x10, lr = the
/// faulting pc. The record is only seen once the thread's context is final, so a resume that comes before the faulting
/// thread parks still goes on where the runtime put it.
/// The boot also looks for the runtime's Cg compiler on a fixed list (libpsm 2.01): app0:/libshacccg.suprx,
/// app0:/module/libshacccg.suprx, host0:/libshacccg.suprx, host0:/module/libshacccg.suprx, sceKernelLoadStartModule
/// on each until one gives a module (&gt; 0); the first is missing in the runtime's app0 and must just fail.
/// Fixes frozen: 2f5b1c3e (exceptions to the waiter), c3741801 (context final before the waiter sees it), ada42aba
/// (an abort the kernel handlers pass on goes to the process). Synthetic code and runtime, no game data.
/// </summary>
[Collection("guest")]
public sealed class PsmMonoBridgeExceptionTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint NullField = 0x8;
    private const uint InfoSize = 0x18, ContextSize = 0x58;
    private const uint ContextCpsr = 4, ContextRegisters = 8;
    private const uint ThumbBit = 0x20;
    private const uint Handled = 0x77;
    private const uint MonoStackDrop = 0x10;
    private const int ModuleNotFound = unchecked((int)0x8002D01C);
    private const string Bridge = "SceLibMonoBridge";

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    public void Dispose()
    {
        ResetUnmappedPage(NullField);
        GuestThread.DeliveredToRuntime = null;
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

    /// <summary>A kernel data abort handler that passes every abort on (NoPsmDrm has none of its own; any plugin's
    /// handler for an abort that is not its own): jumps to its next handler's code (+8), registers restored.</summary>
    private static uint PassingKernelHandler(HleHarness harness) => Words(harness, 0, 0,
        0xE92D0003,  // push {r0, r1}
        0xE51F0014,  // ldr r0, [pc, #-0x14]   (the record's next word)
        0xE2800008,  // add r0, r0, #8
        0xE52D0004,  // str r0, [sp, #-4]!
        0xE59D0004,  // ldr r0, [sp, #4]
        0xE59D1008,  // ldr r1, [sp, #8]
        0xE49DF00C); // ldr pc, [sp], #12

    /// <summary>Mono's ARM JIT code reading a field of a null object (an implicit null check): aborts at +8.</summary>
    private static uint JitNullRead(HleHarness harness) => Words(harness,
        0xE3A04000 | NullField, // mov r4, #8
        0xE3A00005,  // mov r0, #5
        0xE5940000,  // ldr r0, [r4]   (aborts)
        0xE12FFF1E); // bx lr

    /// <summary>The runtime's Thumb throw path, in short: gives back the 0x10 bytes the redirect took from sp,
    /// r0 = 0x77, back to the JIT code's caller (lr is the faulting pc's frame link the redirect left alone). An even
    /// address: the CPSR's T selects Thumb.</summary>
    private static uint ThumbThrowPath(HleHarness harness) => Words(harness,
        0x2077_B004,  // add sp, #0x10 / movs r0, #0x77
        0xBF00_4770); // bx lr / nop

    /// <summary>Calls a libmono_bridge function by its exported name on the calling guest thread, as Mono does.</summary>
    private static unsafe uint Pss(HleHarness harness, GuestThread thread, string name, params uint[] args)
    {
        uint nid = NidDatabase.LookupName(name).First(info => info.Library == Bridge).Nid;
        Action<HleContext> implementation = harness.Emu.Hle.ImplOf(nid) ?? throw new InvalidOperationException($"{name} (0x{nid:X8}) is not bound");
        for (int i = 0; i < 4; i++)
        {
            thread.Core.State->R[i] = i < args.Length ? args[i] : 0;
        }

        implementation(thread.Hle);
        return thread.Core.State->R[0];
    }

    /// <summary>What the runtime read from the faulting thread's context.</summary>
    private sealed class Seen
    {
        public uint FaultPc;
        public uint Cpsr;
        public uint Kind;
        public uint Address;
    }

    /// <summary>
    /// Mono's exception thread (PssExceptionHandlerThread): waits for one exception, reads the faulting thread's context
    /// through pss_get_thread_context, redirects it to <paramref name="throwPath"/> as Mono does (CPSR.T set, sp - 0x10,
    /// the rest as read) and resumes it through pss_set_thread_context and pss_resume_thread.
    /// </summary>
    private static GuestRun StartMonoExceptionThread(HleHarness harness, uint throwPath, Seen seen, ManualResetEventSlim redirected)
    {
        VmThreads vm = harness.Module<VmThreads>();
        uint info = harness.Alloc(InfoSize);
        uint context = harness.Alloc(ContextSize);
        GuestRun runtime = harness.Start(thread =>
        {
            GuestMemory.W32(info, InfoSize);
            Assert.Equal(0, Call(vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort | VmThreads.KindPrefetchAbort, info, new Ptr<uint>(0)));
            uint uid = GuestMemory.R32(info + 4);
            seen.Kind = GuestMemory.R32(info + 8);
            seen.Address = GuestMemory.R32(info + 0x10);
            GuestMemory.W32(context, ContextSize);
            Assert.Equal(0u, Pss(harness, thread, "pss_get_thread_context", uid, context, 0));
            seen.FaultPc = GuestMemory.R32(context + ContextRegisters + 15 * 4);
            seen.Cpsr = GuestMemory.R32(context + ContextCpsr);
            uint sp = GuestMemory.R32(context + ContextRegisters + 13 * 4);
            GuestMemory.W32(context + ContextCpsr, seen.Cpsr | ThumbBit);
            GuestMemory.W32(context + ContextRegisters + 13 * 4, sp - MonoStackDrop);
            GuestMemory.W32(context + ContextRegisters + 15 * 4, throwPath);
            Assert.Equal(0u, Pss(harness, thread, "pss_set_thread_context", uid, context, 0));
            Assert.Equal(0u, Pss(harness, thread, "pss_resume_thread", uid));
            redirected.Set();
        }, "PssExceptionHandlerThread");
        Until(() => runtime.Thread.Status == ThreadStatus.Waiting && vm.ExceptionDeliveryArmed, "the exception wait");
        return runtime;
    }

    private static void RegisterKernelPluginHandler(HleHarness harness) =>
        Assert.Equal(0, Call(harness.Module<ProcessmgrKernel>(), "sceKernelRegisterExceptionHandler", GuestThread.ExceptionDataAbort, 0u, PassingKernelHandler(harness)));

    /// <summary>
    /// The PSM path end to end: the kernel plugin's handler passes the abort on, the process's waiter gets it, Mono
    /// redirects the ARM JIT code to its Thumb throw path through the bridge, and the thread goes on there (r0 = 0x77,
    /// sp given back). <paramref name="resumeBeforeParking"/>: the adverse order, forced: the runtime sets the context
    /// and resumes the thread before the faulting thread's host thread gets past the delivery (intermittent under load
    /// before c3741801: ARM code run as Thumb, a second abort, Mono's assertion BKPT, no frame).
    /// </summary>
    [Theory]
    [InlineData("interp", false)]
    [InlineData("il", false)]
    [InlineData("native", false)]
    [InlineData("interp", true)]
    [InlineData("il", true)]
    [InlineData("native", true)]
    public void ANullCheckOfJitCodeGoesThroughTheBridgeToMonosThumbThrowPath(string backend, bool resumeBeforeParking)
    {
        ResetUnmappedPage(NullField);
        using var harness = new HleHarness(fixture, "gspsm", cpuBackend: backend);
        RegisterKernelPluginHandler(harness);
        var seen = new Seen();
        using ManualResetEventSlim redirected = new();
        GuestRun runtime = StartMonoExceptionThread(harness, ThumbThrowPath(harness), seen, redirected);
        uint jit = JitNullRead(harness);
        if (resumeBeforeParking)
        {
            GuestThread.DeliveredToRuntime = thread =>
            {
                if (thread.Name == "ScePsmMain")
                {
                    Assert.True(redirected.Wait(TimeSpan.FromMinutes(2)), "the runtime never resumed the thread");
                }
            };
        }

        uint result = 0;
        uint spBefore = 0, spAfter = 0;
        try
        {
            harness.OnGuest(thread =>
            {
                unsafe
                {
                    spBefore = thread.Core.State->R[13];
                }

                result = thread.CallGuest(jit);
                unsafe
                {
                    spAfter = thread.Core.State->R[13];
                }

                Assert.Equal(0, thread.SuspendCount);
            }, "ScePsmMain");
        }
        finally
        {
            GuestThread.DeliveredToRuntime = null;
        }

        // checked before waiting for the runtime: an abort that never reached it leaves it waiting
        Assert.True(result == Handled,
            $"the JIT code's caller got 0x{result:X} (want 0x{Handled:X} from Mono's throw path; 0 = the abort never reached the runtime and the "
            + "null page read zeros, the PSM app's NullReferenceException lost; 5 or another abort = the redirect was lost)");
        harness.Join(runtime);
        Assert.Equal(spBefore, spAfter);
        Assert.Equal(VmThreads.KindDataAbort, seen.Kind);
        Assert.Equal(NullField, seen.Address);
        Assert.Equal(jit + 8, seen.FaultPc);
        Assert.Equal(0u, seen.Cpsr & ThumbBit); // the fault was in ARM code
        Assert.Empty(harness.Module<VmThreads>().PendingExceptions());
        CpuExceptionLedger.Record record = Assert.Single(harness.Emu.Vita.CpuExceptions.Records());
        Assert.Equal(CpuExceptionLedger.Outcome.ToProcess, record.Outcome);
    }

    /// <summary>The neighbour that must not change: with no exception thread waiting (a PSM app before Mono starts its
    /// handler, or any game), an abort the kernel plugin passes on still lets the page through: the load reads zeros.</summary>
    [Theory]
    [MemberData(nameof(Backends))]
    public void WithoutMonosWaiterTheNullCheckStillReadsZeros(string backend)
    {
        ResetUnmappedPage(NullField);
        using var harness = new HleHarness(fixture, "gspsm", cpuBackend: backend);
        RegisterKernelPluginHandler(harness);
        uint jit = JitNullRead(harness);
        harness.OnGuest(thread => Assert.Equal(0u, thread.CallGuest(jit)), "ScePsmMain");
        CpuExceptionLedger.Record record = Assert.Single(harness.Emu.Vita.CpuExceptions.Records());
        Assert.Equal(CpuExceptionLedger.Outcome.LetThrough, record.Outcome);
    }

    /// <summary>The bridge's thread-context calls are SceKernelForMono's: what pss_get_thread_context reads of a
    /// suspended thread is what sceKernelGetThreadContextForMono reads, field for field.</summary>
    [Fact]
    public void TheBridgesContextCallsAnswerAsSceKernelForMono()
    {
        ResetUnmappedPage(NullField);
        using var harness = new HleHarness(fixture, "gspsm");
        VmThreads vm = harness.Module<VmThreads>();
        uint info = harness.Alloc(InfoSize);
        uint viaBridge = harness.Alloc(ContextSize);
        uint viaKernel = harness.Alloc(ContextSize);
        GuestRun runtime = harness.Start(thread =>
        {
            GuestMemory.W32(info, InfoSize);
            Assert.Equal(0, Call(vm, "sceKernelWaitExceptionForMono", VmThreads.KindDataAbort, info, new Ptr<uint>(0)));
            uint uid = GuestMemory.R32(info + 4);
            GuestMemory.W32(viaBridge, ContextSize);
            GuestMemory.W32(viaKernel, ContextSize);
            Assert.Equal(0u, Pss(harness, thread, "pss_get_thread_context", uid, viaBridge, 0));
            Assert.Equal(0, Call(vm, "sceKernelGetThreadContextForMono", (int)uid, viaKernel, 0u));
            Assert.Equal(GuestMemory.ReadSpan(viaKernel, (int)ContextSize).ToArray(), GuestMemory.ReadSpan(viaBridge, (int)ContextSize).ToArray());
            GuestMemory.W32(viaBridge + ContextRegisters, Handled);
            GuestMemory.W32(viaBridge + ContextRegisters + 15 * 4, GuestMemory.R32(viaBridge + ContextRegisters + 15 * 4) + 4);
            Assert.Equal(0u, Pss(harness, thread, "pss_set_thread_context", uid, viaBridge, 0));
            Assert.Equal(0u, Pss(harness, thread, "pss_resume_thread", uid));
        }, "PssExceptionHandlerThread");
        Until(() => runtime.Thread.Status == ThreadStatus.Waiting && vm.ExceptionDeliveryArmed, "the exception wait");
        uint jit = JitNullRead(harness);
        harness.OnGuest(thread => Assert.Equal(Handled, thread.CallGuest(jit)), "ScePsmMain");
        harness.Join(runtime);
    }

    /// <summary>
    /// libpsm's search for the runtime's Cg compiler: sceKernelLoadStartModule on each path of its fixed list until one
    /// gives a module. In the runtime's app0 the compiler sits in module/, so the first path fails with
    /// SCE_KERNEL_ERROR_MODULEMGR_NOENT and the second loads it; the host0: paths (the PSM SDK's PC link) are never
    /// tried. <paramref name="inRoot"/>: the neighbour, a copy at the root wins at once.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCgCompilerIsFoundOnLibpsmsListAndAMissingEntryOnlyFails(bool inRoot)
    {
        using var harness = new HleHarness(fixture, "gspsm");
        string app = Path.Combine(harness.Root, "ux0", "app", "PCSI00011");
        Directory.CreateDirectory(Path.Combine(app, "module"));
        SceModuleBuilder builder = new SceModuleBuilder("SceShaccCg").Start(0);
        int five = builder.ReturnConstant(5);
        byte[] compiler = builder.Export("SceShaccCg", 0xA05BBEBB, 0x0001, (0x66814F35u, five)).Build();
        File.WriteAllBytes(Path.Combine(app, "module", "libshacccg.suprx"), compiler);
        if (inRoot)
        {
            File.WriteAllBytes(Path.Combine(app, "libshacccg.suprx"), compiler);
        }

        harness.Emu.Vfs.Mount("app0", app);
        string[] list = ["app0:/libshacccg.suprx", "app0:/module/libshacccg.suprx", "host0:/libshacccg.suprx", "host0:/module/libshacccg.suprx"];
        var answers = new List<int>();
        SystemMisc modules = harness.Module<SystemMisc>();
        harness.OnGuest(_ =>
        {
            uint status = harness.Word(0xFF);
            foreach (string path in list)
            {
                int uid = Call(modules, "sceKernelLoadStartModule", path, 0u, 0u, 0u, 0u, new Ptr<int>(status));
                answers.Add(uid);
                if (uid > 0)
                {
                    Assert.Equal(0u, GuestMemory.R32(status));
                    break;
                }
            }
        }, "ScePsmMain");

        if (inRoot)
        {
            Assert.Single(answers);
            Assert.True(answers[0] > 0, $"app0:/libshacccg.suprx gave 0x{answers[0]:X8}");
        }
        else
        {
            Assert.Equal(2, answers.Count);
            Assert.Equal(ModuleNotFound, answers[0]);
            Assert.True(answers[1] > 0, $"app0:/module/libshacccg.suprx gave 0x{answers[1]:X8}");
        }

        Assert.Contains(harness.Emu.Kernel.Modules.Values, module => module.Name == "SceShaccCg");
    }
}
