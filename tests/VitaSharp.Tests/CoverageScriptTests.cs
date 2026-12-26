using System.Diagnostics;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// build/coverage.sh and build/coverage.ps1 with a fake dotnet and a fake ReportGenerator: the test build gets an empty
/// global PathMap (Release otherwise writes /_/ in the PDBs, coverlet finds no sources and drops every module, which left
/// the CI coverage at "Assemblies: 0" from 05/12), the tests are told it is a coverage run, and a summary without any
/// assembly fails the script (exit 4) instead of passing silently. One part of the suite (VITASHARP_TEST_SHARD) leaves its
/// raw coverage and its number of tests, and --merge adds up the parts only when every one of them is there.
/// </summary>
public abstract class CoverageScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-coverage-script-" + Guid.NewGuid().ToString("N"));

    protected CoverageScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_root);
    }

    /// <summary>The fake dotnet: logs its arguments and the coverage variable, writes a cobertura file into --results-directory.</summary>
    private const string FakeDotnet = """
        #!/usr/bin/env bash
        dir="$(dirname "$0")"
        echo "$* COVERAGE=${VITASHARP_COVERAGE:-}" >> "${dir}/calls.txt"
        results=""
        while (($# > 0)); do
          if [[ "$1" == "--results-directory" ]]; then
            results="$2"
          fi
          shift
        done
        mkdir -p "${results}/run1"
        echo "<coverage/>" > "${results}/run1/coverage.cobertura.xml"
        if [[ -n "${FAKE_COPY:-}" ]]; then
          mkdir -p "${results}/user_machine_date/In/machine"
          echo "${FAKE_COPY}" > "${results}/user_machine_date/In/machine/coverage.cobertura.xml"
        fi
        if [[ -n "${FAKE_TESTS:-}" ]]; then
          echo "<Counters total=\"${FAKE_TESTS}\" executed=\"1\" passed=\"1\" failed=\"2\" error=\"0\" />" > "${results}/coverage.trx"
        fi
        exit 0

        """;

    /// <summary>The fake ReportGenerator: copies summary.txt (next to it) to the report folder.</summary>
    private const string FakeReportGenerator = """
        #!/usr/bin/env bash
        dir="$(dirname "$0")"
        target=""
        for argument in "$@"; do
          case "${argument}" in
            -targetdir:*) target="${argument#-targetdir:}" ;;
          esac
        done
        echo "$*" >> "${dir}/reports.txt"
        mkdir -p "${target}"
        cp "${dir}/summary.txt" "${target}/Summary.txt"
        exit 0

        """;

    private const string FakeDotnetPs1 = """
        $line = ($args -join ' ') + ' COVERAGE=' + $env:VITASHARP_COVERAGE
        Add-Content -Path (Join-Path $PSScriptRoot 'calls.txt') -Value $line
        $index = [array]::IndexOf($args, '--results-directory')
        $results = Join-Path $args[$index + 1] 'run1'
        New-Item -ItemType Directory -Force $results | Out-Null
        Set-Content -Path (Join-Path $results 'coverage.cobertura.xml') -Value '<coverage/>'
        if ($env:FAKE_COPY) {
            $copy = Join-Path $args[$index + 1] 'user_machine_date/In/machine'
            New-Item -ItemType Directory -Force $copy | Out-Null
            Set-Content -Path (Join-Path $copy 'coverage.cobertura.xml') -Value $env:FAKE_COPY
        }
        if ($env:FAKE_TESTS) {
            $counters = '<Counters total="' + $env:FAKE_TESTS + '" executed="1" passed="1" failed="2" error="0" />'
            Set-Content -Path (Join-Path $args[$index + 1] 'coverage.trx') -Value $counters
        }
        exit 0

        """;

    private const string FakeReportGeneratorPs1 = """
        $target = ($args | Where-Object { $_ -like '-targetdir:*' }).Substring('-targetdir:'.Length)
        Add-Content -Path (Join-Path $PSScriptRoot 'reports.txt') -Value ($args -join ' ')
        New-Item -ItemType Directory -Force $target | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'summary.txt') (Join-Path $target 'Summary.txt')
        exit 0

        """;

    private string Lib => Path.Combine(_root, "fakelib");

    private static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    private string Output => Path.Combine(_root, "out");

    /// <summary>What the fakes of <paramref name="script"/> logged ("calls.txt": dotnet, "reports.txt": ReportGenerator); empty when not called.</summary>
    private string Log(string script, string name)
    {
        string log = Path.Combine(script == "ps1" ? Path.Combine(_root, "fakeps") : Lib, name);
        return File.Exists(log) ? File.ReadAllText(log) : "";
    }

    /// <summary>Runs the real script with the fakes; <paramref name="assemblies"/> is the "Assemblies:" line of the summary,
    /// <paramref name="shard"/> and <paramref name="tests"/> the part of the suite and the tests its results count.</summary>
    private (int ExitCode, string Text) RunScript(string script, int assemblies, string? shard = null, string? tests = null, string? merge = null, string? copy = null)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        Directory.CreateDirectory(Lib);
        WriteScript(Path.Combine(Lib, "dotnet"), FakeDotnet);
        WriteScript(Path.Combine(Lib, "reportgenerator"), FakeReportGenerator);
        File.WriteAllText(
            Path.Combine(Lib, "summary.txt"),
            $"Summary\n  Generated on: today\n  Parser: Cobertura\n  Assemblies: {assemblies}\n  Classes: 1\n  Files: 1\n  Line coverage: 81.2%\n");

        string pathDirectory = Lib;
        string reportGenerator = Path.Combine(Lib, "reportgenerator");
        if (script == "ps1")
        {
            // PowerShell scripts: fakes in PowerShell too (a .cmd wrapper would let cmd.exe split the "&" of the test filter)
            string bin = Path.Combine(_root, "fakeps");
            Directory.CreateDirectory(bin);
            WriteScript(Path.Combine(bin, "dotnet.ps1"), FakeDotnetPs1);
            reportGenerator = Path.Combine(bin, "reportgenerator.ps1");
            WriteScript(reportGenerator, FakeReportGeneratorPs1);
            File.Copy(Path.Combine(Lib, "summary.txt"), Path.Combine(bin, "summary.txt"), overwrite: true);
            pathDirectory = bin;
        }

        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string path = Path.Combine(TestRepoRoot.Get(), "build", "coverage." + script);
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (script == "sh")
        {
            psi.ArgumentList.Add(path);
        }
        else
        {
            foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path })
            {
                psi.ArgumentList.Add(argument);
            }
        }

        psi.ArgumentList.Add(Output);
        if (merge != null)
        {
            psi.ArgumentList.Add("--merge=" + merge);
        }

        psi.Environment["PATH"] = pathDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["REPORTGENERATOR"] = reportGenerator;
        psi.Environment.Remove("VITASHARP_COVERAGE");
        // the suite's own part must not reach the script
        psi.Environment["VITASHARP_TEST_SHARD"] = shard ?? "";
        psi.Environment["FAKE_TESTS"] = tests ?? "";
        psi.Environment["FAKE_COPY"] = copy ?? "";

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (text + error.Result).ReplaceLineEndings("\n"));
    }

    protected void Check(string script, int assemblies)
    {
        (int exitCode, string text) = RunScript(script, assemblies);
        string calls = Log(script, "calls.txt");
        Assert.True(calls.Contains(" -p:PathMap= ", StringComparison.Ordinal), calls);
        Assert.True(calls.Contains("COVERAGE=1", StringComparison.Ordinal), calls);
        if (assemblies == 0)
        {
            Assert.True(exitCode == 4, $"exit {exitCode}\n{text}");
            Assert.Contains("coverage is EMPTY", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(exitCode == 0, $"exit {exitCode}\n{text}");
            Assert.DoesNotContain("coverage is EMPTY", text, StringComparison.Ordinal);
        }
    }

    /// <summary>A part leaves its files; one that ran no test (or whose results are missing) fails.</summary>
    protected void CheckPart(string script, string tests, bool good)
    {
        (int exitCode, string text) = RunScript(script, 7, "1/3", tests);
        string part = Path.Combine(Output, "parts", "coverage-part-1-of-3");
        if (!good)
        {
            Assert.True(exitCode == 5, $"exit {exitCode}\n{text}");
            Assert.Contains("no test ran", text, StringComparison.Ordinal);
            Assert.False(File.Exists(part + ".txt"));
            return;
        }

        Assert.True(exitCode == 0, $"exit {exitCode}\n{text}");
        Assert.True(File.Exists(part + ".cobertura.xml"), text);
        Assert.Equal(["tests=" + tests, "failed=2", "assemblies=7"], File.ReadAllLines(part + ".txt"));
    }

    /// <summary>The trx logger leaves a copy of the raw coverage under "In": the same file twice is one measurement, two
    /// different ones are not a part.</summary>
    protected void CheckPartWithCopy(string script, string copy, bool good)
    {
        (int exitCode, string text) = RunScript(script, 7, "1/3", "100", copy: copy);
        string raw = Path.Combine(Output, "parts", "coverage-part-1-of-3.cobertura.xml");
        Assert.True(exitCode == (good ? 0 : 5), $"exit {exitCode}\n{text}");
        Assert.Equal(good, File.Exists(raw));
        if (good)
        {
            Assert.Equal("<coverage/>", File.ReadAllText(raw).Trim());
        }
        else
        {
            Assert.Contains("expected one coverage.cobertura.xml", text, StringComparison.Ordinal);
        }
    }

    /// <summary>The merge: every part given to the report and the tests added up, or exit 5 and no report at all.</summary>
    protected void CheckMerge(string script, string parts, string? error)
    {
        string folder = Path.Combine(_root, "all parts");
        Directory.CreateDirectory(folder);
        // "0/3:100:7" = part 0 of 3 with 100 tests and 7 assemblies; "0/3" = its raw coverage without the numbers
        foreach (string part in parts.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = part.Split(':');
            string name = Path.Combine(folder, "coverage-part-" + fields[0].Replace("/", "-of-", StringComparison.Ordinal));
            File.WriteAllText(name + ".cobertura.xml", "<coverage/>");
            if (fields.Length > 1)
            {
                File.WriteAllText(name + ".txt", $"tests={fields[1]}\nfailed=0\nassemblies={fields[2]}\n");
            }
        }

        (int exitCode, string text) = RunScript(script, 7, merge: folder);
        string reports = Log(script, "reports.txt");
        Assert.Equal("", Log(script, "calls.txt")); // no test runs in a merge
        if (error != null)
        {
            Assert.True(exitCode == 5, $"exit {exitCode}\n{text}");
            Assert.Contains(error, text, StringComparison.Ordinal);
            Assert.Equal("", reports);
            return;
        }

        Assert.True(exitCode == 0, $"exit {exitCode}\n{text}");
        Assert.Equal("Tests: 600 (100 + 200 + 300), failed 0", File.ReadAllText(Path.Combine(Output, "tests.txt")).Trim());
        for (int index = 0; index < 3; index++)
        {
            Assert.Contains($"coverage-part-{index}-of-3.cobertura.xml", reports, StringComparison.Ordinal);
        }
    }
}

/// <summary>build/coverage.sh (Git Bash on Windows).</summary>
public sealed class CoverageShTests : CoverageScriptTests
{
    [PrepushTheory("sh")]
    [InlineData("<coverage/>", true)]
    [InlineData("<coverage other='1'/>", false)]
    public void APartAcceptsOnlyTheSameRawCoverageTwice(string copy, bool good)
    {
        CheckPartWithCopy("sh", copy, good);
    }

    [PrepushTheory("sh")]
    [InlineData(0)]
    [InlineData(7)]
    public void AnEmptyCoverageReportFailsTheScript(int assemblies)
    {
        Check("sh", assemblies);
    }

    [PrepushTheory("sh")]
    [InlineData("4773", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public void APartLeavesItsCoverageAndItsNumberOfTests(string tests, bool good)
    {
        CheckPart("sh", tests, good);
    }

    [PrepushTheory("sh")]
    [InlineData("0/3:100:7 1/3:200:7 2/3:300:7", null)]
    [InlineData("0/3:100:7 2/3:300:7", "part 1/3 is missing")]
    [InlineData("0/3:100:7 1/3:200:7", "part 2/3 is missing")]
    [InlineData("0/3:100:7 1/3 2/3:300:7", "part 1/3 is missing")]
    [InlineData("0/3:100:7 1/3:0:7 2/3:300:7", "part 1/3 has no tests")]
    [InlineData("0/3:100:7 1/3:200:0 2/3:300:7", "part 1/3 has no tests or no assemblies")]
    [InlineData("0/3:100:7 1/2:200:7 2/3:300:7", "another division")]
    [InlineData("", "no parts")]
    public void TheMergeNeedsEveryPart(string parts, string? error)
    {
        CheckMerge("sh", parts, error);
    }
}

/// <summary>build/coverage.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class CoveragePs1Tests : CoverageScriptTests
{
    [PrepushTheory("ps1")]
    [InlineData("<coverage/>", true)]
    [InlineData("<coverage other='1'/>", false)]
    public void APartAcceptsOnlyTheSameRawCoverageTwice(string copy, bool good)
    {
        CheckPartWithCopy("ps1", copy, good);
    }

    [PrepushTheory("ps1")]
    [InlineData(0)]
    [InlineData(7)]
    public void AnEmptyCoverageReportFailsTheScript(int assemblies)
    {
        Check("ps1", assemblies);
    }

    [PrepushTheory("ps1")]
    [InlineData("4773", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public void APartLeavesItsCoverageAndItsNumberOfTests(string tests, bool good)
    {
        CheckPart("ps1", tests, good);
    }

    [PrepushTheory("ps1")]
    [InlineData("0/3:100:7 1/3:200:7 2/3:300:7", null)]
    [InlineData("0/3:100:7 2/3:300:7", "part 1/3 is missing")]
    [InlineData("0/3:100:7 1/3:200:7", "part 2/3 is missing")]
    [InlineData("0/3:100:7 1/3 2/3:300:7", "part 1/3 is missing")]
    [InlineData("0/3:100:7 1/3:0:7 2/3:300:7", "part 1/3 has no tests")]
    [InlineData("0/3:100:7 1/3:200:0 2/3:300:7", "part 1/3 has no tests or no assemblies")]
    [InlineData("0/3:100:7 1/2:200:7 2/3:300:7", "another division")]
    [InlineData("", "no parts")]
    public void TheMergeNeedsEveryPart(string parts, string? error)
    {
        CheckMerge("ps1", parts, error);
    }
}
