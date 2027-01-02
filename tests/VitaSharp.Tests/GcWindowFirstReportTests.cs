using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// "PERF gc window" in a run that reports once (Util/GcWindow.cs): a headless measurement shorter than the periodic
/// summary (~80 s on the desktop) gets its only report at the end, and the window line needed a mark from an earlier
/// report, so the run had no GC numbers at all (and nothing that depends on the line: the pacer's split, the longest
/// young GC). The first report covers the stretch since the first presented frame; the reports after it, as before,
/// the stretch since the previous one. In the pacer's collection: the window is process-wide.
/// </summary>
[Collection(GcPacerCollection.Name)]
public sealed class GcWindowFirstReportTests : IDisposable
{
    public GcWindowFirstReportTests() => GcWindow.ResetForTests();

    public void Dispose() => GcWindow.ResetForTests();

    [Fact]
    public void TheFirstReportCoversTheRunSinceTheFirstFrame()
    {
        for (long frame = 0; frame < 5; frame++)
        {
            GcWindow.OnPresent(frame);
        }

        string? first = GcWindow.Line(5);
        Assert.NotNull(first);
        Assert.StartsWith("PERF gc window (frames 0-5, ", first, StringComparison.Ordinal);
        Assert.Contains("longest young GC", first, StringComparison.Ordinal);

        // the next report: the stretch since the first one
        for (long frame = 5; frame < 9; frame++)
        {
            GcWindow.OnPresent(frame);
        }

        string? second = GcWindow.Line(9);
        Assert.NotNull(second);
        Assert.StartsWith("PERF gc window (frames 5-9, ", second, StringComparison.Ordinal);
    }

    /// <summary>A report with no frame presented since the start (or since the last report) still has no line.</summary>
    [Fact]
    public void NoFrameNoLine()
    {
        Assert.Null(GcWindow.Line(0));
        GcWindow.OnPresent(0);
        Assert.Null(GcWindow.Line(0));
    }

    /// <summary>The desktop's steady-state mark (SessionReport.MarkAllocations) still starts the end-of-run window.</summary>
    [Fact]
    public void AMarkStartsTheNextWindow()
    {
        GcWindow.OnPresent(0);
        GcWindow.OnPresent(1);
        GcWindow.Line(2); // the mark
        GcWindow.OnPresent(2);
        string? line = GcWindow.Line(3);
        Assert.NotNull(line);
        Assert.StartsWith("PERF gc window (frames 2-3, ", line, StringComparison.Ordinal);
    }
}
