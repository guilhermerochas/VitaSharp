namespace VitaSharp.Mobile.Core.Performance;

/// <summary>The rate the game's surface asks of the display.</summary>
public static class DisplayRateChoice
{
    /// <summary>How far from a whole multiple a rate may be (119.88 Hz is twice 60).</summary>
    private const float Tolerance = 0.01f;

    /// <summary>
    /// The game's own rate, or with <paramref name="fastest"/> the highest rate in <paramref name="supported"/> that is
    /// a whole multiple of it: every frame still stays up for a whole number of refreshes, and a finished image waits
    /// for a shorter one. The game's rate when the display has no such rate.
    /// </summary>
    public static float For(float gameRate, ReadOnlySpan<float> supported, bool fastest)
    {
        float chosen = gameRate;
        if (!fastest || gameRate <= 0)
        {
            return chosen;
        }

        foreach (float rate in supported)
        {
            float times = rate / gameRate;
            float whole = MathF.Round(times);
            if (whole >= 1 && MathF.Abs(times - whole) <= whole * Tolerance && rate > chosen && !fastest)
            {
                chosen = rate;
            }
        }

        return chosen;
    }
}
