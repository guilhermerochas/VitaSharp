using System.Collections.Concurrent;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Media;

/// <summary>
/// The codecs the guest asked for in this host process (the codec engine's decoders and encoders: SceAudiodec,
/// SceAudioenc, SceG729, SceJpeg), each marked supported or missing. A missing codec still answers the protocol
/// (sizes, consumed bytes, frame counts) but its data is silence, zero frames or a refusal, so the log names it once
/// at its first use and every F8 capture lists it (context.txt "codec: " lines, report.txt "Codecs").
/// </summary>
public static class CodecUsage
{
    /// <summary>One codec's use: its name, whether the emulator has it, the calls seen and what a missing one does.</summary>
    public sealed class Entry
    {
        public string Name = "";
        public bool Supported;
        public string Detail = "";
        public long Uses;
    }

    private static readonly ConcurrentDictionary<string, Entry> s_entries = new(StringComparer.Ordinal);

    /// <summary>The prefix of a codec's line in a recording's context.txt.</summary>
    public const string ContextPrefix = "codec: ";

    /// <summary>
    /// Records one use of a codec. The first use logs it (a missing one as a warning with what it outputs instead);
    /// later uses only count. <paramref name="name"/> is the codec as the firmware names it (fixed by the format,
    /// e.g. "CELP decoder"), <paramref name="detail"/> what a missing one outputs.
    /// </summary>
    public static void Record(string name, bool supported, string detail = "")
    {
        bool added = false;
        Entry entry = s_entries.GetOrAdd(name, key =>
        {
            added = true;
            return new Entry { Name = key, Supported = supported, Detail = detail };
        });
        Interlocked.Increment(ref entry.Uses);
        if (!added)
        {
            return;
        }

        if (supported)
        {
            Log.Info(detail.Length > 0 ? $"codec: {name} requested (supported: {detail})" : $"codec: {name} requested (supported)");
        }
        else
        {
            Log.Warn($"codec: {name} requested but MISSING in the emulator: {detail}");
        }
    }

    /// <summary>The recorded codecs, missing first, then by name.</summary>
    public static List<Entry> Snapshot()
    {
        List<Entry> list = new(s_entries.Values);
        list.Sort((a, b) => a.Supported != b.Supported ? a.Supported.CompareTo(b.Supported) : string.CompareOrdinal(a.Name, b.Name));
        return list;
    }

    /// <summary>Forgets every record (tests).</summary>
    internal static void Clear()
    {
        s_entries.Clear();
    }

    /// <summary>context.txt lines: "codec: name\tsupported|missing\tuses\tdetail".</summary>
    public static IEnumerable<string> ContextLines()
    {
        foreach (Entry entry in Snapshot())
        {
            yield return string.Join('\t', ContextPrefix + entry.Name, entry.Supported ? "supported" : "missing",
                Interlocked.Read(ref entry.Uses).ToString(System.Globalization.CultureInfo.InvariantCulture), entry.Detail);
        }
    }

    /// <summary>
    /// report.txt's "Codecs" section from a recording's context.txt lines (the stop's, else the start's): the missing
    /// codecs by name with what they output instead, then the supported ones. Empty when the guest asked for none.
    /// </summary>
    public static List<string> ReportSection(IEnumerable<string> start, IEnumerable<string> stop)
    {
        List<string[]> rows = Rows(stop);
        if (rows.Count == 0)
        {
            rows = Rows(start);
        }

        List<string> lines = new();
        if (rows.Count == 0)
        {
            return lines;
        }

        int missing = 0;
        foreach (string[] row in rows)
        {
            if (row[1] == "missing")
            {
                missing++;
            }
        }

        lines.Add($"Codecs: {rows.Count} requested, {missing} missing in the emulator");
        foreach (string[] row in rows)
        {
            string uses = row.Length > 2 ? row[2] : "?";
            if (row[1] == "missing")
            {
                string detail = row.Length > 3 && row[3].Length > 0 ? ": " + row[3] : "";
                lines.Add($"  MISSING {row[0]} ({uses} calls){detail}");
            }
            else
            {
                string detail = row.Length > 3 && row[3].Length > 0 ? ": " + row[3] : "";
                lines.Add($"  supported {row[0]} ({uses} calls){detail}");
            }
        }

        return lines;
    }

    private static List<string[]> Rows(IEnumerable<string> context)
    {
        List<string[]> rows = new();
        foreach (string line in context)
        {
            if (!line.StartsWith(ContextPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string[] fields = line.Substring(ContextPrefix.Length).Split('\t');
            if (fields.Length >= 2)
            {
                rows.Add(fields);
            }
        }

        return rows;
    }
}
