using System.Diagnostics;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// build/coverage.sh and build/coverage.ps1 with a fake dotnet and a fake ReportGenerator: the test build gets an empty
/// global PathMap (Release otherwise writes /_/ in the PDBs, coverlet finds no sources and drops every module, which left
/// the CI coverage at "Assemblies: 0" from 05/12), the tests are told it is a coverage run, and a summary without any
/// assembly fails the script (exit 4) instead of passing silently.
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
        exit 0

        """;

    private const string FakeReportGeneratorPs1 = """
        $target = ($args | Where-Object { $_ -like '-targetdir:*' }).Substring('-targetdir:'.Length)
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

    /// <summary>Runs the real script with the fakes; <paramref name="assemblies"/> is the "Assemblies:" line of the summary.</summary>
    protected void Check(string script, int assemblies)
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
            File.Copy(Path.Combine(Lib, "summary.txt"), Path.Combine(bin, "summary.txt"));
            pathDirectory = bin;
        }

        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string path = Path.Combine(TestRepoRoot.Get(), "build", "coverage." + script);
        string output = Path.Combine(_root, "out");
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

        psi.ArgumentList.Add(output);
        psi.Environment["PATH"] = pathDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment["REPORTGENERATOR"] = reportGenerator;
        psi.Environment.Remove("VITASHARP_COVERAGE");

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        text = (text + error.Result).ReplaceLineEndings("\n");

        string calls = File.ReadAllText(Path.Combine(script == "ps1" ? Path.Combine(_root, "fakeps") : Lib, "calls.txt"));
        Assert.True(calls.Contains(" -p:PathMap= ", StringComparison.Ordinal), calls);
        Assert.True(calls.Contains("COVERAGE=1", StringComparison.Ordinal), calls);
        if (assemblies == 0)
        {
            Assert.True(process.ExitCode == 4, $"exit {process.ExitCode}\n{text}");
            Assert.Contains("coverage is EMPTY", text, StringComparison.Ordinal);
        }
        else
        {
            Assert.True(process.ExitCode == 0, $"exit {process.ExitCode}\n{text}");
            Assert.DoesNotContain("coverage is EMPTY", text, StringComparison.Ordinal);
        }
    }
}

/// <summary>build/coverage.sh (Git Bash on Windows).</summary>
public sealed class CoverageShTests : CoverageScriptTests
{
    [PrepushTheory("sh")]
    [InlineData(0)]
    [InlineData(7)]
    public void AnEmptyCoverageReportFailsTheScript(int assemblies)
    {
        Check("sh", assemblies);
    }
}

/// <summary>build/coverage.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class CoveragePs1Tests : CoverageScriptTests
{
    [PrepushTheory("ps1")]
    [InlineData(0)]
    [InlineData(7)]
    public void AnEmptyCoverageReportFailsTheScript(int assemblies)
    {
        Check("ps1", assemblies);
    }
}
