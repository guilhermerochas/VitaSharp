using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The "PERF capture" line (item 379: make F8 lighter on the phone, which first needs what each part of a recording
/// costs there): host ms per frame of each part of the capture with its thread and bytes per second, the parts summed,
/// and the queues; no line and nothing counted while no capture runs.
/// </summary>
[Collection(CaptureCostCollection.Name)]
public sealed class CaptureCostTests
{
    private static long Ticks(double ms) => (long)Math.Round(ms * Stopwatch.Frequency / 1000);

    private static CaptureCost.Snapshot Snapshot(long frames, double seconds, long dropped = 0, params (CaptureCost.Part Part, double Ms, long Bytes, long Calls)[] parts)
    {
        var snapshot = new CaptureCost.Snapshot { Frames = frames, Timestamp = Ticks(seconds * 1000), Dropped = dropped };
        foreach ((CaptureCost.Part part, double ms, long bytes, long calls) in parts)
        {
            snapshot.Ticks[(int)part] = Ticks(ms);
            snapshot.Bytes[(int)part] = bytes;
            snapshot.Calls[(int)part] = calls;
        }

        return snapshot;
    }

    [Fact]
    public void TheLineGivesEachPartsMsPerFrameThreadAndBytesAndTheirSum()
    {
        CaptureCost.Snapshot from = Snapshot(100, 10);
        // 60 frames in 2 s
        CaptureCost.Snapshot to = Snapshot(160, 12, 3,
            (CaptureCost.Part.DumpCompress, 30, 2 << 20, 4),
            (CaptureCost.Part.Log, 6, 120 << 10, 900),
            (CaptureCost.Part.Input, 3, 0, 40),
            (CaptureCost.Part.StatesHeld, 12, 0, 1));
        string? line = CaptureCost.Line("recording, the last window", from, to, window: true, 48, 3);
        Assert.NotNull(line);
        Assert.StartsWith("PERF capture (recording, the last window, 2.0 s, 60 frames): 0.85 host ms/frame in all (the parts below summed) = ", line, StringComparison.Ordinal);
        Assert.Contains("GPU dump compress 0.50 on thread pool (1024 KB/s)", line, StringComparison.Ordinal);
        Assert.Contains("log 0.10 on every thread that logs (60 KB/s)", line, StringComparison.Ordinal);
        Assert.Contains("input 0.05 on input threads and capture encoder (20.0/s)", line, StringComparison.Ordinal);
        Assert.Contains("game held for the states 0.20 on game threads (stopped) (0.5/s)", line, StringComparison.Ordinal);
        // a part that did not run is not listed
        Assert.DoesNotContain("frames copy", line, StringComparison.Ordinal);
        Assert.DoesNotContain("GPU dump record", line, StringComparison.Ordinal);
        Assert.Contains("3 pictures dropped", line, StringComparison.Ordinal);
        Assert.Contains(" of 48, ", line, StringComparison.Ordinal);
        Assert.Contains("GPU dump chunks waiting max ", line, StringComparison.Ordinal);
        // the parts add up to the total
        double total = double.Parse(Regex.Match(line, @"(\d+\.\d\d) host ms/frame in all").Groups[1].Value, CultureInfo.InvariantCulture);
        double sum = Regex.Matches(line, @" (\d+\.\d\d) on ").Sum(m => double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.Equal(total, sum, 2);
    }

    [Fact]
    public void AWindowWhereNothingOfTheCaptureRanHasNoLine()
    {
        CaptureCost.Snapshot from = Snapshot(100, 10, 0, (CaptureCost.Part.FrameCopy, 5, 1000, 3));
        CaptureCost.Snapshot to = Snapshot(160, 12, 0, (CaptureCost.Part.FrameCopy, 5, 1000, 3));
        Assert.Null(CaptureCost.Line("recording, the last window", from, to, window: true, 48, 3));
    }

    /// <summary>Without a capture the timers do not read the clock and count nothing (also the log's lines); with
    /// one they do. Other captures may run beside it: only what this test adds is checked.</summary>
    [Fact]
    public void NothingIsCountedWithoutACapture()
    {
        Assert.False(CaptureCost.Active, "a capture of another test is still running");
        Assert.Equal(0, CaptureCost.Begin());
        CaptureCost.Snapshot before = CaptureCost.Take(0);
        CaptureCost.End(CaptureCost.Part.DumpWait, CaptureCost.Begin(), 12345);
        Log.Info("capture cost test: a line without a capture");
        CaptureCost.Snapshot after = CaptureCost.Take(0);
        Assert.Equal(before.Bytes[(int)CaptureCost.Part.DumpWait], after.Bytes[(int)CaptureCost.Part.DumpWait]);
        Assert.Equal(before.Calls[(int)CaptureCost.Part.Log], after.Calls[(int)CaptureCost.Part.Log]);
        CaptureCost.Started();
        try
        {
            Assert.True(CaptureCost.Active);
            long begin = CaptureCost.Begin();
            Assert.NotEqual(0, begin);
            CaptureCost.End(CaptureCost.Part.DumpWait, begin, 12345);
            Log.Info("capture cost test: a line with a capture");
            CaptureCost.Snapshot counted = CaptureCost.Take(0);
            Assert.True(counted.Bytes[(int)CaptureCost.Part.DumpWait] - after.Bytes[(int)CaptureCost.Part.DumpWait] >= 12345);
            Assert.True(counted.Calls[(int)CaptureCost.Part.Log] > after.Calls[(int)CaptureCost.Part.Log]);
        }
        finally
        {
            CaptureCost.Stopped();
        }

        Assert.False(CaptureCost.Active);
    }

    /// <summary>The queues' window maximum starts again at every window line; the recording's at its start.</summary>
    [Fact]
    public void TheWindowLineTakesTheQueuesMaximumAndStartsItAgain()
    {
        CaptureCost.Snapshot from = Snapshot(0, 0);
        CaptureCost.Snapshot to = Snapshot(30, 1, 0, (CaptureCost.Part.FrameEncode, 1, 100, 30));
        CaptureCost.Take(0, recordingStart: true);
        CaptureCost.FrameQueue(7);
        CaptureCost.DumpQueue(2);
        Assert.Contains("frame encoder queue max 7 of 48", CaptureCost.Line("w", from, to, window: true, 48, 3), StringComparison.Ordinal);
        Assert.Contains("GPU dump chunks waiting max 0 of 3", CaptureCost.Line("w", from, to, window: true, 48, 3), StringComparison.Ordinal);
        Assert.Contains("frame encoder queue max 7 of 48", CaptureCost.Line("r", from, to, window: false, 48, 3), StringComparison.Ordinal);
        Assert.Contains("GPU dump chunks waiting max 2 of 3", CaptureCost.Line("r", from, to, window: false, 48, 3), StringComparison.Ordinal);
    }
}

/// <summary>The capture's cost counters are process-wide: their tests do not run beside other tests.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CaptureCostCollection
{
    public const string Name = "capture cost";
}
