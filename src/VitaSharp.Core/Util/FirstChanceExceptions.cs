using System.Diagnostics;

namespace VitaSharp.Core.Util;

/// <summary>
/// "PERF exceptions": the managed exceptions thrown in the process (first chance: caught or not), per second over the
/// last report's stretch and in total, and where they come from (type and throwing method). A try block costs almost
/// nothing while nothing throws, but a throw costs microseconds (stack walk, two-pass unwinding), so an exception used
/// as control flow on a hot path (per instruction, per HLE call, per draw) shows up here as thousands per second.
/// The process has one <see cref="FirstChanceCounter"/>, fed by the AppDomain's first-chance event.
/// </summary>
public static class FirstChanceExceptions
{
    private static readonly FirstChanceCounter s_process = new();
    private static int s_installed;

    /// <summary>Exceptions thrown in the process since <see cref="Install"/> (first chance).</summary>
    public static long Total => s_process.Total;

    /// <summary>The process counter (tests read its per-type counts; the line is <see cref="Line"/>).</summary>
    internal static FirstChanceCounter Process => s_process;

    /// <summary>Subscribes the counter once per process (idempotent).</summary>
    public static void Install()
    {
        if (Interlocked.Exchange(ref s_installed, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
    }

    private static void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
    {
        s_process.Record(e.Exception);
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

        return ShortName(trace[start..end].Trim());
    }

    /// <summary>Type.Method of a "Namespace.Type.Method" name: the namespace only makes the line longer.</summary>
    private static string ShortName(string method)
    {
        int lastDot = method.LastIndexOf('.');
        int typeDot = lastDot > 0 ? method.LastIndexOf('.', lastDot - 1) : -1;
        return typeDot >= 0 ? method[(typeDot + 1)..] : method;
    }

    /// <summary>Whether the exception was thrown by the emulator's own code (the first frame of its trace).</summary>
    internal static bool ThrownByOurCode(Exception exception)
    {
        string? trace = exception.StackTrace;
        int start = trace?.IndexOf("at ", StringComparison.Ordinal) ?? -1;
        return start >= 0 && trace!.AsSpan(start + 3).StartsWith(OurNamespace, StringComparison.Ordinal);
    }

    private const string OurNamespace = "VitaSharp.";

    /// <summary>
    /// The emulator method that called into the library which threw (int.Parse, Convert.FromHexString...): at first
    /// chance the exception's own trace holds only the throwing frame, so a library throw would name the library
    /// helper, not our site. The handler runs on the throwing thread before any unwinding, so the current stack still
    /// has the caller: its first frame in our namespace below the throwing frame (the frames above it are the handler
    /// and whoever subscribed it). Null when there is none.
    /// </summary>
    internal static string? OurCaller(Exception exception)
    {
        string text = new StackTrace(1, false).ToString();
        string? trace = exception.StackTrace;
        int throwAt = trace?.IndexOf("at ", StringComparison.Ordinal) ?? -1;
        int at = 0;
        if (throwAt >= 0)
        {
            int nameEnd = trace!.IndexOf('(', throwAt);
            string thrower = nameEnd > throwAt ? trace[throwAt..nameEnd] : trace[throwAt..];
            at = Math.Max(0, text.IndexOf(thrower, StringComparison.Ordinal));
        }

        while ((at = text.IndexOf("at " + OurNamespace, at, StringComparison.Ordinal)) >= 0)
        {
            int start = at + 3;
            int end = text.IndexOf('(', start);
            int lineEnd = text.IndexOf('\n', start);
            if (end < 0 || (lineEnd >= 0 && lineEnd < end))
            {
                end = lineEnd >= 0 ? lineEnd : text.Length;
            }

            string method = text[start..end].Trim();
            at = end;
            if (!method.StartsWith(typeof(FirstChanceExceptions).FullName!, StringComparison.Ordinal)
                && !method.StartsWith(typeof(FirstChanceCounter).FullName!, StringComparison.Ordinal))
            {
                return ShortName(method);
            }
        }

        return null;
    }

    /// <summary>The PERF exceptions line of the process (see <see cref="FirstChanceCounter.Line"/>).</summary>
    public static string Line(long frames)
    {
        return s_process.Line(frames);
    }
}

/// <summary>
/// Counts first-chance throws by type and by site (type + throwing method). Every throw is counted; the site
/// (reflection over the stack trace) is resolved for the first <see cref="SitesExact"/> throws of a type and then one
/// in <see cref="SiteSampling"/>, so a storm of throws does not pay the reflection each time. The site table keeps at
/// most <see cref="MaxSites"/> entries with the space-saving rule (Metwally et al.): a new site past the limit takes
/// the place of the smallest one and inherits its count, so a site that becomes hot late in the run still enters the
/// table and its count is an over-estimate by at most the evicted count, instead of being dropped forever.
/// </summary>
internal sealed class FirstChanceCounter
{
    /// <summary>Throws of a type whose site is always resolved, before the sampling starts.</summary>
    internal const int SitesExact = 16;

    /// <summary>After <see cref="SitesExact"/>, one throw in this many has its site resolved.</summary>
    internal const int SiteSampling = 256;

    /// <summary>Sites kept in the table (the smallest is replaced past this).</summary>
    internal const int MaxSites = 64;

    private readonly object _lock = new();
    private readonly Dictionary<Type, long> _byType = [];
    private readonly Dictionary<(Type Type, string Site), long> _bySite = [];
    private long _total;
    private long _windowTotal;
    private long _windowTimestamp = Stopwatch.GetTimestamp();

    /// <summary>Throws recorded so far.</summary>
    public long Total => Interlocked.Read(ref _total);

    /// <summary>Throws of <paramref name="type"/> recorded so far.</summary>
    public long CountOf(Type type)
    {
        lock (_lock)
        {
            return _byType.GetValueOrDefault(type);
        }
    }

    /// <summary>Records one throw of <paramref name="exception"/>, its site resolved from the stack trace; a throw
    /// from a library (a parser, the file system) also names the emulator method that called it ("X via Y"), so the
    /// line points at our code. Call it from the first-chance handler (the caller is read from the current stack).</summary>
    public void Record(Exception exception)
    {
        Type type = exception.GetType();
        long weight = CountType(type);
        if (weight != 0)
        {
            string site = FirstChanceExceptions.SiteOf(exception);
            if (!FirstChanceExceptions.ThrownByOurCode(exception) && FirstChanceExceptions.OurCaller(exception) is { } caller)
            {
                site += " via " + caller;
            }

            AddSite(type, site, weight);
        }
    }

    /// <summary>Records one throw of <paramref name="type"/> at a known <paramref name="site"/> (tests).</summary>
    internal void Record(Type type, string site)
    {
        long weight = CountType(type);
        if (weight != 0)
        {
            AddSite(type, site, weight);
        }
    }

    /// <summary>Counts the throw; returns the weight its site gets (1 while exact, the sampling step after), or 0
    /// when the site is not sampled this time.</summary>
    private long CountType(Type type)
    {
        Interlocked.Increment(ref _total);
        long ofType;
        lock (_lock)
        {
            ofType = _byType.GetValueOrDefault(type) + 1;
            _byType[type] = ofType;
        }

        if (ofType <= SitesExact)
        {
            return 1;
        }

        return ofType % SiteSampling == 0 ? SiteSampling : 0;
    }

    private void AddSite(Type type, string site, long weight)
    {
        (Type Type, string Site) key = (type, site);
        lock (_lock)
        {
            if (_bySite.TryGetValue(key, out long count))
            {
                _bySite[key] = count + weight;
                return;
            }

            long inherited = 0;
            if (_bySite.Count >= MaxSites)
            {
                // space-saving: the smallest site gives its place (and its count, as the error bound) to the new one
                (Type Type, string Site) smallest = default;
                long smallestCount = long.MaxValue;
                foreach (KeyValuePair<(Type Type, string Site), long> entry in _bySite)
                {
                    if (entry.Value < smallestCount)
                    {
                        smallest = entry.Key;
                        smallestCount = entry.Value;
                    }
                }

                _bySite.Remove(smallest);
                inherited = smallestCount;
            }

            _bySite[key] = inherited + weight;
        }
    }

    /// <summary>The PERF exceptions line: throws per second since the previous call, per frame and in total, and the
    /// busiest types and sites (sites past the first throws of a type are sampled, so their counts are estimates).</summary>
    public string Line(long frames)
    {
        long total = Total;
        long now = Stopwatch.GetTimestamp();
        double seconds = Math.Max(1e-3, (now - _windowTimestamp) / (double)Stopwatch.Frequency);
        double perSecond = (total - _windowTotal) / seconds;
        _windowTotal = total;
        _windowTimestamp = now;
        string types;
        string sites;
        lock (_lock)
        {
            types = string.Join(", ", _byType.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key.Name} {kv.Value}"));
            sites = string.Join(", ", _bySite.OrderByDescending(kv => kv.Value).Take(6).Select(kv => $"{kv.Key.Type.Name} at {kv.Key.Site} ~{kv.Value}"));
        }

        return $"PERF exceptions: {perSecond:F1}/s over the last {seconds:F0} s, {total} first-chance in total ({total / (double)Math.Max(1, frames):F2}/frame)"
            + (total == 0 ? "" : $"; by type: {types}; by site: {sites}");
    }
}
