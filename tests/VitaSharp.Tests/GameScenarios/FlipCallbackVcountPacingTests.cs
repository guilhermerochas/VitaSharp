using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Wipeout 2048", PCSA00015): the game's display queue
/// callback waits for the next vblank by spinning on sceDisplayGetVcount (about 25 cycles of its own code a poll), and
/// each flip must take one vblank: 30 fps with its two-vblank swap interval. On the console a poll is a plain syscall
/// that reads the display state (a kernel entry, no scheduler), so the thread polls at the CPU's speed and sees the
/// count change on the vblank itself. In the emulator each HLE call is charged to the emulated CPU and the thread is
/// paced against the guest clock; the charge has to count toward the pacing window as it goes (PPSSPP's hleEatCycles),
/// else the loop ran ~3,000 polls (~100 ms of emulated time) between two pacing checks, slept it all off at once and
/// saw the count jump by 7: every flip took 8 vblanks, 7.5 fps in the loadings and the whole race.
/// Fixes frozen: 79a3744d (the charge fills the pacing window) and f88d4e79 (sceDisplayGetVcount costs a kernel entry,
/// 2,000 cycles, not a scheduler wait's 12,000: the polls a vblank). Deterministic: the host timestamp the guest clock
/// reads is the test's and moves only while the polling thread sleeps off its pacing, so no host timing decides the
/// result. Each CPU backend.
/// </summary>
[Collection("guest")]
public sealed unsafe class FlipCallbackVcountPacingTests(GuestMemoryFixture fixture)
{
    private const uint GetVcountNid = 0xB6FDE0BA;
    private const double KernelEntryCycles = 2_000; // HleCost.KernelEntry

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    private static uint Words(HleHarness harness, params uint[] words)
    {
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        harness.Emu.Code.Invalidate(at, (uint)(4 * words.Length));
        return at;
    }

    /// <summary>
    /// The flip callback's wait as ARM code: poll sceDisplayGetVcount until it changes (lines the thread up with a vblank),
    /// then poll again until it changes, counting the polls; returns how many vblanks the second wait saw pass, and
    /// stores its poll count at <paramref name="polls"/>.
    /// </summary>
    private static uint FlipWait(HleHarness harness, uint polls)
    {
        uint getVcount = harness.Alloc(16);
        Linker.WriteHleStub(getVcount, harness.Emu.Hle.GetHleFunctionIndex(GetVcountNid, 0, "SceDisplay"), GetVcountNid);
        harness.Emu.Code.Invalidate(getVcount, 16);
        return Words(harness,
            0xE92D4070,  // 00 push {r4-r6, lr}
            0xE59F6038,  // 04 ldr r6, [pc, #0x38]   (sceDisplayGetVcount)
            0xE12FFF36,  // 08 blx r6
            0xE1A04000,  // 0C mov r4, r0
            0xE12FFF36,  // 10 align: blx r6
            0xE1500004,  // 14 cmp r0, r4
            0x0AFFFFFC,  // 18 beq align
            0xE1A04000,  // 1C mov r4, r0
            0xE3A05000,  // 20 mov r5, #0
            0xE12FFF36,  // 24 wait: blx r6
            0xE2855001,  // 28 add r5, r5, #1
            0xE1500004,  // 2C cmp r0, r4
            0x0AFFFFFB,  // 30 beq wait
            0xE0400004,  // 34 sub r0, r0, r4
            0xE59F1008,  // 38 ldr r1, [pc, #8]      (polls)
            0xE5815000,  // 3C str r5, [r1]
            0xE8BD8070,  // 40 pop {r4-r6, pc}
            getVcount,   // 44
            polls);      // 48
    }

    private static readonly FieldInfo s_throttleStart = typeof(CpuCore).GetField("_throttleStart", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo s_throttleCycles = typeof(CpuCore).GetField("_throttleInstrs", BindingFlags.Instance | BindingFlags.NonPublic)!;

    /// <summary>Where the paced thread's cycles put it on the guest clock (ticks): the pacing's own reckoning, the
    /// time it sleeps until.</summary>
    private static long PacedPosition(CpuCore core)
    {
        long start = (long)s_throttleStart.GetValue(core)!;
        long cycles = (long)s_throttleCycles.GetValue(core)!;
        return start + (long)(cycles * (double)Stopwatch.Frequency / CpuCore.InstructionsPerSecond);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheFlipCallbacksVcountLoopSeesOneVblankPerFlip(string backend)
    {
        long oldRate = CpuCore.InstructionsPerSecond;
        bool oldTurbo = GuestClock.Turbo;
        bool oldLagClock = GuestClock.LagClockEnabled;
        CpuCore.InstructionsPerSecond = CpuCore.DefaultClockHz;
        GuestClock.Turbo = false;
        try
        {
            using var harness = new HleHarness(fixture, "gswo", cpuBackend: backend);
            uint polls = harness.Alloc(4);
            uint flip = FlipWait(harness, polls);
            uint vblanks = 0;
            // the host's time is the test's: it stands still until the test moves it, so the pacing's sleep (a guest
            // clock wait) ends only once the test got the clock there, however late the host runs this thread (with a
            // stopped clock the sleep ended after its host time with the clock unmoved, and the loop ran ahead: 3,822
            // polls in a vblank on a loaded machine)
            var host = new StrongBox<long>(Stopwatch.GetTimestamp());
            long pause = (long)(GC.GetTotalPauseDuration().Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));
            GuestClock.HostTimestampForTest = () => Volatile.Read(ref host.Value);
            GuestClock.HostPauseForTest = () => pause;
            GuestClock.LagClockEnabled = false;
            HleHarness.GuestRun callback = harness.Start(thread => vblanks = thread.CallGuest(flip), "SceGxmDisplayQueue");
            // guest time passes only while the callback sleeps off its pacing, up to where its own cycles (code and
            // charged HLE calls) put it: as on the console, the CPU runs at its speed and the vblank comes when its
            // time comes; the pacing decides how far the thread got before it looked again
            CpuCore core = callback.Thread.Core;
            while (!callback.Thread.WaitForExit(0))
            {
                if (core.InThrottle)
                {
                    long behind = PacedPosition(core) - GuestClock.WaitTicks;
                    if (behind > 0)
                    {
                        Interlocked.Add(ref host.Value, behind);
                    }
                }

                Thread.Yield();
            }

            harness.Join(callback);
            uint pollCount = GuestMemory.R32(polls);
            Assert.True(vblanks == 1,
                $"{backend}: the flip callback's vcount loop saw {vblanks} vblanks pass in one wait ({pollCount} polls); want 1 (8 = Wipeout "
                + "2048's 7.5 fps: the polls' charge was paced only after a window of the thread's own cycles)");

            // a vblank of the 333 MHz CPU polling at a kernel entry's cost: about period / 2,000 cycles polls (12,000 =
            // a scheduler wait's cost, a sixth of that), within the pacing's 1 ms lead and the clock's steps
            double expected = VBlank.PeriodSeconds / TimeScale.VBlank * CpuCore.DefaultClockHz / KernelEntryCycles;
            Assert.True(pollCount >= expected * 0.85 && pollCount <= expected * 1.15,
                $"{backend}: {pollCount} polls in one vblank, want about {expected:F0} (a vblank at a kernel entry a poll); a pacing window's "
                + "worth of the loop's own cycles (~3,300) = the charge was paced only at the window, a sixth = polls charged as a scheduler wait");
        }
        finally
        {
            GuestClock.HostTimestampForTest = null;
            GuestClock.HostPauseForTest = null;
            GuestClock.LagClockEnabled = oldLagClock;
            CpuCore.InstructionsPerSecond = oldRate;
            GuestClock.Turbo = oldTurbo;
        }
    }
}
