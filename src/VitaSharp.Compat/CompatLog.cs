namespace VitaSharp.Core.Compat;

/// <summary>Where the compat core's warnings go: the emulator log (VitaSharp.Core's <c>Log</c>), which this project
/// cannot see. The core sets it when it loads (<c>CompatBindings</c>).</summary>
public interface ICompatLogSink
{
    void Warn(string message);

    /// <summary>True only the first time <paramref name="key"/> is seen (the log's once-only keys).</summary>
    bool FirstTime(string key);
}

/// <summary>The compat core's log (the few warnings of its devices and GE). Before the core sets
/// <see cref="Sink"/> (a test that only builds compat devices) a warning goes nowhere.</summary>
public static class CompatLog
{
    public static ICompatLogSink? Sink { get; set; }

    public static void Warn(string message)
    {
        Sink?.Warn(message);
    }

    /// <summary>True only the first time <paramref name="key"/> is seen: the caller formats its message only then.</summary>
    public static bool FirstTime(string key)
    {
        return Sink?.FirstTime(key) ?? false;
    }
}
