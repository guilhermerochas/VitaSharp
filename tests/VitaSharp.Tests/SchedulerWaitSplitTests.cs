using VitaSharp.Core.Capture;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Tests;

/// <summary>
/// The longest wait of a low-priority thread in its three parts ("PERF core wait", Scheduler.WaitSplit.cs): the host's
/// lateness before it got in line and after it was given a core is never shown as a wait for the emulated cores. The
/// clock moves only when a test moves it and every stop is a gate, so the times are exact.
/// </summary>
[Collection("guest")]
public sealed class SchedulerWaitSplitTests : IDisposable
{
    private const string File = "file of the split";
    private const string NoWait = "PERF core wait: no low-priority thread waited";

    private readonly GuestMemoryFixture _fixture;
    private readonly HleHarness _harness;
    private readonly VirtualHostTime _time;
    private readonly List<ManualResetEventSlim> _gates = [];
    private readonly bool _starvedPick = Scheduler.StarvedPick;
    private readonly bool _affinity = Scheduler.CoreAffinity;
    private readonly bool _minHold = Scheduler.MinHold;

    public SchedulerWaitSplitTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        Scheduler.StarvedPick = false;
        Scheduler.CoreAffinity = false;
        Scheduler.MinHold = false;
        _harness = new HleHarness(fixture, "waitsplit");
        long rate = CpuCore.InstructionsPerSecond;
        _time = new VirtualHostTime(lagClock: false);
        CpuCore.InstructionsPerSecond = rate;
    }

    public void Dispose()
    {
        Wait.BeforeCoreForTest = null;
        Scheduler.AfterCoreWake = null;
        foreach (ManualResetEventSlim gate in _gates)
        {
            gate.Set();
        }

        _time.Dispose();
        _harness.Dispose();
        Scheduler.StarvedPick = _starvedPick;
        Scheduler.CoreAffinity = _affinity;
        Scheduler.MinHold = _minHold;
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

    private void Pass(int milliseconds) => _time.Advance(milliseconds * VirtualHostTime.Ms);

    /// <summary>The three emulated cores taken until the gate opens.</summary>
    private GuestRun[] FillCores(ManualResetEventSlim gate)
    {
        Assert.Equal(3, Scheduler.Cores);
        var holders = new GuestRun[3];
        for (int i = 0; i < holders.Length; i++)
        {
            bool running = false;
            holders[i] = _harness.Start(_ =>
            {
                Volatile.Write(ref running, true);
                gate.Wait();
            }, $"holder{i}", 64);
            Until(() => Volatile.Read(ref running), "a holder to take its core");
        }

        return holders;
    }

    /// <summary>A thread asleep on the semaphore, off its core.</summary>
    private GuestRun Sleeper(Semaphore semaphore, int priority = 158)
    {
        GuestRun run = _harness.Start(_ => Assert.Equal(0, semaphore.WaitSema(1, default)), File, priority);
        Until(() => Volatile.Read(ref semaphore.Waiters) == 1 && !Volatile.Read(ref run.Thread.HasCore), "the thread to sleep");
        Pass(1); // the signal comes after the wait began
        return run;
    }

    /// <summary>A stop of <paramref name="run"/>'s host thread: the hook to set, and the moment it got there.</summary>
    private static Action<GuestThread> StopAt(GuestRun run, ManualResetEventSlim there, ManualResetEventSlim goOn)
    {
        return thread =>
        {
            if (thread == run.Thread && !there.IsSet)
            {
                there.Set();
                goOn.Wait();
            }
        };
    }

    private void Join(params GuestRun[] runs)
    {
        foreach (GuestRun run in runs)
        {
            _harness.Join(run);
        }
    }

    private static void AssertSplit(string total, string toLine, string inLine, string toRunning)
    {
        string line = Scheduler.LongestWaitLine();
        Assert.StartsWith($"PERF core wait: longest of a low-priority thread {total}, {File} 0x", line);
        Assert.EndsWith($"; signal to line {toLine} (host), line to core {inLine} (emulated cores), core to running {toRunning} (host)", line);
    }

    /// <summary>The host runs the thread 9 ms after it was given a core: no wait for the cores.</summary>
    [Fact]
    public void TheHostLateAfterTheCoreIsTheThirdPart()
    {
        ManualResetEventSlim cores = Gate(), woken = Gate(), run = Gate();
        GuestRun[] holders = FillCores(cores);
        GuestRun file = _harness.Start(_ => { }, File, 158);
        Until(() => Volatile.Read(ref file.Thread.InLineSince) != 0, "the thread in line");
        Scheduler.AfterCoreWake = StopAt(file, woken, run);
        cores.Set();
        Until(() => woken.IsSet, "the thread to have its core");
        Pass(9);
        run.Set();
        Join(holders);
        Join(file);
        AssertSplit("9.0 ms", "unknown, no signal woke it", "0.0 ms", "9.0 ms");
    }

    /// <summary>Every emulated core is taken for 6 ms.</summary>
    [Fact]
    public void TheCoresTakenAreTheSecondPart()
    {
        ManualResetEventSlim cores = Gate();
        GuestRun[] holders = FillCores(cores);
        GuestRun file = _harness.Start(_ => { }, File, 158);
        Until(() => Volatile.Read(ref file.Thread.InLineSince) != 0, "the thread in line");
        Pass(6);
        cores.Set();
        Join(holders);
        Join(file);
        AssertSplit("6.0 ms", "unknown, no signal woke it", "6.0 ms", "0.0 ms");
    }

    /// <summary>A core is free, but the host runs the thread 7 ms after its signal: it never waited in line.</summary>
    [Fact]
    public void TheHostLateAfterTheSignalIsTheFirstPart()
    {
        ManualResetEventSlim woken = Gate(), run = Gate();
        var semaphore = new Semaphore { MaxCount = 1 };
        GuestRun file = Sleeper(semaphore);
        Wait.BeforeCoreForTest = StopAt(file, woken, run);
        Assert.Equal(0, semaphore.Signal(1));
        Until(() => woken.IsSet, "the thread to wake");
        Pass(7);
        run.Set();
        Join(file);
        AssertSplit("7.0 ms", "7.0 ms", "0.0 ms", "0.0 ms");
        Assert.Equal(0, file.Thread.CoreWaitCount);
    }

    /// <summary>One wait with the three, each its own time; a shorter wait later does not replace it, and the name and the
    /// time of day stay after the thread ended.</summary>
    [Fact]
    public void OneWaitHasItsThreePartsAndStaysAfterTheThreadEnds()
    {
        ManualResetEventSlim cores = Gate(), signalled = Gate(), ask = Gate(), granted = Gate(), run = Gate();
        var semaphore = new Semaphore { MaxCount = 1 };
        GuestRun file = Sleeper(semaphore);
        GuestRun[] holders = FillCores(cores);
        Wait.BeforeCoreForTest = StopAt(file, signalled, ask);
        Scheduler.AfterCoreWake = StopAt(file, granted, run);
        Assert.Equal(0, semaphore.Signal(1));
        Until(() => signalled.IsSet, "the thread to wake");
        Pass(3);
        ask.Set();
        Until(() => Volatile.Read(ref file.Thread.InLineSince) != 0, "the thread in line");
        Pass(5);
        cores.Set();
        Until(() => granted.IsSet, "the thread to have its core");
        Pass(2);
        run.Set();
        Join(holders);
        Join(file);
        AssertSplit("10.0 ms", "3.0 ms", "5.0 ms", "2.0 ms");
        Assert.Matches(@" prio 158, ended \d\d:\d\d:\d\d\.\d\d\d; ", Scheduler.LongestWaitLine());

        ManualResetEventSlim again = Gate();
        holders = FillCores(again);
        GuestRun later = _harness.Start(_ => { }, "a shorter one", 158);
        Until(() => Volatile.Read(ref later.Thread.InLineSince) != 0, "the later thread in line");
        Pass(4);
        again.Set();
        Join(holders);
        Join(later);
        AssertSplit("10.0 ms", "3.0 ms", "5.0 ms", "2.0 ms");
    }

    /// <summary>0x80 is the first low priority; a thread above it is not in the line, however long it waits.</summary>
    [Theory]
    [InlineData(127, false)]
    [InlineData(128, true)]
    public void OnlyLowPriorityThreadsCount(int priority, bool counts)
    {
        ManualResetEventSlim cores = Gate();
        GuestRun[] holders = FillCores(cores);
        GuestRun file = _harness.Start(_ => { }, File, priority);
        Until(() => Volatile.Read(ref file.Thread.InLineSince) != 0, "the thread in line");
        Pass(6);
        cores.Set();
        Join(holders);
        Join(file);
        Assert.Equal(counts, Scheduler.LongestWaitLine() != NoWait);
    }

    /// <summary>The log, the capture's context.txt and report.txt's section have the line; another executable keeps it and
    /// the next session starts without it.</summary>
    [Fact]
    public void TheLogAndTheCaptureShowTheSessionsWait()
    {
        TheCoresTakenAreTheSecondPart();
        Scheduler.Reset();
        const string Shown = "PERF core wait: longest of a low-priority thread 6.0 ms, " + File;
        Assert.Single(SessionReport.PeriodicLines(_harness.Emu), line => line.StartsWith(Shown, StringComparison.Ordinal));
        List<string> context = [.. CaptureContext.Describe(_harness.Emu, "stop").Split('\n').Select(line => line.TrimEnd('\r'))];
        Assert.Single(CaptureContext.HostThreadLines(context), line => line.StartsWith(Shown, StringComparison.Ordinal));
        using var next = new HleHarness(_fixture, "waitsplit-next");
        Assert.Equal(NoWait, Scheduler.LongestWaitLine());
    }

    /// <summary>A new longest wait, the costliest path, allocates nothing on the waiting thread.</summary>
    [Fact]
    public void ANewLongestWaitAllocatesNothing()
    {
        long allocated = -1;
        GuestRun file = _harness.Start(self =>
        {
            for (int round = 1; round <= 2; round++)
            {
                Scheduler.Release(self);
                self.ReadySince = _time.Now;
                Pass(round);
                long before = ThreadAllocations.Start();
                Scheduler.Acquire(self);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }, File, 158);
        Join(file);
        AssertSplit("2.0 ms", "2.0 ms", "0.0 ms", "0.0 ms");
        Assert.Equal(0L, allocated);
    }
}
