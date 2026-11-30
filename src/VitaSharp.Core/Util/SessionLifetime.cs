namespace VitaSharp.Core.Util;

/// <summary>
/// The emulated systems that ended in this host process and whether the garbage collector could take them back. A
/// host that runs one session after another in the same process (Android: leave the game, open another; the test
/// host) must not keep an ended one: something process-wide that still points at it (a static, an event, a cache)
/// holds the whole system (guest heap copies, decoders, GPU state, hundreds of MB). An ended session still reachable
/// after two full collections since its end is "held"; the log says so when the next session starts and the F8
/// capture's context.txt has the count. Costs nothing while a session runs: one entry per ended session.
/// </summary>
public static class SessionLifetime
{
    /// <summary>Full (generation 2) collections after its end before a reachable session counts as held: the first
    /// one may still find it on the stack of the frame that disposed it.</summary>
    private const int FullCollectionsBeforeHeld = 2;

    private static readonly object s_lock = new();
    private static readonly List<(WeakReference<Emulator> Session, int FullCollectionsAtEnd)> s_ended = [];
    private static int s_endedCount;

    /// <summary>The sessions that ended in this process.</summary>
    public static int EndedCount
    {
        get
        {
            lock (s_lock)
            {
                return s_endedCount;
            }
        }
    }

    /// <summary>The system of <paramref name="session"/> (a first process) ended (<see cref="Emulator.Dispose"/>).</summary>
    internal static void Ended(Emulator session)
    {
        lock (s_lock)
        {
            s_endedCount++;
            s_ended.RemoveAll(static entry => !entry.Session.TryGetTarget(out _));
            s_ended.Add((new WeakReference<Emulator>(session), GC.CollectionCount(2)));
        }
    }

    /// <summary>The ended sessions still reachable after <see cref="FullCollectionsBeforeHeld"/> full collections
    /// since they ended (a reference kept by something process-wide).</summary>
    public static List<Emulator> Held()
    {
        var held = new List<Emulator>();
        int fullCollections = GC.CollectionCount(2);
        lock (s_lock)
        {
            s_ended.RemoveAll(static entry => !entry.Session.TryGetTarget(out _));
            foreach ((WeakReference<Emulator> session, int atEnd) in s_ended)
            {
                if (fullCollections - atEnd >= FullCollectionsBeforeHeld && session.TryGetTarget(out Emulator? emulator))
                {
                    held.Add(emulator);
                }
            }
        }
        return held;
    }

    /// <summary>The line of the log and of context.txt: sessions ended in this process and those still held.</summary>
    public static string Line()
    {
        int held = Held().Count;
        string verdict = held == 0 ? "none held" : $"{held} still held in memory after full collections (a leak: something process-wide keeps them)";
        return $"previous sessions: {EndedCount} ended in this process, {verdict}";
    }
}
