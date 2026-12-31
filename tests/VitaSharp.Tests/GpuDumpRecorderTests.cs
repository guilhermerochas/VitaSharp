using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The GPU dump recorder (Gpu/GpuDumpRecorder.cs) charges the GPU worker's wait for its compressors and writer to
/// <see cref="FrameLedger.Cat.DumpWait"/>: the frame that waited is a cost of the capture, not a hitch of the game.
/// Call of Duty: Declassified's present 10828 (340 ms, half a second into a GPU dump) had no cause in the log: the wait
/// was only in the dump's total.
/// </summary>
[Collection("guest")]
public sealed class GpuDumpRecorderTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-gpudumprec-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TempFolder.DeleteIgnoringIoErrors(_dir);
    }

    [Fact]
    public async Task TheWorkersWaitForTheWriterIsChargedToDumpWait()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump writer wait test");
        GuestMemory.Fill(buf, 0x33, Draws * 0x1000);
        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        // the writer (the disk) is held back: the worker does not wait for the compressors, only for the writer
        using var writer = new ManualResetEventSlim(false);
        long before = FrameLedger.Total(FrameLedger.Cat.DumpWait);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = Path.Combine(_dir, "wait.vsgd"),
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeWrite = () => writer.Wait(),
        });
        Assert.NotNull(rec);
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present);
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000;
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
            // the writer is held back by the test: the worker blocks in the hand-over (no host timing decides it)
            Assert.True(SpinWait.SpinUntil(() => rec!.WaitingForWriter, TimeSpan.FromSeconds(30)), "the GPU worker never waited for the writer");
        }
        finally
        {
            writer.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(result.Error);
        Assert.True(result.WriterWaitMs > 0, "the worker waited for the writer");
        double chargedMs = (FrameLedger.Total(FrameLedger.Cat.DumpWait) - before) * 1000.0 / Stopwatch.Frequency;
        Assert.True(chargedMs >= result.WriterWaitMs - 0.001, $"dumpWait got {chargedMs:F3} ms of the worker's {result.WriterWaitMs:F3} ms wait");
    }

    /// <summary>
    /// The GPU worker does not wait for compressors that fall behind (an F8 recording's frame path): the writer writes
    /// a chunk uncompressed when chunks pile up behind it, and every record still reaches the file, in order, with its
    /// bytes. Demon's Souls' recordings waited 2.5-28 ms per frame for two compressors at ~84 ms of Brotli per frame
    /// ("+28,13 ms/frame waiting for the writer"). Here the test holds the compressors back for the whole recording:
    /// the worker must finish the recording without them.
    /// </summary>
    [Fact]
    public async Task TheWorkerDoesNotWaitForCompressorsThatFallBehindAndEveryRecordReachesTheFileInOrder()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump compressors behind test");
        for (int i = 0; i < Draws; i++)
        {
            GuestMemory.Fill(buf + (uint)(i * 0x1000), (byte)(i * 7 + 1), 0x1000);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "behind.vsgd");
        using var compressors = new ManualResetEventSlim(false);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeCompress = () => compressors.Wait(),
        });
        Assert.NotNull(rec);
        bool finishedWithoutCompressors;
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present);
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000; // a new page per draw: ~4 KB of records each, a chunk every 4 draws
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
            // the worker ends the recording (its last present) with every compressor still held back: it counted the
            // frame and left the recording state (armed is not recording either, hence both)
            finishedWithoutCompressors = SpinWait.SpinUntil(() => rec!.FramesRecorded == 1 && !rec.Recording, TimeSpan.FromSeconds(30));
        }
        finally
        {
            compressors.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(finishedWithoutCompressors, $"the GPU worker waited {result.WriterWaitMs:F0} ms for compressors held back");
        Assert.Null(result.Error);
        Assert.Equal(Draws, result.Draws);
        // every draw, in order, after the memory record of its own page with that page's bytes
        int draws = 0;
        var pages = new Dictionary<uint, byte>();
        using var reader = new GpuDumpReader(path);
        while (reader.Next())
        {
            if (reader.Kind == GpuDumpRecord.Memory)
            {
                for (int offset = 0; offset < reader.Data.Length; offset += 0x1000)
                {
                    pages[reader.Address + (uint)offset] = reader.Data[offset];
                }
            }
            else if (reader.Kind == GpuDumpRecord.Draw)
            {
                uint page = buf + (uint)(draws * 0x1000);
                Assert.Equal(page, ((DrawCommand)reader.Command!).IndexAddress);
                Assert.True(pages.TryGetValue(page, out byte first), $"draw {draws}: its page is not in the dump before it");
                Assert.Equal((byte)(draws * 7 + 1), first);
                draws++;
            }
        }
        Assert.Equal(Draws, draws);
    }

    /// <summary>Fills page <paramref name="index"/> of <paramref name="buf"/> like a game's records compress: a short
    /// pattern repeated with a few changed bytes (Brotli finds the repeats at any quality; stored, a page stays 4 KB).</summary>
    private static void FillCompressiblePage(uint buf, int index)
    {
        var random = new Random(index + 1);
        Span<byte> pattern = stackalloc byte[61];
        random.NextBytes(pattern);
        Span<byte> page = GuestMemory.Span(buf + (uint)(index * 0x1000), 0x1000);
        for (int offset = 0; offset < page.Length; offset++)
        {
            page[offset] = pattern[offset % pattern.Length];
        }

        for (int offset = 0; offset < page.Length; offset += 97)
        {
            page[offset] = (byte)random.Next(256);
        }
    }

    /// <summary>The bytes the dump's chunks take when every one is compressed at the recorder's normal quality (its
    /// compressors keeping up): the reference a recording under pressure is measured against.</summary>
    private static long NormalCompressedBytes(string path)
    {
        using FileStream file = File.OpenRead(path);
        GpuDumpCodec.ReadFileHeader(file, out _);
        long total = file.Position;
        byte[] buffer = new byte[1 << 16];
        byte[]? scratch = null;
        while (GpuDumpCodec.ReadChunk(file, ref buffer, ref scratch, out byte type, out int length))
        {
            total += GpuDumpCodec.EncodeChunk(type, buffer.AsSpan(0, length), new GpuDumpOptions { Path = path }.Quality).Length;
        }

        return total;
    }

    /// <summary>
    /// Compressors that fall behind make the writer compress the chunks itself at the same quality, not write them
    /// uncompressed: the dump keeps its normal size (at most 1.1x, the size of a dump whose compressors keep up), and
    /// every record still reaches it in order with its bytes (a replay reads the same). Killzone Mercenary's recordings
    /// with the CPU busy wrote 85-97% of their chunks uncompressed: 3.5-7.0 GB instead of 0.8-1.1 GB in 25 s, the
    /// writer then waited 24-42 ms per frame for the disk, the 1% low fell from 3.3 to 0.4 fps and the 8 GB limit of a
    /// recording came sooner. The worker still does not wait for the compressors held back here.
    /// </summary>
    [Fact]
    public async Task CompressorsThatFallBehindLeaveADumpOfItsNormalSizeWithEveryRecordInOrder()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump fast codec test");
        for (int i = 0; i < Draws; i++)
        {
            FillCompressiblePage(buf, i);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "fast.vsgd");
        using var compressors = new ManualResetEventSlim(false);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeCompress = () => compressors.Wait(),
        });
        Assert.NotNull(rec);
        bool finishedWithoutCompressors;
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present);
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000;
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
            finishedWithoutCompressors = SpinWait.SpinUntil(() => rec!.FramesRecorded == 1 && !rec.Recording, TimeSpan.FromSeconds(30));
        }
        finally
        {
            compressors.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(finishedWithoutCompressors, $"the GPU worker waited {result.WriterWaitMs:F0} ms for compressors held back");
        Assert.Null(result.Error);
        long normal = NormalCompressedBytes(path);
        Assert.True(result.FileBytes * 10 <= normal * 11,
            $"{result.FileBytes} bytes on disk, {result.FileBytes / (double)normal:F2}x the {normal} of a dump whose compressors keep up ({result.StoredChunks} of {result.Chunks} chunks uncompressed)");
        Assert.True(result.WriterChunks > 0, "the writer compressed no chunk itself");
        Assert.Equal(0, result.StoredChunks);
        // every draw, in order, after the memory record of its own page with that page's bytes
        int draws = 0;
        var pages = new Dictionary<uint, byte[]>();
        using var reader = new GpuDumpReader(path);
        while (reader.Next())
        {
            if (reader.Kind == GpuDumpRecord.Memory)
            {
                for (int offset = 0; offset < reader.Data.Length; offset += 0x1000)
                {
                    pages[reader.Address + (uint)offset] = reader.Data.Slice(offset, Math.Min(0x1000, reader.Data.Length - offset)).ToArray();
                }
            }
            else if (reader.Kind == GpuDumpRecord.Draw)
            {
                uint page = buf + (uint)(draws * 0x1000);
                Assert.Equal(page, ((DrawCommand)reader.Command!).IndexAddress);
                Assert.True(pages.TryGetValue(page, out byte[]? bytes), $"draw {draws}: its page is not in the dump before it");
                Assert.True(GuestMemory.ReadSpan(page, bytes!.Length).SequenceEqual(bytes), $"draw {draws}: its page's bytes differ in the dump");
                draws++;
            }
        }
        Assert.Equal(Draws, draws);
    }

    /// <summary>
    /// A recording compresses its chunks with the fast codec (Zstandard) while it records and the finished file is
    /// Brotli at the recorder's quality: the recording pays the fast codec, the file keeps the size of a dump whose
    /// compressors kept up at Brotli (at most 1.1x), with every record in order and its bytes. Killzone Mercenary at
    /// Brotli q2 kept the GPU worker waiting 24-32 ms per frame for the compression (12.9-15.7 fps instead of 18-20
    /// without compression); RenderDoc keeps LZ4 while it captures and compresses strongly when it saves. The end
    /// summary says how the file was recorded and its size before the recompression (the capture report reads them).
    /// </summary>
    [Fact]
    public async Task ARecordingUsesTheFastCodecAndTheFinishedFileIsBrotliOfTheNormalSizeWithEveryRecord()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump fast codec recording test");
        for (int i = 0; i < Draws; i++)
        {
            FillCompressiblePage(buf, i);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "recorded-fast.vsgd");
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
        });
        Assert.NotNull(rec);
        var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
        queue.Submit(present);
        for (int i = 0; i < Draws; i++)
        {
            DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
            d.IndexCount = 0x1000;
            queue.Submit(d);
        }
        queue.Submit(new PresentCommand { Frame = present.Frame });

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Null(result.Error);
        int quality = new GpuDumpOptions { Path = path }.Quality;
        // every chunk of the finished file is Brotli (or stored, where Brotli did not help)
        using (FileStream file = File.OpenRead(path))
        {
            GpuDumpCodec.ReadFileHeader(file, out _);
            byte[] head = new byte[10];
            while (file.Read(head) == head.Length)
            {
                Assert.True(head[9] is GpuDumpFormat.CodecBrotli or GpuDumpFormat.CodecStored, $"a chunk of the finished file has codec {head[9]}");
                file.Seek(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(5)), SeekOrigin.Current);
            }
        }

        long normal = NormalCompressedBytes(path);
        Assert.True(result.FileBytes * 10 <= normal * 11, $"{result.FileBytes} bytes on disk, {result.FileBytes / (double)normal:F2}x the {normal} of a dump at brotli q{quality}");
        int draws = 0;
        using var reader = new GpuDumpReader(path);
        var pages = new Dictionary<uint, byte[]>();
        while (reader.Next())
        {
            if (reader.Kind == GpuDumpRecord.Memory)
            {
                for (int offset = 0; offset < reader.Data.Length; offset += 0x1000)
                {
                    pages[reader.Address + (uint)offset] = reader.Data.Slice(offset, Math.Min(0x1000, reader.Data.Length - offset)).ToArray();
                }
            }
            else if (reader.Kind == GpuDumpRecord.Draw)
            {
                uint page = buf + (uint)(draws * 0x1000);
                Assert.Equal(page, ((DrawCommand)reader.Command!).IndexAddress);
                Assert.True(pages.TryGetValue(page, out byte[]? bytes), $"draw {draws}: its page is not in the dump before it");
                Assert.True(GuestMemory.ReadSpan(page, bytes!.Length).SequenceEqual(bytes), $"draw {draws}: its page's bytes differ in the dump");
                draws++;
            }
        }

        Assert.Equal(Draws, draws);
        Assert.NotNull(reader.Summary);
        // recorded with the fast codec, then recompressed: the summary keeps the recorded size
        Assert.StartsWith("zstd", reader.Summary!["recording-codec"] ?? "(no recording-codec in the summary)");
        Assert.True(reader.Summary.Long("recorded-bytes") > 0, $"recorded bytes in the summary: {reader.Summary["recorded-bytes"] ?? "(none)"}");
        Assert.Equal(quality.ToString(System.Globalization.CultureInfo.InvariantCulture), reader.Summary["recompress-quality"]);
    }

    /// <summary>
    /// The recompression at the stop runs on the writer after the GPU worker has ended the recording: the worker never
    /// waits for it, the recorded file (Zstandard chunks) is complete and reads every record meanwhile, and
    /// <see cref="GpuDumpRecorder.StopNow"/> (the capture's save) waits for it past its own timeout. The result says
    /// the recorded size, the chunks recompressed and the threads; the "[gpudump] saved" line has the records per
    /// frame by kind and the recompression.
    /// </summary>
    [Fact]
    public async Task TheRecompressionRunsAfterTheWorkerEndedTheRecordingAndStopNowWaitsForIt()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 200;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump recompression test");
        for (int i = 0; i < Draws; i++)
        {
            FillCompressiblePage(buf, i);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "recompress.vsgd");
        using var hold = new ManualResetEventSlim(false);
        using var reached = new ManualResetEventSlim(false);
        var recordedCodecs = new List<byte>();
        int recordedDraws = 0;
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeRecompress = recorded =>
            {
                // the recorded file, complete: its chunks and its records
                using (FileStream file = File.OpenRead(recorded))
                {
                    GpuDumpCodec.ReadFileHeader(file, out _);
                    byte[] head = new byte[10];
                    while (file.Read(head) == head.Length)
                    {
                        recordedCodecs.Add(head[9]);
                        file.Seek(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(5)), SeekOrigin.Current);
                    }
                }

                using (var reader = new GpuDumpReader(recorded))
                {
                    while (reader.Next())
                    {
                        if (reader.Kind == GpuDumpRecord.Draw)
                        {
                            recordedDraws++;
                        }
                    }
                }

                reached.Set();
                hold.Wait();
            },
        });
        Assert.NotNull(rec);
        GpuDumpResult? stopped = null;
        Task? stopping = null;
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present);
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000;
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
            Assert.True(reached.Wait(TimeSpan.FromSeconds(30)), "the recompression never started");
            // the worker is done with the recording while the recompression is held
            Assert.False(rec!.Recording);
            Assert.Equal(1, rec.FramesRecorded);
            Assert.True(rec.WorkerFinished);
            Assert.False(rec.Completion.IsCompleted);
            // StopNow with a timeout shorter than the recompression still returns its result
            stopping = Task.Run(() => stopped = rec.StopNow(1));
            bool returnedEarly = await Task.WhenAny(stopping, Task.Delay(200)) == stopping;
            Assert.False(returnedEarly && stopped == null, "StopNow gave up while the recompression ran");
        }
        finally
        {
            hold.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        await stopping!.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Same(result, stopped);
        Assert.Null(result.Error);
        Assert.Equal(Draws, recordedDraws);
        Assert.Contains(GpuDumpFormat.CodecZstd, recordedCodecs);
        Assert.DoesNotContain(GpuDumpFormat.CodecBrotli, recordedCodecs);
        Assert.Equal(GpuDumpFormat.CodecZstd, result.RecordingCodec);
        Assert.Equal(GpuDumpRecorder.FastLevel, result.RecordingLevel);
        Assert.Equal(recordedCodecs.Count, result.RecompressedChunks);
        Assert.True(result.RecompressThreads >= 1);
        Assert.True(result.RecordedBytes > 0 && result.FileBytes == new FileInfo(path).Length);
        Assert.False(File.Exists(path + ".recompress"));
        string line = result.ToString();
        Assert.Contains("records per frame", line);
        Assert.Contains("guest memory", line);
        Assert.Contains("uniform blocks", line);
        Assert.Contains($"recorded with zstd {GpuDumpRecorder.FastLevel}", line);
        Assert.Contains("recompressed to brotli q2 at the stop", line);
        Assert.True(result.CommandBytes > 0 && result.ProgramBytes > 0, $"commands {result.CommandBytes}, programs {result.ProgramBytes} bytes");
    }

    /// <summary>A recording asked for Brotli while it records (the codec before the fast one) writes Brotli chunks and
    /// is not recompressed: the old path stays as it was.</summary>
    [Fact]
    public async Task ARecordingAskedForBrotliIsNotRecompressed()
    {
        const int Draws = 50;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump brotli recording test");
        for (int i = 0; i < Draws; i++)
        {
            FillCompressiblePage(buf, i);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "brotli.vsgd");
        bool recompressed = false;
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = 16 << 10,
            RecordingCodec = GpuDumpFormat.CodecBrotli,
            BeforeRecompress = _ => recompressed = true,
        });
        Assert.NotNull(rec);
        var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
        queue.Submit(present);
        for (int i = 0; i < Draws; i++)
        {
            DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
            d.IndexCount = 0x1000;
            queue.Submit(d);
        }
        queue.Submit(new PresentCommand { Frame = present.Frame });
        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Null(result.Error);
        Assert.False(recompressed);
        Assert.Equal(0, result.RecompressedChunks);
        Assert.Equal(result.RecordedBytes, result.FileBytes);
        using var reader = new GpuDumpReader(path);
        while (reader.Next())
        {
        }

        Assert.Equal("brotli 2", reader.Summary!["recording-codec"]);
        Assert.Null(reader.Summary["recorded-bytes"]);
    }

    /// <summary>
    /// The GPU worker's wait for the writer is split by what held the writer: the disk (a writer held before it
    /// writes) or the compression (its own fast compression held, the compressors held too). The "[gpudump] saved"
    /// line and the dump's end summary (the capture report) carry both and the chunks per codec: the report's "waiting
    /// for the compression" was wrong once compressors that fall behind no longer stop the worker.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWorkersWaitIsSplitBetweenTheWritersCompressionAndTheDisk(bool compression)
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump wait split test");
        for (int i = 0; i < Draws; i++)
        {
            FillCompressiblePage(buf, i);
        }

        using var queue = new GpuQueue();
        queue.Backend = new GpuDumpTests.FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, compression ? "split-compress.vsgd" : "split-disk.vsgd");
        using var hold = new ManualResetEventSlim(false);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeCompress = compression ? () => hold.Wait() : null,
            BeforeWriterCompress = compression ? () => hold.Wait() : null,
            BeforeWrite = compression ? null : () => hold.Wait(),
        });
        Assert.NotNull(rec);
        bool waited;
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present);
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = GpuDumpTests.Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000;
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
            waited = SpinWait.SpinUntil(() => rec!.WaitingForWriter, TimeSpan.FromSeconds(30));
        }
        finally
        {
            hold.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(waited, "the GPU worker never waited for the writer");
        Assert.Null(result.Error);
        double held = compression ? result.WriterWaitCompressMs : result.WriterWaitDiskMs;
        Assert.True(held > 0, $"none of the worker's {result.WriterWaitMs:F3} ms wait is charged to the {(compression ? "compression" : "disk")}");
        Assert.True(result.WriterWaitCompressMs + result.WriterWaitDiskMs <= result.WriterWaitMs + 0.5,
            $"{result.WriterWaitCompressMs:F3} + {result.WriterWaitDiskMs:F3} ms charged of a {result.WriterWaitMs:F3} ms wait");
        string line = result.ToString();
        Assert.Contains("waiting for the writer: ", line);
        Assert.Contains(" compressing, ", line);
        Assert.Contains(" on the disk)", line);
        Assert.Contains($"chunks (brotli q2) {result.Chunks - result.WriterChunks - result.StoredChunks} by the compressors, {result.WriterChunks} by the writer, {result.StoredChunks} uncompressed", line);
        using var reader = new GpuDumpReader(path);
        while (reader.Next())
        {
        }

        Assert.NotNull(reader.Summary);
        Assert.Equal(result.Chunks.ToString(System.Globalization.CultureInfo.InvariantCulture), reader.Summary!["chunks"]);
        Assert.Equal(result.WriterChunks.ToString(System.Globalization.CultureInfo.InvariantCulture), reader.Summary["chunks-writer"]);
        Assert.Equal(result.StoredChunks.ToString(System.Globalization.CultureInfo.InvariantCulture), reader.Summary["chunks-stored"]);
        Assert.NotNull(reader.Summary["recorder-wait-compress-ms"]);
        Assert.NotNull(reader.Summary["recorder-wait-disk-ms"]);
    }
}
