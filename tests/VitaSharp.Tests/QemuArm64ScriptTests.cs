using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/qemu-arm64.sh and build/qemu-arm64.ps1 with a fake WSL, arm64 runtime and binfmt folder. A round of 19/12 reported
/// the ARM64 tests as passed with 94 of 255 skipped: WSL had stopped during the build and came back with qemu 7.2 as the
/// arm64 interpreter, which runs stale code, and the script only warned. With qemu 10 installed another qemu must stop the
/// run, the last line counts the skipped tests by reason, and tests skipped because of qemu make the exit code 3.
/// </summary>
public sealed class QemuArm64ScriptTests : IDisposable
{
    private const string Qemu10 = "qemu10/aarch64-binfmt-P", Qemu7 = "qemu7/aarch64-binfmt-P";
    private const string X64Only = "the native backend emits x64 code only (host is Arm64)";
    private const string Stale = "qemu-user 7.2.22 runs stale code after a rewrite (returned 1,1,1; &quot;qemu 10&quot; does not)";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-qemu-script-" + Guid.NewGuid().ToString("N"));

    public QemuArm64ScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_root);
    }

    /// <summary>Read by every bash of the run (BASH_ENV): an x64 Linux, and a sudo that registers qemu 10 or has no password.</summary>
    private const string FakeSystem = """
        uname() {
          if [[ "$1" == "-m" ]]; then echo x86_64; else echo Linux; fi
        }
        sudo() {
          if [[ ! -f sudo-works ]]; then
            echo "sudo: a password is required" >&2
            return 1
          fi
          echo "interpreter qemu10/aarch64-binfmt-P" >binfmt/qemu-aarch64
        }

        """;

    /// <summary>The arm64 runtime: a test run leaves results.trx in the folder it was asked for.</summary>
    private const string FakeRuntime = """
        #!/usr/bin/env bash
        if [[ "$1" == "--list-runtimes" ]]; then
          exit 0
        fi
        echo run >>tests-run.txt
        for argument in "$@"; do
          case "${argument}" in
            /ResultsDirectory:*) results="${argument#/ResultsDirectory:}" ;;
          esac
        done
        mkdir -p "${results}"
        cp results.trx "${results}/arm64.trx"

        """;

    private const string FakeWsl = """
        $line = $args -join ' '
        Add-Content -Path (Join-Path $PSScriptRoot 'calls.txt') -Value ('wsl ' + $line)
        if ($line -like '*wslpath*')
        {
            $args[$args.Count - 1]
            exit 0
        }
        if ($line -like '*:-*')
        {
            '/qemu/.qemu-arm64'
            exit 0
        }
        if ($line -like '*--register-binfmt*')
        {
            exit [int](Get-Content (Join-Path $PSScriptRoot 'register-exit.txt'))
        }
        exit 3

        """;

    private const string FakeDotnetPs1 = """
        Add-Content -Path (Join-Path $PSScriptRoot 'calls.txt') -Value ('dotnet ' + $args[0])
        exit 0

        """;

    private void Write(string name, string text)
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
        }
    }

    private static string Skipped(string name, string reason) =>
        $"    <UnitTestResult testName=\"{name}\" outcome=\"NotExecuted\">\n      <Output>\n        <ErrorInfo>\n" +
        $"          <Message>{reason}</Message>\n        </ErrorInfo>\n      </Output>\n    </UnitTestResult>\n";

    private static string Passed(string name) => $"    <UnitTestResult testName=\"{name}\" outcome=\"Passed\">\n    </UnitTestResult>\n";

    private (int ExitCode, string Output) Start(ProcessStartInfo psi)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.WorkingDirectory = _root;
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + error.Result).ReplaceLineEndings("\n"));
    }

    /// <summary>Runs the real .sh on built tests, with <paramref name="interpreter"/> registered (paths are relative: an entry
    /// of binfmt_misc has no spaces).</summary>
    private (int ExitCode, string Output) RunSh(string interpreter, string results)
    {
        Write("system.sh", FakeSystem);
        Write("runtime/dotnet", FakeRuntime);
        Write("vstest/tools/net8.0/vstest.console.dll", "");
        Write("qemu7/aarch64-binfmt-P", "#!/usr/bin/env bash\necho 'qemu-aarch64 version 7.2.22 (Debian)'\n");
        Write("binfmt/qemu-aarch64", $"enabled\ninterpreter {interpreter}\n");
        Write("results.trx", $"<TestRun>\n  <Results>\n{results}  </Results>\n</TestRun>\n");
        var psi = new ProcessStartInfo(PrepushCheckTests.Bash()!);
        foreach (string argument in new[] { Path.Combine(TestRepoRoot.Get(), "build", "qemu-arm64.sh"), "--tests-dir", "tests-bin", "--out", "out" })
        {
            psi.ArgumentList.Add(argument);
        }

        psi.Environment["BASH_ENV"] = "system.sh";
        psi.Environment["DOTNET"] = "runtime/dotnet";
        psi.Environment["DOTNET_ARM64_ROOT"] = "runtime";
        psi.Environment["VSTEST_PORTABLE"] = "vstest";
        psi.Environment["QEMU_ARM64_DIR"] = "qemu10";
        psi.Environment["QEMU_ARM64_BINFMT"] = "binfmt";
        return Start(psi);
    }

    private void InstallQemu10() => Write(Qemu10, "#!/usr/bin/env bash\necho 'qemu-aarch64 version 10.0.13 (Debian)'\n");

    private bool TestsRan => File.Exists(Path.Combine(_root, "tests-run.txt"));

    private static string CountLine(string output) => output.Split('\n').Single(line => line.StartsWith("qemu-arm64: tests: ", StringComparison.Ordinal));

    [PrepushTheory("sh")]
    [InlineData(false)]
    [InlineData(true)] // the entry is another one, and sudo can replace it
    public void WithQemu10TheTestsRunAndALineCountsThem(bool registers)
    {
        InstallQemu10();
        if (registers)
        {
            Write("sudo-works", "");
        }

        (int exitCode, string output) = RunSh(registers ? Qemu7 : Qemu10, Passed("A") + Skipped("B", X64Only) + Passed("C") + Skipped("D", X64Only));
        Assert.True(exitCode == 0, output);
        Assert.Contains("run under qemu-user 10.0.13", output, StringComparison.Ordinal);
        Assert.Equal($"qemu-arm64: tests: 2 run, 2 passed, 0 failed, 2 skipped (0 because of qemu): 2 x {X64Only}", CountLine(output));
    }

    [ReleaseWorkflowTests.BashFact]
    public void WithQemu10InstalledAnotherQemuStopsTheRunBeforeTheTests()
    {
        InstallQemu10();
        (int exitCode, string output) = RunSh(Qemu7, Passed("A"));
        Assert.True(exitCode == 1, $"exit {exitCode}\n{output}");
        Assert.Contains($"installed but arm64 processes would run under {Qemu7}", output, StringComparison.Ordinal);
        Assert.False(TestsRan, output);
    }

    [ReleaseWorkflowTests.BashFact]
    public void TestsSkippedBecauseOfQemuFailTheRun()
    {
        (int exitCode, string output) = RunSh(Qemu7, Passed("A") + Skipped("B", Stale) + Skipped("C", X64Only) + Skipped("D", Stale));
        Assert.True(exitCode == 3, $"exit {exitCode}\n{output}");
        Assert.True(TestsRan, output);
        Assert.Equal(
            "qemu-arm64: tests: 1 run, 1 passed, 0 failed, 3 skipped (2 because of qemu): " +
            $"2 x {Stale.Replace("&quot;", "\"", StringComparison.Ordinal)}; 1 x {X64Only}",
            CountLine(output));
    }

    /// <summary>WSL stops while idle: the entry is registered after the build, and the next thing WSL does is the run.</summary>
    [PrepushTheory("ps1")]
    [InlineData(0, 3)] // the run's own exit code
    [InlineData(1, 1)] // not registered: no run
    public void ThePowerShellScriptRegistersAfterTheBuildAndRightBeforeTheRun(int registerExit, int expected)
    {
        Write("bin/wsl.ps1", FakeWsl);
        Write("bin/dotnet.ps1", FakeDotnetPs1);
        Write("bin/register-exit.txt", registerExit == 0 ? "0" : "1");
        var psi = new ProcessStartInfo(PrepushCheckTests.PowerShell()!);
        string script = Path.Combine(TestRepoRoot.Get(), "build", "qemu-arm64.ps1");
        foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script, "-Out", Path.Combine(_root, "out") })
        {
            psi.ArgumentList.Add(argument);
        }

        psi.Environment["PATH"] = Path.Combine(_root, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        (int exitCode, string output) = Start(psi);
        string[] calls = File.ReadAllLines(Path.Combine(_root, "bin", "calls.txt"));
        int build = Array.IndexOf(calls, "dotnet build");
        int register = Array.FindIndex(calls, call => call.Contains("--register-binfmt", StringComparison.Ordinal));
        int run = Array.FindIndex(calls, call => call.Contains("--tests-dir", StringComparison.Ordinal));
        string all = string.Join('\n', calls) + "\n" + output;
        Assert.True(build >= 0 && build < register, all);
        Assert.True(run == (registerExit == 0 ? register + 1 : -1), all);
        Assert.True(exitCode == expected, $"exit {exitCode}\n{all}");
    }
}
