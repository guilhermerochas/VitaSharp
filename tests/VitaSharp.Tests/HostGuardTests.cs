using VitaSharp.Desktop;

namespace VitaSharp.Tests;

/// <summary>
/// Desktop/HostGuard.cs: a host step that must not stop its caller (window title, launcher pictures, the host thread
/// times of the PERF line) reports its failure in the log, once per kind, instead of the empty catches it replaced.
/// </summary>
[Collection("guest")]
public sealed class HostGuardTests
{
    [Fact]
    public void AFailingStepIsFalseAndLoggedOncePerKind()
    {
        bool first = true;
        bool second = true;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            // a new key per attempt: LogCapture repeats the action when another test swapped the log sink meanwhile
            string key = "hostguard-test-" + Guid.NewGuid().ToString("N");
            first = HostGuard.Run(key, "test step", static () => throw new PlatformNotSupportedException("no thread times here"));
            second = HostGuard.Run(key, "test step", static () => throw new PlatformNotSupportedException("no thread times here"));
        });
        Assert.False(first);
        Assert.False(second);
        Assert.Single(warnings, w => w.Contains("test step: PlatformNotSupportedException: no thread times here", StringComparison.Ordinal));
    }

    [Fact]
    public void ASucceedingStepRunsOnceAndIsTrue()
    {
        int runs = 0;
        Assert.True(HostGuard.Run("hostguard-test-ok", "test step", () => runs++));
        Assert.Equal(1, runs);
    }

    [Fact]
    public void AnyExceptionTypeStaysInTheGuard()
    {
        string key = "hostguard-test-types-" + Guid.NewGuid().ToString("N");
        Assert.False(HostGuard.Run(key, "test step", static () => throw new InvalidOperationException("closed window")));
        Assert.False(HostGuard.Run(key, "test step", static () => throw new AggregateException(new IOException("disk"))));
        Assert.False(HostGuard.Run(key, "test step", static () => throw new ArgumentException("bad picture")));
    }
}
