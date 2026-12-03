using VitaSharp.Core.Capture;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;
using Mutex = VitaSharp.Core.Kernel.Mutex;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Tests;

/// <summary>
/// The hang cause in a line (<see cref="HangCause"/>, at the top of the watchdog's and the Android session's STALL dump
/// and in the F8 capture's threads files, context.txt "hang:" and report.txt "Hang cause"): a deadlock of owned objects,
/// a probable impasse of event flags that each thread signalled last for the other (Metal Gear Solid HD's main and End
/// Frame threads), every thread waiting with no timeout (grouped by the waited object), or the threads that run. The
/// waits are reached in a forced order (each thread is seen waiting before the next step), never by the host's clock.
/// </summary>
[Collection("guest")]
public sealed class HangCauseTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "hang-cause");

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    public void Dispose() => _h.Dispose();

    private static string N(GuestThread thread) => WaitGraph.Named(thread);

    private static void UntilWaiting<T>(GuestRun run, string what)
        => Until(() => run.Thread.Status == ThreadStatus.Waiting && run.Thread.CurrentWaitSync is T, what);

    /// <summary>Two threads that each hold the mutex the other waits for: a deadlock, named in the first line.</summary>
    [Fact]
    public void TwoThreadsHoldingEachOthersMutexAreADeadlock()
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const uint LimitUs = 1_000_000;
            int first = Call(Tm, "sceKernelCreateMutex", "hc-first", 0u, 0, 0u);
            int second = Call(Tm, "sceKernelCreateMutex", "hc-second", 0u, 0, 0u);
            using var bothHold = new CountdownEvent(2);
            GuestRun a = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelLockMutex", first, 1, new Ptr<uint>(0)));
                bothHold.Signal();
                bothHold.Wait();
                Call(Tm, "sceKernelLockMutex", second, 1, new Ptr<uint>(_h.Word(LimitUs)));
                Call(Tm, "sceKernelUnlockMutex", first, 1);
            }, "hc-a");
            GuestRun b = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelLockMutex", second, 1, new Ptr<uint>(0)));
                bothHold.Signal();
                bothHold.Wait();
                Call(Tm, "sceKernelLockMutex", first, 1, new Ptr<uint>(_h.Word(LimitUs)));
                Call(Tm, "sceKernelUnlockMutex", second, 1);
            }, "hc-b");
            UntilWaiting<Mutex>(a, "a's mutex wait");
            UntilWaiting<Mutex>(b, "b's mutex wait");

            List<string> lines = HangCause.Analyze(_h.Emu.Kernel.Threads.ToArray());
            Assert.StartsWith("DEADLOCK: each thread holds what the next one waits for: ", lines[0]);
            // each hop cites the mutex's last operation: the waiter's own wait on the mutex the other one holds
            string hopA = $"{N(a.Thread)} waits mutex 'hc-second' held by {N(b.Thread)} [last op: ";
            string lastOpA = $"0x{a.Thread.Uid:X} waits (held by 0x{b.Thread.Uid:X})]";
            string hopB = $"{N(b.Thread)} waits mutex 'hc-first' held by {N(a.Thread)} [last op: ";
            string lastOpB = $"0x{b.Thread.Uid:X} waits (held by 0x{a.Thread.Uid:X})]";
            Assert.Contains(hopA, lines[0], StringComparison.Ordinal);
            Assert.Contains(hopB, lines[0], StringComparison.Ordinal);
            Assert.Contains(lastOpA, lines[0], StringComparison.Ordinal);
            Assert.Contains(lastOpB, lines[0], StringComparison.Ordinal);
            Assert.True(lines[0].EndsWith($" (back to {N(a.Thread)})", StringComparison.Ordinal) || lines[0].EndsWith($" (back to {N(b.Thread)})", StringComparison.Ordinal), lines[0]);
            // the system's lines start with the prefix the F8 report finds in the log
            Assert.StartsWith(HangCause.Prefix + "DEADLOCK", HangCause.Lines(_h.Emu)[0]);

            clock.Advance(LimitUs + 1);
            _h.Join(a);
            _h.Join(b);
        });
    }

    /// <summary>
    /// Each thread waits with no timeout for an event flag bit that only the other one would set, and the other one
    /// is the flag's last signaller: no owner links them (an event flag has none), so the wait graph alone showed two
    /// unrelated waits. The verdict follows the last signallers around the cycle. The same pair with a timeout on one
    /// side is no impasse (that wait ends by itself).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EventFlagsThatEachThreadSignalledLastForTheOtherAreAProbableImpasse(bool oneTimed)
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const uint LimitUs = 1_000_000;
            int frameDone = Call(Tm, "sceKernelCreateEventFlag", "hc-frame-done", 0u, 0u, 0u);
            int frameStart = Call(Tm, "sceKernelCreateEventFlag", "hc-frame-start", 0u, 0u, 0u);
            using var mainSet = new ManualResetEventSlim();
            using var doneSet = new ManualResetEventSlim();
            // 'end frame' sets frame-done bit 0x1 (it is that flag's last signaller), then waits frame-start bit 0x2
            // after the game's set of it
            GuestRun endFrame = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", frameDone, 0x1u));
                doneSet.Set();
                using (Scheduler.Block())
                {
                    mainSet.Wait();
                }

                Call(Tm, "sceKernelWaitEventFlag", frameStart, 0x2u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(oneTimed ? _h.Word(LimitUs) : 0));
            }, "hc-end-frame");
            // 'game' sets frame-start bit 0x1 (its last signaller), then waits frame-done bit 0x2 after end frame's set
            // of it: each flag's last operation is then its waiter's own wait, whatever thread the host runs first
            GuestRun game = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", frameStart, 0x1u));
                mainSet.Set();
                using (Scheduler.Block())
                {
                    doneSet.Wait();
                }

                Call(Tm, "sceKernelWaitEventFlag", frameDone, 0x2u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(0));
            }, "hc-game");
            UntilWaiting<EventFlag>(endFrame, "end frame's flag wait");
            UntilWaiting<EventFlag>(game, "the game's flag wait");

            // the wait graph alone sees two unrelated waits (an event flag has no owner): no cycle there
            Assert.DoesNotContain(WaitGraph.Lines(_h.Emu.Kernel.Threads), l => l.Contains("DEADLOCK", StringComparison.Ordinal));
            List<string> lines = HangCause.Analyze(_h.Emu.Kernel.Threads.ToArray());
            if (oneTimed)
            {
                Assert.DoesNotContain("impasse", lines[0], StringComparison.Ordinal);
                Assert.Contains($"{N(main)} (Running", lines[0], StringComparison.Ordinal);
                clock.Advance(LimitUs + 1);
            }
            else
            {
                Assert.StartsWith("probable impasse: each thread waits with no timeout for an object the next one signalled last, and that one waits too: ", lines[0]);
                Assert.Contains($"{N(game.Thread)} waits eventflag hc-frame-done, last signalled by {N(endFrame.Thread)} (no timeout)", lines[0], StringComparison.Ordinal);
                Assert.Contains($"{N(endFrame.Thread)} waits eventflag hc-frame-start, last signalled by {N(game.Thread)} (no timeout)", lines[0], StringComparison.Ordinal);
                Assert.Contains(" (back to ", lines[0], StringComparison.Ordinal);
                // each hop cites the flag's last operation: the waiter's own wait for the bit the other one never set
                Assert.Contains("(no timeout) [last op: ", lines[0], StringComparison.Ordinal);
                Assert.Contains($"0x{game.Thread.Uid:X} waits 0x2 AND (pattern 0x1)]", lines[0], StringComparison.Ordinal);
                Assert.Contains($"0x{endFrame.Thread.Uid:X} waits 0x2 AND (pattern 0x1)]", lines[0], StringComparison.Ordinal);
                Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", frameStart, 0x2u));
            }

            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", frameDone, 0x2u));
            _h.Join(endFrame);
            _h.Join(game);
        });
    }

    /// <summary>Every thread waits with no timeout and nothing links them: the line says no guest thread runs, and
    /// each waited object follows once with all its waiters, its count and its last signaller (one that signalled it
    /// last itself is marked).</summary>
    [Fact]
    public void EveryThreadWaitingWithNoTimeoutListsTheWaitedObjectsOnce()
    {
        _h.OnGuest(main =>
        {
            int sema = Call(Tm, "sceKernelCreateSema", "hc-sema", 0u, 0, 2, 0u);
            int flag = Call(Tm, "sceKernelCreateEventFlag", "hc-flag", EventFlag.AttrMulti, 0u, 0u);
            GuestRun first = _h.Start(_ => Assert.Equal(0, Call(Tm, "sceKernelWaitSema", sema, 1, new Ptr<uint>(0))), "hc-first-waiter");
            GuestRun second = _h.Start(_ => Assert.Equal(0, Call(Tm, "sceKernelWaitSema", sema, 1, new Ptr<uint>(0))), "hc-second-waiter");
            GuestRun self = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x1u));
                Assert.Equal(0, Call(Tm, "sceKernelWaitEventFlag", flag, 0x2u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(0)));
            }, "hc-self");
            UntilWaiting<Semaphore>(first, "the first sema wait");
            UntilWaiting<Semaphore>(second, "the second sema wait");
            UntilWaiting<EventFlag>(self, "the flag wait");

            List<string> lines = HangCause.Analyze([first.Thread, second.Thread, self.Thread]);
            Assert.Equal("every guest thread waits with no timeout (3): none runs until a host event (vblank, an I/O or audio completion, a callback) or another process signals one", lines[0]);
            string semaLine = Assert.Single(lines, l => l.StartsWith("sema 'hc-sema'", StringComparison.Ordinal));
            Assert.Contains("count 0, never signalled by a thread", semaLine, StringComparison.Ordinal);
            Assert.EndsWith($": waited by {N(first.Thread)} (no timeout), {N(second.Thread)} (no timeout)", semaLine);
            string flagLine = Assert.Single(lines, l => l.StartsWith("eventflag hc-flag", StringComparison.Ordinal));
            Assert.EndsWith($": waited by {N(self.Thread)} (no timeout) (it signalled it last itself)", flagLine);
            Assert.Equal(3, lines.Count);

            Assert.Equal(0, Call(Tm, "sceKernelSignalSema", sema, 2));
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x2u));
            _h.Join(first);
            _h.Join(second);
            _h.Join(self);
        });
    }

    /// <summary>A lightweight cond's line shows its published waiter word (+8, what the guest fast path of a signal
    /// reads) next to the kernel's queue, and names a difference: a word of 0 with a queued waiter turns every signal
    /// into a no-op in guest code (the FIOS scheduler parked in SceFiosSchedulerWakeup with work queued).</summary>
    [Fact]
    public void ALightweightCondsLineShowsItsWaiterWordAgainstTheKernelQueue()
    {
        _h.OnGuest(main =>
        {
            uint mutexWork = _h.Alloc(32), condWork = _h.Alloc(32);
            Assert.Equal(0, Call(Tm, "sceKernelCreateLwMutex", mutexWork, "hc-lw-mutex", 0u, 0, 0u));
            Assert.Equal(0, Call(Tm, "sceKernelCreateLwCond", condWork, "hc-lw-cond", 0u, mutexWork, 0u));
            GuestRun waiter = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelLockLwMutex", mutexWork, 1, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelWaitLwCond", condWork, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelUnlockLwMutex", mutexWork, 1));
            }, "hc-lw-waiter");
            UntilWaiting<CondVar>(waiter, "the lw cond wait");

            List<string> lines = HangCause.Analyze([waiter.Thread]);
            string condLine = Assert.Single(lines, l => l.StartsWith("condvar hc-lw-cond", StringComparison.Ordinal));
            Assert.Contains(", lw word +8 = 1, kernel queue 1, never signalled", condLine, StringComparison.Ordinal);

            GuestMemory.W32(condWork + CondVar.LwQueuedOffset, 0);
            lines = HangCause.Analyze([waiter.Thread]);
            condLine = Assert.Single(lines, l => l.StartsWith("condvar hc-lw-cond", StringComparison.Ordinal));
            Assert.Contains(", lw word +8 = 0, kernel queue 1 (MISMATCH: ", condLine, StringComparison.Ordinal);

            GuestMemory.W32(condWork + CondVar.LwQueuedOffset, 1);
            Assert.Equal(0, Call(Tm, "sceKernelLockLwMutex", mutexWork, 1, new Ptr<uint>(0)));
            Assert.Equal(0, Call(Tm, "sceKernelSignalLwCond", condWork));
            Assert.Equal(0, Call(Tm, "sceKernelUnlockLwMutex", mutexWork, 1));
            _h.Join(waiter);
        });
    }

    /// <summary>A thread that waits with a timeout is counted: it wakes by itself, so the line does not say "no
    /// timeout"; with a thread that runs, the verdict is no wait at all but the running thread; a thread in a delay is a
    /// sleeper with a deadline armed, not a busy thread.</summary>
    [Fact]
    public void ATimedWaitAndARunningThreadAreToldApart()
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const uint LimitUs = 500_000;
            int sema = Call(Tm, "sceKernelCreateSema", "hc-timed", 0u, 0, 1, 0u);
            GuestRun timed = _h.Start(_ => Call(Tm, "sceKernelWaitSema", sema, 1, new Ptr<uint>(_h.Word(LimitUs))), "hc-timed-waiter");
            UntilWaiting<Semaphore>(timed, "the timed wait");

            List<string> waiting = HangCause.Analyze([timed.Thread]);
            Assert.Equal("every guest thread waits (1, 1 with a timeout: those wake by themselves and, with no progress, wait again)", waiting[0]);
            Assert.EndsWith($": waited by {N(timed.Thread)} (timeout {LimitUs} us)", waiting[1]);

            // nowMs 0: before every HLE return, so no thread counts as a loop without kernel calls (a stalled host thread
            // must not change the verdict)
            List<string> running = HangCause.Analyze([main, timed.Thread], 0);
            Assert.StartsWith($"no guest wait holds it: 1 of 2 threads run: {N(main)} (Running", running[0]);

            // a thread in sceKernelDelayThread stays Running but has a deadline armed: a sleeper, not a busy thread
            GuestRun sleeper = _h.Start(_ => Call(Tm, "sceKernelDelayThread", LimitUs), "hc-sleeper");
            Until(() => sleeper.Thread.WaitLimitUs == LimitUs, "the delay");
            List<string> sleeping = HangCause.Analyze([timed.Thread, sleeper.Thread]);
            Assert.Equal("every guest thread waits or sleeps (2, 1 waits with a timeout, 1 in a delay: those wake by themselves and, with no progress, wait again)", sleeping[0]);
            Assert.StartsWith($"{N(sleeper.Thread)} sleeps {LimitUs} us (", sleeping[^1]);

            clock.Advance(LimitUs + 1);
            _h.Join(timed);
            _h.Join(sleeper);
            Assert.Equal(-1, timed.Thread.WaitLimitUs);
            Assert.Equal(-1, sleeper.Thread.WaitLimitUs);
        });
    }

    /// <summary>A wait with a deadline armed, on an event flag whose last operation set a bit the waiter does not wait
    /// for: the verdict line itself names the object and that operation, so the line says why the timed loop never
    /// ends.</summary>
    [Fact]
    public void ATimedWaitsVerdictCitesTheLastOperationOfItsObject()
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const uint LimitUs = 500_000;
            int flag = Call(Tm, "sceKernelCreateEventFlag", "hc-timed-flag", EventFlag.AttrMulti, 0u, 0u);
            GuestRun timed = _h.Start(_ => Call(Tm, "sceKernelWaitEventFlag", flag, 0x2u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(_h.Word(LimitUs))), "hc-timed-flag-waiter");
            UntilWaiting<EventFlag>(timed, "the timed flag wait");
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x1u));

            List<string> lines = HangCause.Analyze([timed.Thread]);
            Assert.StartsWith("every guest thread waits (1, 1 with a timeout: those wake by themselves and, with no progress, wait again); eventflag hc-timed-flag", lines[0]);
            Assert.Contains("[last op: ", lines[0], StringComparison.Ordinal);
            Assert.EndsWith($"set 0x1 by 0x{main.Uid:X} (0x0 -> 0x1, woke 0)]", lines[0]);

            clock.Advance(LimitUs + 1);
            _h.Join(timed);
        });
    }

    /// <summary>report.txt's "Hang cause": the verdict at the stop (context.txt "hang:") and the last stall dump's
    /// "hang cause:" line of the log with its indented details.</summary>
    [Fact]
    public void TheReportShowsTheVerdictAtTheStopAndTheLastStallOfTheLog()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-hangcause-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[12:00:00.000] WARN  [watchdog] STALL: no frame presented for 5 s (frame 10)",
                "hang cause: every guest thread waits with no timeout (2): old",
                "  sema 'old': waited by 'x' 0x1 (no timeout)",
                "guest frame 10; GPU queue: submitted 1, completed 1, executing nothing",
                "[12:00:25.000] WARN  [watchdog] STALL: no frame presented for 30 s (frame 10)",
                "hang cause: probable impasse: 'a' 0x2 waits eventflag f; 'b' 0x3 waits eventflag g (back to 'a' 0x2)",
                "  host: the GPU worker is executing nothing, 1 commands pending",
                "guest frame 10; GPU queue: submitted 2, completed 1, executing nothing",
            ]);
            List<string> context =
            [
                "screen: BUSY",
                CaptureContext.HangPrefix + "every guest thread waits with no timeout (2): none runs",
                CaptureContext.HangPrefix + "  sema 'old': waited by 'x' 0x1 (no timeout)",
            ];

            List<string> section = CaptureAnalyzer.HangCauseSection(dir, context);
            Assert.Equal(
            [
                "Hang cause (who holds whom):",
                "  at the stop: every guest thread waits with no timeout (2): none runs",
                "    sema 'old': waited by 'x' 0x1 (no timeout)",
                "  the last stall in the log (log.txt): probable impasse: 'a' 0x2 waits eventflag f; 'b' 0x3 waits eventflag g (back to 'a' 0x2)",
                "    host: the GPU worker is executing nothing, 1 commands pending",
            ], section);
            Assert.Empty(CaptureAnalyzer.HangCauseSection(Path.Combine(dir, "missing"), ["screen: BUSY"]));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>One thread waits with no timeout for an event flag no thread ever set while another runs: the verdict
    /// names the running thread and, below it, the wait nothing in the process will end (a loader waiting a flag that
    /// is never set while the main thread draws a loading screen). Without the line only the running thread was named.</summary>
    [Fact]
    public void AWaitNoThreadEverSignalsIsNamedWhileAnotherThreadRuns()
    {
        _h.OnGuest(main =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "hc-never-set", EventFlag.AttrMulti, 0u, 0u);
            GuestRun waiter = _h.Start(_ => Assert.Equal(0, Call(Tm, "sceKernelWaitEventFlag", flag, 0x4u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(0))), "hc-loader");
            UntilWaiting<EventFlag>(waiter, "the loader's flag wait");

            List<string> lines = HangCause.Analyze([main, waiter.Thread], 0);
            Assert.StartsWith($"no guest wait holds it: 1 of 2 threads run: {N(main)} (Running", lines[0]);
            Assert.Equal(2, lines.Count);
            Assert.StartsWith($"{N(waiter.Thread)} waits with no timeout for eventflag hc-never-set", lines[1]);
            Assert.Contains(", never signalled by a thread [last op: ", lines[1], StringComparison.Ordinal);
            Assert.EndsWith($"0x{waiter.Thread.Uid:X} waits 0x4 AND (pattern 0x0)]", lines[1]);

            // once a thread set it, the wait is no longer one nobody signals
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x1u));
            Assert.Single(HangCause.Analyze([main, waiter.Thread], 0));

            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x4u));
            _h.Join(waiter);
        });
    }

    /// <summary>A thread that runs with no HLE call for longer than <see cref="HangCause.LoopWithoutCallMs"/> (a spin on
    /// a variable no other thread writes): the verdict says a thread loops in guest code with no kernel call and that
    /// thread's entry gives the gap (host time, pacing, guest cycles). The times are passed in, never read from the
    /// clock: a gap of exactly the limit is still a thread that runs normally, one millisecond more is a loop.</summary>
    [Fact]
    public void AThreadLoopingWithoutAKernelCallIsNamed()
    {
        const long ReturnedAt = 10_000;
        _h.OnGuest(main =>
        {
            using var release = new ManualResetEventSlim();
            using var spinning = new ManualResetEventSlim();
            GuestRun spinner = _h.Start(self =>
            {
                // the harness calls HLE functions directly, past the svc dispatch that stamps the return: stamp it as the
                // dispatch does, at a host time the test chooses
                Call(Tm, "sceKernelGetThreadId");
                self.NoteHleReturn(ReturnedAt);
                spinning.Set();
                release.Wait();
            }, "hc-spinner");
            spinning.Wait();
            try
            {
                Assert.Equal(ThreadStatus.Running, spinner.Thread.Status);

                List<string> looping = HangCause.Analyze([spinner.Thread], ReturnedAt + HangCause.LoopWithoutCallMs + 1);
                Assert.StartsWith($"no guest wait holds it: 1 of 1 threads run, 1 in a loop of guest code with no kernel call for over {HangCause.LoopWithoutCallMs} ms: {N(spinner.Thread)} (Running in guest code pc=0x", looping[0]);
                Assert.Contains($", no HLE call for {HangCause.LoopWithoutCallMs + 1} ms (pacing ", looping[0], StringComparison.Ordinal);
                Assert.Contains(" K guest cycles", looping[0], StringComparison.Ordinal);

                List<string> normal = HangCause.Analyze([spinner.Thread], ReturnedAt + HangCause.LoopWithoutCallMs);
                Assert.StartsWith($"no guest wait holds it: 1 of 1 threads run: {N(spinner.Thread)} (Running in guest code pc=0x", normal[0]);
                Assert.DoesNotContain("no HLE call", normal[0], StringComparison.Ordinal);
            }
            finally
            {
                // a failed assertion must not leave the thread running into the next test
                release.Set();
                _h.Join(spinner);
            }
        });
    }

    /// <summary>A thread that polls a word under a lock (lock, read, unlock, again) makes HLE calls all the time, so the
    /// "no kernel call" loop never names it (Metal Gear Solid 2's main: 16 million sceKernelLockLwMutex +
    /// sceKernelUnlockLwMutex2 with every other thread waiting, reported only as "Running in sceKernelLockLwMutex").
    /// Over <see cref="HangCause.BusyLoopCalls"/> calls with no wait and no core release, the verdict counts a busy loop
    /// and the thread's entry gives the calls, the pc, both functions with their first argument and lr, and the word
    /// that argument points at. Exactly the limit is not one; a wait or a blocked call starts the count again, a
    /// preemption does not.</summary>
    [Fact]
    public void AThreadPollingUnderALockIsNamedABusyLoop()
    {
        const long PreemptEvery = 100_000;
        var lockCall = new HleFunction { Nid = 0, Name = "sceTestLock", Library = "test", CostClass = HleCost.KernelEntry };
        var unlockCall = new HleFunction { Nid = 1, Name = "sceTestUnlock", Library = "test", CostClass = HleCost.KernelEntry };
        var waitCall = new HleFunction { Nid = 2, Name = "sceTestWait", Library = "test", CostClass = HleCost.SchedulerWait };
        _h.OnGuest(main =>
        {
            uint lockWord = _h.Word(0x1234);
            using var step = new SemaphoreSlim(0);
            using var done = new SemaphoreSlim(0);
            int phase = 0;

            void Poll(GuestThread self, long calls)
            {
                for (long i = 0; i < calls; i++)
                {
                    self.SplitAtHleEntry();
                    HleFunction call = (i & 1) == 0 ? lockCall : unlockCall;
                    self.NoteHleCallForLoop(call, lockWord, (i & 1) == 0 ? 0x81000010u : 0x81000020u);
                    self.SplitAtHleReturn(call);
                }
            }

            GuestRun poller = _h.Start(self =>
            {
                while (true)
                {
                    step.Wait();
                    switch (Volatile.Read(ref phase))
                    {
                        case 0:
                            Poll(self, HangCause.BusyLoopCalls);
                            break;
                        case 1:
                            Poll(self, 1);
                            break;
                        case 2:
                            self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                            self.SplitAtHleReturn(waitCall);
                            Poll(self, HangCause.BusyLoopCalls);
                            break;
                        case 3:
                            // the lock blocked once: the thread gave its core away to wait
                            Scheduler.Release(self);
                            Scheduler.Acquire(self);
                            Poll(self, HangCause.BusyLoopCalls);
                            break;
                        case 4:
                            // preempted every 100,000 calls (what Scheduler.Yield does to the thread: its core taken
                            // back, a preemption counted), never waiting after one wait: still one busy loop
                            self.NoteHleCallForLoop(waitCall, 0, 0x81000030u);
                            self.SplitAtHleReturn(waitCall);
                            for (long done = 0; done <= HangCause.BusyLoopCalls; done += PreemptEvery)
                            {
                                self.CountCoreRelease();
                                self.CountPreemption();
                                Poll(self, PreemptEvery);
                            }

                            break;
                        default:
                            return;
                    }

                    done.Release();
                }
            }, "hc-poller");

            void Run(int next)
            {
                Volatile.Write(ref phase, next);
                step.Release();
                done.Wait();
            }

            try
            {
                Run(0);
                List<string> atLimit = HangCause.Analyze([poller.Thread], 0);
                Assert.DoesNotContain("busy loop", atLimit[0], StringComparison.Ordinal);

                Run(1);
                List<string> busy = HangCause.Analyze([poller.Thread], 0);
                Assert.StartsWith($"no guest wait holds it: 1 of 1 threads run, 1 in a busy loop (over {HangCause.BusyLoopCalls} HLE calls with no wait: polling a word another thread should write): {N(poller.Thread)} (", busy[0]);
                Assert.Contains($", busy loop: {HangCause.BusyLoopCalls + 1} HLE calls with no wait, pc=0x", busy[0], StringComparison.Ordinal);
                Assert.Contains($", calling sceTestLock(0x{lockWord:X8}) lr=0x81000010 and sceTestUnlock(0x{lockWord:X8}) lr=0x81000020", busy[0], StringComparison.Ordinal);
                Assert.Contains($", word at 0x{lockWord:X8}: 0x00001234", busy[0], StringComparison.Ordinal);

                // a wait starts the count again
                Run(2);
                Assert.DoesNotContain("busy loop", HangCause.Analyze([poller.Thread], 0)[0], StringComparison.Ordinal);

                // so does a call that blocked (the core given away to wait)
                Run(3);
                Assert.DoesNotContain("busy loop", HangCause.Analyze([poller.Thread], 0)[0], StringComparison.Ordinal);

                // a preemption is not a wait: the count goes on through it (Metal Gear Solid 3's main at the logo,
                // preempted all the time by the scheduler of 01/12, never passed the limit and the sample never ran)
                Run(4);
                List<string> preempted = HangCause.Analyze([poller.Thread], 0);
                Assert.Contains($", busy loop: {HangCause.BusyLoopCalls / PreemptEvery * PreemptEvery + PreemptEvery} HLE calls with no wait, pc=0x", preempted[0], StringComparison.Ordinal);
            }
            finally
            {
                Volatile.Write(ref phase, 5);
                step.Release();
                _h.Join(poller);
            }
        });
    }

    /// <summary>A wait the GPU worker makes inside a command (the fragment sync object of sceGxmBeginScene, held until
    /// the display releases the buffer): the GPU line of the hang cause names what the worker waits for and since when,
    /// and, after a wait that ran out of time, how many did and the last one. A guest thread waiting for the GPU's
    /// progress is counted on the same line.</summary>
    [Fact]
    public void TheGpuWorkerWaitingForASyncObjectIsNamed()
    {
        Core.Gpu.GpuQueue gpu = _h.Emu.Gpu;
        var subject = new TestWaitSubject();
        object monitor = new();
        bool released = false;
        using var waiting = new ManualResetEventSlim();
        long timeoutsBefore = gpu.WorkerWaitTimeouts;
        gpu.Submit(new Core.Gpu.CallbackCommand
        {
            Action = () =>
            {
                waiting.Set();
                gpu.WorkerWait(() => released, monitor, int.MaxValue, subject);
            },
        });
        try
        {
            waiting.Wait();
            Until(() => gpu.DescribeWorkerWait(System.Diagnostics.Stopwatch.GetTimestamp()).Length > 0, "the worker's sync wait");

            string? line = HangCause.GpuLine(gpu, System.Diagnostics.Stopwatch.GetTimestamp());
            Assert.NotNull(line);
            Assert.StartsWith("host: the GPU worker is executing CallbackCommand waiting ", line);
            Assert.Contains(" ms for sync object 0x12340000 to leave the display (test), ", line, StringComparison.Ordinal);
            Assert.DoesNotContain("ran out of time", line, StringComparison.Ordinal);
            Assert.Contains(HangCause.Lines(_h.Emu), l => l.StartsWith("  host: the GPU worker is executing CallbackCommand waiting ", StringComparison.Ordinal));
        }
        finally
        {
            // a failed assertion must not leave the GPU worker held for the next test
            lock (monitor)
            {
                released = true;
                Monitor.PulseAll(monitor);
            }

            gpu.WaitIdle();
        }

        Assert.Equal("", gpu.DescribeWorkerWait(System.Diagnostics.Stopwatch.GetTimestamp()));

        // a wait that runs out of time is counted with its subject
        gpu.Submit(new Core.Gpu.CallbackCommand { Action = () => gpu.WorkerWait(static () => false, monitor, 0, subject) });
        gpu.WaitIdle();
        Assert.Equal(timeoutsBefore + 1, gpu.WorkerWaitTimeouts);
        string? after = HangCause.GpuLine(gpu, System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.NotNull(after);
        Assert.Contains($"; {timeoutsBefore + 1} of its sync waits ran out of time (last: sync object 0x12340000 to leave the display (test))", after, StringComparison.Ordinal);
    }

    private sealed class TestWaitSubject : Core.Gpu.GpuQueue.IWaitSubject
    {
        public string DescribeWait() => "sync object 0x12340000 to leave the display (test)";
    }
}
