using System.Text.RegularExpressions;

namespace VitaSharp.Tests;

/// <summary>A plugin is named in results, logs and captures by "plugin N (kernel or user, short file hash)", never by its
/// module's name; tests that compare whole result lines compare them with the label replaced by "plugin".</summary>
internal static partial class PluginLabels
{
    [GeneratedRegex(@"plugin \d+ \((kernel|user), ([0-9a-f]{8}|no-file)\)")]
    private static partial Regex Label();

    /// <summary>The text with each plugin label replaced by "plugin".</summary>
    public static string Anon(string text) => Label().Replace(text, "plugin");

    public static List<string> Anon(IEnumerable<string> lines) => [.. lines.Select(Anon)];
}
