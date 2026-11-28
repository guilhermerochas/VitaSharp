using System.Collections.Concurrent;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// IPC requests to a system service (<see cref="HleCost.ServiceCall"/>): in the firmware the client library (a SceIpmi
/// client such as np_trophy) sends the request and blocks in a kernel wait until the server replies, so the caller gives
/// its core away and gets one back through the scheduler. The case that broke (Minecraft, black screen at boot): the
/// main thread (priority 160) starts a higher-priority thread (159) that reads the trophy list with service calls and
/// writes "done" (4) at its end; only after the start returns does the main thread write "started" (3). The new thread
/// preempted the main thread (every other core busy) and, its HLE calls answering at once, ran to its end first: the 3
/// overwrote the 4 and the main thread waited forever. The order is forced by the test (holders keep the other cores,
/// the wake-up latency of the service wait is held until the main thread has written), never by host timing.
/// </summary>
[Collection("guest")]
public sealed class ServiceCallTests(GuestMemoryFixture fx) : IDisposable
{
    private const int Started = 3, Done = 4;
    private readonly HleHarness _h = new(fx, "svccall");
    private readonly List<ManualResetEventSlim> _gates = [];
    private uint _nextStub;

    public void Dispose()
    {
        Wait.LatencyForTest = null;
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Set();
        }

        _h.Dispose();
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Dispose();
        }
    }

    private ManualResetEventSlim Gate()
    {
        var gate = new ManualResetEventSlim();
        _gates.Add(gate);
        return gate;
    }

    /// <summary>Guest code "svc; bx lr" of the HLE export <paramref name="name"/>: calling it goes through the thread's
    /// HLE dispatch, as a game's import stub does.</summary>
    private uint Stub(string name)
    {
        if (_nextStub == 0)
        {
            _nextStub = _h.Alloc(0x1000);
        }

        NidInfo info = NidDatabase.LookupName(name).First(n => _h.Emu.Hle.Implements(n.Nid));
        uint at = _nextStub;
        _nextStub += 16;
        Linker.WriteHleStub(at, _h.Emu.Hle.GetHleFunctionIndex(info.Nid, 0, info.Library), info.Nid);
        _h.Emu.Code.Invalidate(at, 16);
        return at;
    }

    /// <summary>A thread that takes a core and keeps it (it never checks for preemption) until its gate opens.</summary>
    private GuestRun Holder(ManualResetEventSlim gate, string name)
    {
        bool running = false;
        GuestRun run = _h.Start(_ =>
        {
            Volatile.Write(ref running, true);
            gate.Wait();
        }, name, 64);
        Until(() => Volatile.Read(ref running), $"{name} to take a core");
        return run;
    }

    /// <summary>
    /// The scenario: two holders keep two cores, "main" (160) has the third and starts "worker" with
    /// <paramref name="workerPriority"/>; the worker makes <paramref name="calls"/> trophy service calls and writes
    /// Done, main writes Started once the start returned (and, when the worker is higher, after the check that gives
    /// the worker its core). The wake-up latency of the worker's service waits is held until main has written. Returns
    /// the final state.
    /// </summary>
    private int RunRace(int workerPriority, int calls)
    {
        Assert.Equal(3, Scheduler.Cores);
        uint getTrophyInfo = Stub("sceNpTrophyGetTrophyInfo");
        int state = 0;
        GuestThread? worker = null;
        Wait.LatencyForTest = () =>
        {
            if (GuestThread.Current == worker)
            {
                Until(() => Volatile.Read(ref state) != 0, "main to write its state while the worker waits for the service");
            }
        };
        ManualResetEventSlim gate = Gate();
        List<GuestRun> holders = [Holder(gate, "holder0"), Holder(gate, "holder1")];
        GuestRun? workerRun = null;
        GuestRun main = _h.Start(self =>
        {
            workerRun = _h.Start(th =>
            {
                for (int i = 0; i < calls; i++)
                {
                    th.CallGuest(getTrophyInfo, 0, 0, (uint)i, 0);
                }

                Volatile.Write(ref state, Done);
            }, "worker", workerPriority);
            worker = workerRun.Thread;
            if (workerPriority < self.Priority)
            {
                // the main thread's next preemption check: the higher-priority worker is in line for its core
                Until(() => Scheduler.IsWaitingForCore(workerRun.Thread), "the worker in line for a core");
                Scheduler.Yield(self);
            }

            Volatile.Write(ref state, Started);
        }, "main", 160);
        _h.Join(main);
        _h.Join(workerRun!);
        gate.Set();
        foreach (GuestRun holder in holders)
        {
            _h.Join(holder);
        }

        return Volatile.Read(ref state);
    }

    /// <summary>The Minecraft case: a higher-priority thread started by main, making service calls, ends after main
    /// recorded the start (on the Vita its first service call blocks and main runs on).</summary>
    [Fact]
    public void HigherPriorityThreadMakingServiceCallsEndsAfterTheThreadThatStartedItRecordedTheStart()
    {
        long before = Interlocked.Read(ref Wait.ServiceCalls);
        Assert.Equal(Done, RunRace(159, 51));
        Assert.Equal(51, Interlocked.Read(ref Wait.ServiceCalls) - before);
    }

    /// <summary>A lower-priority worker never preempts main: main records the start first, with or without service
    /// waits.</summary>
    [Fact]
    public void LowerPriorityThreadMakingServiceCallsRunsAfterMain()
    {
        Assert.Equal(Done, RunRace(191, 8));
    }

    /// <summary>Several threads calling the service at once: every call returns the function's own result and gets a
    /// core back, and no core is left taken or promised when they are done.</summary>
    [Fact]
    public void ConcurrentServiceCallersAllFinishAndLeaveNoCoreTaken()
    {
        uint getTrophyInfo = Stub("sceNpTrophyGetTrophyInfo");
        long before = Interlocked.Read(ref Wait.ServiceCalls);
        var results = new ConcurrentBag<uint>();
        var runs = new List<GuestRun>();
        for (int t = 0; t < 5; t++)
        {
            runs.Add(_h.Start(th =>
            {
                for (int i = 0; i < 20; i++)
                {
                    results.Add(th.CallGuest(getTrophyInfo, 0, 0, (uint)i, 0));
                }
            }, $"caller{t}", 150 + t));
        }

        foreach (GuestRun run in runs)
        {
            _h.Join(run);
            Assert.False(Scheduler.IsWaitingForCore(run.Thread));
        }

        Assert.Equal(100, results.Count);
        Assert.Single(results.Distinct()); // no context: every call returns the same error, unchanged by the wait
        Assert.Equal(100, Interlocked.Read(ref Wait.ServiceCalls) - before);
    }

    /// <summary>With a reply time set (VITASHARP_SERVICE_REPLY_US) the call still returns the function's result; the
    /// reply time is not a timeout that changes it.</summary>
    [Fact]
    public void ReplyTimeKeepsTheFunctionsResult()
    {
        uint getTrophyInfo = Stub("sceNpTrophyGetTrophyInfo");
        int old = Wait.ServiceReplyUs;
        uint plain = 0, delayed = 0;
        try
        {
            _h.OnGuest(th => plain = th.CallGuest(getTrophyInfo, 0, 0, 0, 0));
            Wait.ServiceReplyUs = 50;
            _h.OnGuest(th => delayed = th.CallGuest(getTrophyInfo, 0, 0, 0, 0));
        }
        finally
        {
            Wait.ServiceReplyUs = old;
        }

        Assert.Equal(plain, delayed);
        Assert.NotEqual(0u, plain); // the error of a call without a context
    }
}
