using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;
using Mutex = VitaSharp.Core.Kernel.Mutex;

namespace VitaSharp.Tests;

/// <summary>
/// A blocking sceKernelLockMutex allocates nothing on the waiting thread, as a blocking sceKernelWaitSema: a new wait
/// request per blocking lock was ~0.5 KB per frame in Killzone: Mercenary's gameplay (its job threads contend on their
/// mutexes every frame). The request is reused by the thread's next lock only once it is off every list, so a reused
/// request never carries the previous lock's outcome (ownership, timeout, cancel) into the next one.
/// </summary>
[Collection("guest")]
public sealed class MutexLockAllocationTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Rounds = 200;
    private readonly HleHarness _h = new(fixture, "mutex-lock-alloc");

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    public void Dispose() => _h.Dispose();

    private Mutex MutexOf(int uid) => _h.Emu.Kernel.Objects.Get<Mutex>(uid)!;

    private static void UntilQueued(Mutex mutex)
    {
        while (mutex.Waiters != 1)
        {
            Thread.Yield();
        }
    }

    private static void UntilAtLeast(ref int value, int wanted)
    {
        while (Volatile.Read(ref value) < wanted)
        {
            Thread.Yield();
        }
    }

    [Fact]
    public void BlockingLocksAllocateNothingOnTheWaiter()
    {
        _h.OnGuest(main =>
        {
            int uid = Call(Tm, "sceKernelCreateMutex", "alloc", 0u, 0, 0u);
            Mutex mutex = MutexOf(uid);
            long allocated = -1;
            int failures = 0;
            int relocked = -1;
            int done = 0;
            GuestRun waiter = _h.Start(self =>
            {
                long before = 0;
                for (int i = 0; i <= Rounds; i++)
                {
                    if (i == 1)
                    {
                        before = GC.GetAllocatedBytesForCurrentThread(); // round 0 is the warm-up: the first request
                    }

                    UntilAtLeast(ref relocked, i);
                    failures += mutex.Lock(self, 1, default) == SceError.OK ? 0 : 1;
                    failures += mutex.Unlock(self, 1) == SceError.OK ? 0 : 1;
                    Volatile.Write(ref done, i + 1);
                }

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }, "mutex-alloc-waiter");
            for (int round = 0; round <= Rounds; round++)
            {
                Assert.Equal(SceError.OK, mutex.Lock(main, 1, default));
                Volatile.Write(ref relocked, round);
                UntilQueued(mutex);
                Assert.Equal(SceError.OK, mutex.Unlock(main, 1));
                UntilAtLeast(ref done, round + 1);
            }

            _h.Join(waiter);
            Assert.Equal(0, failures);
            Assert.Equal(0, mutex.Waiters);
            Assert.Equal(0L, allocated);
        });
    }

    /// <summary>
    /// The request a cancelled lock leaves is reused clean: after a WAIT_CANCEL the same thread's next lock is handed
    /// the mutex by the owner's unlock and returns OK, with one waiter in the queue at a time.
    /// </summary>
    [Fact]
    public void AReusedRequestCarriesNothingFromTheLastLock()
    {
        _h.OnGuest(main =>
        {
            int uid = Call(Tm, "sceKernelCreateMutex", "reuse", 0u, 0, 0u);
            Mutex mutex = MutexOf(uid);
            int[] results = [1, 1, 1];
            int step = 0;
            Assert.Equal(SceError.OK, mutex.Lock(main, 1, default));
            GuestRun waiter = _h.Start(self =>
            {
                results[0] = mutex.Lock(self, 1, default); // cancelled
                Volatile.Write(ref step, 1);
                results[1] = mutex.Lock(self, 1, default); // handed over by the owner's unlock
                results[2] = mutex.Unlock(self, 1);
                Volatile.Write(ref step, 2);
            }, "mutex-reuse");

            UntilQueued(mutex);
            Assert.Equal(SceError.OK, mutex.Cancel(main, 1, default)); // sceKernelCancelMutex: main stays the owner
            UntilAtLeast(ref step, 1);
            UntilQueued(mutex);
            Assert.Equal(SceError.OK, mutex.Unlock(main, 1));
            _h.Join(waiter);
            Assert.Equal([SceError.WAIT_CANCEL, SceError.OK, SceError.OK], results);
            Assert.Equal(0, mutex.Waiters);
        });
    }
}
