namespace VitaSharp.Core.Util;

/// <summary>
/// The difference of running totals between two reports: a PERF line that counts from the start cannot tell what the
/// last seconds did (a capture's "since the last line" values).
/// </summary>
internal sealed class TotalsWindow(int count)
{
    private readonly object _lock = new();
    private readonly long[] _previous = new long[count];

    /// <summary>The growth of each of <paramref name="totals"/> since the previous call (the first: since the start).</summary>
    public long[] Advance(ReadOnlySpan<long> totals)
    {
        long[] delta = new long[_previous.Length];
        lock (_lock)
        {
            for (int i = 0; i < _previous.Length; i++)
            {
                delta[i] = totals[i] - _previous[i];
                _previous[i] = totals[i];
            }
        }

        return delta;
    }

    /// <summary>The totals started over.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            Array.Clear(_previous);
        }
    }
}
