using System.Diagnostics;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF exceptions": the managed exceptions thrown in the process (first chance: caught or not), per second over the
/// last report's stretch and in total, and where they come from (type and throwing method). A try block costs almost
/// nothing while nothing throws, but a throw costs microseconds (stack walk, two-pass unwinding), so an exception used
/// as control flow on a hot path (per instruction, per HLE call, per draw) shows up here as thousands per second.
/// The handler counts every throw; the throwing method (reflection over the stack trace) is resolved for the first
/// <see cref="SitesExact"/> throws of a type and then one in <see cref="SiteSampling"/>, so a storm of throws does not
/// pay the reflection each time.
/// </summary>
public static class FirstChanceExceptions
{
    /// <summary>Throws of a type whose site is always resolved, before the sampling starts.</summary>
    internal const int SitesExact = 16;

    /// <summary>After <see cref="SitesExact"/>, one throw in this many has its site resolved.</summary>
    internal const int SiteSampling = 256;

    private const int MaxSites = 64;

    private static readonly object s_lock = new();
    private static readonly Dictionary<Type, long> s_byType = [];
    private static readonly Dictionary<(Type Type, string Site), long> s_bySite = [];
    private static long s_total;
    private static int s_installed;
    private static long s_windowTotal;
    private static long s_windowTimestamp;

    /// <summary>Exceptions thrown in the process since <see cref="Install"/> (first chance).</summary>
    public static long Total => Interlocked.Read(ref s_total);

    /// <summary>Subscribes the counter once per process (idempotent).</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
        {
            return;
        }

        s_windowTimestamp = Stopwatch.GetTimestamp();
        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
    }

    private static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        Interlocked.Increment(ref s_total);
        Type type = e.Exception.GetType();
        long ofType;
        lock (s_lock)
        {
            ofType = s_byType.GetValueOrDefault(type) + 1;
            s_byType[type] = ofType;
        }

        if (ofType > SitesExact && ofType % SiteSampling != 0)
        {
            return;
        }

        string site = SiteOf(e.Exception);
        long weight = ofType > SitesExact ? SiteSampling : 1;
        lock (s_lock)
        {
            if (s_bySite.Count < MaxSites || s_bySite.ContainsKey((type, site)))
            {
                s_bySite[(type, site)] = s_bySite.GetValueOrDefault((type, site)) + weight;
            }
        }
    }

    /// <summary>The throwing method, from the first line of the stack trace ("at Namespace.Type.Method(...)"): the
    /// trace text works under NativeAOT, where the reflection of <see cref="Exception.TargetSite"/> may be trimmed.</summary>
    internal static string SiteOf(Exception exception)
    {
        string? trace = exception.StackTrace;
        if (string.IsNullOrEmpty(trace))
        {
            return "?";
        }

        int start = trace.IndexOf("at ", StringComparison.Ordinal);
        if (start < 0)
        {
            return "?";
        }

        start += 3;
        int end = trace.IndexOf('(', start);
        int lineEnd = trace.IndexOf('\n', start);
        if (end < 0 || (lineEnd >= 0 && lineEnd < end))
        {
            end = lineEnd >= 0 ? lineEnd : trace.Length;
        }

        string method = trace[start..end].Trim();
        // keep Type.Method: the namespace only makes the line longer
        int lastDot = method.LastIndexOf('.');
        int typeDot = lastDot > 0 ? method.LastIndexOf('.', lastDot - 1) : -1;
        return typeDot >= 0 ? method[(typeDot + 1)..] : method;
    }

    /// <summary>The PERF exceptions line: throws per second since the previous call, per frame and in total, and the
    /// busiest types and sites (sites past the first throws of a type are sampled, so their counts are estimates).</summary>
    public static string Line(long frames)
    {
        long total = Total;
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Max(1e-3, (now - s_windowTimestamp) / (double)Stopwatch.Frequency);
        double perSecond = (total - s_windowTotal) / seconds;
        s_windowTotal = total;
        s_windowTimestamp = now;
        string types;
        string sites;
        lock (s_lock)
        {
            types = string.Join(", ", s_byType.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key.Name} {kv.Value}"));
            sites = string.Join(", ", s_bySite.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key.Type.Name} at {kv.Key.Site} ~{kv.Value}"));
        }

        return $"PERF exceptions: {perSecond:F1}/s over the last {seconds:F0} s, {total} first-chance in total ({total / (double)Math.Max(1, frames):F2}/frame)"
            + (total == 0 ? "" : $"; by type: {types}; by site: {sites}");
    }
}
