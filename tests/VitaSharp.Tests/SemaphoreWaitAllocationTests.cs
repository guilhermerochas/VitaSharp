using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Tests;

/// <summary>
/// A blocking sceKernelWaitSema allocates nothing on the waiting thread: Dead Space's mixer and its workers block on
/// semaphores ~80 times a frame, and a new wait request per blocking wait was its largest allocation in gameplay on the
/// phone (sceKernelWaitSema ~5 KB per frame on the PERF allocators line). The waiter's request is reused by its next
/// wait only once it is off every list, so a reused request never carries the previous wait's outcome (units, timeout,
/// cancel) into the next one.
/// </summary>
[Collection("guest")]
public sealed class SemaphoreWaitAllocationTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Rounds = 200;
    private readonly HleHarness _h = new(fixture, "sema-wait-alloc");

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    public void Dispose() => _h.Dispose();

    private Semaphore Sema(int uid) => _h.Emu.Kernel.Objects.Get<Semaphore>(uid)!;

    /// <summary>Until a waiter is in <paramref name="sema"/>'s queue (a yield, not HleHarness.Until's 1 ms sleep, per
    /// round). Not the thread's status: a waiter given its units stays Waiting until its thread runs again.</summary>
    private static void UntilQueued(Semaphore sema)
    {
        while (sema.Info().Waiters != 1)
        {
            Thread.Yield();
        }
    }

    [Fact]
    public void BlockingWaitsAllocateNothingOnTheWaiter()
    {
        _h.OnGuest(main =>
        {
            int uid = Call(Tm, "sceKernelCreateSema", "alloc", 0u, 0, 5, 0u);
            Semaphore sema = Sema(uid);
            long allocated = -1;
            int failures = 0;
            GuestRun waiter = _h.Start(_ =>
            {
                failures += sema.WaitSema(1, default) == SceError.OK ? 0 : 1; // warm-up: the first request

                // a background collection that ends after it gave this thread its allocation context counts the unused
                // rest of it as allocated (up to 8 KB): a full collection waits for it and leaves no context
                GC.Collect();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < Rounds; i++)
                {
                    failures += sema.WaitSema(1, default) == SceError.OK ? 0 : 1;
                }

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            }, "sema-alloc-waiter");
            for (int round = 0; round <= Rounds; round++)
            {
                UntilQueued(sema);
                Assert.Equal(SceError.OK, sema.Signal(1));
            }

            _h.Join(waiter);
            Assert.Equal(0, failures);
            Assert.Equal(0, sema.Count);
            Assert.Equal(0L, allocated);
        });
    }

    /// <summary>
    /// The request a timed-out, cancelled or deleted wait leaves is reused clean: after a WAIT_TIMEOUT and a
    /// WAIT_CANCEL the same thread's next waits are served by signals and return OK, the queue counts one waiter at a
    /// time, and a wait on a deleted semaphore returns WAIT_DELETE while the next one on a new semaphore is served.
    /// </summary>
    [Fact]
    public void AReusedRequestCarriesNothingFromTheLastWait()
    {
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            const uint LimitUs = 1000;
            int uid = Call(Tm, "sceKernelCreateSema", "reuse", 0u, 0, 5, 0u);
            int other = Call(Tm, "sceKernelCreateSema", "reuse-next", 0u, 0, 5, 0u);
            Semaphore sema = Sema(uid);
            Semaphore next = Sema(other);
            uint timeout = _h.Word(LimitUs);
            int[] results = [1, 1, 1, 1, 1];
            int step = 0;
            GuestRun waiter = _h.Start(_ =>
            {
                results[0] = sema.WaitSema(1, new Ptr<uint>(timeout)); // times out
                Volatile.Write(ref step, 1);
                results[1] = sema.WaitSema(1, default); // served by a signal
                Volatile.Write(ref step, 2);
                results[2] = sema.WaitSema(1, default); // cancelled
                Volatile.Write(ref step, 3);
                results[3] = sema.WaitSema(1, default); // served after the cancel
                Volatile.Write(ref step, 4);
                results[4] = next.WaitSema(2, default); // served by a signal of 2 on another semaphore
            }, "sema-reuse");

            UntilQueued(sema);
            clock.Advance(LimitUs);
            Until(() => Volatile.Read(ref step) == 1 && waiter.Thread.Status == ThreadStatus.Waiting, "the second wait");
            Assert.Equal((0, 1), sema.Info());
            Assert.Equal(SceError.OK, sema.Signal(1));
            Until(() => Volatile.Read(ref step) == 2 && waiter.Thread.Status == ThreadStatus.Waiting, "the third wait");
            Assert.Equal(SceError.OK, sema.Cancel(-1, default));
            Until(() => Volatile.Read(ref step) == 3 && waiter.Thread.Status == ThreadStatus.Waiting, "the fourth wait");
            Assert.Equal((0, 1), sema.Info());
            Assert.Equal(SceError.OK, sema.Signal(1));
            Until(() => Volatile.Read(ref step) == 4 && waiter.Thread.Status == ThreadStatus.Waiting, "the fifth wait");
            Assert.Equal(SceError.OK, next.Signal(1));
            Assert.Equal((1, 1), next.Info()); // one unit does not cover a waiter for 2
            Assert.Equal(SceError.OK, next.Signal(1));
            _h.Join(waiter);
            Assert.Equal([SceError.WAIT_TIMEOUT, SceError.OK, SceError.WAIT_CANCEL, SceError.OK, SceError.OK], results);
            Assert.Equal((0, 0), sema.Info());
            Assert.Equal((0, 0), next.Info());
        });
    }
}
