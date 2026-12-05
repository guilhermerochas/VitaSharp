using System.Globalization;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>The F8 capture's line of the keyboard a game opens itself.</summary>
public sealed partial class Ime
{
    /// <summary>Prefix of context.txt's line.</summary>
    internal const string CapturePrefix = "game keyboard: ";

    /// <summary>Whether the keyboard is open, its caret and the length of its text, never the text.</summary>
    internal static string CaptureLine(IEnumerable<Emulator> processes)
    {
        foreach (Emulator process in processes)
        {
            if (process.Hle.Modules.OfType<Ime>().FirstOrDefault()?.Describe() is { } open)
            {
                return CapturePrefix + open;
            }
        }

        return CapturePrefix + "closed";
    }

    /// <summary>Null when it is closed.</summary>
    internal string? Describe()
    {
        lock (_lock)
        {
            if (!_open)
            {
                return null;
            }

            string host = _backend == null ? "none" : _hostText.Text == _text && _hostText.Caret == _caret ? "the same"
                : string.Create(CultureInfo.InvariantCulture, $"caret {_hostText.Caret} of {_hostText.Text.Length}");
            return string.Create(CultureInfo.InvariantCulture,
                $"open, caret {_caret} of {_text.Length} characters (at most {_maxLen}), filter {(_filter != 0 ? "yes" : "no")}, {_events.Count} events waiting, host keyboard: {host}");
        }
    }
}
