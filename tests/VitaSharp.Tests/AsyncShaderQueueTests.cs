using System.Collections.Concurrent;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The shader workers' pipeline queues (VulkanRenderer.TryNextPipelineJob): the pipelines of draws already submitted
/// go before the ones predicted when the game created a program, and the predicted ones wait while the GPU thread
/// builds a pipeline itself. In one FIFO, a new Killzone area's program loads queued their predictions ahead of the
/// pipelines its draws needed; the GPU thread built those itself, slowed by the workers' speculative compiles (3.6 s).
/// </summary>
public sealed class AsyncShaderQueueTests
{
    [Fact]
    public void ThePipelineOfASubmittedDrawRunsBeforeTheSpeculativeOnesQueuedEarlier()
    {
        var needed = new ConcurrentQueue<string>();
        var speculative = new RecentFirstQueue<string>();
        speculative.Enqueue("predicted 1", 1);
        speculative.Enqueue("predicted 2", 1);
        needed.Enqueue("draw");

        Assert.True(VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: false, out string? first));
        Assert.True(VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: false, out string? second));

        Assert.Equal("draw", first);
        Assert.Equal("predicted 1", second);
    }

    [Fact]
    public void SpeculativeJobsWaitWhileTheGpuThreadBuildsAPipeline()
    {
        var needed = new ConcurrentQueue<string>();
        var speculative = new RecentFirstQueue<string>();
        speculative.Enqueue("predicted", 1);

        Assert.False(VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: true, out string? held));
        Assert.Null(held);
        Assert.Equal(1, speculative.Count);

        needed.Enqueue("draw");
        Assert.True(VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: true, out string? draw));
        Assert.Equal("draw", draw);
        Assert.True(VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: false, out string? later));
        Assert.Equal("predicted", later);
    }

    /// <summary>
    /// The predictions of the program the game created last go before the ones of the programs created earlier
    /// (Killzone Mercenary draws a program 10-30 ms after creating it, while the queue held 82 s of older predictions:
    /// in FIFO order the GPU thread built 151 of the new programs' pipelines itself), each program's own in the order
    /// they were queued (its last scene first, then the recent surfaces); the draws' jobs still go first.
    /// </summary>
    [Fact]
    public void TheNewestProgramsPredictionsGoBeforeOlderOnesInTheirOwnOrder()
    {
        var needed = new ConcurrentQueue<string>();
        var speculative = new RecentFirstQueue<string>();
        speculative.Enqueue("old program, last scene", 1);
        speculative.Enqueue("old program, recent surface", 1);
        speculative.Enqueue("new program, last scene", 2);
        speculative.Enqueue("new program, recent surface", 2);
        needed.Enqueue("draw");

        var order = new List<string>();
        while (VulkanRenderer.TryNextPipelineJob(needed, speculative, gpuThreadBuilding: false, out string? job))
        {
            order.Add(job!);
        }

        Assert.Equal(["draw", "new program, last scene", "new program, recent surface", "old program, last scene", "old program, recent surface"], order);
        Assert.True(speculative.IsEmpty);
    }

    /// <summary>A batch queued again later (a surface met again adds to its batch's work) keeps its place among the
    /// others, an older batch number never jumps ahead of a newer one, and Clear empties every batch.</summary>
    [Fact]
    public void RecentFirstQueueKeepsBatchOrderAndClears()
    {
        var queue = new RecentFirstQueue<int>();
        queue.Enqueue(10, 1);
        queue.Enqueue(30, 3);
        queue.Enqueue(20, 2); // queued after batch 3 but older: served after it
        queue.Enqueue(11, 1);

        var order = new List<int>();
        while (queue.TryDequeue(out int item))
        {
            order.Add(item);
        }

        Assert.Equal([30, 20, 10, 11], order);
        Assert.False(queue.TryDequeue(out _));
        queue.Enqueue(1, 5);
        queue.Enqueue(2, 6);
        queue.Clear();
        Assert.True(queue.IsEmpty);
        Assert.False(queue.TryDequeue(out _));
    }

    /// <summary>Workers dequeue while guest threads enqueue: every item comes out exactly once (the ordering between
    /// threads is not timed; the producers and consumers only meet through the queue).</summary>
    [Fact]
    public void RecentFirstQueueHandsEachItemOutOnceUnderConcurrency()
    {
        const int Producers = 4, PerProducer = 2000;
        var queue = new RecentFirstQueue<int>();
        int[] seen = new int[Producers * PerProducer];
        int produced = 0;
        var producers = new Thread[Producers];
        for (int p = 0; p < Producers; p++)
        {
            int producer = p;
            producers[p] = new Thread(() =>
            {
                for (int i = 0; i < PerProducer; i++)
                {
                    queue.Enqueue(producer * PerProducer + i, i / 7 + 1);
                }

                Interlocked.Increment(ref produced);
            });
        }

        var consumers = new Thread[3];
        for (int c = 0; c < consumers.Length; c++)
        {
            consumers[c] = new Thread(() =>
            {
                while (true)
                {
                    if (queue.TryDequeue(out int item))
                    {
                        Interlocked.Increment(ref seen[item]);
                    }
                    else if (Volatile.Read(ref produced) == Producers && queue.IsEmpty)
                    {
                        return;
                    }
                }
            });
        }

        foreach (Thread thread in producers)
        {
            thread.Start();
        }

        foreach (Thread thread in consumers)
        {
            thread.Start();
        }

        foreach (Thread thread in producers)
        {
            thread.Join();
        }

        foreach (Thread thread in consumers)
        {
            thread.Join();
        }

        Assert.All(seen, count => Assert.Equal(1, count));
        Assert.Equal(0, queue.Count);
    }
}
