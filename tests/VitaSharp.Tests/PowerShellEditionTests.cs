using System.Text.RegularExpressions;

namespace VitaSharp.Tests;

/// <summary>
/// The repository's .ps1 scripts run on Windows PowerShell 5.1 (Windows) and on PowerShell 7 (pwsh on Linux and macOS),
/// so they avoid the constructs whose meaning changed between the two editions. The suite runs them with 5.1 on
/// Windows and with pwsh elsewhere: a difference only shows on one side of the CI, which this check catches anywhere.
/// </summary>
public sealed partial class PowerShellEditionTests
{
    /// <summary>-split with a negative limit: "no limit" in 5.1, "split from the right, at most N parts" in 7 (a glob
    /// "delay_*" split with -1 stayed one part in pwsh, so build/testgame-compare.ps1 matched no volatile rule there).</summary>
    [GeneratedRegex(@"-c?split\b[^|;\r\n]*,\s*-\s*\d")]
    private static partial Regex NegativeSplitLimit();

    [Fact]
    public void NoScriptSplitsWithANegativeLimit()
    {
        string root = TestRepoRoot.Get();
        var found = new List<string>();
        foreach (string top in new[] { "build", "tools", "tests", "src", ".github" })
        {
            string folder = Path.Combine(root, top);
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(folder, "*.ps1", SearchOption.AllDirectories))
            {
                int lineNumber = 0;
                foreach (string line in File.ReadLines(file))
                {
                    lineNumber++;
                    if (!line.TrimStart().StartsWith('#') && NegativeSplitLimit().IsMatch(line))
                    {
                        found.Add($"{Path.GetRelativePath(root, file)}:{lineNumber}: {line.Trim()}");
                    }
                }
            }
        }

        Assert.True(found.Count == 0, string.Join(Environment.NewLine, found));
    }

    [Theory]
    [InlineData("$parts = $glob -split '\\*', -1 | ForEach-Object { $_ }", true)]
    [InlineData("$a = $b -csplit \"`t\", -2", true)]
    [InlineData("$parts = $glob -split '\\*' | ForEach-Object { $_ }", false)]
    [InlineData("$fields = $line -split \"`t\", 4", false)]
    public void TheCheckSeesANegativeLimit(string line, bool flagged)
    {
        Assert.Equal(flagged, NegativeSplitLimit().IsMatch(line));
    }
}
