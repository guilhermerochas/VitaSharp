using System.Globalization;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The applications asked for by name or URI (F8 capture, log): per application, how many times it was asked for and by
/// whom last, how many processes started, how many requests went to the process already running, which process replaced
/// an older one, and how the last process ended. A service the shell asks for again and again is read here. Requests are
/// rare, so counting costs nothing on any hot path.
/// </summary>
public sealed class AppLaunchLedger
{
    /// <summary>Prefix of each context.txt line (report.txt's "Application requests").</summary>
    public const string Prefix = "app-request: ";

    private sealed class Entry
    {
        public int Asked;
        public int Started;
        public int Reused;
        public int Replaced;
        public string LastAskedBy = "";
        public string? LastReplacedBy;
        public string? LastEnd;
    }

    private readonly object _gate = new();
    private readonly SortedDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One more request for an application; returns how many there were, this one included.</summary>
    public int Asked(string name, string caller)
    {
        lock (_gate)
        {
            Entry entry = Get(name);
            entry.LastAskedBy = caller;
            return ++entry.Asked;
        }
    }

    /// <summary>A request started a new process.</summary>
    public void Started(string name)
    {
        lock (_gate)
        {
            Get(name).Started++;
        }
    }

    /// <summary>A request went to the process already running.</summary>
    public void Reused(string name)
    {
        lock (_gate)
        {
            Get(name).Reused++;
        }
    }

    /// <summary>A newer process took the application's name and the older one was destroyed.</summary>
    public void Replaced(string name, string newer)
    {
        lock (_gate)
        {
            Entry entry = Get(name);
            entry.Replaced++;
            entry.LastReplacedBy = newer;
        }
    }

    /// <summary>A process of the application ended; only applications that were asked for are kept.</summary>
    public void Ended(string name, string how)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(name, out Entry? entry))
            {
                entry.LastEnd = how;
            }
        }
    }

    /// <summary>context.txt's lines, one per application, each with <see cref="Prefix"/>.</summary>
    public List<string> Lines()
    {
        var lines = new List<string>();
        lock (_gate)
        {
            foreach ((string name, Entry entry) in _entries)
            {
                string replacedBy = entry.LastReplacedBy is { } newer ? $" (last by {newer})" : "";
                lines.Add(Prefix + string.Create(CultureInfo.InvariantCulture,
                    $"{name}: asked {entry.Asked} times (last by {entry.LastAskedBy}), {entry.Started} started, {entry.Reused} given to the running process, {entry.Replaced} replaced{replacedBy}; last end: {entry.LastEnd ?? "none"}"));
            }
        }

        return lines;
    }

    private Entry Get(string name)
    {
        if (!_entries.TryGetValue(name, out Entry? entry))
        {
            entry = new Entry();
            _entries[name] = entry;
        }

        return entry;
    }
}
