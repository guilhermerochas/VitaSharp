using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// The game thread rents draw commands from a stock of its own, refilled a batch at a time from the draws the GPU worker
/// executed (<see cref="GpuQueue.RentDraw"/>): before, every draw took from a queue the worker writes, so the queue's
/// cache lines went back and forth between the two cores once per draw (~0.35 us a draw on the phone). A draw the
/// worker has not executed yet is never rented again.
/// </summary>
public sealed class GpuQueueDrawStockTests
{
    private const int Batch = GpuQueue.DrawBatchSize;

    /// <summary>Submits <paramref name="count"/> rented draws and waits until the worker executed them. The worker is held
    /// (explicitly) while they are rented, so none comes back before all are rented: <paramref name="count"/> different
    /// draws.</summary>
    private static HashSet<DrawCommand> RunDraws(GpuQueue queue, int count)
    {
        using var workerHeld = new ManualResetEventSlim(false);
        queue.Submit(new CallbackCommand { Action = workerHeld.Wait });
        var draws = new HashSet<DrawCommand>(ReferenceEqualityComparer.Instance);
        for (int i = 0; i < count; i++)
        {
            DrawCommand draw = queue.RentDraw();
            draws.Add(draw);
            queue.Submit(draw);
        }

        workerHeld.Set();
        queue.WaitIdle();
        Assert.Equal(count, draws.Count);
        return draws;
    }

    /// <summary>After the worker gave back whole batches, a batch of rents touches the queue of returned draws once,
    /// not once per draw, and every rent is a returned draw.</summary>
    [Fact]
    public void RentsAfterABatchReturnDoNotTouchTheSharedQueue()
    {
        using var queue = new GpuQueue();
        HashSet<DrawCommand> executed = RunDraws(queue, 2 * Batch);
        long before = queue.DrawPoolTakes;
        for (int i = 0; i < Batch; i++)
        {
            Assert.Contains(queue.RentDraw(), executed);
        }

        Assert.True(queue.DrawPoolTakes - before <= 1, $"{queue.DrawPoolTakes - before} takes from the shared queue for {Batch} rents");
    }

    /// <summary>Neighbour: renting a returned draw allocates nothing (PERF allocated: 0 bytes a draw).</summary>
    [Fact]
    public void RentingAReturnedDrawAllocatesNothing()
    {
        using var queue = new GpuQueue();
        RunDraws(queue, 4 * Batch);
        queue.RentDraw(); // the thread's stock exists
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2 * Batch; i++)
        {
            queue.RentDraw();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// The worker is held (explicitly, by a command waiting for the test) with draws queued behind it: no rent made
    /// meanwhile returns one of those draws, nor one still queued. Once the worker ran them they come back. No host
    /// clock decides anything.
    /// </summary>
    [Fact]
    public void ADrawIsNeverRentedBeforeTheWorkerExecutedIt()
    {
        using var queue = new GpuQueue();
        RunDraws(queue, 2 * Batch); // a stock and returned batches exist
        using var workerHeld = new ManualResetEventSlim(false);
        using var workerInside = new ManualResetEventSlim(false);
        queue.Submit(new CallbackCommand
        {
            Action = () =>
            {
                workerInside.Set();
                workerHeld.Wait();
            },
        });
        workerInside.Wait();
        var queued = new HashSet<DrawCommand>(ReferenceEqualityComparer.Instance);
        for (int round = 0; round < 3 * Batch; round++)
        {
            DrawCommand draw = queue.RentDraw();
            Assert.DoesNotContain(draw, queued);
            queued.Add(draw);
            queue.Submit(draw);
        }

        workerHeld.Set();
        queue.WaitIdle();
        RunDraws(queue, 4 * Batch);
    }
}
