#if VITASHARP_DEVELOPER
using System.Globalization;
using System.Text;

namespace VitaSharp.Mobile.Core.Developer;

/// <summary>
/// Developer builds only: the result of a bench matrix (<see cref="BenchMatrix"/>): one TSV row per boot
/// (<c>bench/matrix/results/NAME_RUN.tsv</c>) and a summary per game and variant (<c>NAME_RUN.txt</c>): boots that
/// reached gameplay, median of the boots' mean fps (min-max), median underruns/min, boots with a frozen port, hung
/// boots, median lag clock ms/min.
/// </summary>
public static class BenchTable
{
    /// <summary>The TSV columns, in order.</summary>
    public static readonly string[] Columns =
    [
        "run", "title", "start", "variant", "boot", "gameplay", "fps", "fps-mean", "audio", "underruns-min", "frozen-port",
        "lag-ms-min", "hung", "black", "shot", "note",
    ];

    /// <summary>One TSV line from the probe spec of the boot and the row the game wrote (fields of both).</summary>
    public static string Line(Dictionary<string, string> fields) =>
        string.Join('\t', Columns.Select(c => fields.TryGetValue(c, out string? v) && v.Length > 0 ? v : "-"));

    /// <summary>The header line of the TSV.</summary>
    public static string Header => "# " + string.Join('\t', Columns);

    /// <summary>The summary text over the TSV lines (header and comments skipped).</summary>
    public static string Summary(string name, IEnumerable<string> tsvLines)
    {
        var inv = CultureInfo.InvariantCulture;
        var rows = new List<Dictionary<string, string>>();
        foreach (string line in tsvLines)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string[] values = line.Split('\t');
            var row = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < Columns.Length && i < values.Length; i++)
            {
                row[Columns[i]] = values[i];
            }

            rows.Add(row);
        }

        var sb = new StringBuilder();
        sb.Append(inv, $"bench matrix {name}: {rows.Count} boots\n");
        sb.Append("title      variant          boots  gameplay  fps median (min-max)  underruns/min  frozen  hung  lag ms/min\n");
        foreach (IGrouping<(string, string), Dictionary<string, string>> group in rows.GroupBy(r => (r.GetValueOrDefault("title", "?"), r.GetValueOrDefault("variant", "?"))))
        {
            List<Dictionary<string, string>> boots = group.ToList();
            int played = boots.Count(b => b.GetValueOrDefault("gameplay", "no") is not ("no" or "-"));
            List<double> fps = Numbers(boots, "fps-mean");
            List<double> underruns = Numbers(boots, "underruns-min");
            List<double> lag = Numbers(boots, "lag-ms-min");
            int frozen = boots.Count(b => b.GetValueOrDefault("frozen-port", "-") != "-");
            int hung = boots.Count(b => b.GetValueOrDefault("hung", "no") == "yes");
            string fpsText = fps.Count == 0 ? "-" : string.Create(inv, $"{Median(fps):F1} ({fps.Min():F1}-{fps.Max():F1})");
            sb.Append(inv, $"{group.Key.Item1,-10} {group.Key.Item2,-16} {boots.Count,5}  {played,4}/{boots.Count,-3}  {fpsText,-20}  {Text(underruns),13}  {frozen,6}  {hung,4}  {Text(lag),10}\n");
        }

        return sb.ToString();
    }

    private static string Text(List<double> values) => values.Count == 0 ? "-" : Median(values).ToString("F1", CultureInfo.InvariantCulture);

    private static List<double> Numbers(List<Dictionary<string, string>> rows, string column)
    {
        var values = new List<double>();
        foreach (Dictionary<string, string> row in rows)
        {
            if (row.TryGetValue(column, out string? text) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                values.Add(value);
            }
        }

        return values;
    }

    /// <summary>The median (the mean of the two middle values for an even count).</summary>
    public static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
    }
}
#endif
