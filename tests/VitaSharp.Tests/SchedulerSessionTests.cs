using VitaSharp.Core.Kernel;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The waits for an emulated core in the log and in an F8 capture ("PERF core line", "PERF core losses") are the
/// session's: a host that runs one game after another in the same process (Android, libretro) showed the first game's in
/// the second one's. A process that loads another executable stays in the same session.
/// </summary>
[Collection("guest")]
public sealed class SchedulerSessionTests : IDisposable
{
    private const int Core0 = 0x10000, Core1 = 0x20000, Core2 = 0x40000, AnyCore = 0x70000;
    private const string LostCore = "loader of the first session";

    private readonly GuestMemoryFixture _fixture;
    private readonly bool _starvedPick = Scheduler.StarvedPick;
    private readonly bool _affinity = Scheduler.CoreAffinity;

    public SchedulerSessionTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        Scheduler.StarvedPick = true;
        Scheduler.CoreAffinity = false;
    }

    public void Dispose()
    {
        Scheduler.StarvedPick = _starvedPick;
        Scheduler.CoreAffinity = _affinity;
    }

    private static void Count()
    {
        Scheduler.StarvedPicks = 3;
        Scheduler.WaitsOver2Ms = 40;
        Scheduler.WaitsOver10Ms = 20;
        Scheduler.WaitsOver28Ms = 10;
        Scheduler.LongestLowPriorityWaitMicroseconds = 134_000;
        Scheduler.LowPriorityWaitsOver10Ms = 5;
        Scheduler.LowPriorityWaitsOver28Ms = 4;
    }

    [Fact]
    public void ANewSessionInTheSameProcessStartsFromZero()
    {
        using (new HleHarness(_fixture, "session-first"))
        {
            Count();
        }

        using var second = new HleHarness(_fixture, "session-second");
        Assert.Contains(": waits over 2 ms 0, 10 ms 0, 28 ms 0; longest of a low-priority thread 0.0 ms; cores given to starved threads 0 ", Scheduler.StarvedLine());
        Assert.EndsWith("; low-priority waits over 10 ms 0, 28 ms 0", Scheduler.StarvedLine());
        Assert.True(Scheduler.StarvedPick); // the key is the process's, not the session's
    }

    /// <summary>The process loads another executable (its threads end, the session goes on).</summary>
    [Fact]
    public void AnotherExecutableKeepsTheSessionsWaits()
    {
        using var harness = new HleHarness(_fixture, "session-exec");
        Count();
        Scheduler.Reset();
        Assert.Contains(": waits over 2 ms 40, 10 ms 20, 28 ms 10; longest of a low-priority thread 134.0 ms; cores given to starved threads 3 ", Scheduler.StarvedLine());
    }

    /// <summary>The lost cores are kept when the process loads another executable, and gone in the next session.</summary>
    [Fact]
    public void TheLostCoresAreTheSessions()
    {
        using (var first = new HleHarness(_fixture, "session-losses"))
        {
            LoseACore(first);
            Assert.Contains(LostCore, Scheduler.CoreLossLine());
            Scheduler.Reset();
            Assert.Contains(LostCore, Scheduler.CoreLossLine());
        }

        using var second = new HleHarness(_fixture, "session-no-losses");
        Assert.Contains("PERF core losses: 0 waits", Scheduler.CoreLossLine());
        Assert.DoesNotContain(LostCore, Scheduler.CoreLossLine());
    }

    /// <summary>The stuck voice's line has the losses from 4 s before its first invalid superframe to 1 s after it.</summary>
    [Fact]
    public void TheLossesAroundAMomentAreThoseNearIt()
    {
        using var harness = new HleHarness(_fixture, "session-around");
        LoseACore(harness);
        DateTime now = DateTime.Now;
        Assert.Contains(LostCore, Scheduler.CoreLossesAround(now));
        Assert.DoesNotContain(LostCore, Scheduler.CoreLossesAround(now.AddSeconds(3600)));
        Assert.DoesNotContain(LostCore, Scheduler.CoreLossesAround(now.AddSeconds(-3600)));
    }

    /// <summary>A loader free to run on every core loses the one it has to the job thread pinned there, and waits for
    /// longer than the reported 1 ms.</summary>
    private static void LoseACore(HleHarness harness)
    {
        using var check = new ManualResetEventSlim();
        using var end = new ManualResetEventSlim();
        GuestRun render = Holder(harness, "render", 94, Core0, end);
        GuestRun main = Holder(harness, "main", 96, Core1, end);
        bool running = false;
        GuestRun loader = harness.Start(thread =>
        {
            Volatile.Write(ref running, true);
            check.Wait();
            Scheduler.Yield(thread);
            end.Wait();
        }, LostCore, 158, AnyCore);
        Until(() => Volatile.Read(ref running), "the loader to run");
        GuestRun job = harness.Start(_ => end.Wait(), "job", 97, Core2);
        Until(() => Scheduler.IsWaitingForCore(job.Thread), "the job thread in line");
        check.Set();
        Until(() => Scheduler.IsWaitingForCore(loader.Thread), "the loader in line");
        Until(() => Volatile.Read(ref loader.Thread.InLineSince) != 0, "the loader's wait to count");
        Thread.Sleep(5); // only a minimum: a longer wait on a busy host changes nothing
        end.Set();
        foreach (GuestRun run in new[] { render, main, loader, job })
        {
            harness.Join(run);
        }
    }

    private static GuestRun Holder(HleHarness harness, string name, int priority, int affinity, ManualResetEventSlim end)
    {
        bool running = false;
        GuestRun run = harness.Start(_ =>
        {
            Volatile.Write(ref running, true);
            end.Wait();
        }, name, priority, affinity);
        Until(() => Volatile.Read(ref running), $"{name} to run");
        return run;
    }

    [Theory]
    [InlineData(" 1", true)]
    [InlineData("1 ", true)]
    [InlineData("1\r", true)]
    [InlineData("1", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData("0", false)]
    [InlineData("11", false)]
    [InlineData("1 1", false)]
    public void SpacesAroundTheKeysValueDoNotCount(string? value, bool on) => Assert.Equal(on, Scheduler.StarvedPickFrom(value));
}
