using System.Collections.Concurrent;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "MGS2 / MGS3", PCSE00020; knowledge 13 B2): Metal Gear
/// Solid 3 after Start Game waits for a FIOS operation with its main thread spinning in guest code (pc 0x81017658,
/// reading the operation's done word every frame), while the FIOS threads (SceFiosCallback, SceFiosLibdeflt1) of the
/// same priority need an emulated core to finish it. With the three threadmgr rules of 01/12/2026 (no turn among equal
/// priorities, the affinity masks, a priority change sending a ready thread to the tail) the game stuck at the
/// collection logo in about 5 of 12 boots; with the three off, 0 of 4 (986d8e83 turned them off by default until the
/// lost FIOS operation is found). These tests freeze that default: a spinner of the FIOS threads' priority gives its core
/// to the equal thread in line when every core is busy; a FIOS thread pinned to a busy core runs on the free one; a
/// FIOS thread whose priority is set again while in line keeps its place.
/// <para>They run with the scheduler as this process has it (no VITASHARP_SCHED_* key: the default), never switching
/// the rules themselves; SchedulerContractTests covers threadmgr's mode with the keys on. The order is forced by the
/// test: host-side holders keep cores busy until let go, each thread is seen in line before the spinner looks, and the
/// spinner gives up after a bounded count with 0xDEAD (the logo hang) instead of spinning forever.</para>
/// </summary>
[Collection("guest")]
public sealed class FiosEqualPriorityTurnTests(GuestMemoryFixture fixture)
{
    private const int HolderPriority = 64;
    private const int FiosPriority = 160;
    private const uint GaveUp = 0xDEAD;
    private const uint SpinBound = 2_000_000; // ~12M instructions: well over a hundred of the scheduler's periodic checks

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    private static string DefaultKeys()
    {
        return $"{EnvVars.SchedEqualSlice}={Environment.GetEnvironmentVariable(EnvVars.SchedEqualSlice) ?? "(unset)"}, "
            + $"{EnvVars.SchedAffinity}={Environment.GetEnvironmentVariable(EnvVars.SchedAffinity) ?? "(unset)"}, "
            + $"{EnvVars.SchedPriorityTail}={Environment.GetEnvironmentVariable(EnvVars.SchedPriorityTail) ?? "(unset)"}";
    }

    /// <summary>
    /// The main thread's wait as ARM code (r0 = the operation's words): spin until the go word (+4) is set (the test has
    /// put the FIOS thread in line), then spin until the done word (+0) is set, at most <see cref="SpinBound"/> reads;
    /// returns the reads it took, or <see cref="GaveUp"/>.
    /// </summary>
    private static uint SpinOnDoneWord(HleHarness harness)
    {
        uint[] words =
        [
            0xE5903004, // 00 go: ldr r3, [r0, #4]
            0xE3530000, // 04 cmp r3, #0
            0x0AFFFFFC, // 08 beq go
            0xE3A02000, // 0C mov r2, #0
            0xE5903000, // 10 loop: ldr r3, [r0]
            0xE3530000, // 14 cmp r3, #0
            0x1A000004, // 18 bne done
            0xE2822001, // 1C add r2, r2, #1
            0xE1520001, // 20 cmp r2, r1
            0x3AFFFFF9, // 24 blo loop
            0xE30D0EAD, // 28 movw r0, #0xDEAD
            0xE12FFF1E, // 2C bx lr
            0xE1A00002, // 30 done: mov r0, r2
            0xE12FFF1E, // 34 bx lr
        ];
        uint at = harness.Alloc((uint)(4 * words.Length + 16));
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), words[i]);
        }

        harness.Emu.Code.Invalidate(at, (uint)(4 * words.Length));
        return at;
    }

    /// <summary>A host-side thread that takes a core and keeps it (it never checks for preemption) until its gate opens.</summary>
    private static GuestRun Holder(HleHarness harness, ManualResetEventSlim gate, string name)
    {
        bool running = false;
        GuestRun run = harness.Start(_ =>
        {
            Volatile.Write(ref running, true);
            gate.Wait();
        }, name, HolderPriority);
        Until(() => Volatile.Read(ref running), $"{name} to take a core");
        return run;
    }

    /// <summary>MGS3's main thread spinning on the FIOS operation's done word, started and seen on a core.</summary>
    private static GuestRun Spinner(HleHarness harness, uint operation, Action<uint> result)
    {
        uint code = SpinOnDoneWord(harness);
        bool running = false;
        GuestRun run = harness.Start(thread =>
        {
            Volatile.Write(ref running, true);
            result(thread.CallGuest(code, operation, SpinBound));
        }, "MgsMain", FiosPriority);
        Until(() => Volatile.Read(ref running), "the main thread to take a core");
        return run;
    }

    /// <summary>
    /// Every core busy (two holders and the spinning main thread), the FIOS thread of the main thread's priority in line:
    /// at its periodic check the spinner gives its core to the equal thread (the turn among equals, on by default), which
    /// finishes the operation, and the spinner sees the done word. threadmgr's rule (no turn among equals,
    /// VITASHARP_SCHED_EQUAL_SLICE=0) leaves the FIOS thread in line for as long as the main thread spins: the logo hang.
    /// </summary>
    [Theory]
    [MemberData(nameof(Backends))]
    public void TheSpinningMainThreadGivesItsCoreToTheEqualFiosThread(string backend)
    {
        using var harness = new HleHarness(fixture, "gsfios1", cpuBackend: backend);
        using var gate = new ManualResetEventSlim();
        uint operation = harness.Alloc(8);
        GuestMemory.W32(operation, 0);
        GuestMemory.W32(operation + 4, 0);
        var runs = new List<GuestRun>();
        uint spun = 0;
        try
        {
            Assert.Equal(3, Scheduler.Cores);
            runs.Add(Holder(harness, gate, "holder0"));
            runs.Add(Holder(harness, gate, "holder1"));
            GuestRun main = Spinner(harness, operation, value => spun = value);
            GuestRun fios = harness.Start(_ => GuestMemory.W32(operation, 1), "SceFiosLibdeflt1", FiosPriority);
            // in line, or already run: the spinner may give it its core while it still waits for the go word
            Until(() => Scheduler.IsWaitingForCore(fios.Thread) || GuestMemory.R32(operation) != 0, "the FIOS thread in line for a core");
            GuestMemory.W32(operation + 4, 1);
            harness.Join(main);
            Assert.True(spun != GaveUp,
                $"{backend}: the main thread spun {SpinBound} reads with the FIOS thread of its priority in line and every core busy: "
                + $"no turn among equals, Metal Gear Solid 3 stays on the collection logo ({DefaultKeys()})");
            harness.Join(fios);
        }
        finally
        {
            GuestMemory.W32(operation + 4, 1);
            gate.Set();
            foreach (GuestRun run in runs)
            {
                harness.Join(run);
            }
        }
    }

    /// <summary>
    /// One holder, the spinning main thread, one core free; the FIOS thread is pinned (affinity mask) to the holder's
    /// core: by default the emulated cores are one pool and it runs on the free core at once. With the masks
    /// (VITASHARP_SCHED_AFFINITY=1) it waits for the holder's core, which never frees while the main thread spins.
    /// </summary>
    [Theory]
    [MemberData(nameof(Backends))]
    public void AFiosThreadPinnedToABusyCoreRunsOnTheFreeOne(string backend)
    {
        using var harness = new HleHarness(fixture, "gsfios2", cpuBackend: backend);
        using var gate = new ManualResetEventSlim();
        uint operation = harness.Alloc(8);
        GuestMemory.W32(operation, 0);
        GuestMemory.W32(operation + 4, 0);
        var runs = new List<GuestRun>();
        uint spun = 0;
        try
        {
            Assert.Equal(3, Scheduler.Cores);
            GuestRun holder = Holder(harness, gate, "holder0");
            runs.Add(holder);
            GuestRun main = Spinner(harness, operation, value => spun = value);
            int pinnedTo = holder.Thread.CoreIndex;
            GuestRun fios = harness.Start(_ => GuestMemory.W32(operation, 1), "SceFiosCallback", FiosPriority, 0x10000 << pinnedTo);
            GuestMemory.W32(operation + 4, 1);
            harness.Join(main);
            Assert.True(spun != GaveUp,
                $"{backend}: the FIOS thread pinned to the holder's core {pinnedTo} never ran with a core free: the affinity masks are on, "
                + $"Metal Gear Solid 3 stays on the collection logo ({DefaultKeys()})");
            harness.Join(fios);
        }
        finally
        {
            GuestMemory.W32(operation + 4, 1);
            gate.Set();
            foreach (GuestRun run in runs)
            {
                harness.Join(run);
            }
        }
    }

    /// <summary>
    /// Every core held, the FIOS thread in line and then another thread of its priority; the FIOS thread's priority is
    /// set again (sceKernelChangeThreadPriority to the same value) while it waits. By default it keeps its place and
    /// gets the first freed core; threadmgr (VITASHARP_SCHED_PRIORITY_TAIL=1) sends it behind the other one.
    /// </summary>
    [Fact]
    public void AFiosThreadWhosePriorityIsSetAgainKeepsItsPlaceInLine()
    {
        using var harness = new HleHarness(fixture, "gsfios3");
        using var first = new ManualResetEventSlim();
        using var rest = new ManualResetEventSlim();
        var order = new ConcurrentQueue<string>();
        ThreadMgr threadMgr = harness.Module<ThreadMgr>();
        var runs = new List<GuestRun>();
        try
        {
            Assert.Equal(3, Scheduler.Cores);
            runs.Add(Holder(harness, first, "holder0"));
            runs.Add(Holder(harness, rest, "holder1"));
            runs.Add(Holder(harness, rest, "holder2"));
            GuestRun fios = harness.Start(_ => order.Enqueue("SceFiosCallback"), "SceFiosCallback", FiosPriority);
            Until(() => Scheduler.IsWaitingForCore(fios.Thread), "the FIOS thread in line for a core");
            GuestRun other = harness.Start(_ => order.Enqueue("other"), "other", FiosPriority);
            Until(() => Scheduler.IsWaitingForCore(other.Thread), "the other thread in line for a core");
            Assert.Equal(0, threadMgr.sceKernelChangeThreadPriority(fios.Thread.Uid, FiosPriority));
            first.Set();
            harness.Join(fios);
            harness.Join(other);
            Assert.True(order.SequenceEqual(["SceFiosCallback", "other"]),
                $"order {string.Join(", ", order)}: the FIOS thread went to the tail of its priority when it was set again ({DefaultKeys()})");
        }
        finally
        {
            first.Set();
            rest.Set();
            foreach (GuestRun run in runs)
            {
                harness.Join(run);
            }
        }
    }
}
