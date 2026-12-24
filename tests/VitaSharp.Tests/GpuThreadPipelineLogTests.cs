using System.Diagnostics;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The F8 report's class of each pipeline the GPU thread had to build itself: no prediction for its fragment program
/// yet, the same key predicted (the worker came too late, before or after the GPU thread started it), or only other
/// keys (with the fields of the closest one that differ).
/// </summary>
public sealed class GpuThreadPipelineLogTests
{
    private readonly record struct Key(ulong Fs, int Blend, int Mask);

    private static List<string> Diff(Key built, Key predicted)
    {
        var fields = new List<string>();
        if (built.Blend != predicted.Blend)
        {
            fields.Add($"Blend {predicted.Blend}");
        }

        if (built.Mask != predicted.Mask)
        {
            fields.Add($"Mask {predicted.Mask}");
        }

        return fields;
    }

    private static long Ticks(double ms) => (long)(ms * Stopwatch.Frequency / 1000.0);

    [Fact]
    public void EachPipelineIsClassifiedByWhatTheWorkersPredicted()
    {
        var log = new GpuThreadPipelineLog<Key>(Diff);
        Assert.Equal("none", log.Describe());
        long now = 1_000_000_000;

        // program 1: nothing predicted
        log.NoteBuilt(new Key(1, 0, 15), 1, now);
        // program 2: the same key predicted 5 ms before the GPU thread needed it
        log.NotePredicted(new Key(2, 0, 15), 2, now - Ticks(5));
        log.NoteBuilt(new Key(2, 0, 15), 2, now);
        // program 3: two other keys predicted; the closest differs only in the mask
        log.NotePredicted(new Key(3, 1, 7), 3, now - Ticks(1));
        log.NotePredicted(new Key(3, 0, 7), 3, now - Ticks(1));
        log.NoteBuilt(new Key(3, 0, 15), 3, now);
        // program 4: the worker reached the same key 12 ms after the GPU thread started it
        log.NoteBuilt(new Key(4, 0, 15), 4, now);
        log.NotePredicted(new Key(4, 0, 15), 4, now + Ticks(12));

        string text = log.Describe();
        Assert.Contains("fs 0000000000000001: not reached by a worker", text);
        Assert.Contains("fs 0000000000000002: same key, predicted 5.0 ms before but not built in time", text);
        Assert.Contains("fs 0000000000000003: another key (2 predicted), closest differs in [Mask 7]", text);
        Assert.Contains("fs 0000000000000004: same key, the worker reached it 12.0 ms late", text);
        Assert.Equal(4, log.Built);
    }

    [Fact]
    public void TheListIsBoundedAndSaysHowManyMoreWereBuilt()
    {
        var log = new GpuThreadPipelineLog<Key>(Diff);
        for (int i = 0; i < GpuThreadPipelineLog<Key>.Capacity + 3; i++)
        {
            log.NoteBuilt(new Key((ulong)i, 0, 15), (ulong)i, 1);
        }

        string text = log.Describe();
        Assert.Equal(GpuThreadPipelineLog<Key>.Capacity, text.Split("not reached by a worker").Length - 1);
        Assert.EndsWith("; 3 more not listed", text);
        Assert.Equal(GpuThreadPipelineLog<Key>.Capacity + 3, log.Built);
    }
}
