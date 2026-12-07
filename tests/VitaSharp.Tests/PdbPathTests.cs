using System.Diagnostics;
using System.Reflection;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The Release build of the ordinary .NET libraries and programs names its .pdb, and every source file in it, without the
/// folder it was built in, which has the name of the person who built it (<c>PathMap</c> in Directory.Build.targets). The
/// Debug build keeps the real paths for the debugger, and so do the test projects, whose tests read the source files through
/// <c>CallerFilePath</c>. The Native AOT linker has its own test (<see cref="NativeSymbolPathTests"/>).
/// </summary>
public sealed class PdbPathTests
{
    private static readonly char[] s_separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    [Theory]
    [InlineData("src/VitaSharp.Core/VitaSharp.Core.csproj", "Release", true)]
    [InlineData("src/VitaSharp.Desktop/VitaSharp.Desktop.csproj", "Release", true)]
    [InlineData("src/VitaSharp.Libretro/VitaSharp.Libretro.csproj", "Release", true)]
    [InlineData("src/VitaSharp.LibretroSetup/VitaSharp.LibretroSetup.csproj", "Release", true)]
    [InlineData("src/VitaSharp.Renderer.Vulkan/VitaSharp.Renderer.Vulkan.csproj", "Release", true)]
    [InlineData("src/VitaSharp.Core/VitaSharp.Core.csproj", "Debug", false)]
    [InlineData("src/VitaSharp.Desktop/VitaSharp.Desktop.csproj", "Debug", false)]
    [InlineData("tests/VitaSharp.Tests/VitaSharp.Tests.csproj", "Release", false)]
    public async Task ReleaseMapsTheRepositoryFolderAway(string project, string configuration, bool mapped)
    {
        string root = TestRepoRoot.Get();
        string pathMap = (await EvaluatePathMap(Path.Combine(root, project), configuration)).Trim();
        if (mapped)
        {
            Assert.EndsWith("=/_/", pathMap, StringComparison.Ordinal);
            string folder = pathMap[..^"=/_/".Length];
            Assert.Equal(Path.GetFullPath(root).TrimEnd(s_separators), Path.GetFullPath(folder).TrimEnd(s_separators));
        }
        else
        {
            Assert.Equal("", pathMap);
        }
    }

    [Fact]
    public void TheReleaseLibrariesBesideTheTestsDoNotHaveTheRepositoryFolder()
    {
        if (typeof(PdbPathTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration != "Release")
        {
            return; // a Debug build keeps the real paths, for the debugger
        }

        if (Environment.GetEnvironmentVariable(EnvVars.Coverage) == "1")
        {
            return; // build/coverage.sh keeps the real paths: coverlet drops the modules whose sources it cannot find
        }

        string root = Path.GetFullPath(TestRepoRoot.Get()).TrimEnd(s_separators);
        byte[] ascii = Encoding.ASCII.GetBytes(root);
        byte[] utf16 = Encoding.Unicode.GetBytes(root);
        var found = new List<string>();
        foreach (string file in Directory.EnumerateFiles(AppContext.BaseDirectory, "VitaSharp.*.dll"))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith("VitaSharp.Tests", StringComparison.Ordinal) || name.StartsWith("VitaSharp.TestGame", StringComparison.Ordinal))
            {
                continue; // the test projects keep their real paths
            }

            byte[] bytes = File.ReadAllBytes(file);
            if (bytes.AsSpan().IndexOf(ascii) >= 0 || bytes.AsSpan().IndexOf(utf16) >= 0)
            {
                found.Add(name);
            }
        }

        Assert.True(found.Count == 0, "the folder the repository was built in is in: " + string.Join(", ", found));
    }

    private static async Task<string> EvaluatePathMap(string project, string configuration)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[] { "msbuild", project, "-nologo", "-nodeReuse:false", $"-p:Configuration={configuration}", "-getProperty:PathMap" })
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
        return output;
    }
}
