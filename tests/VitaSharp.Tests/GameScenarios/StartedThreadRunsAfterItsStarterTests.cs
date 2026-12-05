using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Rayman Legends", PCSE00277): the main thread (priority 64,
/// core 0) creates its 'Audio Update Thread' (priority 67, core 2), starts it and only then sets the "running" byte the
/// thread's loop tests first (the game's code, from the F8 capture of 05/12/2026: sceKernelStartThread, then
/// strb r4 to the byte). On the Vita the starter goes on at once and the new thread starts on its core microseconds
/// later, so it always sees 1 and loops (NGS update, audio output). Here the main thread's host thread stopped right
/// after the call (CPU pacing) and the new thread read 0, ended in 1 ms and the game stayed mute.
/// The host stop is the <see cref="GuestThread.HleReturned"/> seam on the starter's start call. The neighbours that must
/// not change: a higher-priority thread (it preempts its starter on the console) is not held, and a starter that blocks
/// right after the start (waits for the thread's end) does not hold it either. Synthetic ARM code, each CPU backend.
/// </summary>
[Collection("guest")]
public sealed class StartedThreadRunsAfterItsStarterTests(GuestMemoryFixture fixture)
{
    private const int StarterPriority = 64;
    private const int StarterAffinity = 0x10000;
    private const int AudioPriority = 67;
    private const int AudioAffinity = 0x40000;

    /// <summary>The worker's exit status: 0x100 + the byte it read.</summary>
    private const int ReadZero = 0x100, ReadOne = 0x101;

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    private static uint Words(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        return at;
    }

    private static uint Stub(HleHarness harness, string name)
    {
        foreach (NidInfo info in NidDatabase.LookupName(name))
        {
            uint index = harness.Emu.Hle.GetHleFunctionIndex(info.Nid, 0, info.Library);
            if (harness.Emu.Hle.GetFunction(index).Invoke != null)
            {
                uint stub = harness.Alloc(16);
                Linker.WriteHleStub(stub, index, info.Nid);
                return stub;
            }
        }

        throw new InvalidOperationException($"no HLE function {name}");
    }

    /// <summary>The audio thread's start (ARM): r1 = its argument block { the byte's address }; returns 0x100 + the byte,
    /// its exit status (the game's thread ends at once when the byte is 0).</summary>
    private static uint AudioThreadEntry(HleHarness harness) => Words(harness,
        0xE5910000,  // ldr r0, [r1]
        0xE5D00000,  // ldrb r0, [r0]
        0xE2800C01,  // add r0, r0, #0x100
        0xE12FFF1E); // bx lr

    /// <summary>Main's code (ARM): r0 = the thread, r1 = the byte, r2 = sceKernelStartThread's stub, r3 = an argument
    /// block; starts the thread, then sets the byte to 1. Returns the start's result.</summary>
    private static uint StartThenSet(HleHarness harness) => Words(harness,
        0xE92D4010,  // push {r4, lr}
        0xE1A04001,  // mov r4, r1
        0xE1A0C002,  // mov r12, r2
        0xE3A01004,  // mov r1, #4
        0xE1A02003,  // mov r2, r3
        0xE12FFF3C,  // blx r12          (sceKernelStartThread(thread, 4, args))
        0xE3A01001,  // mov r1, #1
        0xE5C41000,  // strb r1, [r4]
        0xE8BD8010); // pop {r4, pc}

    /// <summary>Main's code (ARM) that blocks right after the start: r0 = the thread, r1 = sceKernelWaitThreadEnd's stub,
    /// r2 = sceKernelStartThread's stub, r3 = an argument block; starts the thread and waits for its end.</summary>
    private static uint StartThenWaitEnd(HleHarness harness) => Words(harness,
        0xE92D4070,  // push {r4, r5, r6, lr}
        0xE1A04000,  // mov r4, r0
        0xE1A05001,  // mov r5, r1
        0xE1A0C002,  // mov r12, r2
        0xE3A01004,  // mov r1, #4
        0xE1A02003,  // mov r2, r3
        0xE12FFF3C,  // blx r12          (sceKernelStartThread(thread, 4, args))
        0xE1A00004,  // mov r0, r4
        0xE3A01000,  // mov r1, #0
        0xE3A02000,  // mov r2, #0
        0xE12FFF35,  // blx r5           (sceKernelWaitThreadEnd(thread, null, null))
        0xE8BD8070); // pop {r4, r5, r6, pc}

    /// <summary>
    /// Runs main's code with the audio thread at <paramref name="audioPriority"/>; the starter's host thread is stopped
    /// right after its start call (still holding its core) until the new thread is held at its start or has ended.
    /// Returns the new thread's exit status and whether it was held.
    /// </summary>
    private (int Status, bool Held) Run(string backend, int audioPriority)
    {
        using var harness = new HleHarness(fixture, "rayman-start", cpuBackend: backend);
        ThreadMgr threadMgr = harness.Module<ThreadMgr>();
        uint running = harness.Alloc(8);
        GuestMemory.W32(running, 0);
        uint args = harness.Word(running);
        uint entry = AudioThreadEntry(harness);
        uint code = StartThenSet(harness);
        uint startStub = Stub(harness, "sceKernelStartThread");
        GuestThread? audio = null;
        bool held = false;
        GuestThread? starter = null;
        GuestThread.HleReturned = (thread, function) =>
        {
            if (thread == Volatile.Read(ref starter) && function.Name.Contains("StartThread", StringComparison.Ordinal))
            {
                Until(() => audio!.IsWaitingForWaker || audio.WaitForExit(0), "the audio thread held or ended");
                held = audio!.IsWaitingForWaker;
            }
        };
        try
        {
            GuestRun main = harness.Start(thread =>
            {
                int uid = Call(threadMgr, "sceKernelCreateThread", "Audio Update Thread", entry | 0u, audioPriority, 0x20000, 0u, AudioAffinity, 0u);
                Assert.True(uid > 0);
                audio = harness.Emu.Kernel.GetThread(uid)!;
                audio.WakerWaitLimitTicks = long.MaxValue; // the outcome may not depend on how long the host takes
                Volatile.Write(ref starter, thread);
                Assert.Equal(0u, thread.CallGuest(code, (uint)uid, running, startStub, args));
            }, "main", StarterPriority, StarterAffinity);
            harness.Join(main);
            Assert.True(audio!.WaitForExit(120_000), "the audio thread did not end");
        }
        finally
        {
            GuestThread.HleReturned = null;
        }

        return (audio.ExitStatus, held);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void ALowerPriorityThreadStartsAfterItsStarterSetsTheByte(string backend)
    {
        int status = 0;
        bool held = false;
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => (status, held) = Run(backend, AudioPriority));
        Assert.True(held, "the started thread ran while its starter was stopped right after the call");
        Assert.Equal(ReadOne, status);
        // the F8 log says how far a thread got and who started it (the capture had only "exited with status 0x0")
        string exit = Assert.Single(lines, line => line.StartsWith("Thread 'Audio Update Thread'", StringComparison.Ordinal) && line.Contains("exited", StringComparison.Ordinal));
        Assert.Contains("guest cycles, pc=0x", exit, StringComparison.Ordinal);
        Assert.Contains("started by 'main' (first instruction after it)", exit, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AnEqualPriorityThreadIsHeldToo(string backend)
    {
        (int status, bool held) = Run(backend, StarterPriority);
        Assert.True(held);
        Assert.Equal(ReadOne, status);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AHigherPriorityThreadIsNotHeld(string backend)
    {
        // it preempts its starter on the console and runs first: the path before the fix, unchanged
        (int status, bool held) = Run(backend, StarterPriority - 4);
        Assert.False(held);
        Assert.Equal(ReadZero, status);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void AStarterThatWaitsForTheThreadRightAfterDoesNotHoldIt(string backend)
    {
        // main blocks in sceKernelWaitThreadEnd right after the start: the new thread goes on (no hang, no wait limit)
        using var harness = new HleHarness(fixture, "rayman-wait", cpuBackend: backend);
        ThreadMgr threadMgr = harness.Module<ThreadMgr>();
        uint running = harness.Alloc(8);
        GuestMemory.W32(running, 0);
        uint args = harness.Word(running);
        uint entry = AudioThreadEntry(harness);
        uint code = StartThenWaitEnd(harness);
        uint startStub = Stub(harness, "sceKernelStartThread");
        uint waitStub = Stub(harness, "sceKernelWaitThreadEnd");
        GuestThread? audio = null;
        GuestRun main = harness.Start(thread =>
        {
            int uid = Call(threadMgr, "sceKernelCreateThread", "Audio Update Thread", entry | 0u, AudioPriority, 0x20000, 0u, AudioAffinity, 0u);
            audio = harness.Emu.Kernel.GetThread(uid)!;
            audio.WakerWaitLimitTicks = long.MaxValue;
            Assert.Equal(0u, thread.CallGuest(code, (uint)uid, waitStub, startStub, args));
        }, "main", StarterPriority, StarterAffinity);
        harness.Join(main);
        Assert.Equal(ReadZero, audio!.ExitStatus);
    }
}
