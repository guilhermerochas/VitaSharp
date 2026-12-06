using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// "Gravar tudo" when the game process dies while recording (a native crash, a kill): the folder must hold, on disk,
/// what was recorded until about a second before, and say that a recording was in progress. Before, frames.vsfr and
/// gpu.vsgd stayed in 1 MB process buffers, input.tsv was written only at the stop and nothing marked the recording as
/// open: a crash left a folder without input, without the last frames and without anything to close it from
/// (a Killzone crash left a folder with no log, report or reason). The process is not killed here: the recording is
/// read from disk while it still runs, as a process that died at that moment would have left it, and the readers are
/// given every prefix of a file, as a crash can cut it anywhere.
/// </summary>
[Collection("guest")]
public sealed class SessionCaptureCrashTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "capturecrash");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-capturecrash-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        _harness.Dispose();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private SessionCapture NewCapture(string root, Action<IPresentTap?> setTap) => new(_harness.Emu, new SessionCaptureOptions
    {
        Root = root,
        SetPresentTap = setTap,
        StartState = false,
        GpuDump = false,
        Zip = false,
        Threads = () => "no threads",
        Info = () => "test info",
    });

    /// <summary>A file the recording process still holds open, read as it is on disk now (a copy that shares it).</summary>
    private static byte[] OnDisk(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// While a recording runs, its control file sits next to its folder in the captures root with the process, the
    /// folder, the session log and the log's length at the start; the end of the stop removes it, and session.txt says
    /// the recording had it and how often its files were flushed (the F8 line).
    /// </summary>
    [Fact]
    public void ARecordingInProgressHasAControlFileUntilItsStop()
    {
        string root = Path.Combine(_harness.Root, "captures_control");
        IPresentTap? tap = null;
        SessionCapture cap = NewCapture(root, t => tap = t);
        try
        {
            Assert.True(cap.Start("test"));
            HleHarness.Until(() => cap.IsRecording && tap != null, "the recording to start");
            string[] open = Directory.GetFiles(root, "*.capture-open");
            string control = Assert.Single(open);
            Assert.Equal(cap.Dir + ".capture-open", control);
            string text = File.ReadAllText(control);
            Assert.StartsWith("VitaSharp capture in progress\n", text);
            Assert.Contains($"\npid: {Environment.ProcessId}\n", text);
            Assert.Contains($"\nfolder: {cap.Dir}\n", text);
            Assert.Contains("\nlog-offset: ", text);
            Assert.Contains("\nflush-interval-ms: 1000\n", text);
            Assert.Contains("\nreason: test\n", text);

            Assert.True(cap.Stop("test end"));
            Assert.True(cap.Idle.Wait(120_000), "the recording was not saved");
            Assert.Empty(Directory.GetFiles(root, "*.capture-open"));
            string session = File.ReadAllText(Path.Combine(cap.Dir!, "session.txt"));
            Assert.Contains($"crash-safe: control file {Path.GetFileName(cap.Dir!)}.capture-open while recording (removed at the end of the stop); frames.vsfr and input.tsv flushed every 1000 ms: ", session);
            // the control file holds this computer's paths: it never goes into the folder
            Assert.False(File.Exists(Path.Combine(cap.Dir!, Path.GetFileName(control))));
        }
        finally
        {
            cap.Hurry();
            cap.Dispose();
        }
    }

    /// <summary>
    /// A recording that is never stopped (the process dies): frames.vsfr has every presented frame and input.tsv every
    /// event on disk about a second later, readable to the last complete record. Before, both stayed in the process
    /// (frames.vsfr: only its 1 MB buffer; input.tsv: not written until the stop). The neighbour that cannot change:
    /// the stop then writes input.tsv whole, the same as without the crash-safe appends (one header, every event once).
    /// </summary>
    [Fact]
    public void ARecordingCutByACrashHasItsFramesAndInputOnDisk()
    {
        string root = Path.Combine(_harness.Root, "captures_cut");
        IPresentTap? tap = null;
        SessionCapture cap = NewCapture(root, t => tap = t);
        try
        {
            Assert.True(cap.Start("test"));
            HleHarness.Until(() => cap.IsRecording && tap != null, "the recording to start");
            const int Width = 16, Height = 8, Frames = 5;
            byte[] px = new byte[Width * Height * 4];
            for (int f = 0; f < Frames; f++)
            {
                for (int i = 0; i < px.Length; i++)
                {
                    px[i] = (byte)(i * 3 + f * 11);
                }

                tap!.OnPresent(new PresentInfo { Present = f + 1, Flip = f, PresentNs = CaptureClock.NowNs, Hitch = "" }, px, Width, Height);
            }

            cap.NoteKey("crash-test-key");
            string frames = Path.Combine(cap.Dir!, "frames.vsfr");
            string input = Path.Combine(cap.Dir!, "input.tsv");
            string cutFrames = Path.Combine(_harness.Root, "cut.vsfr");
            int framesOnDisk = -1;
            string inputOnDisk = "";
            HleHarness.Until(() =>
            {
                try
                {
                    File.WriteAllBytes(cutFrames, OnDisk(frames));
                    framesOnDisk = FramesFile.ReadIndex(cutFrames).Count;
                    inputOnDisk = File.Exists(input) ? System.Text.Encoding.UTF8.GetString(OnDisk(input)) : "";
                }
                catch (Exception e) when (e is IOException or InvalidDataException)
                {
                    return false;
                }

                return framesOnDisk == Frames && inputOnDisk.Contains("crash-test-key", StringComparison.Ordinal);
            }, "the frames and the input to reach the disk while recording");
            var read = FramesFile.ReadAll(cutFrames).ToList();
            Assert.Equal(Frames, read.Count);
            Assert.All(read, r => Assert.NotNull(r.Picture));
            Assert.StartsWith(InputEvent.Header, inputOnDisk);
            Assert.Contains("start test", inputOnDisk);

            Assert.True(cap.Stop("test end"));
            Assert.True(cap.Idle.Wait(120_000), "the recording was not saved");
            string[] lines = File.ReadAllLines(input);
            Assert.Equal(InputEvent.Header, lines[0]);
            Assert.Single(lines, l => l == InputEvent.Header);
            Assert.Single(lines, l => l.Contains("crash-test-key", StringComparison.Ordinal));
            Assert.Single(lines, l => l.Contains("stop test end", StringComparison.Ordinal));
            Assert.Equal(Frames, FramesFile.ReadIndex(frames).Count);
        }
        finally
        {
            cap.Hurry();
            cap.Dispose();
        }
    }

    /// <summary>
    /// frames.vsfr cut at every byte (a crash cuts it anywhere, its header included): the index has the records that
    /// end before the cut, every one of their pictures decodes, and nothing throws. Before, a file cut inside its
    /// 12-byte header threw "not a VitaSharp frames file".
    /// </summary>
    [Fact]
    public void AFramesFileCutAtAnyByteReadsItsCompleteRecords()
    {
        Directory.CreateDirectory(_dir);
        const int Width = 8, Height = 4;
        var whole = new MemoryStream();
        FramesFile.WriteHeader(whole);
        var ends = new List<long>();
        var enc = new FramesFile.Encoder();
        for (int f = 0; f < 4; f++)
        {
            byte[] px = new byte[Width * Height * 4];
            for (int i = 0; i < px.Length; i++)
            {
                px[i] = (byte)(i + f * 5);
            }

            (byte[] data, byte flags) = enc.Encode(px, Width, Height);
            FramesFile.WriteRecord(whole, new PresentInfo { Present = f + 1, Hitch = f == 2 ? "fileIo" : "" }, flags, data);
            ends.Add(whole.Length);
        }

        byte[] bytes = whole.ToArray();
        string path = Path.Combine(_dir, "cut.vsfr");
        for (int cut = 0; cut <= bytes.Length; cut++)
        {
            File.WriteAllBytes(path, bytes[..cut]);
            int complete = ends.Count(e => e <= cut);
            List<FramesFile.Frame> index = FramesFile.ReadIndex(path);
            Assert.True(complete == index.Count, $"cut at {cut}: {index.Count} records, {complete} complete");
            var all = FramesFile.ReadAll(path).ToList();
            Assert.Equal(complete, all.Count);
            Assert.All(all, r => Assert.NotNull(r.Picture));
        }

        // another file is still refused
        File.WriteAllBytes(path, "NOTFRAMES123"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => FramesFile.ReadIndex(path));
    }

    /// <summary>
    /// gpu.vsgd cut at every byte: inside the file header, a chunk header, a Brotli payload or a stored one. The reader
    /// never throws and gives the records of the chunks that end before the cut. Before, a file cut inside its header
    /// threw; the chunk cuts read to the cut already (kept as the neighbour).
    /// </summary>
    [Fact]
    public void AGpuDumpCutAtAnyByteReadsItsCompleteChunks()
    {
        var whole = new MemoryStream();
        GpuDumpCodec.WriteFileHeader(whole, new GpuDumpHeader { ["title-id"] = "TEST00000" });
        long headerEnd = whole.Length;
        var chunkEnds = new List<(long End, int Records)>();
        byte[]? scratch = null;
        long firstChunk = whole.Length;
        // a Brotli chunk (zeros compress), a stored one (quality 0) and another Brotli one
        foreach ((int quality, int records, byte fill) in new[] { (3, 3, (byte)0), (0, 2, (byte)0x5A), (3, 4, (byte)0) })
        {
            var buffer = new DumpBuffer();
            for (int i = 0; i < records; i++)
            {
                byte[] data = new byte[700];
                Array.Fill(data, fill);
                buffer.U8((byte)GpuDumpRecord.Memory);
                buffer.U32(0x81000000u + (uint)(i * 0x1000));
                buffer.Var((ulong)data.Length);
                buffer.Bytes(data);
            }

            GpuDumpCodec.WriteChunk(whole, GpuDumpFormat.ChunkRecords, buffer.Span, quality, ref scratch);
            chunkEnds.Add((whole.Length, records));
        }

        byte[] bytes = whole.ToArray();
        Assert.Equal(GpuDumpFormat.CodecBrotli, bytes[firstChunk + 9]); // the first chunk is a Brotli one
        for (int cut = 0; cut <= bytes.Length; cut++)
        {
            int expected = chunkEnds.Where(c => c.End <= cut).Sum(c => c.Records);
            int read = 0;
            using (var reader = new GpuDumpReader(new MemoryStream(bytes[..cut])))
            {
                while (reader.Next())
                {
                    Assert.Equal(GpuDumpRecord.Memory, reader.Kind);
                    Assert.Equal(700, reader.Data.Length);
                    read++;
                }

                if (cut >= headerEnd)
                {
                    Assert.Equal("TEST00000", reader.Header["title-id"]);
                }
            }

            Assert.True(expected == read, $"cut at {cut}: {read} records, {expected} in complete chunks");
        }

        // another file is still refused
        Assert.Throws<InvalidDataException>(() => new GpuDumpReader(new MemoryStream("NOTADUMP"u8.ToArray())));
    }
}
