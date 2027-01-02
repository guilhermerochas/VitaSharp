using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// "PERF thread window" (SessionReport.cs, ThreadCpuWindow): the first report of a session covers the time since the
/// process started, which is what its CPU numbers count. FIFA 13 on the phone (01/01/2027): the first line said
/// "last 0.0 s, 1346 frames" and "GPU worker 19400 (74284%)", the window object being made at that first call while the
/// threads' CPU came from the start of the process. The clock is the test's.
/// </summary>
public sealed class ThreadCpuWindowTests
{
    [Fact]
    public void TheFirstWindowCoversTheProcessSinceItStarted()
    {
        using var process = Process.GetCurrentProcess();
        DateTime now = process.StartTime.ToUniversalTime().AddSeconds(100);
        string? line = new ThreadCpuWindow(() => now).Line(process, 1346);
        Assert.NotNull(line);
        Assert.StartsWith("PERF thread window (last 100.0 s, 1346 frames;", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNextWindowStartsAtThePreviousReport()
    {
        using var process = Process.GetCurrentProcess();
        DateTime now = process.StartTime.ToUniversalTime().AddSeconds(100);
        var window = new ThreadCpuWindow(() => now);
        Assert.NotNull(window.Line(process, 1346));
        now = now.AddSeconds(30);
        string? line = window.Line(process, 3089);
        Assert.NotNull(line);
        Assert.StartsWith("PERF thread window (last 30.0 s, 1743 frames;", line, StringComparison.Ordinal);
    }
}
