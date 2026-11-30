using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;
using Mutex = VitaSharp.Core.Kernel.Mutex;

namespace VitaSharp.Tests;

/// <summary>
/// The last operations of each sync object a thread waits on (event flag, mutex, cond, message pipe; the semaphore's
/// are in <see cref="WaitGraphTests"/>), as the thread dumps show them (watchdog STALL, F8 report.txt, end of run: all
/// three print <see cref="WaitGraph.Lines"/>): a synthetic hang per object kind shows the right operations in order. The
/// order between threads is forced by waiting for a thread to reach its wait; nothing depends on the host's clock.
/// </summary>
[Collection("guest")]
public sealed class SyncHistoryTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "sync-history");

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    public void Dispose() => _h.Dispose();

    private List<string> Graph() => WaitGraph.Lines(_h.Emu.Kernel.Threads);

    private static string Uid(GuestThread thread) => $"0x{thread.Uid:X}";

    /// <summary>The dump's history line of the object <paramref name="uid"/>.</summary>
    private string HistoryLine(int uid)
    {
        List<string> graph = Graph();
        List<string> found = graph.FindAll(line => line.StartsWith("history of ", StringComparison.Ordinal) && line.Contains($" 0x{uid:X}: last ops:", StringComparison.Ordinal));
        Assert.True(found.Count == 1, "no single history line in:\n" + string.Join('\n', graph));
        return found[0];
    }

    /// <summary>Each of <paramref name="parts"/> appears in <paramref name="line"/>, in that order.</summary>
    private static void InOrder(string line, params string[] parts)
    {
        int at = 0;
        foreach (string part in parts)
        {
            int found = line.IndexOf(part, at, StringComparison.Ordinal);
            Assert.True(found >= 0, $"'{part}' missing (in order) from: {line}");
            at = found + part.Length;
        }
    }

    /// <summary>An event flag set with bits its waiter does not wait for (AND 0x3, set 0x2) wakes nobody: the dump
    /// shows the wait, the set and what it woke, then the clear; the set that satisfies it shows the waiter woken.</summary>
    [Fact]
    public void EventFlagHistoryShowsASetThatWokeNobody()
    {
        _h.OnGuest(main =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "sh-flag", EventFlag.AttrMulti, 0u, 0u);
            GuestRun waiter = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelWaitEventFlag", flag, 0x3u, EventFlag.WaitAnd, new Ptr<uint>(0), new Ptr<uint>(0)));
            }, "sh-flag-waiter");
            Until(() => waiter.Thread.Status == ThreadStatus.Waiting && waiter.Thread.CurrentWaitSync is EventFlag, "the flag wait");
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x2u));
            Assert.Equal(0, Call(Tm, "sceKernelClearEventFlag", flag, ~0x2u));

            string line = HistoryLine(flag);
            Assert.StartsWith("history of eventflag sh-flag ", line, StringComparison.Ordinal);
            InOrder(line,
                $"{Uid(waiter.Thread)} waits 0x3 AND (pattern 0x0)",
                $"set 0x2 by {Uid(main)} (0x0 -> 0x2, woke 0)",
                $"clear to &0xFFFFFFFD by {Uid(main)} (0x2 -> 0x0)");

            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x3u));
            _h.Join(waiter);
            InOrder(_h.Emu.Kernel.Objects.Get<EventFlag>(flag)!.DescribeHistory(0),
                $"set 0x3 by {Uid(main)} (0x0 -> 0x3, woke 1)",
                $"{Uid(waiter.Thread)} woken for 0x3 AND (got 0x3)");
        });
    }

    /// <summary>A mutex wait: the polling locks that timed out (each a wait replaced by its timeout) fold into one
    /// entry, the wait shows its owner, and the owner's unlock shows whom it handed the mutex to. A lock with a 0
    /// timeout also waits (for no time): the test looks only at the wait after them.</summary>
    [Fact]
    public void MutexHistoryShowsTimeoutsTheWaitAndTheHandOver()
    {
        _h.OnGuest(main =>
        {
            int mutex = Call(Tm, "sceKernelCreateMutex", "sh-mutex", 0u, 0, 0u);
            Assert.Equal(0, Call(Tm, "sceKernelLockMutex", mutex, 1, new Ptr<uint>(0)));
            using var timedOut = new ManualResetEventSlim();
            GuestRun locker = _h.Start(_ =>
            {
                for (int i = 0; i < 3; i++)
                {
                    Assert.Equal(SceError.WAIT_TIMEOUT, Call(Tm, "sceKernelLockMutex", mutex, 1, new Ptr<uint>(_h.Word(0))));
                }

                timedOut.Set();
                Assert.Equal(0, Call(Tm, "sceKernelLockMutex", mutex, 1, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelUnlockMutex", mutex, 1));
            }, "sh-locker");
            timedOut.Wait();
            Until(() => locker.Thread.Status == ThreadStatus.Waiting && locker.Thread.CurrentWaitSync is Mutex, "the mutex wait");

            string line = HistoryLine(mutex);
            InOrder(line,
                $"{Uid(main)} locked at once (count 1)",
                $"{Uid(locker.Thread)} timed out x3",
                $"{Uid(locker.Thread)} waits (held by {Uid(main)})");

            Assert.Equal(0, Call(Tm, "sceKernelUnlockMutex", mutex, 1));
            _h.Join(locker);
            InOrder(_h.Emu.Kernel.Objects.Get<Mutex>(mutex)!.DescribeHistory(0),
                $"unlock by {Uid(main)} handed to {Uid(locker.Thread)} (1 waiting)",
                $"{Uid(locker.Thread)} got it after waiting (count 1)",
                $"unlock by {Uid(locker.Thread)} (free, no waiter)");
        });
    }

    /// <summary>The classic lost wake-up: a cond signal that finds no waiter is gone, and the thread that waits after
    /// it sleeps; the dump shows the lost signal before the wait.</summary>
    [Fact]
    public void CondHistoryShowsASignalThatFoundNoWaiter()
    {
        _h.OnGuest(main =>
        {
            int mutex = Call(Tm, "sceKernelCreateMutex", "sh-cond-mutex", 0u, 0, 0u);
            int cond = Call(Tm, "sceKernelCreateCond", "sh-cond", 0u, mutex, 0u);
            Assert.Equal(0, Call(Tm, "sceKernelSignalCond", cond));
            GuestRun waiter = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelLockMutex", mutex, 1, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelWaitCond", cond, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelUnlockMutex", mutex, 1));
            }, "sh-cond-waiter");
            Until(() => waiter.Thread.Status == ThreadStatus.Waiting && waiter.Thread.CurrentWaitSync is CondVar, "the cond wait");

            string line = HistoryLine(cond);
            InOrder(line,
                $"signal by {Uid(main)} found no waiter",
                $"{Uid(waiter.Thread)} waits (mutex 0x{mutex:X} unlocked, 0 ahead)");

            Assert.Equal(0, Call(Tm, "sceKernelSignalCond", cond));
            _h.Join(waiter);
            InOrder(_h.Emu.Kernel.Objects.Get<CondVar>(cond)!.DescribeHistory(0),
                $"signal by {Uid(main)} woke {Uid(waiter.Thread)}",
                $"{Uid(waiter.Thread)} woken by a signal");
        });
    }

    /// <summary>A send that waits on a full pipe and the receive that makes room for it.</summary>
    [Fact]
    public void MsgPipeHistoryShowsASendWaitingOnAFullBuffer()
    {
        _h.OnGuest(main =>
        {
            int pipe = Call(Tm, "sceKernelCreateMsgPipe", "sh-pipe", 0x40u, 0u, 0x1000u, 0u);
            int capacity = _h.Emu.Kernel.Objects.Get<MsgPipe>(pipe)!.BufferSize;
            uint data = _h.Alloc((uint)capacity);
            Assert.Equal(0, Call(Tm, "sceKernelSendMsgPipe", pipe, data, (uint)capacity, MsgPipe.WaitAll, new Ptr<uint>(0), new Ptr<uint>(0)));
            GuestRun sender = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelSendMsgPipe", pipe, _h.Alloc(8), 8u, MsgPipe.WaitAll, new Ptr<uint>(0), new Ptr<uint>(0)));
            }, "sh-sender");
            Until(() => sender.Thread.Status == ThreadStatus.Waiting && sender.Thread.CurrentWaitSync is MsgPipe, "the send wait");

            string line = HistoryLine(pipe);
            InOrder(line,
                $"{Uid(main)} sent {capacity} bytes at once (buffer {capacity})",
                $"{Uid(sender.Thread)} waits to send 8 bytes (buffer {capacity})");

            Assert.Equal(0, Call(Tm, "sceKernelReceiveMsgPipe", pipe, data, (uint)capacity, MsgPipe.WaitAll, new Ptr<uint>(0), new Ptr<uint>(0)));
            _h.Join(sender);
            InOrder(_h.Emu.Kernel.Objects.Get<MsgPipe>(pipe)!.DescribeHistory(0),
                $"{Uid(main)} received {capacity} bytes at once",
                $"{Uid(sender.Thread)} sent 8 bytes after waiting (buffer 8)");
        });
    }

    /// <summary>A rwlock writer that waits behind readers: refused try-locks fold, the wait names the readers, and the
    /// last read unlock shows it handed the lock to the waiting writer.</summary>
    [Fact]
    public void RwLockHistoryShowsTheWriterWaitingBehindReaders()
    {
        _h.OnGuest(main =>
        {
            int rwLock = Call(Tm, "sceKernelCreateRWLock", "sh-rwlock", 0u, 0u);
            Assert.Equal(0, Call(Tm, "sceKernelLockReadRWLock", rwLock, new Ptr<uint>(0)));
            GuestRun writer = _h.Start(_ =>
            {
                for (int i = 0; i < 2; i++)
                {
                    Assert.Equal(SceError.RW_LOCK_FAILED_TO_LOCK, Call(Tm, "sceKernelTryLockWriteRWLock", rwLock));
                }

                Assert.Equal(0, Call(Tm, "sceKernelLockWriteRWLock", rwLock, new Ptr<uint>(0)));
                Assert.Equal(0, Call(Tm, "sceKernelUnlockWriteRWLock", rwLock));
            }, "sh-writer");
            Until(() => writer.Thread.Status == ThreadStatus.Waiting && writer.Thread.CurrentWaitSync is RwLock, "the write lock wait");

            string line = HistoryLine(rwLock);
            Assert.StartsWith("history of ", line, StringComparison.Ordinal);
            InOrder(line,
                $"{Uid(main)} locked for reading at once (count 1)",
                $"{Uid(writer.Thread)} try-lock for writing refused (readers or waiting writers) x2",
                $"{Uid(writer.Thread)} waits to lock for writing (1 readers hold it)");

            Assert.Equal(0, Call(Tm, "sceKernelUnlockReadRWLock", rwLock));
            _h.Join(writer);
            InOrder(_h.Emu.Kernel.Objects.Get<RwLock>(rwLock)!.DescribeHistory(0),
                $"read unlock by {Uid(main)} (count 1, handed to 1 waiting)",
                $"{Uid(writer.Thread)} got it for writing after waiting (count 1)",
                $"write unlock by {Uid(writer.Thread)} (count 0, handed to nobody)");
        });
    }

    /// <summary>A simple event set with a bit its waiter does not wait for wakes nobody; failed polls fold; the set of
    /// the right bit shows the waiter woken with it (the pattern keeps the create bit 0x4).</summary>
    [Fact]
    public void SimpleEventHistoryShowsASetThatWokeNobody()
    {
        const uint BitA = 0x01000000;
        const uint BitB = 0x02000000;
        _h.OnGuest(main =>
        {
            int simpleEvent = Call(Tm, "sceKernelCreateSimpleEvent", _h.Str("sh-event"), 0u, 0u, 0u);
            Assert.Equal(SceError.EVENT_COND, Call(Tm, "sceKernelPollEvent", simpleEvent, BitB, new Ptr<uint>(0), new Ptr<ulong>(0)));
            Assert.Equal(SceError.EVENT_COND, Call(Tm, "sceKernelPollEvent", simpleEvent, BitB, new Ptr<uint>(0), new Ptr<ulong>(0)));
            GuestRun waiter = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelWaitEvent", simpleEvent, BitB, new Ptr<uint>(0), new Ptr<ulong>(0), new Ptr<uint>(0)));
            }, "sh-event-waiter");
            Until(() => waiter.Thread.Status == ThreadStatus.Waiting && waiter.Thread.CurrentWaitSync is SimpleEvent, "the event wait");
            Assert.Equal(0, Call(Tm, "sceKernelSetEvent", simpleEvent, BitA, 0UL));

            string line = HistoryLine(simpleEvent);
            InOrder(line,
                $"{Uid(main)} polled 0x2000000, not set (pattern 0x4) x2",
                $"{Uid(waiter.Thread)} waits 0x2000000 (pattern 0x4)",
                $"set 0x1000000 by {Uid(main)} (0x4 -> 0x1000004, woke 0)");

            Assert.Equal(0, Call(Tm, "sceKernelSetEvent", simpleEvent, BitB, 0UL));
            _h.Join(waiter);
            InOrder(_h.Emu.Kernel.Objects.Get<SimpleEvent>(simpleEvent)!.DescribeHistory(0),
                $"set 0x2000000 by {Uid(main)} (0x1000004 -> 0x3000004, woke 1)",
                $"{Uid(waiter.Thread)} woken for 0x2000000 (got 0x2000000)");
        });
    }

    /// <summary>A timer waited for before its event fires: the dump shows the event armed, the start and the wait; the
    /// fire shows the waiter it woke.</summary>
    [Fact]
    public void TimerHistoryShowsTheArmedEventTheWaitAndTheFire()
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const ulong IntervalUs = 10_000;
            int timer = Call(Tm, "sceKernelCreateTimer", "sh-timer", 0u, 0u);
            uint interval = _h.Alloc(8);
            new Ptr<ulong>(interval).Value = IntervalUs;
            Assert.Equal(0, Call(Tm, "sceKernelSetTimerEvent", timer, 0, new Ptr<ulong>(interval), 0));
            Assert.Equal(0, Call(Tm, "sceKernelStartTimer", timer));
            GuestRun waiter = _h.Start(_ =>
            {
                Assert.Equal(0, Call(Tm, "sceKernelWaitEvent", timer, EventBits.Timer, new Ptr<uint>(0), new Ptr<ulong>(0), new Ptr<uint>(0)));
            }, "sh-timer-waiter");
            Until(() => waiter.Thread.Status == ThreadStatus.Waiting && waiter.Thread.CurrentWaitSync is TimerObject, "the timer wait");

            string line = HistoryLine(timer);
            InOrder(line,
                $"set event every {IntervalUs} us by {Uid(main)} (once)",
                $"start by {Uid(main)}",
                $"{Uid(waiter.Thread)} waits 0x8000 (pattern 0x0)");

            clock.Advance((long)IntervalUs + 1);
            _h.Join(waiter);
            InOrder(_h.Emu.Kernel.Objects.Get<TimerObject>(timer)!.DescribeHistory(0),
                "timer fired x1 on ",
                "(0x0 -> 0x8000, woke 1)",
                $"{Uid(waiter.Thread)} woken for 0x8000 (got 0x8000)");
        });
    }

    /// <summary>The ring keeps the last <see cref="SyncHistory.Length"/> operations: older ones drop out, oldest first.</summary>
    [Fact]
    public void TheRingKeepsTheLastOperations()
    {
        _h.OnGuest(main =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "sh-ring", EventFlag.AttrMulti, 0u, 0u);
            for (uint bit = 0; bit < SyncHistory.Length + 2; bit++)
            {
                Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 1u << (int)bit));
            }

            string history = _h.Emu.Kernel.Objects.Get<EventFlag>(flag)!.DescribeHistory(0);
            Assert.DoesNotContain("set 0x1 by", history, StringComparison.Ordinal);
            Assert.DoesNotContain("set 0x2 by", history, StringComparison.Ordinal);
            InOrder(history, "set 0x4 by", "set 0x8 by", "set 0x10 by", "set 0x20 by", "set 0x40 by", "set 0x80 by");
            Assert.Equal(SyncHistory.Length, history.Split(" by ").Length - 1);
        });
    }

    /// <summary>A deleted object's history stays readable (a dump that still holds the object reads it after the
    /// delete); an object with no operations has an empty history.</summary>
    [Fact]
    public void ADeletedObjectsHistoryIsStillReadable()
    {
        _h.OnGuest(main =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "sh-deleted", EventFlag.AttrMulti, 0u, 0u);
            EventFlag flagObject = _h.Emu.Kernel.Objects.Get<EventFlag>(flag)!;
            Assert.Equal("", flagObject.DescribeHistory(0));
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x4u));
            Assert.Equal(0, Call(Tm, "sceKernelDeleteEventFlag", flag));
            Assert.Contains($"set 0x4 by {Uid(main)}", flagObject.DescribeHistory(0), StringComparison.Ordinal);
        });
    }

    /// <summary>A host thread stuck holding the object's lock does not hang the dump: it reads the ring without the
    /// lock and says so.</summary>
    [Fact]
    public void TheDumpDoesNotHangOnAHeldLock()
    {
        _h.OnGuest(main =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "sh-locked", EventFlag.AttrMulti, 0u, 0u);
            Assert.Equal(0, Call(Tm, "sceKernelSetEventFlag", flag, 0x1u));
            EventFlag flagObject = _h.Emu.Kernel.Objects.Get<EventFlag>(flag)!;
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                lock (flagObject)
                {
                    held.Set();
                    release.Wait();
                }
            });
            holder.Start();
            try
            {
                held.Wait();
                string history = flagObject.DescribeHistory(0);
                Assert.Contains($"set 0x1 by {Uid(main)}", history, StringComparison.Ordinal);
                Assert.EndsWith("(read without the lock)", history, StringComparison.Ordinal);
            }
            finally
            {
                release.Set();
                holder.Join();
            }

            Assert.DoesNotContain("without the lock", flagObject.DescribeHistory(0), StringComparison.Ordinal);
        });
    }

    /// <summary>Recording costs no allocation: 1000 sets, clears, polls, locks and unlocks allocate nothing.</summary>
    [Fact]
    public void RecordingAllocatesNothing()
    {
        _h.OnGuest(self =>
        {
            int flag = Call(Tm, "sceKernelCreateEventFlag", "sh-alloc", EventFlag.AttrMulti, 0u, 0u);
            int mutex = Call(Tm, "sceKernelCreateMutex", "sh-alloc-mutex", 0u, 0, 0u);
            EventFlag flagObject = _h.Emu.Kernel.Objects.Get<EventFlag>(flag)!;
            Mutex mutexObject = _h.Emu.Kernel.Objects.Get<Mutex>(mutex)!;
            uint outBits = _h.Word(0);
            int failures = 0;
            for (int round = 0; round < 2; round++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1000; i++)
                {
                    flagObject.Set(0x1);
                    failures += flagObject.Poll(0x2, EventFlag.WaitAnd, new Ptr<uint>(outBits)) == SceError.EVF_COND ? 0 : 1;
                    flagObject.Clear(0);
                    failures += mutexObject.TryLock(self, 1) == 0 ? 0 : 1;
                    failures += mutexObject.Unlock(self, 1) == 0 ? 0 : 1;
                }

                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (round == 1)
                {
                    Assert.Equal(0, allocated);
                }
            }

            Assert.Equal(0, failures);
            Assert.Contains("locked at once", mutexObject.DescribeHistory(0), StringComparison.Ordinal);
            Assert.Contains("polled 0x2 AND, not set (pattern 0x1)", flagObject.DescribeHistory(0), StringComparison.Ordinal);
        });
    }
}
