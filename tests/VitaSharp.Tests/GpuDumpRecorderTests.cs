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
}
