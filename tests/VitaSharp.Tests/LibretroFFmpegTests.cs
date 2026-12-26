using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

/// <summary>FFmpeg inside the libretro core: build/FFmpegInside.targets, run with the real MSBuild over made-up static
/// libraries, the script that builds them and the publish scripts. Without the libraries, or when the core does not link with
/// them, the core is the one of before, with the folder "ffmpeg".</summary>
public sealed class LibretroFFmpegTests : IDisposable
{
    private const string Version = "8.1.3";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-core-ffmpeg-" + Guid.NewGuid().ToString("N"));

    public LibretroFFmpegTests()
    {
        Directory.CreateDirectory(Path.Combine(Build, "package"));
    }

    public void Dispose()
    {
        TempFolder.DeleteQuietly(_root);
    }

    private string Build => Path.Combine(_root, "build");

    private string Calls => Path.Combine(_root, "calls.txt");

    private static string Rid => OperatingSystem.IsWindows() ? "win-x64"
        : $"{(OperatingSystem.IsMacOS() ? "osx" : "linux")}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";

    /// <summary>The repository's file <paramref name="name"/> of the folder build, "" when there is none.</summary>
    private static string Read(string name)
    {
        string path = Path.Combine(TestRepoRoot.Get(), "build", name);
        return File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
    }

    private void CopyFromBuild(string name)
    {
        string path = Path.Combine(TestRepoRoot.Get(), "build", name);
        Assert.True(File.Exists(path), $"there is no build/{name}");
        File.Copy(path, Path.Combine(Build, name));
    }

    private static string LibraryName(string rid, string name) => rid.StartsWith("win", StringComparison.Ordinal) ? $"{name}.lib" : $"lib{name}.a";

    private void MakeLibraries(string rid, params string[] names)
    {
        string folder = Path.Combine(_root, "third_party", "ffmpeg-static", Version, rid);
        Directory.CreateDirectory(folder);
        foreach (string name in names)
        {
            File.WriteAllText(Path.Combine(folder, LibraryName(rid, name)), "a library");
        }
    }

    /// <summary>The core is linked with the four libraries, each before the ones it uses (the order counts on Linux), and
    /// exports every function that the code calls. Linux: the core's FFmpeg calls itself, not the frontend's (-Bsymbolic), and
    /// a static library gives only what is asked for (-u).</summary>
    [Theory]
    [InlineData("win-x64")]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    [InlineData("osx-arm64")]
    public void TheLibrariesGoIntoTheCore(string rid)
    {
        MakeLibraries(rid, "avutil", "swresample", "avcodec", "avformat");
        string output = Evaluate(rid);
        string libraries = string.Join(';', new[] { "avformat", "avcodec", "swresample", "avutil" }.Select(name => LibraryName(rid, name)));
        Assert.Contains($"linked=[{libraries}]", output, StringComparison.Ordinal);
        string exported = Regex.Match(output, @"compiler=\[(.*)\]").Groups[1].Value;
        Assert.Equal(FFmpegInside.s_functions, exported.Split(';').Select(argument => argument.Replace("--export-dynamic-symbol:", "", StringComparison.Ordinal)));
        string[] linker = Regex.Match(output, @"linker=\[(.*)\]").Groups[1].Value.Split(';');
        Assert.Equal(rid.StartsWith("linux", StringComparison.Ordinal), linker.Contains("-Wl,-Bsymbolic"));
        if (!rid.StartsWith("win", StringComparison.Ordinal))
        {
            string prefix = rid.StartsWith("osx", StringComparison.Ordinal) ? "-Wl,-u,_" : "-Wl,-u,";
            Assert.All(FFmpegInside.s_functions, function => Assert.Contains(prefix + function, linker));
        }

        string notice = File.ReadAllText(Path.Combine(_root, "published", "FFmpeg.txt"));
        Assert.Contains($"FFmpeg {Version}", notice, StringComparison.Ordinal);
        Assert.Contains("7138d28c96d9d3e3af4ee3d8cad72741f8ffb40da90c1112235dea3ecd3178a3", notice, StringComparison.Ordinal);
        Assert.Contains("LGPL", notice, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_root, "published", "FFmpeg-LICENSE-LGPL.txt")));
    }

    /// <summary>Without one of the libraries, or when told so, the core is built as before, and what is published says that
    /// FFmpeg is in the folder.</summary>
    [Theory]
    [InlineData("win-x64", false)]
    [InlineData("linux-x64", false)]
    [InlineData("linux-x64", true)]
    public void WithoutTheLibrariesTheFolderStays(string rid, bool switchedOff)
    {
        MakeLibraries(rid, switchedOff ? ["avutil", "swresample", "avcodec", "avformat"] : ["avutil", "swresample", "avcodec"]);
        string output = Evaluate(rid, switchedOff ? ["-p:VitaSharpFFmpegInside=false"] : []);
        Assert.Contains("linked=[]", output, StringComparison.Ordinal);
        Assert.Contains("compiler=[]", output, StringComparison.Ordinal);
        Assert.Contains("linker=[]", output, StringComparison.Ordinal);
        Assert.DoesNotContain("7138d28c", File.ReadAllText(Path.Combine(_root, "published", "FFmpeg.txt")), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(_root, "published", "FFmpeg-LICENSE-LGPL.txt")));
    }

    /// <summary>What build/FFmpegInside.targets gives a publish for <paramref name="rid"/>.</summary>
    private string Evaluate(string rid, params string[] properties)
    {
        CopyFromBuild("FFmpegInside.targets");
        CopyFromBuild("package/ffmpeg-inside.txt");
        CopyFromBuild("package/ffmpeg-folder.txt");
        string license = Path.Combine(_root, "third_party", "ffmpeg");
        Directory.CreateDirectory(license);
        File.WriteAllText(Path.Combine(license, "LICENSE-FFmpeg-LGPL.txt"), "a license");
        string project = Path.Combine(_root, "probe.proj");
        File.WriteAllText(project, """
            <Project>
              <PropertyGroup>
                <PublishDir>published/</PublishDir>
              </PropertyGroup>
              <Import Project="build/FFmpegInside.targets" />
              <Target Name="PrepareForPublish" />
              <Target Name="Publish" DependsOnTargets="PrepareForPublish">
                <Message Importance="high" Text="linked=[@(NativeLibrary->'%(Filename)%(Extension)')]" />
                <Message Importance="high" Text="compiler=[@(IlcArg)]" />
                <Message Importance="high" Text="linker=[@(LinkerArg)]" />
              </Target>
            </Project>
            """);
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } path ? path : "dotnet";
        (int exitCode, string output) = Run(host, null, ["msbuild", project, "-t:Publish", "-nologo", "-nodeReuse:false", "-p:RuntimeIdentifier=" + rid, .. properties]);
        Assert.True(exitCode == 0, output);
        return output;
    }

    /// <summary>The version is one: of the libraries in the folder, of the script, and of what the package says.</summary>
    [Fact]
    public void TheVersionIsTheSameInEveryFile()
    {
        Assert.Contains($"ffmpeg-n{Version}-", Read("FFmpeg.Common.props"), StringComparison.Ordinal);
        Assert.Contains($"VERSION='{Version}'", Read("build-ffmpeg.sh"), StringComparison.Ordinal);
        Assert.Contains($"<FFmpegInsideVersion>{Version}</FFmpegInsideVersion>", Read("FFmpegInside.targets"), StringComparison.Ordinal);
    }

    /// <summary>No game loses a movie or a sound to the FFmpeg inside: it has every decoder, demuxer and parser of FFmpeg's own.
    /// And nothing that changes its license.</summary>
    [Fact]
    public void NoDecoderIsLeftOut()
    {
        string[] options = Read("ffmpeg-options.txt").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("--disable-network", options);
        Assert.DoesNotContain(options, option => Regex.IsMatch(option, "everything|decoder|demuxer|parser|protocol|swresample|hwaccel|bsf|gpl|nonfree|version3"));
    }

    /// <summary>A source that is not the expected one is not compiled, and leaves no library.</summary>
    [PrepushTheory("sh")]
    [InlineData("a changed source")]
    public void TheWrongSourceStopsTheScript(string source)
    {
        CopyFromBuild("build-ffmpeg.sh");
        CopyFromBuild("ffmpeg-options.txt");
        string tools = Path.Combine(_root, "tools");
        Directory.CreateDirectory(tools);
        LibretroSqliteTests.WriteScript(Path.Combine(tools, "curl"), $"""
            #!/usr/bin/env bash
            while (($# > 0)); do
              if [[ "$1" == "-o" ]]; then
                echo "{source}" > "$2"
              fi
              shift
            done

            """);
        // Git for Windows' bash puts its own folders, with a real curl, before the ones it was given: the script's shell sets it
        (int exitCode, string output) = Run(PrepushCheckTests.Bash()!, null,
            "-c", "PATH=\"$PWD/tools:$PATH\" exec bash \"$0\"", Path.Combine(Build, "build-ffmpeg.sh"));
        Assert.NotEqual(0, exitCode);
        Assert.Contains("has SHA-256", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "third_party", "ffmpeg-static", Version)));
    }

    /// <summary>A core that does not link with FFmpeg inside is built again without it; one that does not build either way, or
    /// that had no FFmpeg inside, fails as before.</summary>
    [PrepushTheory("sh")]
    [InlineData("links")]
    [InlineData("only without")]
    [InlineData("no libraries")]
    public void PublishShFallsBackToTheFolder(string state)
    {
        CheckPublish("sh", state);
    }

    /// <inheritdoc cref="PublishShFallsBackToTheFolder"/>
    [PrepushTheory("ps1")]
    [InlineData("links")]
    [InlineData("only without")]
    [InlineData("no libraries")]
    public void PublishPs1FallsBackToTheFolder(string state)
    {
        if (OperatingSystem.IsWindows()) // the .ps1 only makes the Windows core
        {
            CheckPublish("ps1", state);
        }
    }

    private void CheckPublish(string script, string state)
    {
        string name = "publish." + script;
        CopyFromBuild(name);
        File.Copy(Path.Combine(TestRepoRoot.Get(), "build", "Sqlite.targets"), Path.Combine(Build, "Sqlite.targets"));
        LibretroSqliteTests.WriteScript(Path.Combine(Build, "build-sqlite.sh"), "#!/usr/bin/env bash\n");
        File.WriteAllText(Path.Combine(Build, "build-sqlite.ps1"), "");
        if (state != "no libraries")
        {
            MakeLibraries(Rid, "avutil", "swresample", "avcodec", "avformat");
        }

        string bash = PrepushCheckTests.Bash()!;
        string tools = FakeDotnet(bash, script == "ps1", state == "links");
        string path = Path.Combine(Build, name);
        (int exitCode, string output) = script == "sh"
            ? Run(bash, tools, path, "--libretro", Rid)
            : Run(PrepushCheckTests.PowerShell()!, tools, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path, "-Libretro", "-Rid", Rid);

        string[] expected = state switch
        {
            "links" => ["core", "setup"],
            "only without" => ["core", "core without", "setup"],
            _ => ["core"],
        };
        Assert.Equal(expected, File.ReadAllLines(Calls).Select(line => line.Trim()));
        Assert.True(state == "no libraries" == (exitCode != 0), output);
        Assert.Equal(state == "only without", output.Contains("with FFmpeg inside failed", StringComparison.Ordinal));
        if (state != "no libraries")
        {
            string system = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
            string package = Path.Combine(_root, "artifacts", "publish", "vitasharp-libretro");
            string notice = Path.Combine(package, $"FFmpeg-{system}.txt");
            Assert.True(File.Exists(notice), "the package does not say where FFmpeg is");
            Assert.Equal(state == "links" ? "inside" : "folder", File.ReadAllText(notice).Trim());
            Assert.Equal(state == "links", File.Exists(Path.Combine(package, "FFmpeg-LICENSE-LGPL.txt")));
        }
    }

    /// <summary>A dotnet whose publish of the core fails, unless told to leave FFmpeg out or when <paramref name="links"/>.</summary>
    private string FakeDotnet(string bash, bool forPowerShell, bool links)
    {
        string tools = Path.Combine(_root, "tools");
        Directory.CreateDirectory(tools);
        string script = Path.Combine(tools, "dotnet");
        LibretroSqliteTests.WriteScript(script, $$"""
            #!/usr/bin/env bash
            what=core
            ffmpeg=inside
            out=""
            while (($# > 0)); do
              case "$1" in
                *LibretroSetup.csproj) what=setup ;;
                -p:VitaSharpFFmpegInside=false) what="core without"; ffmpeg=folder ;;
                -o) out="$2" ;;
              esac
              shift
            done
            echo "${what}" >> "$CALLS"
            if [[ "${what}" == core && {{(links ? 1 : 0)}} == 0 ]]; then
              exit 1
            fi
            mkdir -p "${out}"
            for name in vitasharp_libretro.{dll,so,dylib,info} VitaSharp.LibretroSetup{,.exe}; do
              echo file > "${out}/${name}"
            done
            echo "${ffmpeg}" > "${out}/FFmpeg.txt"
            if [[ "${ffmpeg}" == inside ]]; then
              echo license > "${out}/FFmpeg-LICENSE-LGPL.txt"
            fi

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

    /// <summary>The GitHub build never fails for FFmpeg: its step may fail, and the core then goes out with the folder.</summary>
    [Fact]
    public void TheWorkflowSurvivesAFailedFFmpeg()
    {
        string workflow = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), ".github", "workflows", "ci.yml")).ReplaceLineEndings("\n");
        string[] steps = [.. Regex.Split(workflow, @"\n      - ").Where(step => step.Contains("build-ffmpeg.", StringComparison.Ordinal) && step.Contains("run: ", StringComparison.Ordinal))];
        Assert.Equal(2, steps.Length); // Windows; Linux and macOS
        Assert.All(steps, step =>
        {
            Assert.Contains("continue-on-error: true", step, StringComparison.Ordinal);
            Assert.Contains("timeout-minutes: ", step, StringComparison.Ordinal);
        });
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
