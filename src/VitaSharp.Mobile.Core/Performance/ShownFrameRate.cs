namespace VitaSharp.Mobile.Core.Performance;

/// <summary>
/// The frames per second the overlay shows, from the game's frame count and the time that really passed between two
/// updates. The updates are asked for once a second and run on the interface thread, which a busy phone delays: taking
/// each interval for a whole second, an update after 1.3 s and the next after 0.7 s would show 65 and 35 fps in a game
/// that kept 50.
/// </summary>
public sealed class ShownFrameRate
{
    /// <summary>An update sooner than this after the last one keeps its number: updates that waited together run one right
    /// after the other, and a few milliseconds say nothing of the rate.</summary>
    public const double MinSeconds = 0.5;

    private long _frames, _ticks = -1;
    private double _longest;

    /// <summary>The number to show.</summary>
    public long Fps { get; private set; }

    /// <summary>The game has shown <paramref name="frames"/> frames at <paramref name="ticks"/> (of
    /// <paramref name="frequency"/> per second). Returns <see cref="Fps"/>.</summary>
    public long Update(long frames, long ticks, long frequency)
    {
        if (_ticks >= 0)
        {
            double seconds = (ticks - _ticks) / (double)frequency;
            if (seconds < MinSeconds)
            {
                return Fps;
            }

            Fps = (long)Math.Round((frames - _frames) / seconds);
            _longest = Math.Max(_longest, seconds);
        }

        _frames = frames;
        _ticks = ticks;
        return Fps;
    }

    /// <summary>The longest time between two updates since the last call, seconds (for the log).</summary>
    public double TakeLongest()
    {
        double longest = _longest;
        _longest = 0;
        return longest;
    }
}
