using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The end of a session wakes a GPU worker that sleeps on an empty queue, instead of waiting for its sleep to end (up to
/// 50 ms at the end of every session). The backend here asks for a sleep of hours, so the result does not depend on how
/// fast the machine is: a worker nobody wakes is still alive after <see cref="GpuQueue.WorkerStopWaitMs"/>.
/// </summary>
[Collection("guest")]
public sealed class GpuWorkerStopTests
{
    private const string WaitsForTheWorker = "GPU worker still running a command";

    /// <summary>Backend with nothing to do whose worker sleeps practically for ever once its queue is empty.</summary>
    private sealed class SleepyBackend : IGpuBackend
    {
        public readonly ManualResetEventSlim IdleReached = new();
        public int DisposeCount;

        public int IdleWakeMs => int.MaxValue;

        public long PresentCount => 0;

        public byte[]? ExportDumpState() => null;

        public void Execute(GpuCommand command) { }

        public void Idle() => IdleReached.Set();

        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private sealed class CollectingSink : ILogSink
    {
        private readonly List<string> _messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }
        }

        public bool Contains(string text)
        {
            lock (_messages)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }
    }

    /// <summary>With and without a command run before the worker went to sleep; the stops after the first one (Shutdown
    /// disposes the queue itself, and the owner may dispose it again) neither throw nor dispose the backend twice.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheEndWakesTheSleepingWorker(bool runsACommandFirst)
    {
        int stopWait = GpuQueue.WorkerStopWaitMs;
        ILogSink? savedSink = Log.Sink;
        var sink = new CollectingSink();
        var backend = new SleepyBackend();
        var queue = new GpuQueue();
        try
        {
            GpuQueue.WorkerStopWaitMs = 30_000;
            Log.Sink = sink;
            queue.Backend = backend;
            if (runsACommandFirst)
            {
                // reset on the worker, between the sleep the command ends and the next one
                var ran = new ManualResetEventSlim();
                queue.Submit(new CallbackCommand
                {
                    Action = () =>
                    {
                        backend.IdleReached.Reset();
                        ran.Set();
                    },
                });
                Assert.True(ran.Wait(120_000), "the GPU worker never ran the command");
            }

            Assert.True(backend.IdleReached.Wait(120_000), "the GPU worker never found its queue empty");
            queue.Shutdown();
            Assert.False(sink.Contains(WaitsForTheWorker), "the end did not wake the sleeping GPU worker");
            Assert.Equal(1, backend.DisposeCount);
            queue.Dispose();
            queue.Dispose();
            Assert.Equal(1, backend.DisposeCount);
        }
        finally
        {
            Log.Sink = savedSink;
            GpuQueue.WorkerStopWaitMs = stopWait;
        }
    }
}
