using System.Diagnostics;
using System.Text.Json;

namespace VitaSharp.Tests;

/// <summary>
/// Directory.Build.props' VitaSharpFastBuild (docs/development.md, "Fast intermediate builds"): a normal build keeps
/// every analyzer (code style, the trim/AOT IL* errors of Directory.Build.targets); only -p:VitaSharpFastBuild=true
/// turns RunAnalyzers and RunAnalyzersDuringBuild off, and the same name left in the environment is ignored, so a
/// forgotten export can never reach the CI, build/prepush-check or the build that is delivered.
/// </summary>
public sealed class FastBuildPropertyTests
{
    [Fact]
    public void ANormalBuildRunsTheAnalyzers()
    {
        (string runAnalyzers, string duringBuild) = Evaluate(null, null);
        Assert.NotEqual("false", runAnalyzers, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("false", duringBuild, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void FastBuildTurnsTheAnalyzersOff()
    {
        (string runAnalyzers, string duringBuild) = Evaluate("-p:VitaSharpFastBuild=true", null);
        Assert.Equal("false", runAnalyzers);
        Assert.Equal("false", duringBuild);
    }

    [Fact]
    public void FastBuildFromTheEnvironmentIsIgnored()
    {
        (string runAnalyzers, string duringBuild) = Evaluate(null, "true");
        Assert.NotEqual("false", runAnalyzers, StringComparer.OrdinalIgnoreCase);
        Assert.NotEqual("false", duringBuild, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Evaluates VitaSharp.Core.csproj (no build) and returns its RunAnalyzers and RunAnalyzersDuringBuild.</summary>
    private static (string RunAnalyzers, string DuringBuild) Evaluate(string? property, string? environment)
    {
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet";
        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("msbuild");
        psi.ArgumentList.Add(Path.Combine(RepoRoot(), "src", "VitaSharp.Core", "VitaSharp.Core.csproj"));
        psi.ArgumentList.Add("-nologo");
        psi.ArgumentList.Add("-nodeReuse:false");
        psi.ArgumentList.Add("-p:Configuration=Release");
        psi.ArgumentList.Add("-getProperty:RunAnalyzers");
        psi.ArgumentList.Add("-getProperty:RunAnalyzersDuringBuild");
        if (property != null)
        {
            psi.ArgumentList.Add(property);
        }

        psi.Environment.Remove("VitaSharpFastBuild");
        if (environment != null)
        {
            psi.Environment["VitaSharpFastBuild"] = environment;
        }

        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(120_000), "msbuild did not finish in 120 s");
        Assert.True(process.ExitCode == 0, $"msbuild exit {process.ExitCode}:\n{output}{error.Result}");

        using var json = JsonDocument.Parse(output);
        JsonElement properties = json.RootElement.GetProperty("Properties");
        return (properties.GetProperty("RunAnalyzers").GetString() ?? "",
            properties.GetProperty("RunAnalyzersDuringBuild").GetString() ?? "");
    }

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "VitaSharp.sln")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir ?? throw new InvalidOperationException("VitaSharp.sln not found above " + AppContext.BaseDirectory);
    }
}
