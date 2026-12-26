using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro core on its way to the people who use it, with made-up files: what build/publish --libretro puts in the package, and
/// which packages build/check-libretro-zip refuses.
/// </summary>
public sealed class LibretroReleaseTests : IDisposable
{
    private const string Folder = "vitasharp-libretro/", InfoFile = "vitasharp_libretro.info", Version = "1.2.3";
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-core-release-").FullName;

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    private static string Build => Path.Combine(TestRepoRoot.Get(), "build");

    /// <summary>The system these tests run on, as the package names it.</summary>
    private static (string Name, string Rid, string Library, string Program) ThisSystem()
    {
        string architecture = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return OperatingSystem.IsWindows() ? ("Windows", "win-x64", "dll", ".exe")
            : OperatingSystem.IsMacOS() ? ("macOS", "osx-" + architecture, "dylib", "")
            : ("Linux", "linux-" + architecture, "so", "");
    }

    /// <summary>One system's files are the ones the package had before, whatever else the build leaves, and a release's version shows.</summary>
    [PrepushTheory("sh")]
    [InlineData("sh", Version, Version)]
    [InlineData("sh", "ci-7", "")]
    [InlineData("ps1", Version, Version)]
    [InlineData("ps1", "ci-7", "")]
    public void ThePackageHasTheSameFilesAsBefore(string script, string version, string shown)
    {
        if (script == "ps1" && !OperatingSystem.IsWindows())
        {
            return; // build/publish.ps1 makes only Windows's files
        }

        (string name, string rid, string library, string program) = ThisSystem();
        string core = "core/vitasharp_libretro." + library;
        string[] copied = [core, "core/" + InfoFile, "core/ffmpeg/LICENSE.txt", "core/ffmpeg/codec"];
        string source = Path.Combine(_root, rid + "-libretro");
        foreach (string file in copied.Concat(["core/vitasharp_libretro.pdb", "core/vitasharp_libretro.so.dbg", "core/other.json", "core/" + Shaderc(library),
                     "setup/VitaSharp.LibretroSetup" + program, "setup/VitaSharp.LibretroSetup.pdb"]))
        {
            Write(Path.Combine(source, file), file);
        }

        File.Copy(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Libretro", InfoFile), Path.Combine(source, "core", InfoFile), true);
        File.Copy(Path.Combine(Build, "package", "ffmpeg-inside.txt"), Path.Combine(source, "core", "FFmpeg.txt"));
        Write(Path.Combine(source, "core", "FFmpeg-LICENSE-LGPL.txt"), "license");

        (int exit, string output) = script == "sh"
            ? Run(script, "publish", new() { ["OUT"] = Slashes(_root), ["VERSION"] = version }, "--libretro", "--skip-publish", rid)
            : Run(script, "publish", [], "-Libretro", "-SkipPublish", "-Rid", rid, "-Version", version, "-Out", _root);

        Assert.True(exit == 0, output);
        string package = Path.Combine(_root, "vitasharp-libretro");
        Assert.Equal([.. copied.Concat(["VitaSharp-Instalador-" + name + program, $"FFmpeg-{name}.txt", "FFmpeg-LICENSE-LGPL.txt"]).Order(StringComparer.Ordinal)],
            Files(package).Keys.Order(StringComparer.Ordinal));
        string[] before = File.ReadAllLines(Path.Combine(source, "core", InfoFile));
        Assert.Contains("display_version = \"\"", before);
        Assert.Equal(before.Select(line => line.StartsWith("display_version", StringComparison.Ordinal) ? $"display_version = \"{shown}\"" : line),
            File.ReadAllLines(Path.Combine(package, "core", InfoFile)));
    }

    /// <summary>Each system alone, and all of them, with the version and the sum of the release.</summary>
    [PrepushTheory("ps1")]
    [InlineData("sh")]
    [InlineData("ps1")]
    public void AWholePackageIsAccepted(string script)
    {
        foreach (string[] systems in new string[][] { ["Windows"], ["Linux"], ["macOS"], ["Windows", "Linux", "macOS"] })
        {
            string zip = Zip(Package(systems));
            string sums = Path.Combine(_root, "SHA256SUMS.txt");
            File.WriteAllText(sums, $"{new string('0', 64)}  other.zip\n{Sum(zip)}  {Path.GetFileName(zip)}\n");
            (int exit, string output) = Check(script, zip, Version, sums);
            Assert.True(exit == 0, output);
            Assert.Contains($"ok ({systems.Length} systems)", output, StringComparison.Ordinal);
            Assert.Equal(!systems.Contains("macOS"), output.Contains("has no macOS", StringComparison.Ordinal));
        }
    }

    [PrepushTheory("ps1")]
    [InlineData("sh")]
    [InlineData("ps1")]
    public void APackageWithoutOneOfItsFilesIsRefused(string script)
    {
        string[] needed = ["LICENSE", "LEIA-ME-README.txt", "FFmpeg-LICENSE-LGPL.txt", "FFmpeg-Linux.txt", "VitaSharp-Instalador-Linux",
            "core/" + InfoFile, "core/vitasharp_libretro.so", "core/ffmpeg/LICENSE.txt"];
        foreach (string file in needed)
        {
            Dictionary<string, string> package = Package("Linux", "Windows");
            Assert.True(package.Remove(file));
            (int exit, string output) = Check(script, Zip(package));
            Assert.True(exit == 1, file + ": " + output);
            Assert.Contains("missing or empty: " + file, output, StringComparison.Ordinal);
        }
    }

    /// <summary>An empty file counts as missing; a file of the build's own, a game or a key has no place in the package.</summary>
    [PrepushTheory("ps1")]
    [InlineData("sh")]
    [InlineData("ps1")]
    public void APackageWithAnEmptyOrForeignFileIsRefused(string script)
    {
        Dictionary<string, string> package = Package("Windows");
        package["core/vitasharp_libretro.dll"] = "";
        (int exit, string output) = Check(script, Zip(package));
        Assert.Equal(1, exit);
        Assert.Contains("missing or empty: core/vitasharp_libretro.dll", output, StringComparison.Ordinal);

        string[] foreign = ["core/vitasharp_libretro.pdb", "core/data-root.txt", "core/ffmpeg/ffmpeg.exe", "work.bin", "core/LICENSE", "a file.txt",
            "core/shaderc_shared.dll", "core/libshaderc_shared.so", "core/libshaderc_shared.dylib"];
        foreach (string file in foreign)
        {
            package = Package("Windows");
            package[file] = "x";
            (exit, output) = Check(script, Zip(package));
            Assert.True(exit == 1, file + ": " + output);
            Assert.Contains("does not belong in the package: " + Folder + file, output, StringComparison.Ordinal);
        }
    }

    [PrepushTheory("ps1")]
    [InlineData("sh")]
    [InlineData("ps1")]
    public void AnotherVersionOrSumIsRefused(string script)
    {
        string zip = Zip(Package("Linux"));
        string sums = Path.Combine(_root, "SHA256SUMS.txt");
        File.WriteAllText(sums, $"{new string('0', 64)}  {Path.GetFileName(zip)}\n");
        (int exit, string output) = Check(script, zip, "1.2.4", sums);
        Assert.Equal(1, exit);
        Assert.Contains("shows version '1.2.3', not '1.2.4'", output, StringComparison.Ordinal);
        Assert.Contains("the zip is not the one in SHA256SUMS.txt", output, StringComparison.Ordinal);
    }

    /// <summary>Git Bash has no unzip on GitHub's Windows machines: the check is the PowerShell one there, with the same answers. Any other
    /// system says what it needs, and does not accept the package.</summary>
    [PrepushTheory("sh")]
    [InlineData("whole", 0, "vitasharp-libretro.zip: ok (1 systems)")]
    [InlineData("file", 1, "error: missing or empty: core/vitasharp_libretro.so")]
    [InlineData("version", 1, "error: the core's .info shows version '1.2.3', not '1.2.4'")]
    [InlineData("sum", 1, "error: the zip is not the one in SHA256SUMS.txt")]
    [InlineData("system", 1, "error: unzip is needed to read vitasharp-libretro.zip")]
    public void ThePackageIsCheckedOnAWindowsWithoutUnzip(string problem, int expected, string says)
    {
        if (problem != "system" && !OperatingSystem.IsWindows())
        {
            return; // no PowerShell to go to
        }

        Dictionary<string, string> package = Package("Linux");
        if (problem == "file")
        {
            package.Remove("core/vitasharp_libretro.so");
        }

        string zip = Zip(package);
        string sums = Path.Combine(_root, "SHA256SUMS.txt");
        File.WriteAllText(sums, $"{(problem == "sum" ? new string('0', 64) : Sum(zip))}  {Path.GetFileName(zip)}\n");
        (int exit, string output) = Run("sh", "check-libretro-zip", WithoutUnzip(problem == "system" ? "uname() { echo Linux; }\n" : ""), Slashes(zip), problem == "version" ? "1.2.4" : Version, Slashes(sums));
        Assert.True(exit == expected, $"exit code {exit}: {output}");
        Assert.Contains(says, output, StringComparison.Ordinal);
        Assert.Equal(expected, output.Split('\n').Count(line => line.StartsWith("error: ", StringComparison.Ordinal)));
    }

    /// <summary>A Windows PowerShell started from PowerShell 7 (GitHub's steps) inherits its module folders, and with them loses the
    /// commands that 5.1 keeps in a module, as Get-FileHash. The check has the same answers there, also through the .sh.</summary>
    [PrepushTheory("sh")]
    [InlineData("ps1", true)]
    [InlineData("ps1", false)]
    [InlineData("sh", true)]
    [InlineData("sh", false)]
    public void ThePackageIsCheckedUnderPowerShell7(string script, bool listed)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // pwsh has its own modules
        }

        string modules = Path.Combine(_root, "modules");
        Write(Path.Combine(modules, "Microsoft.PowerShell.Utility", "Microsoft.PowerShell.Utility.psd1"), """
            @{
                GUID = '1DA87E53-152B-403E-98DC-74D7B4D63D59'
                ModuleVersion = '7.0.0.0'
                CompatiblePSEditions = @('Core')
                PowerShellVersion = '3.0'
                CmdletsToExport = @('Add-Type', 'Get-FileHash', 'New-Object', 'Write-Host')
                NestedModules = @('Microsoft.PowerShell.Commands.Utility.dll')
            }
            """);
        string zip = Zip(Package("Linux"));
        string sums = Path.Combine(_root, "SHA256SUMS.txt");
        File.WriteAllText(sums, $"{(listed ? Sum(zip) : new string('0', 64))}  {Path.GetFileName(zip)}\n");
        Dictionary<string, string> variables = script == "sh" ? WithoutUnzip("") : [];
        variables["PSModulePath"] = modules;
        (int exit, string output) = Run(script, "check-libretro-zip", variables, Slashes(zip), Version, Slashes(sums));
        Assert.True(exit == (listed ? 0 : 1), $"exit code {exit}: {output}");
        Assert.Contains(listed ? "vitasharp-libretro.zip: ok (1 systems)" : "error: the zip is not the one in SHA256SUMS.txt", output, StringComparison.Ordinal);
    }

    /// <summary>The variables of a bash that finds no unzip, installed or not, and says so as bash does.</summary>
    private Dictionary<string, string> WithoutUnzip(string more)
    {
        string file = Path.Combine(_root, "without-unzip.sh");
        File.WriteAllText(file, """
            command() {
              if [[ "$1" == -v && "$2" == unzip ]]; then
                return 1
              fi
              builtin command "$@"
            }
            unzip() {
              echo "${BASH_SOURCE[1]}: line ${BASH_LINENO[0]}: unzip: command not found" >&2
              return 127
            }

            """.ReplaceLineEndings("\n") + more);
        return new() { ["BASH_ENV"] = Slashes(file) };
    }

    /// <summary>The check runs where the zip is made and where it is published.</summary>
    [Fact]
    public void TheWorkflowsCheckThePackage()
    {
        string workflows = Path.Combine(TestRepoRoot.Get(), ".github", "workflows");
        Assert.Contains("bash build/check-libretro-zip.sh artifacts/libretro/vitasharp-libretro.zip", File.ReadAllText(Path.Combine(workflows, "ci.yml")), StringComparison.Ordinal);
        string release = File.ReadAllText(Path.Combine(workflows, "release.yml")).ReplaceLineEndings("\n");
        int check = release.IndexOf("bash build/check-libretro-zip.sh release/vitasharp-libretro.zip \"$version\" release/SHA256SUMS.txt", StringComparison.Ordinal);
        Assert.InRange(check, release.IndexOf("- name: Checksums\n", StringComparison.Ordinal), release.IndexOf("- name: Publish\n", StringComparison.Ordinal));
    }

    /// <summary>The compiler that older cores had next to them: an old build's file does not go into a package.</summary>
    private static string Shaderc(string library)
    {
        return (library == "dll" ? "shaderc_shared." : "libshaderc_shared.") + library;
    }

    private static string Slashes(string path)
    {
        return path.Replace('\\', '/');
    }

    private static string Sum(string file)
    {
        return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
    }

    private static void Write(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    /// <summary>Every file of a folder, by its name there, with its sum.</summary>
    private static SortedDictionary<string, string> Files(string folder)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
        {
            files.Add(Slashes(Path.GetRelativePath(folder, file)), Sum(file));
        }

        return files;
    }

    /// <summary>The files of a package with these systems, FFmpeg inside the cores.</summary>
    private static Dictionary<string, string> Package(params string[] systems)
    {
        string inside = File.ReadAllText(Path.Combine(Build, "package", "ffmpeg-inside.txt"));
        var files = new Dictionary<string, string>
        {
            ["LICENSE"] = "license",
            ["LEIA-ME-README.txt"] = "readme",
            ["FFmpeg-LICENSE-LGPL.txt"] = "license",
            ["core/" + InfoFile] = $"# Software Information\ndisplay_version = \"{Version}\"\n",
        };
        foreach (string system in systems)
        {
            string library = system == "Windows" ? "dll" : system == "Linux" ? "so" : "dylib";
            files["VitaSharp-Instalador-" + system + (system == "Windows" ? ".exe" : "")] = "installer";
            files[$"FFmpeg-{system}.txt"] = inside;
            files["core/vitasharp_libretro." + library] = "core";
            if (system != "macOS")
            {
                files["core/ffmpeg/LICENSE.txt"] = "license";
                files["core/ffmpeg/" + (system == "Windows" ? "avcodec-62.dll" : "libavcodec.so.62")] = "codec";
            }
        }

        return files;
    }

    private string Zip(Dictionary<string, string> files)
    {
        string zip = Path.Combine(_root, "vitasharp-libretro.zip");
        File.Delete(zip);
        using ZipArchive archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach ((string name, string text) in files)
        {
            using var writer = new StreamWriter(archive.CreateEntry(Folder + name).Open());
            writer.Write(text);
        }

        return zip;
    }

    private (int Exit, string Output) Check(string script, string zip, string version = "", string sums = "")
    {
        return script == "sh" ? Run(script, "check-libretro-zip", [], Slashes(zip), version, Slashes(sums))
            : version.Length == 0 ? Run(script, "check-libretro-zip", [], zip)
            : Run(script, "check-libretro-zip", [], zip, version, sums);
    }

    private (int Exit, string Output) Run(string script, string name, Dictionary<string, string> variables, params string[] arguments)
    {
        var start = new ProcessStartInfo(script == "sh" ? PrepushCheckTests.Bash()! : PrepushCheckTests.PowerShell()!)
        {
            WorkingDirectory = _root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (script == "ps1")
        {
            foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File" })
            {
                start.ArgumentList.Add(argument);
            }
        }

        start.ArgumentList.Add(Slashes(Path.Combine(Build, name + "." + script)));
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach ((string variable, string value) in variables)
        {
            start.Environment[variable] = value;
        }

        var output = new System.Text.StringBuilder();
        using var process = new Process { StartInfo = start };
        process.OutputDataReceived += Add;
        process.ErrorDataReceived += Add;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        return (process.ExitCode, output.ToString());

        void Add(object sender, DataReceivedEventArgs line)
        {
            lock (output)
            {
                output.AppendLine(line.Data);
            }
        }
    }
}
