using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/testgame-compare.sh and build/testgame-compare.ps1: a test game run compared with the results a real PS Vita
/// recorded (the pspautotests model, where the console's output is the expected one). A recording made with --record
/// keeps every value except the volatile ones (any value, or kernel object IDs only); the comparison passes the same
/// results with other IDs and other volatile values, and reports each planted divergence: a status, a value, a check
/// missing from the run. SKIP on either side and checks newer than the recording are counted, never compared.
/// </summary>
public abstract class TestGameCompareScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-testgame-compare-" + Guid.NewGuid().ToString("N"));

    protected TestGameCompareScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public static TheoryData<string> Cases => new()
    {
        "record", "record-incomplete", "match", "diverge",
    };

    private const string VolatileRules = "# test rules\n"
        + "threads\tdelay_*\tany\tmeasured time\n"
        + "threads\t*_create\tuid\tkernel object IDs\n";

    /// <summary>What the console wrote (ux0:data/VSTEST/results.txt).</summary>
    private const string ConsoleResults = "# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n"
        + "# firmware 3.74 0x03740011\n"
        + "gfx\ttex_UBC1_linear\tOK\t16/16 blocks\n"
        + "gfx\tlines\tOK\t56 lit pixels (56 expected)\n"
        + "gfx\tmsaa_4x_edges\tOK\t60 partial pixels, inside FFFFFFFF\n"
        + "gfx\ttex_cube\tSKIP\tneeds a samplerCUBE fragment program\n"
        + "threads\tdelay_1ms\tOK\t1372 us (+372 us late)\n"
        + "threads\tsema_create\tOK\t0x4001005D 'vstest_sema' init 0 count 0 max 100\n"
        + "threads\tcond_create\tOK\t0x4001006D, bad mutex 0x80028141\n"
        + "# done ok=6 fail=0 skip=1\n";

    /// <summary>The same results from the emulator: other IDs and another delay, nothing else.</summary>
    private const string Matching = "# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n"
        + "# firmware 3.74 0x03740011\n"
        + "gfx\ttex_UBC1_linear\tOK\t16/16 blocks\n"
        + "gfx\tlines\tOK\t56 lit pixels (56 expected)\n"
        + "gfx\tmsaa_4x_edges\tOK\t60 partial pixels, inside FFFFFFFF\n"
        + "gfx\ttex_cube\tSKIP\tneeds a samplerCUBE fragment program\n"
        + "threads\tdelay_1ms\tSKIP\t1772 us (+772 us late)\n"
        + "threads\tsema_create\tOK\t0x40010011 'vstest_sema' init 0 count 0 max 100\n"
        + "threads\tcond_create\tOK\t0x40010013, bad mutex 0x80028141\n"
        + "files\tnew_check\tOK\tnewer than the recording\n"
        + "# done ok=6 fail=0 skip=2\n";

    /// <summary>Planted divergences: a value (UBC1), a status (lines), an error code next to an ID (cond_create) and a
    /// check missing (msaa).</summary>
    private const string Diverging = "# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n"
        + "# firmware 3.74 0x03740011\n"
        + "gfx\ttex_UBC1_linear\tOK\t15/16 blocks\n"
        + "gfx\tlines\tFAIL\t55 lit pixels (56 expected)\n"
        + "gfx\ttex_cube\tSKIP\tneeds a samplerCUBE fragment program\n"
        + "threads\tdelay_1ms\tOK\t1001 us (+1 us late)\n"
        + "threads\tsema_create\tOK\t0x40010011 'vstest_sema' init 0 count 0 max 100\n"
        + "threads\tcond_create\tOK\t0x40010013, bad mutex 0x80028142\n"
        + "# done ok=5 fail=1 skip=1\n";

    protected void Check(string script, string testCase)
    {
        string volatilePath = Write("volatile.txt", VolatileRules);
        string recording = Path.Combine(_root, "vita-3.74.txt");
        if (testCase == "record-incomplete")
        {
            string incomplete = Write("incomplete.txt", ConsoleResults.Replace("# done ok=6 fail=0 skip=1\n", "", StringComparison.Ordinal));
            Result refused = Run(script, true, incomplete, recording, volatilePath);
            Assert.True(refused.ExitCode == 2, refused.Output);
            Assert.Contains("is not a complete run", refused.Output);
            Assert.False(File.Exists(recording));
            return;
        }

        Result recorded = Run(script, true, Write("console.txt", ConsoleResults), recording, volatilePath);
        Assert.True(recorded.ExitCode == 0, recorded.Output);
        Assert.Contains("(7 checks)", recorded.Output);
        string text = File.ReadAllText(recording).ReplaceLineEndings("\n");
        switch (testCase)
        {
            case "record":
                Assert.Contains("# firmware 3.74 0x03740011\n", text);
                Assert.Contains("gfx\ttex_UBC1_linear\tOK\t16/16 blocks\n", text);
                Assert.Contains("threads\tdelay_1ms\tOK\t<*>\n", text);
                Assert.Contains("threads\tsema_create\tOK\t<uid> 'vstest_sema' init 0 count 0 max 100\n", text);
                Assert.Contains("threads\tcond_create\tOK\t<uid>, bad mutex 0x80028141\n", text);
                Assert.DoesNotContain("# done", text);
                break;
            case "match":
            {
                Result result = Run(script, false, Write("run.txt", Matching), recording, null);
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("vita-3.74.txt (console firmware 3.74 0x03740011, this run 3.74 0x03740011): 5 compared, 0 diverged, 0 missing, 2 not compared (SKIP), 1 not recorded", result.Output);
                Assert.Contains("testgame-compare: ok", result.Output);
                Assert.DoesNotContain("DIVERGE", result.Output);
                break;
            }
            case "diverge":
            {
                Result result = Run(script, false, Write("run.txt", Diverging), recording, null);
                Assert.True(result.ExitCode == 1, result.Output);
                Assert.Contains("DIVERGE gfx tex_UBC1_linear: value on the console \"16/16 blocks\", here \"15/16 blocks\"", result.Output);
                Assert.Contains("DIVERGE gfx lines: status on the console OK, here FAIL", result.Output);
                Assert.Contains("DIVERGE threads cond_create: value on the console \"<uid>, bad mutex 0x80028141\", here \"0x40010013, bad mutex 0x80028142\"", result.Output);
                Assert.Contains("MISSING gfx msaa_4x_edges: recorded on the console, not in this run", result.Output);
                Assert.DoesNotContain("DIVERGE threads delay_1ms", result.Output);
                Assert.DoesNotContain("DIVERGE threads sema_create", result.Output);
                Assert.Contains("5 compared, 3 diverged, 1 missing, 1 not compared (SKIP), 0 not recorded", result.Output);
                Assert.Contains("testgame-compare: 4 divergences from the console", result.Output);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, null);
        }
    }

    /// <summary>The repository's rules: four tab-separated fields, the mode any or uid, and a reason.</summary>
    protected static void CheckRepositoryRules()
    {
        string path = Path.Combine(RepoRoot(), "tests", "VitaSharp.TestGame", "expected", "volatile.txt");
        int rules = 0;
        foreach (string line in File.ReadAllLines(path))
        {
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            string[] fields = line.Split('\t');
            Assert.True(fields.Length == 4, line);
            Assert.True(fields[2] is "any" or "uid", line);
            Assert.False(string.IsNullOrWhiteSpace(fields[3]), line);
            rules++;
        }

        Assert.True(rules > 0, path);
    }

    protected sealed record Result(int ExitCode, string Output);

    private string Write(string name, string text)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string RepoRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitaSharp.sln")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("VitaSharp.sln not found above " + AppContext.BaseDirectory);
    }

    private Result Run(string script, bool record, string first, string second, string? volatilePath)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string scriptPath = Path.Combine(RepoRoot(), "build", "testgame-compare." + script);
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        var arguments = new List<string>();
        if (script == "ps1")
        {
            arguments.AddRange(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File"]);
        }

        arguments.Add(scriptPath);
        if (record)
        {
            arguments.Add(script == "sh" ? "--record" : "-Record");
        }

        arguments.Add(first);
        arguments.Add(second);
        if (volatilePath != null)
        {
            arguments.Add(volatilePath);
        }

        foreach (string argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new Result(process.ExitCode, (text + error.Result).ReplaceLineEndings("\n"));
    }
}

/// <summary>build/testgame-compare.sh (Git Bash on Windows).</summary>
public sealed class TestGameCompareShTests : TestGameCompareScriptTests
{
    [PrepushTheory("sh")]
    [MemberData(nameof(Cases))]
    public void Sh(string testCase)
    {
        Check("sh", testCase);
    }

    [Fact]
    public void RepositoryRulesAreWellFormed()
    {
        CheckRepositoryRules();
    }
}

/// <summary>build/testgame-compare.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class TestGameComparePs1Tests : TestGameCompareScriptTests
{
    [PrepushTheory("ps1")]
    [MemberData(nameof(Cases))]
    public void Ps1(string testCase)
    {
        Check("ps1", testCase);
    }
}
