using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VitaSharp.Tests;

/// <summary>SQLite inside the libretro core on every system, not only on Windows: build/Sqlite.targets, run with the real
/// MSBuild over a made-up static library, and the publish scripts, which make that library first.</summary>
public sealed class LibretroSqliteTests : IDisposable
{
    private const string Version = "3.50.4";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-core-sqlite-" + Guid.NewGuid().ToString("N"));

    public LibretroSqliteTests()
    {
        Directory.CreateDirectory(Build);
        File.Copy(Path.Combine(TestRepoRoot.Get(), "build", "Sqlite.targets"), Path.Combine(Build, "Sqlite.targets"));
    }

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_root);
    }

    private string Build => Path.Combine(_root, "build");

    private string Calls => Path.Combine(_root, "calls.txt");

    private static string LibraryName(string rid) => rid.StartsWith("win", StringComparison.Ordinal) ? "e_sqlite3.lib" : "libe_sqlite3.a";

    private void MakeLibrary(string rid)
    {
        string folder = Path.Combine(_root, "third_party", "sqlite", Version, rid);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, LibraryName(rid)), "a library");
    }

    /// <summary>The core is linked with the library that build-sqlite made for its system, calls it directly, and its
    /// publish folder has no SQLite next to the core.</summary>
    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-x64")]
    [InlineData("osx-arm64")]
    public void TheLibraryGoesIntoTheCore(string rid)
    {
        MakeLibrary(rid);
        string output = Evaluate(rid);
        Assert.Contains($"linked=[{LibraryName(rid)}]", output, StringComparison.Ordinal);
        Assert.Contains("direct=[e_sqlite3]", output, StringComparison.Ordinal);
        Assert.Contains("switch=[VitaSharp.Libretro.SqliteInside]", output, StringComparison.Ordinal);
        Assert.Contains("published=[vitasharp_libretro.info]", output, StringComparison.Ordinal);
    }

    /// <summary>Without the library (another system's does not count) the core is built as before, with SQLite next to it.</summary>
    [Theory]
    [InlineData("win-x64", "linux-x64")]
    [InlineData("linux-x64", "linux-arm64")]
    public void WithoutTheLibrarySqliteStaysNextToTheCore(string rid, string other)
    {
        MakeLibrary(other);
        string output = Evaluate(rid);
        Assert.Contains("linked=[]", output, StringComparison.Ordinal);
        Assert.Contains("direct=[]", output, StringComparison.Ordinal);
        Assert.Contains("switch=[]", output, StringComparison.Ordinal);
        Assert.Contains("published=[e_sqlite3.dll;libe_sqlite3.so;libe_sqlite3.dylib;vitasharp_libretro.info]", output, StringComparison.Ordinal);
    }

    /// <summary>What build/Sqlite.targets gives a publish for <paramref name="rid"/>.</summary>
    private string Evaluate(string rid)
    {
        string project = Path.Combine(_root, "probe.proj");
        File.WriteAllText(project, """
            <Project>
              <Import Project="build/Sqlite.targets" />
              <Target Name="ComputeResolvedFilesToPublishList">
                <ItemGroup>
                  <ResolvedFileToPublish Include="e_sqlite3.dll;libe_sqlite3.so;libe_sqlite3.dylib;vitasharp_libretro.info" />
                </ItemGroup>
              </Target>
              <Target Name="Probe" DependsOnTargets="ComputeResolvedFilesToPublishList">
                <Message Importance="high" Text="linked=[@(NativeLibrary->'%(Filename)%(Extension)')]" />
                <Message Importance="high" Text="direct=[@(DirectPInvoke)]" />
                <Message Importance="high" Text="switch=[@(RuntimeHostConfigurationOption)]" />
                <Message Importance="high" Text="published=[@(ResolvedFileToPublish)]" />
              </Target>
            </Project>
            """);
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet";
        (int exitCode, string output) = Run(host, null, "msbuild", project, "-t:Probe", "-nologo", "-nodeReuse:false", "-p:RuntimeIdentifier=" + rid);
        Assert.True(exitCode == 0, output);
        return output;
    }

    /// <summary>The package of the Releases page has SQLite inside the core: the script makes the library before it publishes,
    /// once, and a failure (no internet) leaves the core as it was.</summary>
    [PrepushTheory("sh")]
    [InlineData("made")]
    [InlineData("there")]
    [InlineData("fails")]
    public void PublishShMakesTheLibraryFirst(string state)
    {
        CheckPublish("sh", state);
    }

    /// <inheritdoc cref="PublishShMakesTheLibraryFirst"/>
    [PrepushTheory("ps1")]
    [InlineData("made")]
    [InlineData("there")]
    [InlineData("fails")]
    public void PublishPs1MakesTheLibraryFirst(string state)
    {
        if (OperatingSystem.IsWindows()) // the .ps1 only makes the Windows core
        {
            CheckPublish("ps1", state);
        }
    }

    private void CheckPublish(string script, string state)
    {
        string rid = OperatingSystem.IsWindows() ? "win-x64"
            : $"{(OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
        string name = "publish." + script;
        File.Copy(Path.Combine(TestRepoRoot.Get(), "build", name), Path.Combine(Build, name));
        string fail = state == "fails" ? "exit 1" : "exit 0";
        WriteScript(Path.Combine(Build, "build-sqlite.sh"), $"#!/usr/bin/env bash\necho sqlite >> \"$CALLS\"\n{fail}\n");
        File.WriteAllText(Path.Combine(Build, "build-sqlite.ps1"),
            "Add-Content -Encoding ascii -Path $env:CALLS -Value sqlite\r\n" + (state == "fails" ? "throw 'no internet'\r\n" : ""));
        if (state == "there")
        {
            MakeLibrary(rid);
        }

        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string tools = FakeDotnet(bash, script == "ps1");
        string path = Path.Combine(Build, name);
        (int exitCode, string output) = script == "sh"
            ? Run(bash, tools, path, "--libretro", rid)
            : Run(PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell"), tools,
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path, "-Libretro", "-Rid", rid);

        Assert.True(exitCode == 0, output);
        string[] expected = state == "there" ? ["publish", "publish"] : ["sqlite", "publish", "publish"];
        Assert.Equal(expected, File.ReadAllLines(Calls).Select(line => line.Trim()));
        Assert.Equal(state == "fails", output.Contains("SQLite was not built", StringComparison.Ordinal));
    }

    /// <summary>A dotnet, first on the PATH, whose publish makes the files the scripts collect. Windows: a bash script for Git
    /// Bash and a .cmd for PowerShell, in separate folders.</summary>
    private string FakeDotnet(string bash, bool forPowerShell)
    {
        string tools = Path.Combine(_root, "tools");
        Directory.CreateDirectory(tools);
        string script = Path.Combine(tools, "dotnet");
        WriteScript(script, """
            #!/usr/bin/env bash
            echo "$1" >> "$CALLS"
            out=""
            while (($# > 0)); do
              if [[ "$1" == "-o" ]]; then
                out="$2"
              fi
              shift
            done
            mkdir -p "${out}"
            for name in vitasharp_libretro.{dll,so,dylib,info} VitaSharp.LibretroSetup{,.exe}; do
              echo file > "${out}/${name}"
            done

            """);
        if (!forPowerShell)
        {
            return tools;
        }

        string commands = Path.Combine(_root, "commands");
        Directory.CreateDirectory(commands);
        File.WriteAllText(Path.Combine(commands, "dotnet.cmd"), $"@\"{bash}\" \"{script}\" %*\r\n");
        return commands;
    }

    internal static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
        }
    }

    private (int ExitCode, string Output) Run(string program, string? tools, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["CALLS"] = Calls;
        if (tools != null)
        {
            start.Environment["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        }

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
