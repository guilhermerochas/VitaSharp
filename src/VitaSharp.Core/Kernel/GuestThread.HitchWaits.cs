using VitaSharp.Core.Hle;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// What the thread waited since the last present, for the <c>[hitch]</c> line (<see cref="FrameLedger"/>): its wait
/// calls (the longest one by name) and its waits for the emulated memory card. A long present interval names the host's
/// causes; which of the game's threads stood still, and in what, was only in a capture. Kept by the thread itself at the
/// end of each wait, whose times the time split reads anyway (GuestThread.TimeSplit.cs): a few field writes per wait,
/// nothing per present and no allocation; the text is only made for a hitch.
/// </summary>
public sealed partial class GuestThread
{
    /// <summary>A thread's waits in the present interval, in host Stopwatch ticks.</summary>
    internal readonly record struct HitchWaits(string Thread, bool Presenter, long WaitTicks, long CardTicks, long LongestTicks, string Longest);

    /// <summary>The present interval (<see cref="FrameLedger.HitchInterval"/>) the fields below are of.</summary>
    private int _hitchInterval;
    private long _hitchWaitTicks;
    private long _hitchCardTicks;
    private long _hitchLongestTicks;
    private HleFunction? _hitchLongest;

    /// <summary>When the thread began the wait for the emulated card it is in, 0 outside one.</summary>
    private long _cardWaitFrom;

    /// <summary>The thread's first wait to end after a present starts its totals again.</summary>
    private void EnterHitchInterval()
    {
        int interval = FrameLedger.HitchInterval;
        if (interval == _hitchInterval)
        {
            return;
        }

        _hitchInterval = interval;
        _hitchWaitTicks = 0;
        _hitchCardTicks = 0;
        _hitchLongestTicks = 0;
        _hitchLongest = null;
    }

    /// <summary>The part of a wait since <paramref name="from"/> that is inside the present interval.</summary>
    private static long InHitchInterval(long from, long now)
    {
        return Math.Max(0, now - Math.Max(from, FrameLedger.HitchIntervalStart));
    }

    /// <summary>A wait call ended (the time split's two host times).</summary>
    private void NoteHitchWait(HleFunction function, long from, long now)
    {
        EnterHitchInterval();
        long ticks = InHitchInterval(from, now);
        _hitchWaitTicks += ticks;
        if (ticks > _hitchLongestTicks)
        {
            _hitchLongestTicks = ticks;
            _hitchLongest = function;
        }
    }

    /// <summary>The thread starts to wait for the emulated card to complete its read.</summary>
    internal void CardWaitBegins()
    {
        Volatile.Write(ref _cardWaitFrom, GuestClock.HostNow());
    }

    /// <summary>The wait for the emulated card ended.</summary>
    internal void CardWaitEnds()
    {
        EnterHitchInterval();
        _hitchCardTicks += InHitchInterval(_cardWaitFrom, GuestClock.HostNow());
        Volatile.Write(ref _cardWaitFrom, 0);
    }

    /// <summary>The waits since the last present, the one the thread is in now included (read by the thread that
    /// presents: racy, statistics).</summary>
    internal HitchWaits HitchWaitsNow(bool presenter, long now)
    {
        bool current = _hitchInterval == FrameLedger.HitchInterval;
        long waits = current ? _hitchWaitTicks : 0;
        long card = current ? _hitchCardTicks : 0;
        long longestTicks = current ? _hitchLongestTicks : 0;
        HleFunction? longest = current ? _hitchLongest : null;
        long cardFrom = Volatile.Read(ref _cardWaitFrom);
        long waitFrom = Volatile.Read(ref _splitMarkHost);
        if (cardFrom != 0)
        {
            card += InHitchInterval(cardFrom, now);
        }
        else if ((_hleSeq & 1) == 1 && waitFrom != 0 && (Status == ThreadStatus.Waiting || BlockedInHost))
        {
            long open = InHitchInterval(waitFrom, now);
            waits += open;
            if (open > longestTicks)
            {
                longestTicks = open;
                longest = _loopLastCall;
            }
        }

        return new HitchWaits(Name, presenter, waits, card, longestTicks, longest?.Name ?? "");
    }
}
