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

    /// <summary>Six other exception types, each thrown <paramref name="times"/> times: a busy process whose top
    /// types and sites push out a type thrown once (what the rest of the suite does to the process counter).</summary>
    private static void ThrowOtherTypes(int times)
    {
        for (int round = 0; round < times; round++)
        {
            try
            {
                throw new ArgumentException();
            }
            catch (ArgumentException)
            {
            }

            try
            {
                throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
            }

            try
            {
                throw new IOException();
            }
            catch (IOException)
            {
            }

            try
            {
                throw new FormatException();
            }
            catch (FormatException)
            {
            }

            try
            {
                throw new NotSupportedException();
            }
            catch (NotSupportedException)
            {
            }

            try
            {
                throw new KeyNotFoundException();
            }
            catch (KeyNotFoundException)
            {
            }
        }
    }

    [Fact]
    public void ACaughtThrowIsCountedWithItsTypeAndSite()
    {
        // the process counter is shared with every test running in parallel: the line is checked on a counter of
        // our own, fed with the same exceptions, while the process counter is made busy with other types first
        FirstChanceExceptions.Install();
        FirstChanceCounter counter = new();
        ThrowOtherTypes(10);
        for (int round = 0; round < 10; round++)
        {
            try
            {
                ThrowMarker();
            }
            catch (MarkerException e)
            {
                counter.Record(e);
            }
        }

        try
        {
            ThrowMarker();
        }
        catch (MarkerException e)
        {
            counter.Record(e);
        }

        Assert.Equal(11, counter.Total);
        Assert.Equal(11, counter.CountOf(typeof(MarkerException)));
        string line = counter.Line(100);
        Assert.StartsWith("PERF exceptions: ", line);
        Assert.Contains(" 11 first-chance in total (", line);
        Assert.Contains("by type: MarkerException 11", line);
        Assert.Contains("MarkerException at FirstChanceExceptionsTests.ThrowMarker ~11", line);
    }

    [Fact]
    public void TheInstalledHandlerCountsACaughtThrowOfTheProcess()
    {
        FirstChanceExceptions.Install();
        ThrowOtherTypes(10);
        // only this class throws MarkerException, and xUnit runs a class's tests one at a time
        long before = FirstChanceExceptions.Process.CountOf(typeof(MarkerException));
        long totalBefore = FirstChanceExceptions.Total;
        try
        {
            ThrowMarker();
        }
        catch (MarkerException)
        {
        }

        Assert.Equal(before + 1, FirstChanceExceptions.Process.CountOf(typeof(MarkerException)));
        Assert.True(FirstChanceExceptions.Total >= totalBefore + 1);
        Assert.StartsWith("PERF exceptions: ", FirstChanceExceptions.Line(100));
    }

    [Fact]
    public void ASiteThatGetsHotAfterTheTableIsFullStillEntersIt()
    {
        // 64 sites of 64 types, three throws each, fill the table; a site that starts throwing afterwards takes the
        // place of a smallest one (space-saving) instead of never being counted
        FirstChanceCounter counter = new();
        Type[] fillers = typeof(object).Assembly.GetExportedTypes().Where(t => !t.IsGenericTypeDefinition).Take(FirstChanceCounter.MaxSites).ToArray();
        Assert.Equal(FirstChanceCounter.MaxSites, fillers.Length);
        for (int round = 0; round < 3; round++)
        {
            foreach (Type filler in fillers)
            {
                counter.Record(filler, "Filler.Throw" + filler.Name);
            }
        }

        for (int i = 0; i < 5; i++)
        {
            counter.Record(typeof(MarkerException), "Hot.Site");
        }

        string line = counter.Line(1);
        // the first throw inherits the evicted count (3), so the estimate over-counts by at most that much
        Assert.Contains("MarkerException at Hot.Site ~8", line);
        Assert.Equal(FirstChanceCounter.MaxSites * 3 + 5, counter.Total);
    }

    [Fact]
    public void PastTheExactThrowsOneSiteInTheSamplingStepIsCountedWithItsWeight()
    {
        FirstChanceCounter counter = new();
        for (int i = 0; i < FirstChanceCounter.SiteSampling; i++)
        {
            counter.Record(typeof(MarkerException), "Storm.Site");
        }

        // 16 exact throws (weight 1) plus the 256th (weight 256): the estimate of 256 real throws
        string line = counter.Line(1);
        Assert.Contains("by type: MarkerException 256", line);
        Assert.Contains("MarkerException at Storm.Site ~" + (FirstChanceCounter.SitesExact + FirstChanceCounter.SiteSampling), line);
    }

    [ThreadStatic]
    private static FirstChanceCounter? s_threadCounter;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int ParseNotANumber()
    {
        return int.Parse("not a number", System.Globalization.CultureInfo.InvariantCulture);
    }

    [Fact]
    public void ALibraryThrowAlsoNamesTheEmulatorMethodThatCalledIt()
    {
        // int.Parse throws from a library helper: the site alone would name that helper, not the code to fix
        static void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            s_threadCounter?.Record(e.Exception);
        }

        FirstChanceCounter counter = new();
        s_threadCounter = counter;
        AppDomain.CurrentDomain.FirstChanceException += OnThrow;
        try
        {
            ParseNotANumber();
        }
        catch (FormatException)
        {
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
            s_threadCounter = null;
        }

        string line = counter.Line(1);
        Assert.Contains("FormatException at ", line);
        Assert.Contains(" via FirstChanceExceptionsTests.ParseNotANumber ~1", line);

        // our own throw keeps its plain site (no "via")
        FirstChanceCounter own = new();
        s_threadCounter = own;
        AppDomain.CurrentDomain.FirstChanceException += OnThrow;
        try
        {
            ThrowMarker();
        }
        catch (MarkerException)
        {
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
            s_threadCounter = null;
        }

        Assert.Contains("MarkerException at FirstChanceExceptionsTests.ThrowMarker ~1", own.Line(1));
        Assert.DoesNotContain(" via ", own.Line(1));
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
