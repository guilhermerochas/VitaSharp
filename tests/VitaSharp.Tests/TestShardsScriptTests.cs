using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/test-shards.sh and build/test-shards.ps1 (the suite as N parallel shard processes) with a fake dotnet first on
/// the PATH that answers by VITASHARP_TEST_SHARD: each script must pass only when every shard passed and the shards add
/// up to the whole suite, and fail when a shard fails, when a run was aborted (exit 0 on purpose: the exit code alone
/// is not the check), when a shard prints no summary, when the shards' listings lose a test of the whole suite or list
/// one twice, and when a shard runs fewer tests than it lists; the same verdict from both scripts.
/// </summary>
public abstract class TestShardsScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-test-shards-" + Guid.NewGuid().ToString("N"));

    protected TestShardsScriptTests()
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

    /// <summary>Every case, for both scripts.</summary>
    public static TheoryData<string> Cases => new()
    {
        "pass", "fail", "abort", "silent", "lost", "twice", "short", "shard-variable",
    };

    /// <summary>The fake dotnet: the whole suite lists T.A, T.B and T.C; shard 0/2 has T.A and T.B, shard 1/2 T.C.
    /// The scenario file next to it picks how shard 1/2 misbehaves.</summary>
    private const string FakeDotnet = """
        #!/usr/bin/env bash
        # fake dotnet of TestShardsScriptTests: the scenario file next to this script picks the outcome of shard 1/2
        dir="$(dirname "$0")"
        scenario="$(cat "${dir}/scenario.txt")"
        shard="${VITASHARP_TEST_SHARD:-}"
        echo "${shard:-whole} $1" >> "${dir}/calls.txt"
        if [[ "$1" == "build" ]]; then
          exit 0
        fi
        for arg in "$@"; do
          if [[ "${arg}" == "--list-tests" ]]; then
            echo "The following Tests are available:"
            case "${shard}" in
              "") printf '    T.A\n    T.B\n    T.C\n' ;;
              0/2) printf '    T.A\n    T.B\n' ;;
              1/2)
                case "${scenario}" in
                  lost) ;;
                  twice) printf '    T.B\n    T.C\n' ;;
                  *) printf '    T.C\n' ;;
                esac
                ;;
            esac
            exit 0
          fi
        done
        if [[ "${shard}" == "0/2" ]]; then
          echo "Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2"
          exit 0
        fi
        if [[ "${shard}" != "1/2" ]]; then
          echo "unexpected shard: ${shard}"
          exit 3
        fi
        case "${scenario}" in
          fail)
            echo "  Failed T.C [12 ms]"
            echo "Failed!  - Failed:     1, Passed:     0, Skipped:     0, Total:     1"
            exit 1
            ;;
          abort)
            echo "The active test run was aborted. Reason: Test host process crashed" >&2
            echo "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1"
            echo "Test Run Aborted."
            exit 0
            ;;
          silent)
            exit 0
            ;;
          short)
            echo "Passed!  - Failed:     0, Passed:     0, Skipped:     0, Total:     0"
            exit 0
            ;;
          *)
            echo "Passed!  - Failed:     0, Passed:     1, Skipped:     0, Total:     1"
            exit 0
            ;;
        esac

        """;

    /// <summary>Runs one case with <paramref name="script"/> ("sh" or "ps1") and checks its verdict.</summary>
    protected void Check(string script, string testCase)
    {
        switch (testCase)
        {
            case "pass":
            {
                Result result = Run(script, "pass");
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("test-shards: 2 shards, 3 tests listed (2 1)", result.Output);
                Assert.Contains("test-shards: total 3 (passed 3, failed 0, skipped 0), 3 listed", result.Output);
                Assert.Contains("test-shards: ok", result.Output);
                break;
            }
            case "fail":
                AssertFailed(Run(script, "fail"), "test-shards: shard 1/2: dotnet test exited with 1");
                break;
            case "abort":
                AssertFailed(Run(script, "abort"), "test-shards: shard 1/2: the test run was aborted");
                break;
            case "silent":
                AssertFailed(Run(script, "silent"), "test-shards: shard 1/2: no test summary");
                break;
            case "lost":
                AssertFailed(Run(script, "lost"), "test-shards: the shards list 2 tests, the whole suite 3");
                break;
            case "twice":
                AssertFailed(Run(script, "twice"), "test-shards: the shards list 4 tests, the whole suite 3");
                break;
            case "short":
                AssertFailed(Run(script, "short"), "test-shards: shard 1/2: 0 tests ran, 1 listed");
                break;
            case "shard-variable":
            {
                // the whole suite is listed without the variable, each shard runs with its own value
                Result result = Run(script, "pass");
                Assert.True(result.ExitCode == 0, result.Output);
                string[] calls = File.ReadAllLines(Path.Combine(_root, "fakelib", "calls.txt"));
                Assert.Contains("whole build", calls);
                // each shard: its listing and its run; the whole suite: its listing only
                Assert.Equal(2, calls.Count(call => call == "0/2 test"));
                Assert.Equal(2, calls.Count(call => call == "1/2 test"));
                Assert.Single(calls, call => call == "whole test");
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, null);
        }
    }

    private static void AssertFailed(Result result, string message)
    {
        Assert.True(result.ExitCode != 0, $"exit code 0, expected a failure with \"{message}\":\n{result.Output}");
        Assert.Contains(message, result.Output);
        Assert.DoesNotContain("test-shards: ok", result.Output);
    }

    protected sealed record Result(int ExitCode, string Output);

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "VitaSharp.sln")))
            {
                return d.FullName;
            }
        }

        throw new InvalidOperationException("VitaSharp.sln not found above " + AppContext.BaseDirectory);
    }

    private static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>The fake dotnet first on the PATH. Windows: a bash script for Git Bash and a .cmd wrapper for
    /// PowerShell, in separate folders.</summary>
    private string FakeTools(string scenario, string bash, bool forPowerShell)
    {
        string lib = Path.Combine(_root, "fakelib");
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(lib, "scenario.txt"), scenario + "\n");
        WriteScript(Path.Combine(lib, "dotnet"), FakeDotnet);
        if (!OperatingSystem.IsWindows() || !forPowerShell)
        {
            return lib;
        }

        string bin = Path.Combine(_root, "fakecmd");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "dotnet.cmd"), $"@\"{bash}\" \"{Path.Combine(lib, "dotnet")}\" %*\r\n");
        return bin;
    }

    /// <summary>A scratch tree with the real script, run with the fake dotnet of <paramref name="scenario"/>.</summary>
    private Result Run(string script, string scenario)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");

        string repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(Path.Combine(repo, "build"));
        string name = "test-shards." + script;
        File.WriteAllText(Path.Combine(repo, "build", name), File.ReadAllText(Path.Combine(RepoRoot(), "build", name)));
        string results = Path.Combine(_root, "results");

        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = repo,
        };
        if (script == "sh")
        {
            foreach (string arg in new[] { Path.Combine(repo, "build", name), "--results-directory", results })
            {
                psi.ArgumentList.Add(arg);
            }
        }
        else
        {
            foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(repo, "build", name), "-ResultsDirectory", results })
            {
                psi.ArgumentList.Add(arg);
            }
        }

        string fakes = FakeTools(scenario, bash, script == "ps1");
        psi.Environment["PATH"] = fakes + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        // the shard of the test process itself (build/test-shards runs the suite in shards) is not the script's
        psi.Environment.Remove(Core.Util.EnvVars.TestShard);
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new Result(process.ExitCode, (output + error.Result).ReplaceLineEndings("\n"));
    }
}

/// <summary>build/test-shards.sh (Git Bash on Windows).</summary>
public sealed class TestShardsShTests : TestShardsScriptTests
{
    [PrepushTheory("sh")]
    [MemberData(nameof(Cases))]
    public void Sh(string testCase)
    {
        Check("sh", testCase);
    }
}

/// <summary>build/test-shards.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class TestShardsPs1Tests : TestShardsScriptTests
{
    [PrepushTheory("ps1")]
    [MemberData(nameof(Cases))]
    public void Ps1(string testCase)
    {
        Check("ps1", testCase);
    }
}
