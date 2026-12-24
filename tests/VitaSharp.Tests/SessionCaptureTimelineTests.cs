using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>
/// timeline.tsv of the F8 capture: one line per present, now with the GPU worker's time in commands and its own CPU
/// since the previous present (workerMs, workerCpuMs), so a slow stretch tells CPU work on the worker from wall time
/// without CPU (Call of Duty Declassified's 52 ms per frame could not be split from the capture).
/// </summary>
public sealed class SessionCaptureTimelineTests
{
    [Fact]
    public void EachLineHasTheWorkersTimeAndCpu()
    {
        var info = new PresentInfo
        {
            Present = 10534,
            Flip = 10530,
            VBlank = 21000,
            GuestUs = 351_000_000,
            FlipNs = 2_000_000,
            PresentNs = 3_000_000,
            IntervalMs = 116,
            GpuMs = 12.07f,
            Draws = 900,
            Scenes = 4,
            Hitch = "gpuWorker",
            HitchMs = 90,
            Address = 0x81000000,
            SrcW = 960,
            SrcH = 544,
            WorkerMs = 52.3f,
            WorkerCpuMs = 17f,
        };

        string line = SessionCapture.TimelineLine(info, FramesFile.FlagPreRoll, 4096, 1_000_000);
        string[] header = SessionCapture.TimelineHeader.TrimStart('#', ' ').Split('\t');
        string[] fields = line.Split('\t');

        Assert.Contains("workerMs", header);
        Assert.Contains("workerCpuMs", header);
        Assert.Equal(header.Length, fields.Length);
        Assert.Equal("52.30", fields[Array.IndexOf(header, "workerMs")]);
        Assert.Equal("17.00", fields[Array.IndexOf(header, "workerCpuMs")]);
        Assert.Equal("1", fields[Array.IndexOf(header, "preroll")]);
        Assert.Equal("4096", fields[Array.IndexOf(header, "pictureBytes")]);
        Assert.Equal("1.000", fields[Array.IndexOf(header, "flipMs")]);
    }

    /// <summary>The columns before the new ones stay where they were (readers that count columns).</summary>
    [Fact]
    public void TheOldColumnsKeepTheirPlaces()
    {
        Assert.StartsWith("# present\tflip\tvblank\tguestUs\tflipMs\tpresentMs\tintervalMs\tgpuMs\tdraws\tscenes\tnewShaders\tnewPipelines\thitch\thitchMs\tfb\tsize\tpreroll\tpictureBytes\tvisTests\tvisVisible\t",
            SessionCapture.TimelineHeader);
    }
}
