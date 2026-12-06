using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The names the PERF thread lines give host threads (<see cref="NativeThread.Names"/>): a guest thread's host thread is
/// named while it runs, and its name goes when it ends. The OS reuses an ended thread's id (Windows at once): a name
/// left behind went to whatever host thread got the id next, and the PERF lines charged its CPU to a guest thread
/// that no longer existed (CI 06/12/2026: a thread pool worker reported as "PssExceptionHandlerThread", a guest
/// thread of an earlier test).
/// </summary>
[Collection("guest")]
public sealed class HostThreadNamesTests(GuestMemoryFixture fixture)
{
    [Fact]
    public void AGuestThreadIsNamedWhileItRunsAndNotAfterItEnds()
    {
        const string Name = "names-ended-thread";
        using var harness = new HleHarness(fixture, "thread-names");
        int hostId = 0;
        string? nameWhileRunning = null;
        harness.OnGuest(_ =>
        {
            hostId = NativeThread.CurrentId();
            nameWhileRunning = NativeThread.Names.GetValueOrDefault(hostId);
        }, Name);

        Assert.Equal(Name, nameWhileRunning);
        Assert.NotEqual(Name, NativeThread.Names.GetValueOrDefault(hostId));
    }

    [Fact]
    public void AnEndingGuestThreadLeavesTheNameAnotherThreadGaveItsIdAlone()
    {
        // the id was taken by another thread meanwhile (it registered after the guest thread): its name stays
        using var harness = new HleHarness(fixture, "thread-names-reused");
        GuestThread? thread = null;
        harness.OnGuest(guest =>
        {
            thread = guest;
            NativeThread.Names[NativeThread.CurrentId()] = "another thread";
        }, "names-reused-thread");

        Assert.NotNull(thread);
        Assert.Equal("another thread", NativeThread.Names.GetValueOrDefault(thread.HostTid));
        NativeThread.Names.TryRemove(new KeyValuePair<int, string>(thread.HostTid, "another thread"));
    }
}
