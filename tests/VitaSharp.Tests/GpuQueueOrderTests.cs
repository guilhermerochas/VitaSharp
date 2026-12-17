using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// Commands submitted by several threads at once (the game's thread and the display queue's) run in the order of their
/// numbers, so a thread that waits for its command's number finds the command done. The test game's gxm_held_kick read
/// 0x00000000 in about 1 of 10 runs: a flip with a higher number ran first, and sceGxmFinish returned before its scene.
/// </summary>
public sealed class GpuQueueOrderTests
{
    private const int Threads = 4;

    [Fact]
    public async Task CommandsRunInTheOrderOfTheirNumbers()
    {
        const int PerThread = 100_000;
        using var queue = new GpuQueue();
        long last = 0;
        int outOfOrder = 0;
        await OnThreads(() =>
        {
            for (int i = 0; i < PerThread; i++)
            {
                var command = new CallbackCommand { Action = () => { } };
                command.Action = () =>
                {
                    outOfOrder += command.Sequence < last ? 1 : 0; // the GPU worker alone
                    last = command.Sequence;
                };
                queue.Submit(command);
            }
        });
        queue.WaitIdle();
        Assert.Equal(Threads * PerThread, last);
        Assert.Equal(0, outOfOrder);
    }

    [Fact]
    public async Task AThreadThatWaitsForItsCommandFindsItDone()
    {
        const int PerThread = 10_000;
        using var queue = new GpuQueue();
        int early = 0;
        await OnThreads(() =>
        {
            for (int i = 0; i < PerThread; i++)
            {
                bool ran = false;
                queue.WaitFor(queue.Submit(new CallbackCommand { Action = () => Volatile.Write(ref ran, true) }));
                if (!Volatile.Read(ref ran))
                {
                    Interlocked.Increment(ref early);
                }
            }
        });
        Assert.Equal(0, early);
    }

    private static Task OnThreads(Action body)
    {
        var start = new Barrier(Threads);
        return Task.WhenAll(Enumerable.Range(0, Threads).Select(_ => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            body();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
    }
}
