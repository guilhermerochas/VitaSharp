using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// The report (report.txt, CaptureAnalyzer) of a "Gravar tudo" capture whose process died while it recorded: the
/// folder has what reached the disk before the crash (frames.vsfr and gpu.vsgd cut anywhere, input.tsv with a cut last
/// line, no timeline.tsv, no context.txt and no session.txt of the stop) and crash.txt, written by whoever closed it
/// afterwards. The report has to read every file to its last complete record, show the frames and the contact sheet
/// of what was recorded, and say first how the process ended. Before, a frames.vsfr cut inside its header threw, the
/// contact sheet needed timeline.tsv (written only by the stop) and nothing said the process had crashed.
/// </summary>
public sealed class CaptureCrashReportTests : IDisposable
{
    private const int Frames = 6;
    private const int Width = 16;
    private const int Height = 16;
    private const long FrameNs = 33_333_333;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-capturecrashreport-" + Guid.NewGuid().ToString("N"));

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

    /// <summary>frames.vsfr with <paramref name="frames"/> records, as bytes (header first).</summary>
    internal static byte[] FramesBytes(int frames)
    {
        using var stream = new MemoryStream();
        FramesFile.WriteHeader(stream);
        var encoder = new FramesFile.Encoder();
        for (int i = 0; i < frames; i++)
        {
            byte[] picture = new byte[Width * Height * 4];
            for (int p = 0; p < picture.Length; p++)
            {
                picture[p] = (byte)(p * 7 + i * 29);
            }

            (byte[] data, byte flags) = encoder.Encode(picture, Width, Height);
            var info = new PresentInfo { Present = i + 1, Flip = i, PresentNs = (i + 1) * FrameNs, IntervalMs = 33.3f, Hitch = "" };
            FramesFile.WriteRecord(stream, info, flags, data);
        }

        return stream.ToArray();
    }

    /// <summary>gpu.vsgd with one chunk of <paramref name="frames"/> presents and the start of a second chunk, as bytes.</summary>
    internal static byte[] DumpBytesCutInsideAChunk(int frames)
    {
        using var stream = new MemoryStream();
        GpuDumpCodec.WriteFileHeader(stream, new GpuDumpHeader { ["title-id"] = "TEST00000" });
        byte[] whole = PresentsChunk(1, frames);
        stream.Write(whole);
        byte[] next = PresentsChunk(frames + 1, 3);
        stream.Write(next, 0, next.Length / 2);
        return stream.ToArray();
    }

    private static byte[] PresentsChunk(int first, int count)
    {
        var records = new DumpBuffer(1 << 12);
        for (int i = first; i < first + count; i++)
        {
            records.U8((byte)GpuDumpRecord.Present);
            records.U32(0x60000000);
            records.U32(960);
            records.U32(960);
            records.U32(544);
            records.U32(0);
            GpuDumpCodec.WritePresentInfo(records, (i - 1) * 33_333, i - 1, i);
        }

        return GpuDumpCodec.EncodeChunk(GpuDumpFormat.ChunkRecords, records.Buffer.AsSpan(0, records.Length), 1);
    }

    /// <summary>A capture folder as a crash leaves it: no file of the stop, every recorded file cut.</summary>
    private string CutCapture(string name, byte[] frames)
    {
        string dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "frames.vsfr"), frames);
        File.WriteAllBytes(Path.Combine(dir, "gpu" + GpuDumpFormat.Extension), DumpBytesCutInsideAChunk(Frames));
        // input.tsv as appended while recording: the last line cut by the crash
        File.WriteAllText(Path.Combine(dir, "input.tsv"), InputEvent.Header + "\n"
            + new InputEvent("mark", FrameNs, 0, 0, "start test") + "\n"
            + new InputEvent("pad", 2 * FrameNs, 33_333, 1, "0 0x00000010 128 128 128 128") + "\n"
            + "pad\t1000");
        File.WriteAllText(Path.Combine(dir, "log.txt"), "[capture] recording\n[native crash reporter] FATAL native exception 0xC0000005 at test.dll+0x1234\n");
        return dir;
    }

    /// <summary>
    /// A crash cut frames.vsfr inside its 7th record, gpu.vsgd inside its 2nd chunk and input.tsv inside its last line:
    /// the report shows the 6 complete frames, the 6 presents of the complete chunk, the input read to its last whole
    /// line and the contact sheet (frames.png) of the 6 frames. Before, the contact sheet took its frame count from
    /// timeline.tsv, which only the stop writes: a cut capture had none.
    /// </summary>
    [Fact]
    public void TheReportOfACutCaptureReadsEachFileToItsLastCompleteRecord()
    {
        byte[] frames = FramesBytes(Frames + 1);
        int seventh = FramesBytes(Frames).Length;
        string dir = CutCapture("cut", frames[..(seventh + (frames.Length - seventh) / 2)]);

        string report = CaptureAnalyzer.Analyze(dir, quiet: true);

        Assert.Contains($"frames: {Frames} presented (0 in the pre-roll, before the recording start)", report);
        Assert.Contains($"GPU dump: {Frames} frames, presents 1-{Frames}", report);
        Assert.Contains("input: 1 pad, 0 touch", report);
        Assert.DoesNotContain("unreadable", report);
        Assert.Contains("contact sheet: frames.png (6 frames across the recording", report);
        Assert.True(File.Exists(Path.Combine(dir, "frames.png")), "no contact sheet");
    }

    /// <summary>
    /// A crash right after the recording started: frames.vsfr cut inside its 12-byte header. The report says no frame
    /// was presented and reads the rest. Before, the analysis threw "not a VitaSharp frames file" and wrote no report.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(11)]
    public void TheReportOfACaptureCutInsideTheFramesHeaderHasNoFrames(int cut)
    {
        string dir = CutCapture("header" + cut, FramesBytes(0)[..cut]);

        string report = CaptureAnalyzer.Analyze(dir, quiet: true);

        Assert.Contains("frames: 0 presented", report);
        Assert.Contains($"GPU dump: {Frames} frames", report);
        Assert.True(File.Exists(Path.Combine(dir, "report.txt")), "no report.txt");
    }

    /// <summary>
    /// crash.txt in the folder (a capture closed after its process died): the report's first section after the title
    /// says so, with the exit code, the reason, where it crashed and the last log lines, before the frames.
    /// </summary>
    [Fact]
    public void TheReportOfACrashedCaptureSaysFirstHowTheProcessEnded()
    {
        string dir = CutCapture("crash", FramesBytes(Frames));
        File.WriteAllLines(Path.Combine(dir, "crash.txt"),
        [
            "VitaSharp crash: the game process died while recording; this capture was salvaged after a crash by the launcher",
            "exit: exit code 0xC0000005 (access violation)",
            "reason: native exception 0xC0000005 at test.dll+0x1234",
            "where: test.dll+0x1234",
            "crash record (native-crash.bin): none for this process (no record file, or a later session took it)",
            "last log lines (2, oldest first):",
            "  [capture] recording",
            "  [native crash reporter] FATAL native exception 0xC0000005 at test.dll+0x1234",
        ]);

        string report = CaptureAnalyzer.Analyze(dir, quiet: true);

        int crash = report.IndexOf("Crash (salvaged after a crash: the game process died while recording; crash.txt has its crash record):", StringComparison.Ordinal);
        Assert.True(crash > 0, "no Crash section:\n" + report);
        Assert.True(crash < report.IndexOf("frames: ", StringComparison.Ordinal), "the Crash section is not before the frames");
        Assert.Contains("  exit: exit code 0xC0000005 (access violation)", report);
        Assert.Contains("  reason: native exception 0xC0000005 at test.dll+0x1234", report);
        Assert.Contains("  where: test.dll+0x1234", report);
        Assert.Contains("    [native crash reporter] FATAL native exception 0xC0000005 at test.dll+0x1234", report);
        Assert.DoesNotContain("crash record (native-crash.bin)", report[crash..report.IndexOf("frames: ", StringComparison.Ordinal)]);
    }

    /// <summary>
    /// The neighbour that cannot change: a capture stopped in order (session.txt, timeline.tsv, no crash.txt) has no
    /// Crash section, and its contact sheet still takes its frame count from timeline.tsv.
    /// </summary>
    [Fact]
    public void AnOrderlyCaptureHasNoCrashSectionAndItsSheetFromTheTimeline()
    {
        string dir = CutCapture("orderly", FramesBytes(Frames));
        File.WriteAllText(Path.Combine(dir, "session.txt"), "title-id: TEST00000\ntitle: Test\nstart-ns: 0\n");
        // a timeline of 3 rows: the sheet picks its cells among the first 3 frames, as before
        File.WriteAllText(Path.Combine(dir, "timeline.tsv"), "# present\n1\n2\n3\n");

        string report = CaptureAnalyzer.Analyze(dir, quiet: true);

        Assert.DoesNotContain("Crash (", report);
        Assert.Contains($"frames: {Frames} presented", report);
        Assert.Contains("contact sheet: frames.png (3 frames across the recording", report);
    }
}
