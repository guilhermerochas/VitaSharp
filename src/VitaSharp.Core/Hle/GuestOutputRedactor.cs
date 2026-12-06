using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Hle;

/// <summary>Keeps a licence dump that a guest prints on its stdout/stderr out of the log (last.log, and so the F8
/// capture's log.txt). A runtime prints "dump rif data (N bytes) start", the licence bytes in hex over several lines,
/// then a line with "finished": the log gets one "[licença omitida: N bytes]" line in place of the whole block; a block
/// that never ends stays redacted to the end of the process. Every other line goes to the log unchanged. Only the log
/// copy is filtered: the guest's write itself is untouched. One per process (<see cref="Emulator.GuestOutput"/>).</summary>
public sealed class GuestOutputRedactor
{
    // the runtime's own text (fixed by the program that prints it, so a name match is the model; regras.md exception)
    private const string StartMark = "dump rif data";
    private const string EndMark = "finished";

    private readonly object _gate = new();
    private bool _inBlock;
    private int _blocks;

    /// <summary>How many licence dumps were redacted so far (F8 context.txt "license dump redacted: N").</summary>
    public int Blocks
    {
        get
        {
            lock (_gate)
            {
                return _blocks;
            }
        }
    }

    /// <summary>context.txt's line, or null when nothing was redacted.</summary>
    public string? CaptureLine()
    {
        int blocks = Blocks;
        return blocks == 0 ? null : "license dump redacted: " + blocks.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>The one that filters what a module prints: its process's, or a shared one for a module that runs without
    /// an emulator (a module built alone by a test).</summary>
    public static GuestOutputRedactor For(Emulator? emulator)
    {
        return emulator?.GuestOutput ?? s_detached;
    }

    private static readonly GuestOutputRedactor s_detached = new();

    /// <summary>The text of one guest write to log in place of <paramref name="text"/>: the same string when it holds
    /// no licence dump (the usual case, no allocation), the text with the dump replaced, or null when nothing is left
    /// to log.</summary>
    public string? Filter(string text)
    {
        lock (_gate)
        {
            if (!_inBlock && !text.Contains(StartMark, StringComparison.Ordinal))
            {
                return text;
            }

            var kept = new StringBuilder();
            foreach (string line in text.Split('\n'))
            {
                if (line.Contains(StartMark, StringComparison.Ordinal))
                {
                    // a new dump (also one that starts before the previous one ended)
                    _blocks++;
                    _inBlock = true;
                    AppendLine(kept, "[licença omitida: " + DeclaredSize(line) + " bytes]");
                    int startAt = line.IndexOf(StartMark, StringComparison.Ordinal);
                    if (line.IndexOf(EndMark, startAt + StartMark.Length, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _inBlock = false;
                    }
                }
                else if (_inBlock)
                {
                    if (line.Contains(EndMark, StringComparison.OrdinalIgnoreCase))
                    {
                        _inBlock = false;
                    }
                }
                else if (line.Length > 0)
                {
                    AppendLine(kept, line);
                }
            }

            return kept.Length == 0 ? null : kept.ToString();
        }
    }

    private static void AppendLine(StringBuilder kept, string line)
    {
        if (kept.Length > 0)
        {
            kept.Append('\n');
        }

        kept.Append(line);
    }

    /// <summary>N of "(N bytes)" on the start line; "?" when the line does not say.</summary>
    private static string DeclaredSize(string line)
    {
        int open = line.IndexOf('(');
        if (open < 0)
        {
            return "?";
        }

        int end = open + 1;
        while (end < line.Length && char.IsAsciiDigit(line[end]))
        {
            end++;
        }

        return end > open + 1 ? line.Substring(open + 1, end - open - 1) : "?";
    }
}
