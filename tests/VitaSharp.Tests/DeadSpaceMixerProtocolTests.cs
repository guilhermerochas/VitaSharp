using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The audio protocol of a port whose sound stopped for good (Dead Space, so_loader + pthread-embedded), as a
/// scenario on virtual host time (<see cref="VirtualHostTime"/>): no game, no host clock.
/// <para>
/// The port's output thread sleeps one grain (512 samples at 44.1 kHz, 11.6 ms) and then posts the mixer's
/// semaphore. The mixer's round hands a job to a worker thread and waits for it in 500 us timed waits (the
/// pthread-embedded sem_wait loop). On the console the round takes well under a grain of process time. The port's
/// sem_post always posts the kernel semaphore, so a post that finds the mixer still in its round leaves a stale unit:
/// the game's own count goes to -1 and the output thread never posts again. So the contract is: <b>every round ends,
/// in guest time, before the next grain's post</b> (no post to a busy mixer), whatever the host does meanwhile.
/// </para>
/// <para>
/// The host: the worker's first job is cold (28 ms of host time for its 35K instructions, ~0.1 ms on the console), the
/// later ones take 0.4 ms; and the game's loader thread holds a core and is behind its emulated CPU for the whole
/// time (a slow load). The lag clock must leave the cold job out even though the loader asks for time all along.
/// </para>
/// </summary>
[Collection("guest")]
public sealed class DeadSpaceMixerProtocolTests : IDisposable
{
    private const long GrainUs = 11_610;
    private const long JobInstructions = 35_000;
    private static long Step => VirtualHostTime.Us * 500; // the mixer's timed-wait slice: every thread looks this often

    private readonly VirtualHostTime _host = new();

    public void Dispose()
    {
        _host.Dispose();
    }

    /// <summary>What one run of the protocol saw.</summary>
    private readonly record struct Outcome(int Rounds, int PostsToABusyMixer);

    /// <summary>Runs <paramref name="grains"/> grains of the protocol with a loader late throughout (when
    /// <paramref name="slowLoader"/>) and the worker's first job taking <paramref name="coldJobMs"/> of host time.</summary>
    private Outcome Run(int grains, bool slowLoader, int coldJobMs)
    {
        using CpuCore loader = VirtualHostTime.RunningCore();
        if (!slowLoader)
        {
            loader.SettleThrottle(0); // the loader is blocked (it holds no core): it is never late
        }

        for (int i = 0; i < 200; i++)
        {
            _host.Advance(10 * VirtualHostTime.Ms); // the boot's load before the music: 2 s behind its CPU
            CpuCore.SettleLagClock();
        }

        using CpuCore worker = VirtualHostTime.RunningCore();
        worker.SettleThrottle(0); // waits for its first job
        int rounds = 0;
        int busyPosts = 0;
        for (int grain = 0; grain < grains; grain++)
        {
            // the output thread posts and goes back to its grain sleep; the mixer hands the round's job to the worker
            long sleepStart = GuestClock.WaitTicks;
            long jobHost = (grain == 0 ? coldJobMs * VirtualHostTime.Ms : 4 * VirtualHostTime.Ms / 10);
            long jobDone = 0;
            worker.ResetThrottle();
            worker.LeaveHostWork();
            bool roundOver = false;
            while (true)
            {
                _host.Advance(Step);
                if (!roundOver)
                {
                    jobDone += Step;
                    long instructionsNow = Math.Min(JobInstructions, JobInstructions * jobDone / jobHost);
                    worker.ChargeInstructions(instructionsNow - (JobInstructions * (jobDone - Step) / jobHost));
                    if (jobDone >= jobHost)
                    {
                        worker.SettleThrottle(0); // the job is done: the worker blocks, the mixer's wait sees it
                        roundOver = true;
                        rounds++;
                    }
                }

                // the output thread's sleep at its slice: asks the threads with a core first (Wait's LagSettled)
                CpuCore.SettleLagClock();
                if (Wait.Expired(sleepStart, GrainUs))
                {
                    if (!roundOver)
                    {
                        busyPosts++; // the next grain's post found the mixer in its round: a stale unit
                    }

                    break;
                }
            }

            if (!roundOver)
            {
                worker.SettleThrottle(0);
                rounds++;
            }
        }

        return new Outcome(rounds, busyPosts);
    }

    [Fact]
    public void TheColdFirstRoundEndsBeforeTheNextGrainWhileTheLoaderIsLate()
    {
        Outcome outcome = Run(grains: 20, slowLoader: true, coldJobMs: 28);
        Assert.Equal(20, outcome.Rounds);
        Assert.Equal(0, outcome.PostsToABusyMixer);
    }

    [Fact]
    public void TheColdFirstRoundEndsBeforeTheNextGrainWithAnIdleLoader()
    {
        Outcome outcome = Run(grains: 20, slowLoader: false, coldJobMs: 28);
        Assert.Equal(0, outcome.PostsToABusyMixer);
    }

    /// <summary>The scenario is sharp: without the lag clock the same host timing posts to the busy mixer (what the
    /// port did on the host before the clock existed).</summary>
    [Fact]
    public void WithoutTheLagClockTheColdRoundGetsAPost()
    {
        GuestClock.LagClockEnabled = false;
        Outcome outcome = Run(grains: 5, slowLoader: false, coldJobMs: 28);
        Assert.True(outcome.PostsToABusyMixer > 0);
    }

    /// <summary>Warm rounds well inside a grain never meet a post, with or without a late loader (the neighbour
    /// contract: the clock leaves nothing out for threads that keep up).</summary>
    [Fact]
    public void WarmRoundsNeverMeetAPost()
    {
        Outcome outcome = Run(grains: 20, slowLoader: true, coldJobMs: 1);
        Assert.Equal(0, outcome.PostsToABusyMixer);
    }
}
