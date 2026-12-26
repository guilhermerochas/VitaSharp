using System.Globalization;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

public sealed partial class GpuQueue
{
    /// <summary>Ticks and count of each <see cref="GuestWait"/> site, then of the display holds, then the frames.</summary>
    private const int GuestWaitTotals = (5 + 1) * 2 + 1;

    private static readonly TotalsWindow s_guestWaitWindow = new(GuestWaitTotals);

    /// <summary>What the reports add to the PERF guest waits line: the same per-frame values since the last time.</summary>
    public static string GuestWaitSinceLast(long frames)
    {
        long[] totals = new long[GuestWaitTotals];
        for (int i = 0; i < s_guestWaitTicks.Length; i++)
        {
            totals[i * 2] = Interlocked.Read(ref s_guestWaitTicks[i]);
            totals[i * 2 + 1] = Interlocked.Read(ref s_guestWaitCount[i]);
        }

        totals[^3] = Interlocked.Read(ref s_displayHoldTicks);
        totals[^2] = Interlocked.Read(ref s_displayHoldCount);
        totals[^1] = frames;
        return GuestWaitSince(s_guestWaitWindow, totals);
    }

    /// <summary><see cref="GuestWaitSinceLast"/> from the totals (unit-tested).</summary>
    internal static string GuestWaitSince(TotalsWindow window, ReadOnlySpan<long> totals)
    {
        long[] delta = window.Advance(totals);
        long frames = Math.Max(1, delta[^1]);
        double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        CultureInfo inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(inv, $" since the last line ({delta[^1]} frames):");
        for (int i = 0; i < s_guestWaitTicks.Length; i++)
        {
            sb.Append(inv, $" {(GuestWait)i} {delta[i * 2] * tickMs / frames:F2} ({delta[i * 2 + 1] / (double)frames:F2});");
        }

        sb.Append(inv, $" GPU worker held for the display {delta[^3] * tickMs / frames:F2} ({delta[^2] / (double)frames:F2});");
        return sb.ToString();
    }
}
