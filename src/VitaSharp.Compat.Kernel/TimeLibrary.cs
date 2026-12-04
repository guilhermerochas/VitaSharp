namespace VitaSharp.Core.Compat.Kernel;

/// <summary>ThreadManForUser's time, alarms and timers. Contracts from the open PSPSDK's headers and PPSSPP's measured
/// notes (studied for behaviour only).</summary>
internal static class TimeLibrary
{
    private const string Name = "ThreadManForUser";
    private const uint MicrosecondsPerSecond = 1_000_000;

    /// <summary>The soonest an alarm runs, and the longest wait it takes.</summary>
    private const long ShortestAlarmUs = 215;
    private const ulong LongestAlarmUs = 1UL << 52;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceKernelGetSystemTime", kernel => StoreTime(kernel, kernel.Argument(0), kernel.TimeUs));
        linker.AddHandler(Name, "sceKernelGetSystemTimeLow", kernel => (uint)kernel.TimeUs);
        linker.AddHandler(Name, "sceKernelGetSystemTimeWide", kernel => kernel.WideResult(kernel.TimeUs));
        linker.AddHandler(Name, "sceKernelUSec2SysClock", kernel => StoreTime(kernel, kernel.Argument(1), kernel.Argument(0)));
        linker.AddHandler(Name, "sceKernelUSec2SysClockWide", kernel => kernel.WideResult(kernel.Argument(0)));
        linker.AddHandler(Name, "sceKernelSysClock2USec", SplitClock);
        linker.AddHandler(Name, "sceKernelSysClock2USecWide", kernel => Split(kernel, kernel.WideArgument(0), kernel.Argument(2), kernel.Argument(3)));
        linker.AddHandler(Name, "sceKernelSetAlarm", kernel => SetAlarm(kernel, kernel.Argument(0)));
        linker.AddHandler(Name, "sceKernelSetSysClockAlarm", SetClockAlarm);
        linker.AddHandler(Name, "sceKernelCancelAlarm", CancelAlarm);
        linker.AddHandler(Name, "sceKernelReferAlarmStatus", GetAlarmStatus);
        linker.AddHandler(Name, "sceKernelCreateVTimer", CreateTimer);
        linker.AddHandler(Name, "sceKernelDeleteVTimer", kernel => WithTimer(kernel, timer => DeleteTimer(kernel, timer)));
        linker.AddHandler(Name, "sceKernelStartVTimer", kernel => WithIdleTimer(kernel, timer => StartTimer(kernel, timer)));
        linker.AddHandler(Name, "sceKernelStopVTimer", kernel => WithIdleTimer(kernel, timer => StopTimer(kernel, timer)));
        linker.AddHandler(Name, "sceKernelGetVTimerBase", kernel => WithTimer(kernel, timer => StoreTime(kernel, kernel.Argument(1), timer.BaseUs)));
        linker.AddHandler(Name, "sceKernelGetVTimerBaseWide", kernel => kernel.WideResult(Find(kernel)?.BaseUs ?? -1));
        linker.AddHandler(Name, "sceKernelGetVTimerTime", kernel => WithTimer(kernel, timer => StoreTime(kernel, kernel.Argument(1), timer.CurrentUs(kernel))));
        linker.AddHandler(Name, "sceKernelGetVTimerTimeWide", kernel => kernel.WideResult(Find(kernel)?.CurrentUs(kernel) ?? -1));
        linker.AddHandler(Name, "sceKernelSetVTimerTime", kernel => WithTimer(kernel, timer => SetTimerTime(kernel, timer)));
        linker.AddHandler(Name, "sceKernelSetVTimerTimeWide", SetTimerTimeWide);
        linker.AddHandler(Name, "sceKernelSetVTimerHandler", SetTimerHandler);
        linker.AddHandler(Name, "sceKernelSetVTimerHandlerWide", kernel => SetHandler(kernel, (long)kernel.WideArgument(2), kernel.Argument(4), kernel.Argument(5)));
        linker.AddHandler(Name, "sceKernelCancelVTimerHandler", kernel => SetHandler(kernel, 0, 0, 0));
        linker.AddHandler(Name, "sceKernelReferVTimerStatus", kernel => WithTimer(kernel, timer => GetTimerStatus(kernel, timer)));
    }

    private static uint StoreTime(CompatKernel kernel, uint address, long time)
    {
        if (IsClock(address))
        {
            kernel.Memory.Write64(address, (ulong)time);
        }

        return CompatKernelError.Ok;
    }

    private static bool IsClock(uint address)
    {
        return (address & 3) == 0 && CompatKernelMemory.IsUser(address, 8);
    }

    /// <summary>(clock, seconds, microseconds)</summary>
    private static uint SplitClock(CompatKernel kernel)
    {
        uint clock = kernel.Argument(0);
        return IsClock(clock) ? Split(kernel, kernel.Memory.Read64(clock), kernel.Argument(1), kernel.Argument(2)) : CompatKernelError.IllegalAddress;
    }

    private static uint Split(CompatKernel kernel, ulong clock, uint secondsAddress, uint microsecondsAddress)
    {
        kernel.Memory.TryWrite32(secondsAddress, (uint)(clock / MicrosecondsPerSecond));
        kernel.Memory.TryWrite32(microsecondsAddress, (uint)(clock % MicrosecondsPerSecond));
        return CompatKernelError.Ok;
    }

    /// <summary>(microseconds or where they are, function, argument)</summary>
    private static uint SetAlarm(CompatKernel kernel, ulong microseconds)
    {
        uint entry = kernel.Argument(1);
        if (!CompatKernelMemory.IsUser(entry, 4))
        {
            return CompatKernelError.IllegalAddress;
        }

        long wait = (long)Math.Min(microseconds, LongestAlarmUs);
        CompatAlarm alarm = new(entry, kernel.Argument(2)) { ScheduleUs = kernel.TimeUs + wait };
        uint uid = kernel.AddTimer(alarm);
        kernel.SetDue(alarm, kernel.TimeUs + Math.Max(wait, ShortestAlarmUs));
        return uid;
    }

    private static uint SetClockAlarm(CompatKernel kernel)
    {
        uint clock = kernel.Argument(0);
        return IsClock(clock) ? SetAlarm(kernel, kernel.Memory.Read64(clock)) : CompatKernelError.IllegalAddress;
    }

    /// <summary>(alarm)</summary>
    private static uint CancelAlarm(CompatKernel kernel)
    {
        CompatAlarm? alarm = kernel.FindTimer<CompatAlarm>(kernel.Argument(0));
        if (alarm == null)
        {
            return CompatKernelError.UnknownAlarmId;
        }

        kernel.DeleteTimer(alarm);
        return CompatKernelError.Ok;
    }

    /// <summary>(alarm, status)</summary>
    private static uint GetAlarmStatus(CompatKernel kernel)
    {
        CompatAlarm? alarm = kernel.FindTimer<CompatAlarm>(kernel.Argument(0));
        return alarm == null
            ? CompatKernelError.UnknownAlarmId
            : kernel.Memory.WriteFields(kernel.Argument(1), [(uint)alarm.ScheduleUs, (uint)(alarm.ScheduleUs >> 32), alarm.Entry, alarm.Argument]);
    }

    /// <summary>(name, options)</summary>
    private static uint CreateTimer(CompatKernel kernel)
    {
        string? name = kernel.Memory.ReadName(kernel.Argument(0));
        return name == null ? CompatKernelError.Error : kernel.AddTimer(new CompatVirtualTimer(name));
    }

    private static uint DeleteTimer(CompatKernel kernel, CompatVirtualTimer timer)
    {
        kernel.DeleteTimer(timer);
        return CompatKernelError.Ok;
    }

    /// <summary>1: it ran already.</summary>
    private static uint StartTimer(CompatKernel kernel, CompatVirtualTimer timer)
    {
        if (timer.Active)
        {
            return 1;
        }

        timer.Start(kernel);
        return 0;
    }

    /// <summary>1: it ran.</summary>
    private static uint StopTimer(CompatKernel kernel, CompatVirtualTimer timer)
    {
        if (!timer.Active)
        {
            return 0;
        }

        timer.Stop(kernel);
        return 1;
    }

    /// <summary>(timer, time): the time before comes back in the same place.</summary>
    private static uint SetTimerTime(CompatKernel kernel, CompatVirtualTimer timer)
    {
        uint clock = kernel.Argument(1);
        if (!IsClock(clock))
        {
            return CompatKernelError.IllegalAddress;
        }

        long before = timer.CurrentUs(kernel);
        timer.SetTime(kernel, (long)kernel.Memory.Read64(clock));
        return StoreTime(kernel, clock, before);
    }

    /// <summary>(timer, time)</summary>
    private static uint SetTimerTimeWide(CompatKernel kernel)
    {
        CompatVirtualTimer? timer = Find(kernel);
        if (timer == null || kernel.InInterrupt)
        {
            return kernel.WideResult(-1);
        }

        long before = timer.CurrentUs(kernel);
        timer.SetTime(kernel, (long)kernel.WideArgument(2));
        return kernel.WideResult(before);
    }

    /// <summary>(timer, when, function, argument)</summary>
    private static uint SetTimerHandler(CompatKernel kernel)
    {
        uint clock = kernel.Argument(1);
        return SetHandler(kernel, IsClock(clock) ? (long)kernel.Memory.Read64(clock) : 0, kernel.Argument(2), kernel.Argument(3));
    }

    /// <summary>Without a function the timer keeps when the last one was due.</summary>
    private static uint SetHandler(CompatKernel kernel, long schedule, uint entry, uint argument)
    {
        return WithIdleTimer(kernel, timer =>
        {
            timer.SetHandler(kernel, entry, entry != 0 ? argument : timer.Argument, entry != 0 ? schedule : timer.ScheduleUs);
            return CompatKernelError.Ok;
        });
    }

    /// <summary>(timer, status)</summary>
    private static uint GetTimerStatus(CompatKernel kernel, CompatVirtualTimer timer)
    {
        long current = timer.CurrentUs(kernel);
        return kernel.Memory.WriteStatus(
            kernel.Argument(1),
            timer.Name,
            [
                timer.Active ? 1u : 0u, (uint)timer.BaseUs, (uint)(timer.BaseUs >> 32), (uint)current, (uint)(current >> 32),
                (uint)timer.ScheduleUs, (uint)(timer.ScheduleUs >> 32), timer.Entry, timer.Argument,
            ]);
    }

    private static CompatVirtualTimer? Find(CompatKernel kernel)
    {
        return kernel.FindTimer<CompatVirtualTimer>(kernel.Argument(0));
    }

    private static uint WithTimer(CompatKernel kernel, Func<CompatVirtualTimer, uint> answer)
    {
        CompatVirtualTimer? timer = Find(kernel);
        return timer == null ? CompatKernelError.UnknownTimerId : answer(timer);
    }

    /// <summary>For the calls a timer's own handler may not make.</summary>
    private static uint WithIdleTimer(CompatKernel kernel, Func<CompatVirtualTimer, uint> answer)
    {
        return WithTimer(kernel, timer => kernel.IsRunning(timer) ? CompatKernelError.IllegalTimerId : answer(timer));
    }
}
