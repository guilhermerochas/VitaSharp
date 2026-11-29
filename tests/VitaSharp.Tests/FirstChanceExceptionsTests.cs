using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The "PERF exceptions" line (Util/FirstChanceExceptions.cs): every managed throw of the process is counted (first
/// chance, caught or not) with its type and throwing method, and the F8 capture report carries the last line.
/// </summary>
public sealed class FirstChanceExceptionsTests
{
    private sealed class MarkerException : Exception
    {
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ThrowMarker()
    {
        throw new MarkerException();
    }

    [Fact]
    public void ACaughtThrowIsCountedWithItsTypeAndSite()
    {
        FirstChanceExceptions.Install();
        long before = FirstChanceExceptions.Total;
        try
        {
            ThrowMarker();
        }
        catch (MarkerException)
        {
        }

        // other tests may throw meanwhile: at least ours
        Assert.True(FirstChanceExceptions.Total >= before + 1);
        string line = FirstChanceExceptions.Line(100);
        Assert.StartsWith("PERF exceptions: ", line);
        Assert.Contains("MarkerException", line);
        Assert.Contains("MarkerException at FirstChanceExceptionsTests.ThrowMarker", line);
    }

    [Fact]
    public void TheSiteIsTheTypeAndMethodOfTheFirstStackFrame()
    {
        Exception thrown;
        try
        {
            ThrowMarker();
            throw new InvalidOperationException("not reached");
        }
        catch (MarkerException e)
        {
            thrown = e;
        }

        Assert.Equal("FirstChanceExceptionsTests.ThrowMarker", FirstChanceExceptions.SiteOf(thrown));
        Assert.Equal("?", FirstChanceExceptions.SiteOf(new MarkerException()));
    }

    [Fact]
    public void TheCaptureReportCarriesTheLastExceptionsLine()
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-fce-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllLines(Path.Combine(dir, "log.txt"),
            [
                "[20:26:01.000] [Info ] [1] PERF exceptions: 1.0/s over the last 60 s, 10 first-chance in total (0.01/frame)",
                "[20:27:01.000] [Info ] [1] PERF exceptions: 0.0/s over the last 60 s, 10 first-chance in total (0.01/frame)",
            ]);

            List<string> lines = VitaSharp.Core.Capture.CaptureAnalyzer.HitchLines(dir);

            Assert.Contains("  managed exceptions thrown (the last PERF exceptions line): 0.0/s over the last 60 s, 10 first-chance in total (0.01/frame)", lines);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
