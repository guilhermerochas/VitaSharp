using System.Diagnostics;
using System.Text.RegularExpressions;

namespace VitaSharp.Tests;

/// <summary>
/// The promises of the GitHub workflows: the packages build beside the tests, but nothing is published unless the whole CI
/// run passed; a suite divided into parts has all of them; and a CI run is repeated by itself only for the jobs that got no
/// machine, at most twice. The scripts of the steps run here (bash) with a fake gh that answers from files.
/// </summary>
public sealed class CiWorkflowTests : IDisposable
{
    private const string NoRunner = "The job was not acquired by Runner of type hosted even after multiple attempts";

    private readonly string _work = Path.Combine(Path.GetTempPath(), "vitasharp-ci-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_work);
    }

    private static string Workflow(string name)
    {
        string path = Path.Combine(TestRepoRoot.Get(), ".github", "workflows", name);
        Assert.True(File.Exists(path), $"no workflow {name}");
        return path;
    }

    /// <summary>The jobs of ci.yml: name of the job and its text, without the comments.</summary>
    private static Dictionary<string, string> CiJobs()
    {
        string text = File.ReadAllText(Workflow("ci.yml")).ReplaceLineEndings("\n");
        text = Regex.Replace(text[text.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"^ *#.*\n", "", RegexOptions.Multiline);
        string[] pieces = Regex.Split(text, @"^  ([a-z0-9-]+):\n", RegexOptions.Multiline);
        var jobs = new Dictionary<string, string>();
        for (int i = 1; i < pieces.Length; i += 2)
        {
            jobs.Add(pieces[i], pieces[i + 1]);
        }

        return jobs;
    }

    [Fact]
    public void ThePackagesDoNotWaitForTheTests()
    {
        Dictionary<string, string> jobs = CiJobs();
        Assert.DoesNotMatch(@"(?m)^    needs:", jobs["publish-aot"]);
        Assert.DoesNotMatch(@"(?m)^    needs:", jobs["android-arm64"]);
        Assert.Matches(@"(?m)^    needs: publish-aot$", jobs["libretro-zip"]);
    }

    /// <summary>No job may fail without failing the run, and the release asks for the success of the whole run.</summary>
    [Fact]
    public void NothingIsPublishedUnlessTheWholeRunPassed()
    {
        Dictionary<string, string> jobs = CiJobs();
        foreach (string job in new[] { "build-test", "testgame", "coverage", "coverage-report", "publish-aot", "libretro-zip", "android-arm64" })
        {
            Assert.True(jobs.ContainsKey(job), job);
            Assert.DoesNotMatch(@"(?m)^    continue-on-error:", jobs[job]);
        }

        string release = File.ReadAllText(Workflow("release.yml")).ReplaceLineEndings("\n");
        Assert.Contains("\n    if: github.event_name != 'workflow_run' || (github.event.workflow_run.conclusion == 'success' && github.event.workflow_run.event == 'push')\n", release, StringComparison.Ordinal);
        Assert.Contains("\n    needs: [prepare, build]\n", release, StringComparison.Ordinal);
        Assert.Contains("needs.prepare.result == 'success' && (needs.build.result == 'success' || needs.build.result == 'skipped')", release, StringComparison.Ordinal);
        Assert.Contains("\n    if: needs.prepare.outputs.automatic != 'true'\n", release, StringComparison.Ordinal);
    }

    /// <summary>Every system that divides the suite has the parts 0/n to n-1/n, each once, numbered from 1.</summary>
    [Theory]
    [InlineData("build-test", "windows-latest", 3)]
    [InlineData("build-test", "macos-latest", 3)]
    [InlineData("coverage", null, 3)]
    public void ADividedSuiteHasEveryPart(string job, string? system, int count)
    {
        string text = CiJobs()[job];
        string os = system == null ? "" : $"os: {Regex.Escape(system)}, ";
        List<string> parts = [.. Regex.Matches(text, $@"- \{{ {os}part: (\d+), shard: (\d+/\d+) \}}").Select(match => match.Groups[1].Value + "=" + match.Groups[2].Value)];
        Assert.Equal(Enumerable.Range(0, count).Select(index => $"{index + 1}={index}/{count}"), parts);
        Assert.Contains("VITASHARP_TEST_SHARD: ${{ matrix.shard }}", text, StringComparison.Ordinal);
        Assert.Contains("fail-fast: false", text, StringComparison.Ordinal);
    }

    /// <summary>The systems of the suite: Linux whole, the other two only in parts (a whole run beside them would repeat every test).</summary>
    [Fact]
    public void EverySystemRunsTheSuite()
    {
        string text = CiJobs()["build-test"];
        Assert.Contains("os: [ubuntu-latest]\n", text, StringComparison.Ordinal);
        Assert.Contains("--filter \"Category!=Slow\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCoverageReportAddsUpTheParts()
    {
        Dictionary<string, string> jobs = CiJobs();
        Assert.Contains("path: coverage/parts", jobs["coverage"], StringComparison.Ordinal);
        string report = jobs["coverage-report"];
        Assert.Contains("needs: coverage\n", report, StringComparison.Ordinal);
        Assert.Contains("pattern: coverage-part-*\n", report, StringComparison.Ordinal);
        Assert.Contains("run: ./build/coverage.ps1 coverage --merge=coverage-parts\n", report, StringComparison.Ordinal);
        Assert.Contains("name: coverage-report\n", report, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRetryHasNoMorePermissionsThanItNeedsAndRunsNoCodeOfTheRepository()
    {
        string retry = File.ReadAllText(Workflow("retry-ci.yml")).ReplaceLineEndings("\n");
        Match permissions = Regex.Match(retry, @"^permissions:\n((?:  .+\n)+)", RegexOptions.Multiline);
        Assert.Equal(["actions: write", "contents: read"], Regex.Matches(permissions.Groups[1].Value, @"^  ([a-z-]+: [a-z]+)", RegexOptions.Multiline).Select(match => match.Groups[1].Value));
        Assert.Single(Regex.Matches(retry, "permissions:"));
        Assert.DoesNotContain("uses:", retry, StringComparison.Ordinal);
        Assert.Contains("branches: [main]", retry, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.event == 'push'", retry, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.head_repository.full_name == github.repository", retry, StringComparison.Ordinal);
        Assert.Contains("github.event.workflow_run.run_attempt < 3", retry, StringComparison.Ordinal);
        // the event's values reach the script through the environment only
        Assert.DoesNotContain("${{", ReleaseWorkflowTests.StepScript(Workflow("retry-ci.yml"), "Repeat the jobs without a runner"), StringComparison.Ordinal);
    }

    /// <summary>
    /// The fake gh: "jobs-N" is the list of the jobs of attempt N that did not pass, "message-ID" the messages of a job,
    /// "state" the state of the run ("state-after-N" replaces it at the Nth repeat), "tags" the build-* tags and
    /// "run-*" the fields of a run. Every POST goes to "posts".
    /// </summary>
    private const string FakeGh = """
        #!/usr/bin/env bash
        cd "$(dirname "$0")" || exit 1
        all="$*"
        show() { if [[ -f "$1" ]]; then cat "$1"; fi; }
        case "${all}" in
          *"--method POST"*rerun-failed-jobs*)
            echo rerun >> posts
            show "state-after-$(grep -c rerun posts)" > state
            ;;
          *"--method POST"*release.yml/dispatches*) echo "release ${all##*release.yml/dispatches }" >> posts ;;
          *"--method"*) exit 1 ;;
          */attempts/*/jobs*) n="${all#*/attempts/}"; show "jobs-${n%%/*}" ;;
          */check-runs/*/annotations*) n="${all#*/check-runs/}"; show "message-${n%%/*}" ;;
          */matching-refs/*) show tags ;;
          *"--jq .head_sha") show run-commit ;;
          *"--jq .run_number") show run-number ;;
          *"--jq .html_url") echo "https://example.com/run" ;;
          */actions/runs/*) show state ;;
          *) exit 1 ;;
        esac

        """;

    private void Answer(string name, string text)
    {
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, name), text.Length == 0 ? "" : text + "\n");
    }

    private (int ExitCode, string Text) RunStep(string workflow, string step, Dictionary<string, string> environment)
    {
        Answer("gh", FakeGh.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(_work, "gh"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // as the runner does: bash -e
        Answer("step.sh", "set -e\nPATH=\"${PWD}:${PATH}\"\n" + ReleaseWorkflowTests.StepScript(Workflow(workflow), step));
        var start = new ProcessStartInfo(ReleaseWorkflowTests.Bash()!, ["step.sh"])
        {
            WorkingDirectory = _work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment["GITHUB_REPOSITORY"] = "owner/name";
        start.Environment["GITHUB_API_URL"] = "http://127.0.0.1:9";
        start.Environment["GITHUB_STEP_SUMMARY"] = "summary";
        start.Environment["GITHUB_OUTPUT"] = "output";
        foreach ((string name, string value) in environment)
        {
            start.Environment[name] = value;
        }

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, text + error.Result);
    }

    private string[] Posts()
    {
        string posts = Path.Combine(_work, "posts");
        return File.Exists(posts) ? File.ReadAllLines(posts) : [];
    }

    private (int ExitCode, string Text) Retry(int attempt = 1)
    {
        return RunStep("retry-ci.yml", "Repeat the jobs without a runner", new Dictionary<string, string>
        {
            ["RUN"] = "7",
            ["ATTEMPT"] = $"{attempt}",
            ["COMMIT"] = "0123456789abcdef",
            ["POLL_SECONDS"] = "0",
        });
    }

    [ReleaseWorkflowTests.BashFact]
    public void AJobWithoutARunnerIsRepeatedAndTheReleaseIsStarted()
    {
        Answer("state", "1 completed");
        Answer("jobs-1", "11\tcancelled\t0\tBuild and test (macos-latest, part 3)\n12\tcancelled\t0\tTest game (macos-latest)");
        Answer("message-11", NoRunner + "\nDue to capacity constraints, jobs may wait longer.");
        Answer("message-12", NoRunner);
        Answer("state-after-1", "2 completed success");
        (int exitCode, string text) = Retry();
        Assert.True(exitCode == 0, text);
        Assert.Equal(["rerun", "release -f ref=main -f inputs[version]=automatic -f inputs[ci_run]=7"], Posts());
    }

    [ReleaseWorkflowTests.BashFact]
    public void AReleaseThatStartedByItselfIsNotStartedAgain()
    {
        Answer("state", "1 completed");
        Answer("jobs-1", "11\tcancelled\t0\tScripts on macOS");
        Answer("message-11", NoRunner);
        Answer("state-after-1", "2 completed success");
        Answer("tags", "refs/tags/build-0123456");
        (int exitCode, string text) = Retry();
        Assert.True(exitCode == 0, text);
        Assert.Equal(["rerun"], Posts());
    }

    /// <summary>A failure, a cancellation by a person (with or without a runner already) or a mix is left alone.</summary>
    [ReleaseWorkflowTests.BashTheory]
    [InlineData("11\tfailure\t5\tCoverage", "Process completed with exit code 1.")]
    [InlineData("11\tfailure\t0\tCoverage", NoRunner)]
    [InlineData("11\tcancelled\t0\tBuild", "The run was canceled by a person.")]
    [InlineData("11\tcancelled\t0\tBuild", "")]
    [InlineData("11\tcancelled\t5\tBuild", NoRunner)]
    [InlineData("11\ttimed_out\t5\tBuild", "The job running on runner x has exceeded the maximum execution time.")]
    [InlineData("12\tcancelled\t0\tmacOS\n11\tfailure\t5\tCoverage", "Process completed with exit code 1.")]
    [InlineData("12\tcancelled\t0\tmacOS\n11\tcancelled\t0\tBuild", "The operation was canceled.")]
    [InlineData("", "")]
    public void NothingElseIsRepeated(string jobs, string message)
    {
        Answer("state", "1 completed");
        Answer("jobs-1", jobs);
        Answer("message-11", message);
        Answer("message-12", NoRunner);
        (int exitCode, string text) = Retry();
        Assert.True(exitCode == 0, text);
        Assert.Empty(Posts());
    }

    [ReleaseWorkflowTests.BashFact]
    public void ARunIsRepeatedAtMostTwice()
    {
        Answer("state", "1 completed");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            Answer($"jobs-{attempt}", "11\tcancelled\t0\tmacOS");
            Answer($"state-after-{attempt}", $"{attempt + 1} completed failure");
        }

        Answer("message-11", NoRunner);
        (int exitCode, string text) = Retry();
        Assert.True(exitCode == 0, text);
        Assert.Equal(["rerun", "rerun"], Posts());

        // the end of the second repeat, seen by another run of the workflow
        (exitCode, text) = Retry(3);
        Assert.True(exitCode == 0, text);
        Assert.Equal(2, Posts().Length);
    }

    /// <summary>A repeat whose tests fail is not repeated, and one that somebody already started is left to them.</summary>
    [ReleaseWorkflowTests.BashTheory]
    [InlineData("1 completed", "2 completed failure", 1)]
    [InlineData("2 in_progress", "", 0)]
    public void ARepeatThatFailsOrIsAlreadyRunningIsLeftAlone(string state, string after, int posts)
    {
        Answer("state", state);
        Answer("jobs-1", "11\tcancelled\t0\tmacOS");
        Answer("message-11", NoRunner);
        Answer("state-after-1", after);
        Answer("jobs-2", "21\tfailure\t5\tmacOS");
        Answer("message-21", "Process completed with exit code 1.");
        (int exitCode, string text) = Retry();
        Assert.True(exitCode == 0, text);
        Assert.Equal(posts, Posts().Length);
    }

    private const string PassedRun = ".github/workflows/ci.yml push main owner/name completed success";

    private (int ExitCode, string Text) FindRun(string ciRun)
    {
        Answer("run-commit", "0123456789abcdef");
        Answer("run-number", "42");
        return RunStep("release.yml", "Find the CI run", new Dictionary<string, string>
        {
            ["INPUT_CI_RUN"] = ciRun,
            ["COMMIT"] = "event",
            ["EVENT_RUN"] = "",
            ["EVENT_NUMBER"] = "",
            ["EVENT_URL"] = "",
        });
    }

    [ReleaseWorkflowTests.BashTheory]
    [InlineData("", "published=false")]
    [InlineData("refs/tags/build-0123456", "published=true")]
    public void AReleaseOfAPassedRunTakesItsCommitOnce(string tags, string published)
    {
        Answer("state", PassedRun);
        Answer("tags", tags);
        (int exitCode, string text) = FindRun("7");
        Assert.True(exitCode == 0, text);
        Assert.Equal(["commit=0123456789abcdef", "run=7", "number=42", "url=https://example.com/run", published], File.ReadAllLines(Path.Combine(_work, "output")));
        Assert.Contains("needs.prepare.outputs.published != 'true'", File.ReadAllText(Workflow("release.yml")), StringComparison.Ordinal);
    }

    /// <summary>Only a CI run of a push to this repository's main that passed as a whole may be published by its id.</summary>
    [ReleaseWorkflowTests.BashTheory]
    [InlineData("7", ".github/workflows/ci.yml push main owner/name completed failure")]
    [InlineData("7", ".github/workflows/ci.yml push main owner/name in_progress ")]
    [InlineData("7", ".github/workflows/ci.yml pull_request main owner/name completed success")]
    [InlineData("7", ".github/workflows/ci.yml push main fork/name completed success")]
    [InlineData("7", ".github/workflows/ci.yml push other owner/name completed success")]
    [InlineData("7", ".github/workflows/release.yml push main owner/name completed success")]
    [InlineData("7/../8", PassedRun)]
    public void AnyOtherRunIsRefused(string ciRun, string state)
    {
        Answer("state", state);
        (int exitCode, string text) = FindRun(ciRun);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("::error::", text, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_work, "output")));
    }
}
