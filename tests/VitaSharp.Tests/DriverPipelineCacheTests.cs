using System.Buffers.Binary;
using System.Diagnostics;
using Silk.NET.Vulkan;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The title's driver pipeline cache file (<see cref="DriverCacheSaver"/>, <see cref="DriverCacheFile"/>), without a GPU.
/// Killzone: Mercenary's reaches 520 MB: while the game waited for its 2,468 recorded pipelines the file was written
/// again every 96 of them, found in the cache or not; a write asked for during another was dropped; the copy of the
/// data (~715 MB) stayed allocated; and over the size limit nothing was written and nothing said so.
/// </summary>
public sealed class DriverPipelineCacheTests : IDisposable
{
    private static readonly DriverCacheOwner s_owner = new(0x10DE, 0x1F9D, 0x88880000, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16]);

    private readonly string _folder = Directory.CreateTempSubdirectory("vitasharp-drivercache-").FullName;

    private string CachePath => Path.Combine(_folder, "vk.cache");

    public void Dispose() => TempFolder.DeleteQuietly(_folder);

    [Fact]
    public void PipelinesFoundInTheCacheAreNotWrittenAgain()
    {
        var writes = new Writes();
        writes.Create(200, DriverCacheAnswer.Hit);
        writes.Saver.RequestIfNew("test");
        writes.RunBackground();
        Assert.Empty(writes.Reasons);
    }

    /// <summary>During the game: as before, a write each 96 new pipelines. A driver without an answer counts as new.</summary>
    [Theory]
    [InlineData(nameof(DriverCacheAnswer.Miss))]
    [InlineData(nameof(DriverCacheAnswer.Unknown))]
    public void NewPipelinesAreWrittenEvery96(string cacheAnswer)
    {
        var writes = new Writes();
        DriverCacheAnswer answer = Enum.Parse<DriverCacheAnswer>(cacheAnswer);
        writes.Create(95, answer);
        Assert.Empty(writes.Reasons);
        writes.Create(1, answer);
        Assert.Single(writes.Reasons);
        writes.Create(96, answer);
        Assert.Equal(2, writes.Reasons.Count);
    }

    [Fact]
    public void AWriteAskedForDuringAnotherIsDoneAfterIt()
    {
        var writes = new Writes();
        writes.DuringTheFirst = () =>
        {
            for (int i = 0; i < 100; i++)
            {
                writes.Saver.PipelineCreated(DriverCacheAnswer.Miss);
            }
        };
        writes.Create(96, DriverCacheAnswer.Miss);
        Assert.Equal(2, writes.Reasons.Count);
    }

    /// <summary>While the game waits for its recorded pipelines: one write at the end, only if one of them was new.</summary>
    [Theory]
    [InlineData(2467, 0, 0)]
    [InlineData(1638, 829, 1)]
    [InlineData(2467, 1, 1)]
    public void TheBootLoadIsWrittenOnceAtItsEnd(int found, int compiled, int expected)
    {
        var writes = new Writes();
        writes.Saver.BeginBootLoad();
        writes.Create(found, DriverCacheAnswer.Hit);
        writes.Create(compiled, DriverCacheAnswer.Miss);
        writes.Saver.RequestIfNew("end of the prewarm");
        writes.RunBackground();
        Assert.Empty(writes.Reasons);
        writes.Saver.EndBootLoad();
        writes.RunBackground();
        Assert.Equal(expected, writes.Reasons.Count);
    }

    /// <summary>After the load (or its cancelling) the game's own new pipelines are written as before.</summary>
    [Fact]
    public void AfterTheBootLoadNewPipelinesAreWrittenEvery96()
    {
        var writes = new Writes();
        writes.Saver.BeginBootLoad();
        writes.Saver.EndBootLoad();
        writes.Create(96, DriverCacheAnswer.Miss);
        Assert.Single(writes.Reasons);
    }

    [Fact]
    public void TheCopyOfTheCacheIsReleasedAfterTheWrite()
    {
        byte[] data = DriverData(1 << 20);
        var file = new DriverCacheFile(CachePath, s_owner, new Driver(data) { Growing = 2 });
        file.Write("test");
        byte[] written = File.ReadAllBytes(CachePath);
        Assert.Null(DriverCacheFile.WhyDiscarded(written, s_owner));
        Assert.Equal(data, written[DriverCacheFile.HeaderSize..]);
        Assert.Equal(0, file.HeldBytes);
    }

    /// <summary>A driver that calls every pipeline new (NVIDIA 546.17 does) still gets no write of the same data: neither
    /// after a load nor after a write. When its cache grows, or the file is gone, it is written.</summary>
    [Fact]
    public void ACacheThatDidNotGrowIsNotWrittenAgain()
    {
        var driver = new Driver(DriverData(4096));
        var file = new DriverCacheFile(CachePath, s_owner, driver);
        file.Write("first");
        File.WriteAllText(CachePath, "marker");
        file.Write("same data");
        Assert.Equal("marker", File.ReadAllText(CachePath));

        var loaded = new DriverCacheFile(CachePath, s_owner, driver);
        loaded.Loaded(4096);
        loaded.Write("same data");
        Assert.Equal("marker", File.ReadAllText(CachePath));
        Assert.Equal("driver cache not written, 1x skipped (nothing new in it)", loaded.Describe());

        driver.Data = DriverData(8192);
        loaded.Write("grown");
        Assert.Equal(8192 + DriverCacheFile.HeaderSize, new FileInfo(CachePath).Length);
        File.Delete(CachePath);
        loaded.Write("file gone");
        Assert.True(File.Exists(CachePath));

        // another driver's size was not measured: its answers alone decide, as in DriverCacheSaver
        var other = new DriverCacheFile(CachePath, s_owner with { Vendor = 0x1002 }, driver);
        other.Loaded(8192);
        File.WriteAllText(CachePath, "marker");
        other.Write("same size");
        Assert.NotEqual("marker", File.ReadAllText(CachePath));
    }

    [Fact]
    public void ACacheOverTheLimitIsReportedOnce()
    {
        File.WriteAllText(CachePath, "earlier");
        var warnings = new List<string>();
        var file = new DriverCacheFile(CachePath, s_owner, new Driver([], (nuint)DriverCacheFile.MaxBytes + 1)) { Warn = warnings.Add };
        file.Write("test");
        file.Write("test");
        Assert.Contains("over the limit", Assert.Single(warnings), StringComparison.Ordinal);
        Assert.Equal("earlier", File.ReadAllText(CachePath));
    }

    /// <summary>The log names each write's size, time and reason.</summary>
    [Fact]
    public void EachWriteIsLogged()
    {
        var lines = new List<string>();
        var file = new DriverCacheFile(CachePath, s_owner, new Driver(DriverData(4096))) { Info = lines.Add };
        Assert.Equal("driver cache not written", file.Describe());
        file.Write("96 new pipelines");
        Assert.Matches(@"^\[shadercache\] driver cache written: 4 KB in \d+ ms, 96 new pipelines$", Assert.Single(lines));
        Assert.StartsWith("driver cache written 1x (", file.Describe(), StringComparison.Ordinal);
    }

    /// <summary>A file of another GPU or driver, or a damaged one, is not used, for the same reasons as always.</summary>
    [Fact]
    public void AForeignOrDamagedFileIsNotUsed()
    {
        new DriverCacheFile(CachePath, s_owner, new Driver(DriverData(4096))).Write("test");
        byte[] good = File.ReadAllBytes(CachePath);
        Assert.Null(DriverCacheFile.WhyDiscarded(good, s_owner));
        Assert.Equal("discarded (other GPU)", DriverCacheFile.WhyDiscarded(good, s_owner with { Device = 1 }));
        Assert.Equal("discarded (driver changed)", DriverCacheFile.WhyDiscarded(good, s_owner with { DriverVersion = 1 }));
        Assert.Equal("discarded (driver changed)", DriverCacheFile.WhyDiscarded(good, s_owner with { CacheUuid = new byte[16] }));
        Assert.Equal("discarded (bad header)", DriverCacheFile.WhyDiscarded([], s_owner));
        Assert.Equal("discarded (bad header)", DriverCacheFile.WhyDiscarded(good.AsSpan(1), s_owner));
        Assert.Equal("discarded (corrupted)", DriverCacheFile.WhyDiscarded(good.AsSpan(0, good.Length - 1), s_owner));
        byte[] flipped = [.. good];
        flipped[^1] ^= 1;
        Assert.Equal("discarded (corrupted)", DriverCacheFile.WhyDiscarded(flipped, s_owner));
        byte[] foreign = DriverData(4096);
        foreign[16] ^= 1;
        new DriverCacheFile(CachePath, s_owner, new Driver(foreign)).Write("test");
        Assert.Equal("discarded (driver header mismatch)", DriverCacheFile.WhyDiscarded(File.ReadAllBytes(CachePath), s_owner));
    }

    [Theory]
    [InlineData(false, false, nameof(DriverCacheAnswer.Unknown))]
    [InlineData(false, true, nameof(DriverCacheAnswer.Unknown))]
    [InlineData(true, false, nameof(DriverCacheAnswer.Miss))]
    [InlineData(true, true, nameof(DriverCacheAnswer.Hit))]
    public void TheDriversAnswerIsReadFromItsFeedback(bool valid, bool hit, string expected)
    {
        PipelineCreationFeedbackFlags flags = (valid ? PipelineCreationFeedbackFlags.ValidBit : 0)
            | (hit ? PipelineCreationFeedbackFlags.ApplicationPipelineCacheHitBit : 0);
        Assert.Equal(expected, DriverCacheAnswers.From(flags).ToString());
    }

    [Fact]
    public void TheReportGivesTheFileTimesAndTheDriversAnswers()
    {
        long ms = Stopwatch.Frequency / 1000;
        var report = new DriverCacheReport { ReadTicks = 310 * ms, CheckTicks = 60 * ms, MergeTicks = 900 * ms };
        report.Record(DriverCacheAnswer.Hit, 12 * ms);
        report.Record(DriverCacheAnswer.Hit, 20 * ms);
        report.Record(DriverCacheAnswer.Miss, 117 * ms);
        Assert.Equal("driver cache file read 310 ms, checked 60 ms, merged 900 ms; pipelines by the driver's answer: 2 hits (32 ms), 1 misses (117 ms), 0 without an answer (0 ms); 2 slower than 16 ms (137 ms)",
            report.Describe());
    }

    /// <summary>Driver data as Vulkan lays it out: its 32-byte header, then the compiled code.</summary>
    private static byte[] DriverData(int bytes)
    {
        byte[] data = new byte[bytes];
        new Random(1).NextBytes(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), s_owner.Vendor);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(12), s_owner.Device);
        s_owner.CacheUuid.CopyTo(data, 16);
        return data;
    }

    /// <summary>Counts the writes, and runs them only when the test says so.</summary>
    private sealed class Writes : IDriverCacheWriter
    {
        private readonly Queue<Action> _background = new();

        public Writes()
        {
            Saver = new DriverCacheSaver(this, _background.Enqueue);
        }

        public DriverCacheSaver Saver { get; }

        public List<string> Reasons { get; } = [];

        /// <summary>What happens while the first write runs.</summary>
        public Action? DuringTheFirst { get; set; }

        public void Write(string reason)
        {
            Reasons.Add(reason);
            Action? during = DuringTheFirst;
            DuringTheFirst = null;
            during?.Invoke();
        }

        public void RunBackground()
        {
            while (_background.TryDequeue(out Action? write))
            {
                write();
            }
        }

        public void Create(int pipelines, DriverCacheAnswer cacheAnswer)
        {
            for (int i = 0; i < pipelines; i++)
            {
                Saver.PipelineCreated(cacheAnswer);
                RunBackground();
            }
        }
    }

    /// <summary>A driver's cache: its data, or only a size.</summary>
    private sealed unsafe class Driver(byte[] data, nuint? size = null) : IDriverCacheSource
    {
        public byte[] Data { get; set; } = data;

        /// <summary>How many copies fail because the cache grew meanwhile.</summary>
        public int Growing { get; set; }

        public Result Read(ref nuint bytes, byte* buffer)
        {
            if (buffer == null)
            {
                bytes = size ?? (nuint)Data.Length;
                return Result.Success;
            }

            if (Growing > 0)
            {
                Growing--;
                return Result.Incomplete;
            }

            Data.CopyTo(new Span<byte>(buffer, (int)bytes));
            bytes = (nuint)Data.Length;
            return Result.Success;
        }
    }
}
