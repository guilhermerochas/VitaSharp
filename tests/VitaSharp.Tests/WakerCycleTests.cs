using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Threads that pass signals around (a ping-pong, a ring of jobs) and find them already there, without blocking, each
/// keep the one that signalled them as waker (<see cref="GuestThread.WaitForWaker"/>): the "who waits for whom" may
/// close on itself. All of them then hold their cores at a system call, none makes progress, and only the 100 ms host
/// limit let them go (FIFA: frames of 100 ms and more in the middle of a match). On the Vita none of them waits at
/// all. Every call goes through the real dispatch; the only thing the tests force is when a host thread stands still
/// between two calls, as a busy host does. The limit is off: a cycle that is not undone hangs.
/// </summary>
[Collection("guest")]
public sealed class WakerCycleTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "waker-cycle");

    private int _stage;

    public void Dispose() => _h.Dispose();

    private static uint Sema(GuestThread thread, HleHarness harness, string name)
    {
        uint uid = thread.DispatchForTest("sceKernelCreateSema", harness.Str(name), 0, 0, 16);
        Assert.True((int)uid > 0, $"sceKernelCreateSema 0x{uid:X8}");
        return uid;
    }

    private static void Signal(GuestThread thread, uint sema, uint count = 1) => Assert.Equal(0u, thread.DispatchForTest("sceKernelSignalSema", sema, count));

    private static void Take(GuestThread thread, uint sema) => Assert.Equal(0u, thread.DispatchForTest("sceKernelWaitSema", sema, 1, 0));

    /// <summary>Guest code that runs <paramref name="cycles"/> without a system call, then makes one.</summary>
    private static void WorkThenCall(GuestThread thread, long cycles)
    {
        thread.Core.ChargeInstructions(cycles);
        thread.DispatchForTest("sceKernelGetThreadId");
    }

    private void Reach(int stage) => Volatile.Write(ref _stage, stage);

    /// <summary>The host stops this thread between two calls (it keeps its emulated core) until the others got there.</summary>
    private void StoppedUntil(int stage) => Until(() => Volatile.Read(ref _stage) >= stage, $"stage {stage}");

    private GuestRun StartWithoutLimit(Action<GuestThread> body, string name) => _h.Start(thread =>
    {
        thread.WakerWaitLimitTicks = long.MaxValue;
        body(thread);
    }, name);

    /// <summary>
    /// Two threads: ping signals pong; pong takes it at once and answers with a signal for two, which wakes a parked
    /// helper (the call costs a scheduler pass) and leaves one for ping; ping takes it at once. Pong is now further past
    /// ping's signal than ping is, and ping further past pong's than pong is.
    /// </summary>
    [Fact]
    public void TwoThreadsThatTookEachOthersSignalGoOn()
    {
        uint toPong = 0, toPing = 0;
        _h.OnGuest(thread =>
        {
            toPong = Sema(thread, _h, "to-pong");
            toPing = Sema(thread, _h, "to-ping");
        });
        GuestRun helper = StartWithoutLimit(thread => Take(thread, toPing), "cycle-helper");
        Until(() => helper.Thread.Status == ThreadStatus.Waiting, "the helper's wait");

        GuestRun ping = StartWithoutLimit(thread =>
        {
            Signal(thread, toPong);
            Reach(1);
            StoppedUntil(2);
            Take(thread, toPing);
            WorkThenCall(thread, 5_000);
        }, "cycle-ping");
        GuestRun pong = StartWithoutLimit(thread =>
        {
            StoppedUntil(1);
            Take(thread, toPong);
            Signal(thread, toPing, 2);
            Reach(2);
            WorkThenCall(thread, 0);
        }, "cycle-pong");

        _h.Join(ping);
        _h.Join(pong);
        _h.Join(helper);
    }

    /// <summary>
    /// Three threads, each signalling the next one once (a chain of jobs that comes back to the first): every signal is
    /// there when it is asked for, and each thread then works on for a few tens of microseconds and makes a call.
    /// </summary>
    [Fact]
    public void ThreeThreadsInARingGoOn()
    {
        RunRing();
    }

    private void RunRing()
    {
        uint toSecond = 0, toThird = 0, toFirst = 0;
        _h.OnGuest(thread =>
        {
            toSecond = Sema(thread, _h, "to-second");
            toThird = Sema(thread, _h, "to-third");
            toFirst = Sema(thread, _h, "to-first");
        });
        GuestRun first = StartWithoutLimit(thread =>
        {
            Signal(thread, toSecond);
            Reach(1);
            StoppedUntil(3);
            Take(thread, toFirst);
            WorkThenCall(thread, 28_000);
        }, "ring-first");
        GuestRun second = StartWithoutLimit(thread =>
        {
            StoppedUntil(1);
            Take(thread, toSecond);
            Signal(thread, toThird);
            thread.Core.ChargeInstructions(30_000);
            Reach(2);
            thread.DispatchForTest("sceKernelGetThreadId");
        }, "ring-second");
        GuestRun third = StartWithoutLimit(thread =>
        {
            StoppedUntil(2);
            Take(thread, toThird);
            thread.Core.ChargeInstructions(10_000);
            Signal(thread, toFirst);
            Reach(3);
            WorkThenCall(thread, 25_000);
        }, "ring-third");

        _h.Join(first);
        _h.Join(second);
        _h.Join(third);
    }

    /// <summary>Every wait that ends at the limit writes its own line, with the chain of threads, the object and what the
    /// last thread was doing (the log had one line a session, and no chain).</summary>
    [Fact]
    public void EveryWaitThatHitsTheLimitLogsItsChain()
    {
        uint toHeld = 0;
        _h.OnGuest(thread => toHeld = Sema(thread, _h, "to-held"));
        List<string> lines = LogCapture.Warnings(() =>
        {
            for (int round = 0; round < 2; round++)
            {
                Reach(0);
                GuestRun running = StartWithoutLimit(thread =>
                {
                    Signal(thread, toHeld);
                    Reach(1);
                    StoppedUntil(2);
                }, "limit-running");
                GuestRun held = _h.Start(thread =>
                {
                    thread.WakerWaitLimitTicks = System.Diagnostics.Stopwatch.Frequency / 1000;
                    StoppedUntil(1);
                    Take(thread, toHeld);
                    WorkThenCall(thread, 20_000);
                    Reach(2);
                }, "limit-held");
                _h.Join(held);
                _h.Join(running);
            }
        }).FindAll(line => line.Contains("'limit-held' waited", StringComparison.Ordinal));
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line =>
        {
            Assert.Contains("'limit-held' (prio ", line, StringComparison.Ordinal);
            Assert.Contains("before sceKernelGetThreadId waits for 'limit-running' (semaphore to-held, ", line, StringComparison.Ordinal);
            Assert.Contains("-> 'limit-running' (prio ", line, StringComparison.Ordinal);
            Assert.Contains("Running core=held", line, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// The neighbour that must not change: a chain that ends in a thread still running (stopped by the host) is no
    /// cycle. Both threads behind it stay held, and go on once it blocks.
    /// </summary>
    [Fact]
    public void AChainThatEndsInARunningThreadStaysHeld()
    {
        uint toSecond = 0, toThird = 0;
        _h.OnGuest(thread =>
        {
            toSecond = Sema(thread, _h, "to-second");
            toThird = Sema(thread, _h, "to-third");
        });
        int callsDone = 0;
        GuestRun? second = null;
        GuestRun? third = null;
        GuestRun first = StartWithoutLimit(thread =>
        {
            Signal(thread, toSecond);
            Reach(1);
            StoppedUntil(3);
            Until(() => second is { Thread.IsWaitingForWaker: true } && third is { Thread.IsWaitingForWaker: true }, "the chain");
            for (int look = 0; look < 20; look++)
            {
                Thread.Sleep(1);
                Assert.True(second!.Thread.IsWaitingForWaker && third!.Thread.IsWaitingForWaker, "a held thread went on");
            }

            Assert.Equal(0, Volatile.Read(ref callsDone));
            thread.DispatchForTest("sceKernelDelayThread", 1000);
        }, "chain-first");
        second = StartWithoutLimit(thread =>
        {
            StoppedUntil(1);
            Take(thread, toSecond);
            Signal(thread, toThird);
            Reach(2);
            WorkThenCall(thread, 20_000);
            Interlocked.Increment(ref callsDone);
        }, "chain-second");
        third = StartWithoutLimit(thread =>
        {
            StoppedUntil(2);
            Take(thread, toThird);
            Reach(3);
            WorkThenCall(thread, 60_000);
            Interlocked.Increment(ref callsDone);
        }, "chain-third");

        _h.Join(first);
        _h.Join(second);
        _h.Join(third);
        Assert.Equal(2, callsDone);
    }
}
