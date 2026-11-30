using System.Collections.Concurrent;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;

namespace VitaSharp.Tests;

/// <summary>
/// Callbacks do not nest (8f6bdcf7, Jak 1's host stack overflow): while one of a thread's callbacks runs, no wait it
/// makes (a plain wait, a delay, sceKernelCheckCallback) runs the callbacks notified meanwhile, even though the outer
/// *CB wait left the thread's CallbackWait set. They stay pending, their counts add up, and they run in the outer wait
/// once the running callback returns, in creation order. Every step is forced by the test: the callbacks are host stubs
/// on the owner's thread, the notifications that must be held are made before the inner wait starts (or while main
/// sees it queued), guest time is a stopped clock the test moves, never the host's.
/// </summary>
[Collection("guest")]
public sealed class CallbackNestingTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "callback-nesting");

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    public void Dispose() => _h.Dispose();

    /// <summary>A guest address that runs <paramref name="body"/> (an HLE host stub) and returns its result.</summary>
    private uint Stub(string name, Func<HleContext, uint> body)
    {
        uint stub = _h.Alloc(16);
        VitaSharp.Core.Loader.Linker.WriteHleStub(stub, _h.Emu.Hle.RegisterHostFunction(name, context => context.Return(body(context))), 0);
        _h.Emu.Code.Invalidate(stub, 16);
        return stub;
    }

    private Semaphore Sema(int uid) => _h.Emu.Kernel.Objects.Get<Semaphore>(uid)!;

    /// <summary>
    /// The first run of callback A notifies itself and notifies B three times, then waits inside the callback
    /// (<paramref name="inner"/>: a plain semaphore wait, a delay, a check). Nothing runs inside that wait: A's second
    /// run and B's run (once, count 3, the last argument) come after A's first run ends, inside the outer *CB wait
    /// (<paramref name="outer"/>: a semaphore CB wait, DelayThreadCB as Jak's vblank thread does), at depth 1.
    /// </summary>
    [Theory]
    [InlineData("sema-cb", "plain-sema")]
    [InlineData("sema-cb", "delay")]
    [InlineData("sema-cb", "check")]
    [InlineData("delay-cb", "plain-sema")]
    [InlineData("delay-cb", "delay")]
    [InlineData("delay-cb", "check")]
    public void AWaitInsideACallbackRunsNoCallback(string outer, string inner)
    {
        const uint InnerDelayUs = 1_000;
        ConcurrentQueue<string> events = new();
        int callbackA = 0;
        int callbackB = 0;
        int innerSema = 0;
        int runsOfA = 0;
        int checkResult = -1;
        bool innerEntered = false;
        bool innerLeft = false;
        uint stubA = Stub("cbnest:a", context =>
        {
            GuestThread self = GuestThread.Current!;
            int run = Interlocked.Increment(ref runsOfA);
            events.Enqueue($"A{run} depth={self.CallbackDepth} count={context.Gpr(1)} arg={context.Gpr(2)}");
            if (run == 1)
            {
                Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackA, 2));
                Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackB, 5));
                Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackB, 6));
                Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackB, 7));
                Assert.True(self.CallbackWait); // the outer *CB wait's flag stays set inside its callback
                Volatile.Write(ref innerEntered, true);
                switch (inner)
                {
                    case "plain-sema":
                        Assert.Equal(0, Call(Tm, "sceKernelWaitSema", innerSema, 1, new Ptr<uint>(0)));
                        break;
                    case "delay":
                        Assert.Equal(0, Call(Tm, "sceKernelDelayThread", InnerDelayUs));
                        break;
                    default:
                        checkResult = Call(Tm, "sceKernelCheckCallback");
                        break;
                }
                Volatile.Write(ref innerLeft, true);
                events.Enqueue("A1 end");
            }

            return 0;
        });
        uint stubB = Stub("cbnest:b", context =>
        {
            events.Enqueue($"B depth={GuestThread.Current!.CallbackDepth} count={context.Gpr(1)} arg={context.Gpr(2)}");
            return 0;
        });
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            int outerSema = Call(Tm, "sceKernelCreateSema", "cbnest-outer", 0u, 0, 1, 0u);
            innerSema = Call(Tm, "sceKernelCreateSema", "cbnest-inner", 0u, 0, 1, 0u);
            bool outerEntered = false;
            bool outerDone = false;
            int outerResult = -1;
            GuestRun owner = _h.Start(th =>
            {
                callbackA = Call(Tm, "sceKernelCreateCallback", "nest-a", 0u, stubA, 0u);
                callbackB = Call(Tm, "sceKernelCreateCallback", "nest-b", 0u, stubB, 0u);
                Volatile.Write(ref outerEntered, true);
                outerResult = outer == "sema-cb"
                    ? (int)th.DispatchForTest("_sceKernelWaitSemaCB", (uint)outerSema, 1u, 0u)
                    : (int)th.DispatchForTest("sceKernelDelayThreadCB", 1_000_000u);
                Volatile.Write(ref outerDone, true);
            }, "cbnest-owner");
            Until(() => Volatile.Read(ref outerEntered), "the owner's outer wait");
            if (outer == "sema-cb")
            {
                Until(() => Sema(outerSema).Waiters == 1, "the owner queued on the outer semaphore");
            }

            Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackA, 1));
            Until(() => Volatile.Read(ref innerEntered), "callback A's inner wait");
            switch (inner)
            {
                case "plain-sema":
                    Until(() => Sema(innerSema).Waiters == 1, "callback A queued on the inner semaphore");
                    Assert.Equal(0, Call(Tm, "sceKernelSignalSema", innerSema, 1));
                    break;
                case "delay":
                    Until(() =>
                    {
                        clock.Advance(InnerDelayUs);
                        return Volatile.Read(ref innerLeft);
                    }, "callback A's inner delay");
                    break;
            }
            Until(() => events.Count == 4, "the held callbacks after callback A's first run");
            if (outer == "sema-cb")
            {
                Until(() => Sema(outerSema).Waiters == 1, "the owner queued again on the outer semaphore");
                Assert.Equal(0, Call(Tm, "sceKernelSignalSema", outerSema, 1));
            }
            else
            {
                Until(() =>
                {
                    clock.Advance(100_000);
                    return Volatile.Read(ref outerDone);
                }, "the end of the outer DelayThreadCB");
            }
            _h.Join(owner);
            Assert.Equal(0, outerResult);
            Assert.Equal(0, owner.Thread.CallbackDepth);
            Assert.Equal(0, owner.Thread.PendingCallbacks);
        });
        Assert.Equal(
            ["A1 depth=1 count=1 arg=1", "A1 end", "A2 depth=1 count=1 arg=2", "B depth=1 count=3 arg=7"],
            events.ToArray());
        if (inner == "check")
        {
            Assert.Equal(0, checkResult); // inside a callback the check runs nothing
        }
    }

    /// <summary>
    /// Notifications from another thread while the callback sits in a plain wait add up: the thread's description (the
    /// F8 thread list) shows the callback running with them held, and the held callback runs once after the running one
    /// returns, with the count of both notifications and the last argument.
    /// </summary>
    [Fact]
    public void NotificationsFromAnotherThreadDuringACallbackAddUpAndRunAfterIt()
    {
        ConcurrentQueue<string> events = new();
        int innerSema = 0;
        int runsOfA = 0;
        uint stubA = Stub("cbnest:held-a", context =>
        {
            int run = Interlocked.Increment(ref runsOfA);
            events.Enqueue($"A{run}");
            if (run == 1)
            {
                Assert.Equal(0, Call(Tm, "sceKernelWaitSema", innerSema, 1, new Ptr<uint>(0)));
                events.Enqueue("A1 end");
            }

            return 0;
        });
        uint stubB = Stub("cbnest:held-b", context =>
        {
            events.Enqueue($"B depth={GuestThread.Current!.CallbackDepth} count={context.Gpr(1)} arg={context.Gpr(2)}");
            return 0;
        });
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            int outerSema = Call(Tm, "sceKernelCreateSema", "cbheld-outer", 0u, 0, 1, 0u);
            innerSema = Call(Tm, "sceKernelCreateSema", "cbheld-inner", 0u, 0, 1, 0u);
            int callbackA = 0;
            int callbackB = 0;
            GuestRun owner = _h.Start(th =>
            {
                callbackA = Call(Tm, "sceKernelCreateCallback", "held-a", 0u, stubA, 0u);
                callbackB = Call(Tm, "sceKernelCreateCallback", "held-b", 0u, stubB, 0u);
                Assert.Equal(0, (int)th.DispatchForTest("_sceKernelWaitSemaCB", (uint)outerSema, 1u, 0u));
            }, "cbheld-owner");
            Until(() => Sema(outerSema).Waiters == 1, "the owner's outer CB wait");
            Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackA, 0));
            Until(() => Sema(innerSema).Waiters == 1, "callback A's plain wait");
            Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackB, 8));
            Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callbackB, 9));
            Assert.Equal(1, Sema(innerSema).Waiters); // a plain wait is not ended by a notification
            Assert.Contains("in-callback pending-callbacks=2", owner.Thread.Describe());
            Assert.Equal(0, Call(Tm, "sceKernelSignalSema", innerSema, 1));
            Until(() => events.Count == 3, "the held callback");
            Until(() => Sema(outerSema).Waiters == 1, "the owner queued again on the outer semaphore");
            Assert.DoesNotContain("pending-callbacks", owner.Thread.Describe());
            Assert.Equal(0, Call(Tm, "sceKernelSignalSema", outerSema, 1));
            _h.Join(owner);
        });
        Assert.Equal(["A1", "A1 end", "B depth=1 count=2 arg=9"], events.ToArray());
    }

    /// <summary>
    /// A *CB wait left by an exception (a callback that ends the thread, run by the wait before it blocks) restores the
    /// thread's CallbackWait flag and clears its in-guest-code mark (the callback's turn) on the way out, and the
    /// exception reaches the caller with its type (the try/finally of the dispatcher's CB-wait path and of the guest
    /// turn; moving them out of the hot methods must keep this).
    /// </summary>
    [Fact]
    public void ACallbackWaitLeftByAThreadExitRestoresTheFlag()
    {
        int runs = 0;
        uint stub = Stub("cbnest:exit", context =>
        {
            Interlocked.Increment(ref runs);
            Assert.True(GuestThread.Current!.CallbackWait); // the wait's flag is set while its callbacks run
            throw new GuestThreadExitException(0, false);
        });
        using var clock = ControlledGuestClock.Stop();
        _h.OnGuest(main =>
        {
            bool flagBefore = true;
            bool flagAfter = true;
            bool inGuestAfter = true;
            Exception? left = null;
            GuestRun owner = _h.Start(th =>
            {
                int callback = Call(Tm, "sceKernelCreateCallback", "exit-cb", 0u, stub, 0u);
                Assert.Equal(0, Call(Tm, "sceKernelNotifyCallback", callback, 1));
                flagBefore = th.CallbackWait;
                try
                {
                    th.DispatchForTest("sceKernelDelayThreadCB", 1_000u);
                }
                catch (Exception e)
                {
                    left = e;
                }

                flagAfter = th.CallbackWait;
                inGuestAfter = th.InGuestCode; // the callback's guest turn ended by the exception is not guest code
            }, "cbnest-exit");
            _h.Join(owner);
            Assert.False(flagBefore);
            Assert.IsType<GuestThreadExitException>(left);
            Assert.False(flagAfter);
            Assert.False(inGuestAfter);
        });
        Assert.Equal(1, runs);
    }

    /// <summary>
    /// A guest turn left by an exception thrown while guest code runs (not inside an HLE call, which clears the mark
    /// itself) is no longer guest code: SuspendForVm and sceKernelSuspendThread read the mark and would wait for or
    /// stop a thread that is not running guest code (the try/finally around the guest turn). The exception keeps its
    /// type, and the thread's next guest call runs normally.
    /// </summary>
    [Fact]
    public void AGuestTurnLeftByAnExceptionIsNoLongerGuestCode()
    {
        uint spin = _h.Alloc(16);
        GuestMemory.W32(spin, 0xEAFFFFFE); // b . (ARM): runs until the core's periodic check
        uint ret = spin + 8;
        GuestMemory.W32(ret, 0xE3A0002A); // mov r0, #42
        GuestMemory.W32(ret + 4, 0xE12FFF1E); // bx lr
        _h.Emu.Code.Invalidate(spin, 16);
        _h.OnGuest(main =>
        {
            Exception? left = null;
            bool inGuestDuringTurn = false;
            bool inGuestAfter = true;
            uint nextCall = 0;
            GuestRun owner = _h.Start(th =>
            {
                Func<bool>? shouldYield = th.Core.ShouldYield;
                th.Core.ShouldYield = () =>
                {
                    inGuestDuringTurn = th.InGuestCode;
                    throw new InvalidOperationException("turn left");
                };
                try
                {
                    th.CallGuest(spin);
                }
                catch (Exception e)
                {
                    left = e;
                }
                finally
                {
                    th.Core.ShouldYield = shouldYield;
                }

                inGuestAfter = th.InGuestCode;
                nextCall = th.CallGuest(ret);
            }, "guest-turn-exit");
            _h.Join(owner);
            Assert.IsType<InvalidOperationException>(left);
            Assert.True(inGuestDuringTurn);
            Assert.False(inGuestAfter);
            Assert.Equal(42u, nextCall);
        });
    }
}
