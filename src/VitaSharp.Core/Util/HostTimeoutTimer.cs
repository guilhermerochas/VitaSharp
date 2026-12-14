using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// Ends timed waits on a monitor at their microsecond deadline. Monitor.Wait only takes whole milliseconds, so a
/// sceKernelWaitSema with a 500 us timeout used to wait a whole millisecond plus the host timer's slack (1.1 ms, up to
/// 2 ms), where the Vita's threadmgr arms a microsecond timer. A waiter arms its deadline here and waits on its monitor
/// with a millisecond more as a fallback; one host thread blocks on a high-resolution timer (Linux and Android: a
/// timerfd; Windows: a high-resolution waitable timer) set to the earliest armed deadline and pulses that monitor when
/// it passes. Re-arming the timer from the waiting threads moves its expiry while it sleeps. Ryujinx's and Dolphin's
/// host timers work the same way (one timer thread on a precise OS timer). macOS has neither timer object here:
/// <see cref="Available"/> is false and the waits keep the millisecond rounding.
/// <para>
/// A precise deadline (a guest delay: <see cref="Arm(object, long, bool)"/> with precise) ends on time also where the
/// host timer is coarse. Windows' high-resolution waitable timer fires on a 0.5 ms tick, about half a millisecond after
/// any short expiry (measured on Windows 11: 500 us asked, 1030-1110 us slept; 1000 us, 1540-1750 us), so a
/// sceKernelDelayThread(1000) lasted 1.5 ms of guest time against about 1 ms on the Vita, and the four 1 ms sleeps of a
/// mixer round (pthread-embedded's sem_destroy) took 2 ms more than the console. The timer thread wakes the host
/// timer's measured lateness before such a deadline and spins the rest, then pulses the waiter: only this one thread
/// spins, only near a deadline, instead of every delaying thread (the per-thread spin took half a host core per
/// polling thread). Nothing spins where <see cref="HostTuning.AvoidBusyWaits"/> is set (phones; the desktop's phone profile keeps this
/// spin, <see cref="HostTuning.PhoneTimerAccuracy"/>), and where the host
/// timer is precise (Linux: tens of microseconds) the spin is that short.
/// </para>
/// </summary>
public static class HostTimeoutTimer
{
    /// <summary>The clock, timer object and pulse <see cref="DeadlineQueue"/> runs on: the host's, or a test's.</summary>
    internal interface IHost
    {
        /// <summary>Now (Stopwatch ticks).</summary>
        long Now();

        /// <summary>Sets the timer to expire at <paramref name="targetTicks"/> (also while <see cref="WaitTimer"/>
        /// blocks in another thread: it then returns at the new expiry).</summary>
        void SetTimer(long targetTicks);

        /// <summary>Blocks until the timer expires.</summary>
        void WaitTimer();

        /// <summary>A short busy wait (the stretch before a precise deadline).</summary>
        void Spin();

        /// <summary>Wakes the threads waiting on <paramref name="sync"/>; false if it could not take the lock.</summary>
        bool Pulse(object sync);
    }

    /// <summary>
    /// The armed deadlines and one pass of the timer thread (<see cref="Step"/>): pulse what is due, spin before a
    /// precise deadline that is closer than the host timer's lateness, or sleep on the timer until the next one.
    /// </summary>
    internal sealed class DeadlineQueue
    {
        /// <summary>One thread's armed deadline (each host thread waits on one monitor at a time).</summary>
        internal sealed class Entry
        {
            public long Deadline;
            public long Target;
            public object? Sync;
            public int Index = -1;
        }

        private readonly IHost _host;
        private readonly Func<bool> _spinAllowed;
        private readonly object _lock = new();
        private readonly List<Entry> _armed = new();
        private object[] _due = new object[16];
        private long _timerTarget = long.MaxValue;
        private long _overshootTicks;
        private long _spinStart = -1;

        /// <summary>Statistics: monitors pulsed at their deadline, timer wake-ups measured and their lateness in total
        /// (Stopwatch ticks), and the time spent spinning before precise deadlines (Stopwatch ticks).</summary>
        public long Fired, TimerWakes, TimerLateTicks, SpinTicks;

        /// <param name="host">Clock, timer and pulse.</param>
        /// <param name="initialOvershootTicks">What the host timer is known to overshoot by before the first
        /// measurement (Windows: half a millisecond).</param>
        /// <param name="spinAllowed">Whether a precise deadline may be spun to now (read at every arm: phones turn
        /// spinning off after start-up).</param>
        public DeadlineQueue(IHost host, long initialOvershootTicks, Func<bool> spinAllowed)
        {
            _host = host;
            _overshootTicks = initialOvershootTicks;
            _spinAllowed = spinAllowed;
        }

        /// <summary>How late the host timer fires, as measured (Stopwatch ticks): a precise deadline's timer is set
        /// this much before it.</summary>
        public long OvershootTicks => Volatile.Read(ref _overshootTicks);

        /// <summary>Arms <paramref name="entry"/> to pulse <paramref name="sync"/> at <paramref name="deadlineTicks"/>;
        /// <paramref name="precise"/>: spun to the deadline when the host timer would fire late.</summary>
        public void Arm(Entry entry, object sync, long deadlineTicks, bool precise)
        {
            long target = precise && _spinAllowed() ? deadlineTicks - OvershootTicks : deadlineTicks;
            lock (_lock)
            {
                entry.Sync = sync;
                entry.Deadline = deadlineTicks;
                entry.Target = target;
                if (entry.Index < 0)
                {
                    entry.Index = _armed.Count;
                    _armed.Add(entry);
                }

                if (target < _timerTarget)
                {
                    _timerTarget = target;
                    _host.SetTimer(target);
                }
            }
        }

        /// <summary>The entry's wait ended: its deadline is no longer armed (a timer already set for it fires once
        /// for nothing and re-arms for the next deadline).</summary>
        public void Disarm(Entry entry)
        {
            if (entry.Index < 0)
            {
                return;
            }

            lock (_lock)
            {
                RemoveLocked(entry);
            }
        }

        private void RemoveLocked(Entry entry)
        {
            int index = entry.Index;
            if (index < 0)
            {
                return;
            }

            int last = _armed.Count - 1;
            Entry moved = _armed[last];
            _armed[index] = moved;
            moved.Index = index;
            _armed.RemoveAt(last);
            entry.Index = -1;
            entry.Sync = null;
        }

        /// <summary>One pass of the timer thread: pulses the monitors whose deadline passed; then spins once when a
        /// precise deadline is inside its spin window, or sleeps on the host timer until the next target.</summary>
        public void Step()
        {
            long now = _host.Now();
            int due = 0;
            bool spinning = false;
            lock (_lock)
            {
                long next = long.MaxValue;
                for (int i = _armed.Count - 1; i >= 0; i--)
                {
                    Entry entry = _armed[i];
                    if (entry.Deadline <= now)
                    {
                        if (due == _due.Length)
                        {
                            Array.Resize(ref _due, due * 2);
                        }

                        if (entry.Sync is { } sync)
                        {
                            _due[due++] = sync; // pulsed below, outside this lock
                        }

                        RemoveLocked(entry);
                    }
                    else if (entry.Target <= now)
                    {
                        spinning = true; // a precise deadline closer than the timer's lateness
                    }
                    else if (entry.Target < next)
                    {
                        next = entry.Target;
                    }
                }

                if (!spinning && next != _timerTarget)
                {
                    _timerTarget = next;
                    if (next != long.MaxValue)
                    {
                        _host.SetTimer(next);
                    }
                }
            }

            for (int i = 0; i < due; i++)
            {
                object sync = _due[i];
                _due[i] = null!;
                if (_host.Pulse(sync))
                {
                    Interlocked.Increment(ref Fired);
                }
            }

            if (spinning)
            {
                if (_spinStart < 0)
                {
                    _spinStart = now;
                }

                _host.Spin();
                return;
            }

            if (_spinStart >= 0)
            {
                Interlocked.Add(ref SpinTicks, now - _spinStart);
                _spinStart = -1;
            }

            if (due > 0)
            {
                return; // time passed while pulsing: look again before sleeping
            }

            _host.WaitTimer();
            long woke = _host.Now();
            long waitedFor;
            lock (_lock)
            {
                waitedFor = _timerTarget;
                _timerTarget = long.MaxValue; // the next pass sets the timer again for what is armed then
            }

            if (waitedFor != long.MaxValue && woke >= waitedFor)
            {
                long late = woke - waitedFor;
                Interlocked.Increment(ref TimerWakes);
                Interlocked.Add(ref TimerLateTicks, late);
                Volatile.Write(ref _overshootTicks, PreciseSleep.NextOvershootEstimate(OvershootTicks, late, Stopwatch.Frequency));
            }
        }
    }

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static DeadlineQueue.Entry? t_entry;

    private static readonly object s_startLock = new();
    private static DeadlineQueue? s_queue;
    private static bool s_started, s_failed;

    /// <summary>Tests and A/B: false makes every wait use the millisecond rounding again.</summary>
    internal static bool Enabled { get; } = Environment.GetEnvironmentVariable(EnvVars.PreciseTimeouts) is not ("0" or "off");

    /// <summary>Statistics: monitors pulsed at their deadline.</summary>
    public static long Fired => s_queue?.Fired ?? 0;

    /// <summary>The host has a timer object this class can use (Windows, Linux, Android).</summary>
    public static bool Available => Enabled && !s_failed && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsAndroid());

    /// <summary>
    /// The host's own sleeps end too late for a guest delay (Windows: half a millisecond, see the class summary), so
    /// guest delays wait on a monitor with a precise deadline here instead of sleeping on their own thread. Linux,
    /// Android and macOS sleep to tens of microseconds in the delaying thread itself (nanosleep with a 1 us timer
    /// slack), which beats the timer thread's extra hand-off.
    /// </summary>
    public static bool PreciseDelays => Available && OperatingSystem.IsWindows();

    /// <summary>Whether the timer thread spins the host timer's lateness before a precise deadline (read at every arm):
    /// on the desktop and in its phone profile, never on a phone (<see cref="HostTuning.SpinToDeadline"/>).</summary>
    internal static bool SpinAllowed()
    {
        return HostTuning.SpinToDeadline;
    }

    /// <summary>
    /// Arms a pulse of <paramref name="sync"/> (which the caller holds and is about to Monitor.Wait on) at
    /// <paramref name="deadlineTicks"/> (Stopwatch ticks). The pulse cannot be lost: it takes <paramref name="sync"/>,
    /// which the caller only gives up inside its Monitor.Wait. <paramref name="precise"/>: the deadline is spun to when
    /// the host timer fires late (guest delays). Returns false when no timer is available (the caller keeps its own
    /// millisecond timeout).
    /// </summary>
    public static bool Arm(object sync, long deadlineTicks, bool precise = false)
    {
        if (!Available || !EnsureStarted())
        {
            return false;
        }

        DeadlineQueue.Entry entry = t_entry ??= new DeadlineQueue.Entry();
        s_queue!.Arm(entry, sync, deadlineTicks, precise);
        return true;
    }

    /// <summary>The calling thread's wait ended: its deadline is no longer armed.</summary>
    public static void Disarm()
    {
        if (t_entry is { } entry && s_queue is { } queue)
        {
            queue.Disarm(entry);
        }
    }

    /// <summary>The F8/PERF line: deadlines pulsed, the host timer's measured lateness and the spin it costs.</summary>
    public static string PerfLine(double frames)
    {
        DeadlineQueue? queue = s_queue;
        if (queue == null)
        {
            return "PERF host timer: not started";
        }

        double toUs = 1e6 / Stopwatch.Frequency;
        double lateUs = queue.TimerWakes > 0 ? queue.TimerLateTicks * toUs / queue.TimerWakes : 0;
        return $"PERF host timer: {queue.Fired / frames:F1} deadlines/frame pulsed; timer late {lateUs:F0} us on average ({queue.TimerWakes} wakes), estimate {queue.OvershootTicks * toUs:F0} us; spun {queue.SpinTicks * toUs / 1000 / frames:F2} ms/frame before precise deadlines (delays {(PreciseDelays ? "on the timer" : "sleep on their thread")}{(SpinAllowed() ? "" : ", no spin")})";
    }

    private static bool EnsureStarted()
    {
        if (Volatile.Read(ref s_started))
        {
            return true;
        }

        lock (s_startLock)
        {
            if (s_started)
            {
                return true;
            }

            if (s_failed)
            {
                return false;
            }

            ITimerObject timer;
            try
            {
                timer = OperatingSystem.IsWindows() ? new WindowsTimer() : new TimerFd();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                s_failed = true;
                Log.WarnOnce("host-timeout-timer", $"precise wait timeouts off: {e.Message}");
                return false;
            }

            long initial = PreciseSleep.InitialOvershootMicroseconds(OperatingSystem.IsWindows()) * Stopwatch.Frequency / 1_000_000;
            s_queue = new DeadlineQueue(new RealHost(timer), initial, SpinAllowed);
            var thread = new Thread(Run) { IsBackground = true, Name = "HLE timeouts", Priority = ThreadPriority.AboveNormal };
            HostThreads.StartProcessWide(thread);
            Volatile.Write(ref s_started, true);
            return true;
        }
    }

    private static void Run()
    {
        NativeThread.Register("HLE timeouts", NativeThread.Role.Other);
        PreciseSleep.Microseconds(1); // Linux and Android: the 1 us timer slack of the threads that sleep precisely
        DeadlineQueue queue = s_queue!;
        while (true)
        {
            queue.Step();
        }
    }

    /// <summary>The host's clock and timer object; pulses without blocking the timer thread behind a long holder (a
    /// few tries, then the waiter's own millisecond fallback ends its wait).</summary>
    private sealed class RealHost : IHost
    {
        private readonly ITimerObject _timer;

        public RealHost(ITimerObject timer)
        {
            _timer = timer;
        }

        public long Now() => Stopwatch.GetTimestamp();

        public void SetTimer(long targetTicks)
        {
            long left = targetTicks - Stopwatch.GetTimestamp();
            long nanoseconds = Math.Max(1, left <= 0 ? 1 : (long)(left * (1_000_000_000.0 / Stopwatch.Frequency)));
            _timer.Set(nanoseconds);
        }

        public void WaitTimer() => _timer.Wait();

        public void Spin() => Thread.SpinWait(32);

        public bool Pulse(object sync)
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                if (Monitor.TryEnter(sync))
                {
                    try
                    {
                        Monitor.PulseAll(sync);
                    }
                    finally
                    {
                        Monitor.Exit(sync);
                    }

                    return true;
                }

                Thread.Yield();
            }
            return false;
        }
    }

    private interface ITimerObject
    {
        /// <summary>Sets the expiry (relative, nanoseconds; thread safe, also while another thread waits).</summary>
        void Set(long nanoseconds);

        /// <summary>Blocks until the timer expires.</summary>
        void Wait();
    }

    private sealed class WindowsTimer : ITimerObject
    {
        private const uint CREATE_WAITABLE_TIMER_HIGH_RESOLUTION = 0x2, TIMER_ALL_ACCESS = 0x1F0003, INFINITE = 0xFFFFFFFF;
        private readonly nint _handle;

        public WindowsTimer()
        {
            _handle = CreateWaitableTimerExW(0, null, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
            if (_handle == 0)
            {
                throw new InvalidOperationException($"CreateWaitableTimerExW failed ({Marshal.GetLastPInvokeError()})");
            }
        }

        public void Set(long nanoseconds)
        {
            long due = -Math.Max(1, nanoseconds / 100); // relative, 100 ns units
            SetWaitableTimerEx(_handle, ref due, 0, 0, 0, 0, 0);
        }

        public void Wait() => WaitForSingleObject(_handle, INFINITE);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

        [DllImport("kernel32.dll")]
        private static extern bool SetWaitableTimerEx(nint timer, ref long dueTime, int period, nint completion, nint arg, nint wakeContext, uint tolerableDelay);

        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(nint handle, uint ms);
    }

    /// <summary>Linux and Android: a CLOCK_MONOTONIC timerfd; read blocks until it expires.</summary>
    private sealed unsafe class TimerFd : ITimerObject
    {
        private const int CLOCK_MONOTONIC = 1, EINTR = 4;
        private readonly int _fd;

        public TimerFd()
        {
            _fd = timerfd_create(CLOCK_MONOTONIC, 0);
            if (_fd < 0)
            {
                throw new InvalidOperationException($"timerfd_create failed (errno {Marshal.GetLastPInvokeError()})");
            }
        }

        public void Set(long nanoseconds)
        {
            // struct itimerspec { timespec it_interval; timespec it_value; }: four pointer-sized fields on every ABI
            nint* spec = stackalloc nint[4];
            spec[0] = 0;
            spec[1] = 0;
            spec[2] = (nint)(nanoseconds / 1_000_000_000);
            spec[3] = (nint)(nanoseconds % 1_000_000_000);
            timerfd_settime(_fd, 0, spec, null);
        }

        public void Wait()
        {
            ulong expirations;
            while (read(_fd, &expirations, 8) < 0 && Marshal.GetLastPInvokeError() == EINTR)
            {
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int timerfd_create(int clock, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int timerfd_settime(int fd, int flags, nint* newValue, nint* oldValue);

        [DllImport("libc", SetLastError = true)]
        private static extern nint read(int fd, void* buffer, nint count);
    }
}
