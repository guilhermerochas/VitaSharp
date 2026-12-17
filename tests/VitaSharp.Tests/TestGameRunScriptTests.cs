using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/testgame-run.sh and build/testgame-run.ps1 with a fake dotnet first on the PATH that "runs" the test game: it
/// writes the results.txt and the log of a scenario. Without FFmpeg on the host (the log's "FFmpeg libraries not
/// found", the macOS CI runner before it installed Homebrew's) the video checks' FAIL lines are skipped with that
/// reason and the run passes; with FFmpeg they still fail, and a FAIL of another area fails the run either way. With a
/// recording from a real PS Vita in the recordings folder (vita-*.txt) the run is also compared with it
/// (build/testgame-compare): the same results pass, a value the console did not give fails the run; without one the
/// run says so and only the checks decide. The voice checks that need the starved thread's turn (off by default) run again
/// with it on when they fail: OK there skips them with that reason, a FAIL there, or of any other check, fails the run.
/// A few clips missed in the hold's run while the emulator kept the reader's core are the machine's, and skipped too.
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
        TempFolder.DeleteQuietly(_root);
    }

    public static TheoryData<string> Cases => new()
    {
        "no-ffmpeg", "ffmpeg", "no-ffmpeg-gfx-fail", "pass", "console-match", "console-diverge",
        "voice-rule", "voice-rule-red", "voice-rule-not-done", "voice-rule-gfx-fail", "hold-rule", "hold-rule-red",
        "voice-rule-third-run", "hold-machine", "hold-machine-core-taken", "hold-machine-many-clips", "hold-machine-no-count",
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
          printf '# firmware 3.74 0x03740011\n'
          printf 'video\tinit\tOK\thandle 0x10\n'
          case "${scenario}" in
            pass | console-* | voice-* | hold-*) printf 'video\tpictures\tOK\t120 of 120\n' ;;
            *) printf 'video\tpictures\tFAIL\t0 of 120\n' ;;
          esac
          if [[ "${scenario}" == "no-ffmpeg-gfx-fail" ]]; then
            printf 'gfx\ttriangle_fan\tFAIL\tright FF000000 left FF000000\n'
          fi
          if [[ "${scenario}" == voice-* ]]; then
            voice=FAIL
            if [[ "${VITASHARP_SCHED_STARVED_PICK:-}" == "1" && "${scenario}" != "voice-rule-red" ]]; then
              echo run >>"${dir}/runs.txt"
              if [[ "${scenario}" != "voice-rule-third-run" || "$(grep -c run "${dir}/runs.txt")" -ge 3 ]]; then
                voice=OK
              fi
            fi
            printf 'audio\tngs_stream_refilled_core0_busy\t%s\tareas=%s\n' "${voice}" "$(cat "$(dirname "${results}")/only_areas" 2>/dev/null)"
            printf 'audio\tngs_stream_splice_header_then_block\t%s\t40 seen\n' "${voice}"
          fi
          if [[ "${scenario}" == hold-* ]]; then
            hold=FAIL
            if [[ "${VITASHARP_SCHED_MIN_HOLD:-}" == "1" && "${scenario}" == "hold-rule" ]]; then
              hold=OK
            fi
            clips="2 of 150 clips, "
            if [[ "${scenario}" == "hold-machine-many-clips" ]]; then
              clips="6 of 150 clips, "
            elif [[ "${scenario}" == "hold-rule" ]]; then
              clips=""
            fi
            printf 'audio\tngs_stream_splice_nobody_woken\t%s\t%sareas=%s\n' "${hold}" "${clips}" "$(cat "$(dirname "${results}")/only_areas" 2>/dev/null)"
          fi
          if [[ "${scenario}" == "voice-rule-gfx-fail" ]]; then
            printf 'gfx\ttriangle_fan\tFAIL\tright FF000000 left FF000000\n'
          fi
          if [[ "${scenario}" != "voice-rule-not-done" || "${VITASHARP_SCHED_STARVED_PICK:-}" != "1" ]]; then
            printf '# done ok=2 fail=1 skip=0\n'
          fi
        } >"${results}"
        {
          echo "[Info ] VitaSharp"
          case "${scenario}" in
            no-ffmpeg*) echo "[Warn ] [Guest:main] FFmpeg libraries not found: videos (SceAvPlayer) disabled" ;;
            hold-machine | hold-machine-many-clips) echo "PERF core line: low-priority cores lost with under 0.5 ms run 2; more" ;;
            hold-machine-core-taken | hold-rule-red) echo "PERF core line: low-priority cores lost with under 0.5 ms run 21; more" ;;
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
                Assert.Contains("no results recorded on a real PS Vita", result.Output);
                break;
            case "console-match":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("testgame-run: ok", result.Output);
                Assert.Contains("2 compared, 0 diverged", CompareReport());
                break;
            case "console-diverge":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.DoesNotContain("testgame-run: ok", result.Output);
                Assert.Contains("DIVERGE video pictures: value on the console \"119 of 120\", here \"120 of 120\"", result.Output);
                Assert.Contains("DIVERGE video pictures", CompareReport());
                break;
            case "voice-rule":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("testgame-run: ok", result.Output);
                Assert.Contains("audio\tngs_stream_refilled_core0_busy\tSKIP\toff by default; OK with VITASHARP_SCHED_STARVED_PICK=1 (areas=audio): areas=\n", results);
                Assert.Contains("audio\tngs_stream_splice_header_then_block\tSKIP\toff by default", results);
                Assert.DoesNotContain("\tFAIL\t", results);
                break;
            case "voice-rule-red":
            case "voice-rule-not-done":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("the voice checks fail with the rule on too", result.Output);
                Assert.Contains("audio\tngs_stream_splice_header_then_block\tFAIL\t40 seen", results);
                break;
            case "voice-rule-third-run":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Equal(3, result.Output.Split("the audio area again with").Length - 1);
                Assert.Contains("audio\tngs_stream_splice_header_then_block\tSKIP\toff by default; OK with VITASHARP_SCHED_STARVED_PICK=1", results);
                break;
            case "hold-machine":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("the emulator took a low-priority core 2 times", result.Output);
                Assert.Contains("audio\tngs_stream_splice_nobody_woken\tSKIP\toff by default; the machine stopped the reader with VITASHARP_SCHED_MIN_HOLD=1 (2 of 150 clips, areas=audio): 2 of 150 clips, areas=\n", results);
                break;
            case "voice-rule-gfx-fail":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("audio\tngs_stream_refilled_core0_busy\tSKIP\toff by default", results);
                Assert.Contains("gfx\ttriangle_fan\tFAIL", results);
                break;
            case "hold-rule":
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains("audio\tngs_stream_splice_nobody_woken\tSKIP\toff by default; OK with VITASHARP_SCHED_MIN_HOLD=1 (areas=audio): areas=\n", results);
                Assert.DoesNotContain("VITASHARP_SCHED_STARVED_PICK=1", result.Output);
                break;
            case "hold-rule-red":
            case "hold-machine-core-taken":
            case "hold-machine-many-clips":
            case "hold-machine-no-count":
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("the voice checks fail with the rule on too", result.Output);
                Assert.Contains("audio\tngs_stream_splice_nobody_woken\tFAIL", results);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, null);
        }
    }

    protected sealed record Result(int ExitCode, string Output);

    private string CompareReport()
    {
        return File.ReadAllText(Path.Combine(_root, "out", "compare.txt")).ReplaceLineEndings("\n");
    }

    /// <summary>The recordings folder of the run: a recording from a real console for the console-* scenarios (the
    /// handle is any value, as volatile.txt makes it), none otherwise.</summary>
    private string Recordings(string scenario)
    {
        string recordings = Path.Combine(_root, "recordings");
        Directory.CreateDirectory(recordings);
        if (scenario.StartsWith("console-", StringComparison.Ordinal))
        {
            string pictures = scenario == "console-match" ? "120 of 120" : "119 of 120";
            File.WriteAllText(Path.Combine(recordings, "vita-3.74.txt"),
                "# firmware 3.74 0x03740011\nvideo\tinit\tOK\thandle <*>\nvideo\tpictures\tOK\t" + pictures + "\n");
        }

        return recordings;
    }

    private static string RepoRoot()
    {
        return TestRepoRoot.Get();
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
        string recordings = Recordings(scenario);
        string[] arguments = script == "sh"
            ? [scriptPath, desktop, vpk, output, "30", recordings]
            : ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath, desktop, vpk, output, "30", recordings];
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
