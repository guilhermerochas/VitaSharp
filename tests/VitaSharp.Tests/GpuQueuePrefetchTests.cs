using System.Collections.Concurrent;
using System.Reflection;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// Who runs the backend's prefetch (<see cref="IGpuBackend.Prefetch"/>: the Vulkan renderer's shader and pipeline
/// prediction for a submitted draw). With VITASHARP_GPU_PREFETCH=worker (off by default) the
/// game's thread only queues the command; the GPU worker prefetches the commands behind it while it waits (a display
/// release hold, a scene gate, between commands) and at the latest when it takes each command, before running it. FIFA
/// 13 (Android, 11/12): the prefetch ran on the render thread for every one of ~560 draws a frame, inside the
/// ~4.8 ms "body of the draws" that had no measure of its own. With guest the old path is unchanged: the submitting
/// thread prefetches each command before it is queued. The prefetch only starts compilation early; it never changes
/// what is drawn, so the order checked here is the contract: every command prefetched once, in submission order, before
/// it runs.
/// </summary>
public sealed class GpuQueuePrefetchTests
{
    private const int Commands = 40;

    /// <summary>A command the fake backend can tell apart; <see cref="Hold"/> makes the worker wait inside it.</summary>
    private sealed class TestCommand(int index, bool hold = false) : GpuCommand
    {
        public int Index { get; } = index;
        public bool Hold { get; } = hold;
    }

    /// <summary>Records every prefetch (with its thread) and every execution, in the order they happen.</summary>
    private sealed class CountingBackend : IGpuBackend
    {
        public readonly ConcurrentQueue<string> Events = new();
        public readonly ConcurrentDictionary<int, int> PrefetchesByThread = new();
        public GpuQueue? Queue;
        public readonly object HoldMonitor = new();
        public volatile bool HoldReleased;
        public readonly ManualResetEventSlim HoldEntered = new();
        public volatile bool ThrowOnPrefetch;
        public volatile bool HoldPassed;
        private int _prefetches;

        public int Prefetches => Volatile.Read(ref _prefetches);

        public void Prefetch(GpuCommand command)
        {
            if (command is not TestCommand test)
            {
                return;
            }

            PrefetchesByThread.AddOrUpdate(Environment.CurrentManagedThreadId, 1, static (_, n) => n + 1);
            Events.Enqueue($"prefetch {test.Index}");
            Interlocked.Increment(ref _prefetches);
            if (ThrowOnPrefetch)
            {
                throw new InvalidOperationException("prefetch failed (test)");
            }
        }

        public void Execute(GpuCommand command)
        {
            if (command is not TestCommand test)
            {
                return;
            }

            Events.Enqueue($"execute {test.Index}");
            if (test.Hold)
            {
                HoldEntered.Set();
                // no time limit in practice (Timeout.Infinite is not one for WorkerWait: it returns at once); the result is
                // checked on the test's thread (an assertion on the worker would only be logged)
                HoldPassed = Queue!.WorkerWait(() => HoldReleased, HoldMonitor, int.MaxValue);
            }
        }

        public void Idle()
        {
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Selects the prefetch's thread on <paramref name="queue"/> (VITASHARP_GPU_PREFETCH per queue, as the
    /// tests of the held kick switch Gxm.KickOnWorker). Through reflection so that this file also builds where the switch
    /// does not exist yet: there the queue keeps the old path and the assertions below say what is wrong.</summary>
    private static void SetPrefetchOnWorker(GpuQueue queue, bool onWorker)
    {
        PropertyInfo? property = typeof(GpuQueue).GetProperty("PrefetchOnWorker", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        property?.SetValue(queue, onWorker);
    }

    private static (GpuQueue Queue, CountingBackend Backend) NewQueue(bool onWorker)
    {
        var queue = new GpuQueue();
        var backend = new CountingBackend { Queue = queue };
        SetPrefetchOnWorker(queue, onWorker);
        queue.Backend = backend;
        return (queue, backend);
    }

    private static int PrefetchesOn(CountingBackend backend, int threadId) => backend.PrefetchesByThread.TryGetValue(threadId, out int n) ? n : 0;

    /// <summary>Each command is prefetched exactly once and before it runs, in submission order.</summary>
    private static void AssertPrefetchedOnceBeforeRunning(CountingBackend backend, int count)
    {
        string[] events = backend.Events.ToArray();
        for (int i = 0; i < count; i++)
        {
            int prefetch = Array.IndexOf(events, $"prefetch {i}");
            int execute = Array.IndexOf(events, $"execute {i}");
            Assert.True(prefetch >= 0, $"command {i} was never prefetched");
            Assert.True(execute > prefetch, $"command {i} ran before its prefetch");
            Assert.Equal(1, events.Count(e => e == $"prefetch {i}"));
            if (i > 0)
            {
                Assert.True(prefetch > Array.IndexOf(events, $"prefetch {i - 1}"), $"command {i} was prefetched before command {i - 1}");
            }
        }
    }

    /// <summary>
    /// The game submits <see cref="Commands"/> draws: none is prefetched on its thread, the GPU worker prefetches each one
    /// before running it.
    /// </summary>
    [Fact]
    public void WithTheWorkerModeTheGameThreadRunsNoPrefetch()
    {
        (GpuQueue queue, CountingBackend backend) = NewQueue(onWorker: true);
        using (queue)
        {
            for (int i = 0; i < Commands; i++)
            {
                queue.Submit(new TestCommand(i));
            }

            queue.WaitIdle();
            Assert.Equal(0, PrefetchesOn(backend, Environment.CurrentManagedThreadId));
            Assert.Equal(Commands, backend.Prefetches);
            AssertPrefetchedOnceBeforeRunning(backend, Commands);
            queue.Backend = null;
        }
    }

    /// <summary>
    /// The worker waits in a hold (a scene behind the display's release): the commands submitted behind it are prefetched
    /// while it waits, before the hold passes and before any of them runs (the shader workers get their jobs during the
    /// hold, as they did when the game's thread prefetched at submission).
    /// </summary>
    [Fact]
    public void TheWorkerPrefetchesTheCommandsBehindItWhileItWaitsInAHold()
    {
        (GpuQueue queue, CountingBackend backend) = NewQueue(onWorker: true);
        using (queue)
        {
            queue.Submit(new TestCommand(0, hold: true));
            Assert.True(backend.HoldEntered.Wait(120_000), "the worker never entered the hold");
            for (int i = 1; i < Commands; i++)
            {
                queue.Submit(new TestCommand(i));
            }

            // the worker looks at its queue at least every 2 ms in the hold; the hold has no time limit
            Assert.True(SpinWait.SpinUntil(() => backend.Prefetches >= Commands, 120_000), $"{backend.Prefetches} of {Commands} prefetched while the worker was held");
            Assert.DoesNotContain(backend.Events, e => e.StartsWith("execute ", StringComparison.Ordinal) && e != "execute 0");
            Assert.Equal(0, PrefetchesOn(backend, Environment.CurrentManagedThreadId));
            lock (backend.HoldMonitor)
            {
                backend.HoldReleased = true;
                Monitor.PulseAll(backend.HoldMonitor);
            }

            queue.WaitIdle();
            Assert.True(backend.HoldPassed, "the hold ended without its release");
            AssertPrefetchedOnceBeforeRunning(backend, Commands);
            queue.Backend = null;
        }
    }

    /// <summary>VITASHARP_GPU_PREFETCH=guest, the old path: the submitting thread prefetches every command before it is
    /// queued, and the worker prefetches none.</summary>
    [Fact]
    public void WithTheGuestModeTheSubmittingThreadPrefetchesEveryCommand()
    {
        (GpuQueue queue, CountingBackend backend) = NewQueue(onWorker: false);
        using (queue)
        {
            for (int i = 0; i < Commands; i++)
            {
                queue.Submit(new TestCommand(i));
            }

            queue.WaitIdle();
            Assert.Equal(Commands, PrefetchesOn(backend, Environment.CurrentManagedThreadId));
            Assert.Equal(Commands, backend.Prefetches);
            AssertPrefetchedOnceBeforeRunning(backend, Commands);
            queue.Backend = null;
        }
    }

    /// <summary>Without VITASHARP_GPU_PREFETCH=worker a new queue is on the old path, also on the phone.</summary>
    [Fact]
    public void ANewQueueFollowsTheKeyAndTheKeyIsOffByDefault()
    {
        bool onWorker = Environment.GetEnvironmentVariable("VITASHARP_GPU_PREFETCH") is "worker" or "1";
        using var queue = new GpuQueue();
        Assert.Equal(onWorker, queue.PrefetchOnWorker);
        Assert.Equal(onWorker, GpuQueue.s_prefetchOnWorkerKey);
    }

    /// <summary>A prefetch that throws on the worker is logged once; the command still runs, and so do the next ones.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailingPrefetchDoesNotStopTheCommands(bool onWorker)
    {
        (GpuQueue queue, CountingBackend backend) = NewQueue(onWorker);
        backend.ThrowOnPrefetch = true;
        using (queue)
        {
            for (int i = 0; i < Commands; i++)
            {
                queue.Submit(new TestCommand(i));
            }

            queue.WaitIdle();
            Assert.Equal(Commands, backend.Events.Count(e => e.StartsWith("execute ", StringComparison.Ordinal)));
            queue.Backend = null;
        }
    }

    /// <summary>An empty queue prefetches nothing, and commands submitted without a backend are retired without one.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoBackendOrNoCommandsMeansNoPrefetch(bool onWorker)
    {
        (GpuQueue queue, CountingBackend backend) = NewQueue(onWorker);
        using (queue)
        {
            queue.WaitIdle();
            Assert.Equal(0, backend.Prefetches);
            queue.Backend = null;
            for (int i = 0; i < Commands; i++)
            {
                queue.Submit(new TestCommand(i));
            }

            queue.WaitIdle();
            Assert.Equal(0, backend.Prefetches);
            Assert.Equal(queue.Submitted, queue.Completed);
        }
    }
}
