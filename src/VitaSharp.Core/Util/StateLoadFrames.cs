using System.Diagnostics;
using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>
/// The frames right after a save state's load: how many were presented, the longest time between two of them and how many
/// came more than <see cref="LongMs"/> after the one before. It is measured whether or not the load translates the state's
/// blocks (<see cref="EnvVars.StateWarmup"/>), so the two sides are compared by the same numbers. Times are the emulation's
/// (<see cref="EmulationPause.ActiveHostTicks"/>): the load itself and a pause are not a gap. One comparison per present
/// outside the window; no allocation in it but the line at its end.
/// </summary>
internal static class StateLoadFrames
{
    /// <summary>The seconds after the load that are measured.</summary>
    public const int Seconds = 15;

    /// <summary>A frame that comes later than this after the one before is counted.</summary>
    public const int LongMs = 50;

    private static readonly object s_lock = new();
    private static volatile bool s_measuring;
    private static bool s_measured;
    private static long s_start;
    private static long s_last;
    private static long s_longest;
    private static int s_frames;
    private static int s_long;

    /// <summary>The load is done and the game goes on at <paramref name="now"/>: a new measurement.</summary>
    public static void Begin(long now)
    {
        lock (s_lock)
        {
            s_start = now;
            s_last = now;
            s_longest = 0;
            s_frames = 0;
            s_long = 0;
            s_measured = true;
            s_measuring = true;
        }
    }

    /// <summary>A present at the emulation's time now.</summary>
    public static void OnPresent()
    {
        if (s_measuring && Present(EmulationPause.ActiveHostTicks) && Cpu.StateWarmup.Line is { } line)
        {
            Log.Info(line);
        }
    }

    /// <summary>A present at <paramref name="now"/>; true for the one that ends the measurement.</summary>
    internal static bool Present(long now)
    {
        lock (s_lock)
        {
            if (!s_measuring)
            {
                return false;
            }

            long gap = now - s_last;
            s_last = now;
            s_longest = Math.Max(s_longest, gap);
            s_frames++;
            if (gap > LongMs * Stopwatch.Frequency / 1000)
            {
                s_long++;
            }

            s_measuring = now - s_start < Seconds * Stopwatch.Frequency;
            return !s_measuring;
        }
    }

    /// <summary>The numbers as of <paramref name="now"/>; null before the first load. While it measures, the time since the
    /// last frame counts as a gap, so a game that stopped is seen before its next frame.</summary>
    public static string? Text(long now)
    {
        lock (s_lock)
        {
            if (!s_measured)
            {
                return null;
            }

            long longest = s_measuring ? Math.Max(s_longest, now - s_last) : s_longest;
            string window = s_measuring ? $"{Math.Max(0, now - s_start) / Stopwatch.Frequency} s so far" : $"{Seconds} s";
            return string.Create(CultureInfo.InvariantCulture,
                $"longest gap between frames {longest * 1000.0 / Stopwatch.Frequency:F0} ms and {s_long} of {s_frames} frames over {LongMs} ms in the {window} after");
        }
    }

    /// <summary>As before the first load (tests).</summary>
    internal static void Reset()
    {
        lock (s_lock)
        {
            s_measuring = false;
            s_measured = false;
        }
    }
}
