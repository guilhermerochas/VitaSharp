using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>A Native AOT file for Windows names its .pdb without the folder it was built in, which has the name of the person
/// who built it (Directory.Build.targets).</summary>
public sealed class NativeSymbolPathTests
{
    [Theory]
    [InlineData("VitaSharp.Libretro", "win-x64", true)]
    [InlineData("VitaSharp.Desktop", "win-x64", true)]
    [InlineData("VitaSharp.Libretro", "linux-x64", false)]
    public async Task TheLinkerLeavesTheFolderOut(string project, string runtime, bool expected)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        string file = Path.Combine(TestRepoRoot.Get(), "src", project, $"{project}.csproj");
        foreach (string argument in new[] { "msbuild", file, "-nologo", "-nodeReuse:false", "-p:Configuration=Release", "-p:VitaSharpRelease=true", "-p:VitaSharpAot=true", $"-p:RuntimeIdentifier={runtime}", "-getItem:LinkerArg" })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"msbuild exit {process.ExitCode}:\n{output}{await error}");
        Assert.Equal(expected, output.Contains("/PDBALTPATH:%_PDB%", StringComparison.Ordinal));
    }
}
