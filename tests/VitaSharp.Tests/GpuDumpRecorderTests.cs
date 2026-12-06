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
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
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
        using var compressors = new ManualResetEventSlim(false);
        long before = FrameLedger.Total(FrameLedger.Cat.DumpWait);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = Path.Combine(_dir, "wait.vsgd"),
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeCompress = () => compressors.Wait(),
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
            // the compressors are held back by the test: the worker blocks in the hand-over (no host timing decides it)
            Assert.True(SpinWait.SpinUntil(() => rec!.WaitingForWriter, TimeSpan.FromSeconds(30)), "the GPU worker never waited for the writer");
        }
        finally
        {
            compressors.Set();
        }

        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(result.Error);
        Assert.True(result.WriterWaitMs > 0, "the worker waited for the writer");
        double chargedMs = (FrameLedger.Total(FrameLedger.Cat.DumpWait) - before) * 1000.0 / Stopwatch.Frequency;
        Assert.True(chargedMs >= result.WriterWaitMs - 0.001, $"dumpWait got {chargedMs:F3} ms of the worker's {result.WriterWaitMs:F3} ms wait");
    }
}
