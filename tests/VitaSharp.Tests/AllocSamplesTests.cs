using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The PERF allocators line by thread (Util/AllocSamples, VITASHARP_ALLOC_SAMPLES): FIFA 13's match on the phone
/// (26/12/2026) had 48.5 of 54 KB per frame "not attributed (other threads)", 24 young GCs per 30 s and 430 MB of large
/// objects, and no line said which thread or type allocated them. The runtime's allocation samples name both.
/// </summary>
public sealed class AllocSamplesTests
{
    [Fact]
    public void TheBusiestThreadsComeFirstWithTheirLargeObjectsAndType()
    {
        var window = new Dictionary<string, AllocSamples.ThreadSamples>
        {
            ["VitaSharp present"] = Samples(30 * 1024 * 10, 30 * 1024 * 10, ("System.Byte[]", 30 * 1024 * 10)),
            ["host#12"] = Samples(10 * 1024 * 10, 0, ("System.String", 6 * 1024 * 10), ("System.Object[]", 4 * 1024 * 10)),
            ["JIT worker"] = Samples(12 * 1024 * 10, 0, ("Block", 12 * 1024 * 10)),
        };

        string line = AllocSamples.Format(10, window);

        Assert.Equal("; by thread (GC allocation samples, ~100 KB each; 58% large objects): VitaSharp present 30.0 (100% large, mostly System.Byte[]), JIT worker 12.0 (0% large, mostly Block), host#12 10.0 (0% large, mostly System.String)", line);
    }

    [Fact]
    public void NothingToSayLeavesTheLineAsItWas()
    {
        Assert.Equal("", AllocSamples.Format(10, new Dictionary<string, AllocSamples.ThreadSamples>()));
        Assert.Equal("", AllocSamples.Format(0, new Dictionary<string, AllocSamples.ThreadSamples> { ["x"] = Samples(1, 0) }));
    }

    /// <summary>A thread of its own allocates small and large objects: the PERF allocators line, which said only "not
    /// attributed (other threads)", names it by its PERF thread name (live, through the runtime's events).</summary>
    [Fact]
    public void ThePerfAllocatorsLineNamesTheThreadThatAllocated()
    {
        Assert.True(AllocSamples.Start(force: true));
        string name = "alloc sample test " + Guid.NewGuid().ToString("N")[..8];
        string? found = null;
        long frame = 1_000_000;
        for (int attempt = 0; attempt < 5 && found == null; attempt++)
        {
            AllocLedger.Line(frame, []);
            long seenBefore = AllocSamples.BytesSeen(name);
            var thread = new Thread(() =>
            {
                NativeThread.Register(name);
                for (int i = 0; i < 20_000; i++)
                {
                    GC.KeepAlive(new byte[200]);
                }

                for (int i = 0; i < 64; i++)
                {
                    GC.KeepAlive(new byte[512 * 1024]);
                }

                // the runtime hands the samples to the listener on a thread of its own, which names the thread when they
                // come: it ends only once they came (the wait only guards against a hang)
                SpinWait.SpinUntil(() => AllocSamples.BytesSeen(name) >= seenBefore + (16 << 20), TimeSpan.FromSeconds(10));
                NativeThread.Unregister(name);
            });
            thread.Start();
            thread.Join();
            frame += 100;
            string? line = AllocLedger.Line(frame, []);
            if (line != null && line.Contains(name, StringComparison.Ordinal))
            {
                found = line;
            }
        }

        Assert.NotNull(found);
        Assert.Contains("not attributed (other threads)", found);
        Assert.Contains("% large objects", found);
    }

    private static AllocSamples.ThreadSamples Samples(long bytes, long large, params (string Type, long Bytes)[] types)
    {
        var samples = new AllocSamples.ThreadSamples { Bytes = bytes, LargeBytes = large };
        foreach ((string type, long typeBytes) in types)
        {
            samples.Types[type] = typeBytes;
        }

        return samples;
    }
}
