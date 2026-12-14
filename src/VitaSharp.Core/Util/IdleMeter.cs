namespace VitaSharp.Core.Util;

/// <summary>The time a worker thread spent waiting for work, the wait it is in now included: a total added only when a
/// wait ends reads as "busy" for the whole of a long wait still open. Written by the worker, read by any thread.</summary>
internal sealed class IdleMeter
{
    private long _endedTicks;
    private long _since;

    /// <summary>The worker starts to wait at <paramref name="now"/>.</summary>
    public void Begin(long now)
    {
        Volatile.Write(ref _since, now);
    }

    /// <summary>The worker's wait ended at <paramref name="now"/>.</summary>
    public void End(long now)
    {
        long since = _since;
        if (since == 0)
        {
            return;
        }

        Volatile.Write(ref _since, 0);
        Volatile.Write(ref _endedTicks, _endedTicks + Math.Max(0, now - since));
    }

    /// <summary>Ticks waited until <paramref name="now"/>.</summary>
    public long SoFar(long now)
    {
        long since = Volatile.Read(ref _since);
        return Volatile.Read(ref _endedTicks) + (since == 0 ? 0 : Math.Max(0, now - since));
    }
}
