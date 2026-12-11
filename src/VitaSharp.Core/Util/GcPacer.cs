namespace VitaSharp.Core.Util;

/// <summary>
/// Frame-boundary young collections (A/B, <c>VITASHARP_GC_PACE=&lt;KB&gt;</c>, off by default). Not implemented yet: the
/// API with the old behaviour (no collection is ever paced), for the tests of the next commit.
/// </summary>
public static class GcPacer
{
    /// <summary>Collections this pacer ran since the process started.</summary>
    public static int PacedCollections => 0;

    /// <summary>The runtime pause time of those collections.</summary>
    public static TimeSpan PacedPause => TimeSpan.Zero;

    /// <summary>The managed thread id that ran the last paced collection (0: none yet).</summary>
    public static int LastPacedThreadId => 0;

    /// <summary>True when the pacer is on.</summary>
    public static bool Enabled => false;

    /// <summary>Sets the threshold in KB (0 turns the pacer off).</summary>
    public static void Configure(long thresholdKb)
    {
    }

    /// <summary>The policy (pure).</summary>
    internal static bool ShouldCollect(long allocatedSinceLastGen0, long thresholdBytes) => false;

    /// <summary>Once per presented frame.</summary>
    public static void OnPresent()
    {
    }

    /// <summary>For the PERF gc window line: the pacer's counters as of now.</summary>
    internal static (int Collections, double PauseMs) Sample() => (0, 0);
}
