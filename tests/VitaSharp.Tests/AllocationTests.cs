using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Allocation-free helpers: logging handlers and the uniform arena.</summary>
public sealed class AllocationTests
{
    private static int s_evaluations;
    private static int Evaluate()
    {
        s_evaluations++;
        return 42;
    }

    [Fact]
    public void DisabledDebugDoesNotFormat()
    {
        LogLevel level = Log.Level;
        try
        {
            Log.Level = LogLevel.Info;
            s_evaluations = 0;
            Log.Debug($"value {Evaluate()}");
            Log.Trace($"value {Evaluate()}");
            Assert.Equal(0, s_evaluations);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Log.Debug($"value {i} {i * 2.5}");
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        finally
        {
            Log.Level = level;
        }
    }

    [Fact]
    public void WarnOnceWithInterpolatedKeyFormatsTheMessageOnce()
    {
        string tag = Guid.NewGuid().ToString("N");
        s_evaluations = 0;
        for (int i = 0; i < 3; i++)
        {
            Log.WarnOnce($"alloc-test-{tag}-{0x1234:X8}", $"first {Evaluate()}");
        }

        Assert.Equal(1, s_evaluations);
        // the same key built as a plain string is the same entry
        Log.WarnOnce($"alloc-test-{tag}-00001234", "never");
        Log.WarnOnce($"alloc-test-{tag}-{0x1234:X8}", $"again {Evaluate()}");
        Assert.Equal(1, s_evaluations);
        // a seen key costs no allocation
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
        {
            Log.WarnOnce($"alloc-test-{tag}-{0x1234:X8}", $"again {i}");
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void InfoOnceWithInterpolatedKeyLogsTheSameLineOnceAndThenCostsNothing()
    {
        string tag = Guid.NewGuid().ToString("N");
        uint nid = 0xCAFE1234;
        long before = 0;
        long after = 0;
        List<string> lines = LogCapture.Lines(LogLevel.Info, () =>
        {
            Log.InfoOnce($"alloc-info-{tag}-{nid}", $"SceTest NID_{nid}: first {tag}");
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Log.InfoOnce($"alloc-info-{tag}-{nid}", $"SceTest NID_{nid}: again {i}");
            }

            after = GC.GetAllocatedBytesForCurrentThread();
        });

        Assert.Equal([$"SceTest NID_{nid}: first {tag}"], lines.Where(l => l.Contains(tag, StringComparison.Ordinal)));
        Assert.Equal(0, after - before);
        // the interpolated key is the same entry as the string key the old callers built ("prefix" + value)
        Assert.DoesNotContain(LogCapture.Lines(LogLevel.Info, () => Log.InfoOnce("alloc-info-" + tag + "-" + nid, "never")), l => l == "never");
    }

    [Fact]
    public void InfoOnceWithInfoOffNeitherFormatsNorConsumesTheKey()
    {
        string tag = Guid.NewGuid().ToString("N");
        LogLevel level = Log.Level;
        try
        {
            Log.Level = LogLevel.Warn;
            s_evaluations = 0;
            // warm up (the first call of each path loads its handler types)
            Log.InfoOnce($"alloc-info-off-{tag}-{0}", $"off {Evaluate()}");
            Log.InfoOnce("alloc-info-off-const", $"off {Evaluate()}");
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Log.InfoOnce($"alloc-info-off-{tag}-{i & 3}", $"off {Evaluate()}");
                Log.InfoOnce("alloc-info-off-const", $"off {Evaluate()}");
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(0, s_evaluations);
        }
        finally
        {
            Log.Level = level;
        }
        // the key was not used up while info was off (InfoOnce(string, string) behaves the same)
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => Log.InfoOnce($"alloc-info-off-{tag}-{1}", $"on {tag}"));
        Assert.Contains($"on {tag}", lines);
    }

    [Fact]
    public void OnceWithAStringKeyFormatsTheMessageOnlyTheFirstTime()
    {
        string warnKey = "alloc-warn-str-" + Guid.NewGuid().ToString("N");
        string infoKey = "alloc-info-str-" + Guid.NewGuid().ToString("N");
        s_evaluations = 0;
        long before = 0;
        long after = 0;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            Log.WarnOnce(warnKey, $"{warnKey}: first {Evaluate()}");
            Log.InfoOnce(infoKey, $"{infoKey}: first {Evaluate()}");
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Log.WarnOnce(warnKey, $"{warnKey}: again {Evaluate()}");
                Log.InfoOnce(infoKey, $"{infoKey}: again {Evaluate()}");
            }

            after = GC.GetAllocatedBytesForCurrentThread();
        });

        Assert.Equal([$"{warnKey}: first 42"], warnings.Where(l => l.Contains(warnKey, StringComparison.Ordinal)));
        Assert.Equal(2, s_evaluations);
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void ARepeatedGuestOverflowWarningLogsItsLineOnceAndThenCostsNothing()
    {
        // Clib's checked string functions report every truncation through here: a guest loop hits it per call
        string fn = "__strcpy_chk_" + Guid.NewGuid().ToString("N");
        long before = 0;
        long after = 0;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            VitaSharp.Core.Hle.Modules.Clib.Overflow(fn);
            before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                VitaSharp.Core.Hle.Modules.Clib.Overflow(fn);
            }

            after = GC.GetAllocatedBytesForCurrentThread();
        });

        Assert.Equal([$"{fn}: destination buffer too small (guest bug), truncating"], warnings.Where(l => l.Contains(fn, StringComparison.Ordinal)));
        Assert.Equal(0, after - before);
    }

    [Fact]
    public void UniformArenaSlicesAreZeroedAndReused()
    {
        var chunks = new List<(UniformChunk Chunk, int Offset)>();
        for (int i = 0; i < 4000; i++)
        {
            UniformChunk c = UniformArena.Rent(1000, out int off);
            // zero only with the old invariant (VITASHARP_UB_ZERO=recycle); by default the renter writes every byte
            if (UniformArena.ZeroOnRecycle)
            {
                Assert.All(c.Span.Slice(off, 1000).ToArray(), b => Assert.Equal(0, b));
            }

            c.Span.Slice(off, 1000).Fill(0xAB);
            chunks.Add((c, off));
        }
        // slices of one chunk never overlap
        foreach (IGrouping<UniformChunk, (UniformChunk Chunk, int Offset)> g in chunks.GroupBy(x => x.Chunk))
        {
            var offs = g.Select(x => x.Offset).OrderBy(x => x).ToList();
            for (int i = 1; i < offs.Count; i++)
            {
                Assert.True(offs[i] - offs[i - 1] >= 1000);
            }
        }
        foreach ((UniformChunk? c, int _) in chunks)
        {
            UniformArena.Release(c);
        }
        // released chunks come back
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
        {
            UniformArena.Release(UniformArena.Rent(1000, out _));
        }

        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 1 << 20);
    }

    /// <summary>Slices rented without clearing are zero too: writers mark what they write (UniformChunk.MarkWritten) and a
    /// recycled chunk clears exactly that, including granules at word boundaries and odd sizes.</summary>
    [Fact]
    public void UniformArenaClearsWhatWasMarked()
    {
        var rng = new Random(7);
        for (int round = 0; round < 3; round++)
        {
            var held = new List<UniformChunk>();
            for (int i = 0; i < 3000; i++)
            {
                int len = 16 + rng.Next(20000);
                UniformChunk c = UniformArena.Rent(len, out int off, clear: false);
                Span<byte> slice = c.Span.Slice(off, len);
                if (UniformArena.ZeroOnRecycle)
                {
                    Assert.True(slice.IndexOfAnyExcept((byte)0) < 0, $"round {round} slice {i} not zero");
                }
                // a few writes of random size and place, each marked
                for (int k = 0; k < 3; k++)
                {
                    int a = rng.Next(len), n = 1 + rng.Next(Math.Min(len - a, 17000));
                    slice.Slice(a, n).Fill(0x5A);
                    c.MarkWritten(off + a, n);
                }
                held.Add(c);
            }
            foreach (UniformChunk c in held)
            {
                UniformArena.Release(c);
            }
        }
    }
}
