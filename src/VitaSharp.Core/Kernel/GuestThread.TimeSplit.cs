using System.Diagnostics;
using VitaSharp.Core.Hle;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Where a guest thread's time went, all of it: every stretch of guest code between two HLE calls, every HLE call that
/// is not a wait and every wait, however short (the GAPTRACE lines only show stretches over 300 µs, and Dead Space's
/// mixer round on the phone spent most of its ~11.5 ms of guest time in shorter ones). Per kind it adds up how many
/// there were, their host time, the guest time the clock moved meanwhile and the time the lag clock left out
/// meanwhile (process-wide, as the GAPTRACE lag field), plus how many times the thread gave its core away. Cost per HLE
/// call: two host timestamps (the clock's, a test seam), two clock readings and a few adds, no allocation. The F8 report and the thread
/// descriptions show the totals; every GAPTRACE line shows what changed since the thread's previous line.
/// </summary>
public sealed partial class GuestThread
{
    /// <summary>One kind of stretch: how many, their host time, the guest time and the time the clock left out over
    /// them (Stopwatch ticks).</summary>
    public struct TimeSplitPart
    {
        public long Count;
        public long HostTicks;
        public long GuestTicks;
        public long LagTicks;

        internal void Add(long hostTicks, long guestTicks, long lagTicks)
        {
            Count++;
            HostTicks += hostTicks;
            GuestTicks += guestTicks;
            LagTicks += lagTicks;
        }

        public readonly TimeSplitPart Minus(in TimeSplitPart earlier)
        {
            return new TimeSplitPart
            {
                Count = Count - earlier.Count,
                HostTicks = HostTicks - earlier.HostTicks,
                GuestTicks = GuestTicks - earlier.GuestTicks,
                LagTicks = LagTicks - earlier.LagTicks,
            };
        }

        /// <summary>"n host/guest/lag ms".</summary>
        public readonly string Format()
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            return $"{Count} {HostTicks * ms:F1}/{GuestTicks * ms:F1}/{LagTicks * ms:F1}";
        }
    }

    /// <summary>The thread's time by kind of stretch, since it started.</summary>
    public struct TimeSplit
    {
        /// <summary>Guest code between an HLE call's return and the next call's entry.</summary>
        public TimeSplitPart Code;

        /// <summary>HLE calls that do not wait in the scheduler (their declared cost is not <see cref="HleCost.SchedulerWait"/>
        /// or <see cref="HleCost.ServiceCall"/>).</summary>
        public TimeSplitPart Calls;

        /// <summary>HLE calls that wait or reschedule in the scheduler.</summary>
        public TimeSplitPart Waits;

        /// <summary>Of <see cref="Waits"/>: the IPC requests to a system service (<see cref="HleCost.ServiceCall"/>: NP,
        /// libshellsvc, liblocation, screenshot and media export), so a report tells a service's round trips from
        /// the thread's own waits.</summary>
        public long ServiceCalls;

        /// <summary>Times the thread gave its emulated core away.</summary>
        public long CoreReleases;

        public readonly TimeSplit Minus(in TimeSplit earlier)
        {
            return new TimeSplit
            {
                Code = Code.Minus(earlier.Code),
                Calls = Calls.Minus(earlier.Calls),
                Waits = Waits.Minus(earlier.Waits),
                ServiceCalls = ServiceCalls - earlier.ServiceCalls,
                CoreReleases = CoreReleases - earlier.CoreReleases,
            };
        }

        /// <summary>"code n h/g/lag ms, calls ..., waits ... (service calls n), core releases n".</summary>
        public readonly string Format()
        {
            return $"code {Code.Format()}, calls {Calls.Format()}, waits {Waits.Format()} (n host/guest/lag ms; service calls {ServiceCalls}), core releases {CoreReleases}";
        }
    }

    private TimeSplit _timeSplit;
    private long _splitMarkHost;
    private long _splitMarkGuest;
    private long _splitMarkLag;
    private TimeSplit _splitAtLastGapLine;

    /// <summary>The thread's time split so far (read by other threads for reports: racy, statistics).</summary>
    public TimeSplit TimeSplitSoFar
    {
        get
        {
            TimeSplit split = _timeSplit;
            split.CoreReleases = CoreReleases;
            return split;
        }
    }

    /// <summary>Ends the open stretch at "now" into <paramref name="part"/> and starts the next one.</summary>
    private void SplitAt(ref TimeSplitPart part)
    {
        long host = Util.GuestClock.HostNow();
        long guest = Util.GuestClock.Ticks;
        long lag = Util.GuestClock.LagTotalTicks;
        if (_splitMarkHost != 0)
        {
            part.Add(host - _splitMarkHost, guest - _splitMarkGuest, lag - _splitMarkLag);
        }

        _splitMarkHost = host;
        _splitMarkGuest = guest;
        _splitMarkLag = lag;
    }

    /// <summary>At an HLE call's entry: the guest code stretch since the last return ends.</summary>
    internal void SplitAtHleEntry()
    {
        SplitAt(ref _timeSplit.Code);
    }

    /// <summary>At an HLE call's return: the call ends, as a wait or a call by its declared cost.</summary>
    internal void SplitAtHleReturn(HleFunction function)
    {
        if (function.CostClass is HleCost.SchedulerWait or HleCost.ServiceCall)
        {
            SplitAt(ref _timeSplit.Waits);
            if (function.CostClass == HleCost.ServiceCall)
            {
                _timeSplit.ServiceCalls++;
            }
        }
        else
        {
            SplitAt(ref _timeSplit.Calls);
        }
    }

    /// <summary>The split since this thread's previous GAPTRACE line (for the next one), and starts the next interval.</summary>
    private string TimeSplitSinceLastGapLine()
    {
        TimeSplit now = TimeSplitSoFar;
        TimeSplit since = now.Minus(_splitAtLastGapLine);
        _splitAtLastGapLine = now;
        return since.Format();
    }

    /// <summary>For a thread description: the split since the thread started.</summary>
    private string DescribeTimeSplit()
    {
        return _timeSplit.Code.Count + _timeSplit.Calls.Count + _timeSplit.Waits.Count == 0 ? "" : $" time-split=[{TimeSplitSoFar.Format()}]";
    }
}
