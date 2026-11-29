using System.Collections.Concurrent;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The device interrupt lines as a source of the one guest-time scheduler (4bc4a8ff, <see cref="TimerDispatcher"/>):
/// a line armed for a guest microsecond is raised at that time, on the interrupt thread (a kernel guest thread made
/// by the first armed line), in the order of the lines' times, never before its time; a line late by several periods
/// fires once per period as its device re-arms it; a disarmed line never fires; and the lines share the dispatcher
/// with the kernel timers' events, each at its own time. Guest time is a stopped clock the test moves: a fire is
/// waited for, a "not yet" is proven by a later source firing in the same pass, never by the host's clock.
/// </summary>
[Collection("guest")]
public sealed class GuestInterruptSchedulerTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _h = new(fixture, "interrupt-lines");
    private readonly ConcurrentQueue<(uint Line, ulong Deadline, string Thread, bool KernelMode)> _fired = new();
    private GuestInterruptScheduler? _scheduler;

    public void Dispose()
    {
        _scheduler?.DisarmAll();
        _h.Dispose();
    }

    private ThreadMgr Tm => _h.Module<ThreadMgr>();

    /// <summary>A scheduler whose device records each fire and re-arms the line <paramref name="period"/> later (0: the
    /// line stays disarmed, a one-shot device).</summary>
    private GuestInterruptScheduler Make(Func<uint, ulong> period)
    {
        GuestInterruptScheduler? scheduler = null;
        scheduler = new GuestInterruptScheduler(_h.Emu, (line, deadline) =>
        {
            GuestThread? current = GuestThread.Current;
            _fired.Enqueue((line, deadline, current?.Name ?? "(host)", current?.KernelMode ?? false));
            ulong next = period(line);
            if (next != 0)
            {
                scheduler!.Arm(line, deadline + next);
            }
        });
        _scheduler = scheduler;
        return scheduler;
    }

    private static ulong Now(GuestInterruptScheduler scheduler) => scheduler.NowUs;

    /// <summary>
    /// Nothing runs before a line is armed. Lines armed out of order are raised in the order of their times on the
    /// interrupt thread, each with the time it was armed for, and the later line is not raised by the move that reaches
    /// only the earlier one.
    /// </summary>
    [Fact]
    public void LinesFireAtTheirTimesInOrderOnTheInterruptThread()
    {
        using var clock = ControlledGuestClock.Stop();
        GuestInterruptScheduler scheduler = Make(static _ => 0);
        Assert.False(scheduler.DispatcherStarted);
        ulong start = Now(scheduler);
        scheduler.Arm(40, start + 30_000);
        scheduler.Arm(41, start + 10_000);
        scheduler.Arm(42, start + 20_000);
        Assert.True(scheduler.DispatcherStarted);
        Assert.Equal(3, scheduler.ArmedLines);
        clock.AdvanceTo(start + 20_000);
        Until(() => _fired.Count == 2, "lines 41 and 42");
        Assert.Equal(1, scheduler.ArmedLines); // line 40, due later, was not raised by this move
        Assert.Equal(start + 30_000, scheduler.Deadline(40));
        clock.AdvanceTo(start + 30_000);
        Until(() => _fired.Count == 3, "line 40");
        Assert.Equal(
            [
                (41u, start + 10_000, GuestInterruptScheduler.ThreadName, true),
                (42u, start + 20_000, GuestInterruptScheduler.ThreadName, true),
                (40u, start + 30_000, GuestInterruptScheduler.ThreadName, true),
            ],
            _fired.ToArray());
        Assert.Equal(0, scheduler.ArmedLines);
    }

    /// <summary>
    /// A periodic line the clock moves several periods past at once fires once per period, with each period's time
    /// (the counts a handler keeps do not fall behind guest time), and then waits for its next period.
    /// </summary>
    [Fact]
    public void ALatePeriodicLineFiresOncePerPeriod()
    {
        const ulong Period = 1_000;
        using var clock = ControlledGuestClock.Stop();
        GuestInterruptScheduler scheduler = Make(static _ => Period);
        ulong start = Now(scheduler);
        scheduler.Arm(50, start + Period);
        clock.AdvanceTo(start + (5 * Period));
        Until(() => _fired.Count == 5, "five periods of line 50");
        Assert.Equal(
            [start + Period, start + (2 * Period), start + (3 * Period), start + (4 * Period), start + (5 * Period)],
            _fired.Select(fire => fire.Deadline).ToArray());
        Assert.Equal(start + (6 * Period), scheduler.Deadline(50));
        clock.AdvanceTo(start + (6 * Period));
        Until(() => _fired.Count == 6, "the sixth period");
        Assert.Equal(start + (6 * Period), _fired.Last().Deadline);
    }

    /// <summary>A line late by more than <see cref="GuestInterruptScheduler.MaxCatchUp"/> periods fires that many
    /// times in one hand-over and the rest at the next one, never skipping a period.</summary>
    [Fact]
    public void CatchUpIsBoundedPerHandOver()
    {
        const ulong Period = 100;
        int periods = GuestInterruptScheduler.MaxCatchUp + 10;
        using var clock = ControlledGuestClock.Stop();
        GuestInterruptScheduler scheduler = Make(static _ => Period);
        ulong start = Now(scheduler);
        scheduler.Arm(51, start + Period);
        clock.AdvanceTo(start + ((ulong)periods * Period));
        Until(() => _fired.Count == periods, "every late period of line 51");
        ulong[] deadlines = _fired.Select(fire => fire.Deadline).ToArray();
        for (int i = 0; i < periods; i++)
        {
            Assert.Equal(start + ((ulong)(i + 1) * Period), deadlines[i]);
        }
    }

    /// <summary>A line disarmed before its time never fires; one re-armed takes its new time (the earlier is
    /// forgotten). Proven by a later line firing in the same move.</summary>
    [Fact]
    public void DisarmedAndReArmedLines()
    {
        using var clock = ControlledGuestClock.Stop();
        GuestInterruptScheduler scheduler = Make(static _ => 0);
        ulong start = Now(scheduler);
        scheduler.Arm(60, start + 5_000);
        scheduler.Arm(61, start + 6_000);
        scheduler.Arm(62, start + 20_000);
        scheduler.Disarm(60);
        scheduler.Arm(61, start + 8_000); // re-armed later: fires once, at the new time
        Assert.Null(scheduler.Deadline(60));
        clock.AdvanceTo(start + 20_000);
        Until(() => _fired.Count >= 2, "lines 61 and 62");
        Assert.Equal([(61u, start + 8_000), (62u, start + 20_000)], _fired.Select(fire => (fire.Line, fire.Deadline)).ToArray());
    }

    /// <summary>
    /// A kernel timer's event and a device line share the one dispatcher: the move to the timer's time fires the timer
    /// and not the line due after it, and the move to the line's time raises the line.
    /// </summary>
    [Fact]
    public void TimersAndLinesShareTheDispatcherEachAtItsTime()
    {
        using var clock = ControlledGuestClock.Stop();
        GuestInterruptScheduler scheduler = Make(static _ => 0);
        _h.OnGuest(main =>
        {
            int uid = Call(Tm, "sceKernelCreateTimer", "shared-timer", 0u, 0u);
            TimerObject timer = _h.Emu.Kernel.Objects.Get<TimerObject>(uid)!;
            timer.Clock = static () => (ulong)GuestClock.Microseconds;
            ulong start = (ulong)GuestClock.Microseconds;
            ulong lineStart = Now(scheduler);
            uint word = _h.Alloc(8);
            new Ptr<ulong>(word).Value = 10_000;
            Assert.Equal(0, Call(Tm, "sceKernelSetTimerEvent", uid, 0, new Ptr<ulong>(word), 0));
            Assert.Equal(0, Call(Tm, "sceKernelStartTimer", uid));
            scheduler.Arm(70, lineStart + 40_000);
            clock.AdvanceTo(start + 10_000);
            Until(() => Call(Tm, "sceKernelPollEvent", uid, EventBits.Timer, new Ptr<uint>(0), new Ptr<ulong>(0)) == 0, "the timer's event");
            Assert.Empty(_fired);
            Assert.Equal(1, scheduler.ArmedLines);
            clock.AdvanceTo(lineStart + 40_000);
            Until(() => _fired.Count == 1, "line 70");
            Assert.Equal((70u, lineStart + 40_000), (_fired.Single().Line, _fired.Single().Deadline));
        });
    }
}
