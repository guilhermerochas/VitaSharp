using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/testgame-run.sh and build/testgame-run.ps1 with a fake dotnet first on the PATH that "runs" the test game: it
/// writes the results.txt and the log of a scenario. Without FFmpeg on the host (the log's "FFmpeg libraries not
/// found", the macOS CI runner before it installed Homebrew's) the video checks' FAIL lines are skipped with that
/// reason and the run passes; with FFmpeg they still fail, and a FAIL of another area fails the run either way.
/// </summary>
public abstract class TestGameRunScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-testgame-run-" + Guid.NewGuid().ToString("N"));

    protected TestGameRunScriptTests()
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
        "no-ffmpeg", "ffmpeg", "no-ffmpeg-gfx-fail", "pass",
    };

    /// <summary>The fake dotnet: writes the scenario's results.txt under --data= and its log at --log=.</summary>
    private const string FakeDotnet = """
        #!/usr/bin/env bash
        # fake dotnet of TestGameRunScriptTests: the scenario file next to this script picks the results and the log
        dir="$(dirname "$0")"
        scenario="$(cat "${dir}/scenario.txt")"
        data=""
        log=""
        for arg in "$@"; do
          case "${arg}" in
            --data=*) data="${arg#--data=}" ;;
            --log=*) log="${arg#--log=}" ;;
          esac
        done
        results="${data}/fs/ux0/data/VSTEST/results.txt"
        mkdir -p "$(dirname "${results}")"
        {
          printf '# VitaSharp test game results: area\tcheck\tOK|FAIL|SKIP\tvalue\n'
          printf 'video\tinit\tOK\thandle 0x10\n'
          case "${scenario}" in
            pass) printf 'video\tpictures\tOK\t120 of 120\n' ;;
            *) printf 'video\tpictures\tFAIL\t0 of 120\n' ;;
          esac
          if [[ "${scenario}" == "no-ffmpeg-gfx-fail" ]]; then
            printf 'gfx\ttriangle_fan\tFAIL\tright FF000000 left FF000000\n'
          fi
          printf '# done ok=2 fail=1 skip=0\n'
        } >"${results}"
        {
          echo "[Info ] VitaSharp"
          case "${scenario}" in
            no-ffmpeg*) echo "[Warn ] [Guest:main] FFmpeg libraries not found: videos (SceAvPlayer) disabled" ;;
          esac
        } >"${log}"
        exit 0
        """;

    protected void Check(string script, string testCase)
    {
        Result result = Run(script, testCase);
        string results = File.ReadAllText(Path.Combine(_root, "out", "results.txt")).ReplaceLineEndings("\n");
        switch (testCase)
        {
            case "no-ffmpeg":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("testgame-run: no FFmpeg on this host", result.Output);
                Assert.Contains("video\tpictures\tSKIP\tno FFmpeg on this host", results);
                Assert.Contains("0 of 120", results);
                Assert.DoesNotContain("\tFAIL\t", results);
                break;
            case "ffmpeg":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("video\tpictures\tFAIL\t0 of 120", results);
                Assert.DoesNotContain("no FFmpeg", result.Output);
                break;
            case "no-ffmpeg-gfx-fail":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("gfx\ttriangle_fan\tFAIL", results);
                Assert.Contains("video\tpictures\tSKIP", results);
                break;
            case "pass":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("testgame-run: ok", result.Output);
                Assert.Contains("video\tpictures\tOK\t120 of 120", results);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, null);
        }
    }

    protected sealed record Result(int ExitCode, string Output);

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

    private Result Run(string script, string scenario)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string name = "testgame-run." + script;
        string scriptPath = Path.Combine(RepoRoot(), "build", name);
        string desktop = Path.Combine(_root, "VitaSharp.Desktop.dll");
        string vpk = Path.Combine(_root, "VitaSharpTest.vpk");
        File.WriteAllText(desktop, "");
        File.WriteAllText(vpk, "");
        string output = Path.Combine(_root, "out");
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        string[] arguments = script == "sh"
            ? [scriptPath, desktop, vpk, output, "30"]
            : ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, desktop, vpk, output, "30"];
        foreach (string argument in arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        string fakes = FakeTools(scenario, bash, script == "ps1");
        psi.Environment["PATH"] = fakes + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new Result(process.ExitCode, (text + error.Result).ReplaceLineEndings("\n"));
    }
}

/// <summary>build/testgame-run.sh (Git Bash on Windows).</summary>
public sealed class TestGameRunShTests : TestGameRunScriptTests
{
    [PrepushTheory("sh")]
    [MemberData(nameof(Cases))]
    public void Sh(string testCase)
    {
        Check("sh", testCase);
    }
}

/// <summary>build/testgame-run.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class TestGameRunPs1Tests : TestGameRunScriptTests
{
    [PrepushTheory("ps1")]
    [MemberData(nameof(Cases))]
    public void Ps1(string testCase)
    {
        Check("ps1", testCase);
    }
}
