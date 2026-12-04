using System.Globalization;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A handler that runs when its time comes.</summary>
internal abstract class CompatTimer : CompatInterruptHandler
{
    public int Uid { get; set; }

    /// <summary>The kernel time it runs at; null: it does not.</summary>
    public long? DueUs { get; set; }

    /// <summary>The save state has what the timer holds besides what it is made with.</summary>
    public virtual void Transfer(CompatStateStream stream)
    {
        Uid = stream.Value(Uid);
        DueUs = stream.Optional(DueUs);
    }
}

/// <summary>An alarm: one call, and again after the microseconds its function returns.</summary>
internal sealed class CompatAlarm(uint entry, uint argument) : CompatTimer
{
    public override uint Entry => entry;

    public uint Argument => argument;

    /// <summary>The time it was asked to run at.</summary>
    public long ScheduleUs { get; set; }

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        ScheduleUs = stream.Value(ScheduleUs);
    }

    public override string Description => string.Create(CultureInfo.InvariantCulture, $"alarm {Uid}");

    /// <summary>(argument)</summary>
    public override void SetArguments(CompatKernel kernel, CompatThread context)
    {
        context.Gpr[4] = argument;
    }

    public override void Returned(CompatKernel kernel, uint result)
    {
        if ((int)result <= 0)
        {
            kernel.DeleteTimer(this);
        }
        else if (kernel.FindTimer<CompatAlarm>((uint)Uid) != null)
        {
            // counted from when it was due: a late call does not move the next ones
            ScheduleUs = ScheduleUs + result > kernel.TimeUs ? ScheduleUs + result : kernel.TimeUs + result;
            kernel.SetDue(this, ScheduleUs);
        }
    }
}

/// <summary>A virtual timer: a clock the title starts, stops and sets, with a function called at one of its times.</summary>
internal sealed class CompatVirtualTimer(string name) : CompatTimer
{
    /// <summary>The soonest the function is called.</summary>
    private const long ShortestUs = 250;

    /// <summary>The handler's stack begins under its two times.</summary>
    private const uint StackArea = 0x30;

    private uint _entry;
    private long _stoppedUs;

    public string Name => name;

    public bool Active { get; private set; }

    /// <summary>The kernel time of its start; 0 while stopped.</summary>
    public long BaseUs { get; private set; }

    /// <summary>The time of its own at which the function is called.</summary>
    public long ScheduleUs { get; private set; }

    public uint Argument { get; private set; }

    public override uint Entry => _entry;

    public override string Description => string.Create(CultureInfo.InvariantCulture, $"timer {Uid} {name}");

    public long CurrentUs(CompatKernel kernel)
    {
        return _stoppedUs + (Active ? kernel.TimeUs - BaseUs : 0);
    }

    public void Start(CompatKernel kernel)
    {
        Active = true;
        BaseUs = kernel.TimeUs;
        Schedule(kernel, ScheduleUs);
    }

    public void Stop(CompatKernel kernel)
    {
        _stoppedUs = CurrentUs(kernel);
        Active = false;
        BaseUs = 0;
        Schedule(kernel, ScheduleUs);
    }

    public void SetTime(CompatKernel kernel, long time)
    {
        _stoppedUs += time - CurrentUs(kernel);
        Schedule(kernel, ScheduleUs);
    }

    public void SetHandler(CompatKernel kernel, uint entry, uint argument, long schedule)
    {
        _entry = entry;
        Argument = argument;
        Schedule(kernel, schedule);
    }

    public override void Transfer(CompatStateStream stream)
    {
        base.Transfer(stream);
        _entry = stream.Value(_entry);
        _stoppedUs = stream.Value(_stoppedUs);
        Active = stream.Value(Active);
        BaseUs = stream.Value(BaseUs);
        ScheduleUs = stream.Value(ScheduleUs);
        Argument = stream.Value(Argument);
    }

    /// <summary>(timer, the time it was due, its time now, argument)</summary>
    public override void SetArguments(CompatKernel kernel, CompatThread context)
    {
        uint times = context.Gpr[29] - 16;
        kernel.Memory.Write64(times, (ulong)ScheduleUs);
        kernel.Memory.Write64(times + 8, (ulong)CurrentUs(kernel));
        context.Gpr[4] = (uint)Uid;
        context.Gpr[5] = times;
        context.Gpr[6] = times + 8;
        context.Gpr[7] = Argument;
        context.Gpr[29] -= StackArea;
    }

    /// <summary>0: not again; else the microseconds to the next call.</summary>
    public override void Returned(CompatKernel kernel, uint result)
    {
        if (result == 0)
        {
            SetHandler(kernel, 0, Argument, ScheduleUs);
        }
        else
        {
            Schedule(kernel, ScheduleUs + result);
        }
    }

    private void Schedule(CompatKernel kernel, long schedule)
    {
        kernel.Forget(this);
        ScheduleUs = schedule;
        long due = BaseUs + Math.Max(schedule, ShortestUs) - _stoppedUs;
        kernel.SetDue(this, Active && _entry != 0 ? Math.Max(due, kernel.TimeUs + ShortestUs) : null);
    }
}

/// <summary>The compat kernel's alarms and timers.</summary>
public sealed partial class CompatKernel
{
    private readonly OrderedDictionary<int, CompatTimer> _timers = [];

    internal uint AddTimer(CompatTimer added)
    {
        added.Uid = NewUid();
        lock (_tablesLock)
        {
            _timers[added.Uid] = added;
        }

        return (uint)added.Uid;
    }

    /// <summary>The alarm or timer of an id; null when there is none of this type.</summary>
    internal T? FindTimer<T>(uint uid)
        where T : CompatTimer
    {
        return _timers.GetValueOrDefault((int)uid) as T;
    }

    internal void DeleteTimer(CompatTimer deleted)
    {
        Forget(deleted);
        deleted.DueUs = null;
        lock (_tablesLock)
        {
            _timers.Remove(deleted.Uid);
        }
    }

    internal void SetDue(CompatTimer timer, long? due)
    {
        timer.DueUs = due;

        // the core's run was cut for the events known before this one
        _core.Stop();
    }

    /// <summary>The timer's own handler runs.</summary>
    internal bool IsRunning(CompatTimer timer)
    {
        return _runningInterrupt == timer;
    }

    private long NextTimerUs()
    {
        long next = long.MaxValue;
        foreach (CompatTimer timer in _timers.Values)
        {
            next = Math.Min(next, timer.DueUs ?? long.MaxValue);
        }

        return next;
    }

    /// <summary>The handlers whose time came take their turn, in time order.</summary>
    private void QueueDueTimers()
    {
        long due = NextTimerUs();
        while (due <= TimeUs)
        {
            CompatTimer timer = _timers.Values.First(timer => timer.DueUs == due);
            timer.DueUs = null;
            Queue(timer);
            due = NextTimerUs();
        }
    }
}
