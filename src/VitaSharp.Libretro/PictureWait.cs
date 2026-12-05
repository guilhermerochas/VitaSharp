namespace VitaSharp.Libretro;

/// <summary>
/// Whether retro_run waits for the picture of the flip the guest made in the vblank period that just ended. The GPU worker
/// finishes it a few ms after the frontend's call takes the newest picture; without a wait it goes out one call later, a
/// frame (16.7 ms) of delay between the pad and the screen. LRPS2's retro_run waits for its frame the same way, with a
/// limit, and repeats the last picture when it is not there in time. The guest's clock is not involved: the wait starts
/// after its next period was given, so the game lives its 60 vblanks a second as before.
/// </summary>
internal sealed class PictureWait
{
    /// <summary>A wait that ran out this many times in a row (the GPU is slower than a vblank now) rests for <see cref="RestCalls"/>.</summary>
    internal const int MissesBeforeRest = 2;

    /// <summary>The calls without a wait after the limit ran out <see cref="MissesBeforeRest"/> times in a row (a second).</summary>
    internal const int RestCalls = 60;

    /// <summary>The flips counted at the last call; -1 before the first.</summary>
    private long _flips = -1;

    /// <summary>How many pictures the frontend should have had by now: one per flip, since the last time they were counted anew.</summary>
    private long _expected;

    private int _misses;
    private int _rest;

    /// <summary>The longest a call waits for its picture (tests change it).</summary>
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromMilliseconds(5);

    /// <summary>Waits that got their picture in time, since the last reading (the speed line).</summary>
    public int Arrived { get; private set; }

    /// <summary>Waits that ran out, since the last reading.</summary>
    public int Late { get; private set; }

    /// <summary>The guest lived up to the vblank: the number of pictures <paramref name="pictures"/> is to have published
    /// before the frontend gets one, or 0 for no wait (no flip in the period, the emulation paused, the picture already
    /// there, or the waits resting).</summary>
    /// <param name="flips">The guest's flips so far.</param>
    /// <param name="published">The pictures published so far.</param>
    /// <param name="paused">The emulation is paused.</param>
    public long Due(long flips, long published, bool paused)
    {
        if (_flips < 0 || flips < _flips)
        {
            Forget(flips, published); // the first call, or a state put the counter back
            return 0;
        }

        long newFlips = flips - _flips;
        _flips = flips;
        _expected = Math.Max(_expected + newFlips, published); // pictures with no flip (the display's scanout) count too
        if (newFlips == 0 || paused || published >= _expected)
        {
            return 0;
        }

        if (_rest > 0)
        {
            _rest--;
            _expected = published;
            return 0;
        }

        return _expected;
    }

    /// <summary>Waits for the picture <see cref="Due"/> names, at most <see cref="Limit"/>; one that is not there in time
    /// comes with a later call, as without a wait.</summary>
    public bool Await(PictureQueue pictures, long flips, bool paused)
    {
        long due = Due(flips, pictures.Published, paused);
        if (due == 0)
        {
            return false;
        }

        if (pictures.WaitFor(due, Limit))
        {
            Arrived++;
            _misses = 0;
            return true;
        }

        Late++;
        _expected = pictures.Published; // the late ones are not waited for again
        if (++_misses >= MissesBeforeRest)
        {
            _misses = 0;
            _rest = RestCalls;
        }

        return false;
    }

    /// <summary>Counts anew from here (a state was saved or loaded).</summary>
    public void Forget(long flips, long published)
    {
        _flips = flips;
        _expected = published;
        _misses = 0;
        _rest = 0;
    }

    /// <summary>The counts of <see cref="Arrived"/> and <see cref="Late"/>, and starts them anew.</summary>
    public (int Arrived, int Late) Take()
    {
        (int, int) counts = (Arrived, Late);
        (Arrived, Late) = (0, 0);
        return counts;
    }
}
