using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace VitaSharp.Tests;

/// <summary>
/// The Releases page gets every package the CI builds, the Android APK included: the "Collect the packages" step of
/// .github/workflows/release.yml runs here (bash) over the artifacts the CI uploads, with the names its upload steps
/// and the build scripts give them (build/build-android-apk.sh: VitaSharp-&lt;version&gt;-android-arm64.apk). Before
/// f2679736 the APK went up as VitaSharp-android-arm64-nativeaot, which the release's VitaSharp-*-packages pattern
/// never downloaded, and no check said so.
/// </summary>
public sealed class ReleaseWorkflowTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "vitasharp-release-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_work, true);
        }
        catch (DirectoryNotFoundException) { }
    }

    private static string Root([CallerFilePath] string source = "")
    {
        for (var d = new DirectoryInfo(Path.GetDirectoryName(source)!); d != null; d = d.Parent)
        {
            if (File.Exists(Path.Combine(d.FullName, "VitaSharp.sln")))
            {
                return d.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root");
    }

    /// <summary>Git's bash on Windows (never the WSL bash.exe of System32), the system one elsewhere; null when absent.</summary>
    private static string? Bash()
    {
        if (!OperatingSystem.IsWindows())
        {
            return File.Exists("/bin/bash") ? "/bin/bash" : null;
        }

        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string git = Path.Combine(dir, "git.exe");
            if (dir.Length == 0 || !File.Exists(git))
            {
                continue;
            }

            // <Git>\cmd\git.exe or <Git>\bin\git.exe or <Git>\mingw64\bin\git.exe -> <Git>\bin\bash.exe
            for (var d = new DirectoryInfo(dir); d != null; d = d.Parent)
            {
                string bash = Path.Combine(d.FullName, "bin", "bash.exe");
                if (File.Exists(bash))
                {
                    return bash;
                }
            }
        }
        string programFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
        return File.Exists(programFiles) ? programFiles : null;
    }

    /// <summary>The body of the "run: |" of the step named <paramref name="step"/>, unindented.</summary>
    private static string StepScript(string workflow, string step)
    {
        string[] lines = File.ReadAllLines(workflow);
        int at = Array.FindIndex(lines, l => l.Trim() == $"- name: {step}");
        Assert.True(at >= 0, $"no step '{step}' in {workflow}");
        int run = Array.FindIndex(lines, at, l => l.Trim() == "run: |");
        int indent = lines[run].IndexOf("run:", StringComparison.Ordinal) + 2;
        var body = new List<string>();
        for (int i = run + 1; i < lines.Length; i++)
        {
            if (lines[i].Trim().Length > 0 && lines[i].Length - lines[i].TrimStart().Length < indent)
            {
                break;
            }

            body.Add(lines[i].Length >= indent ? lines[i][indent..] : "");
        }
        return string.Join("\n", body) + "\n";
    }

    /// <summary>The literal artifact names the CI uploads, and the desktop rids of its package matrix.</summary>
    private static (List<string> Literal, List<string> DesktopRids) UploadedPackages(string ci)
    {
        string text = File.ReadAllText(ci);
        var literal = Regex.Matches(text, @"name: (VitaSharp-[A-Za-z0-9-]+-packages)\s*$", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Contains("name: VitaSharp-aot-${{ matrix.rid }}-packages", text);
        var rids = Regex.Matches(text, @"rid: ([a-z]+-(?:x64|arm64))").Select(m => m.Groups[1].Value).Distinct().ToList();
        return (literal, rids);
    }

    private (int Code, string Output) Collect(string bash, string script, IEnumerable<(string Artifact, string File)> files)
    {
        foreach ((string artifact, string file) in files)
        {
            string dir = Path.Combine(_work, "packages", artifact);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, file), "package");
        }
        return Run(bash, script);
    }

    private (int Code, string Output) Run(string bash, string script, params string[] arguments)
    {
        Directory.CreateDirectory(_work);
        File.WriteAllText(Path.Combine(_work, "step.sh"), "set -euo pipefail\n" + script);
        var psi = new ProcessStartInfo(bash, ["step.sh", .. arguments])
        {
            WorkingDirectory = _work,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["VERSION"] = "1.2.3";
        psi.Environment["SOURCE_VERSION"] = "ci-7";
        using Process p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }

    private static List<(string, string)> CiPackages(List<string> literal, List<string> rids)
    {
        var files = new List<(string, string)>();
        foreach (string rid in rids)
        {
            string artifact = $"VitaSharp-aot-{rid}-packages";
            string[] kinds = rid.StartsWith("win", StringComparison.Ordinal) ? [".zip", "-setup.exe"]
                : rid.StartsWith("linux", StringComparison.Ordinal) ? [".tar.gz", ".AppImage"]
                : [".app.zip", ".dmg"];
            foreach (string kind in kinds)
            {
                // build/publish.sh names the AppImage by its architecture (VitaSharp-<VERSION>-x86_64.AppImage)
                string name = kind == ".AppImage" ? $"VitaSharp-ci-7-{AppImageArch(rid)}{kind}" : $"VitaSharp-ci-7-{rid}{kind}";
                files.Add((artifact, name));
            }
        }
        // build/build-android-apk.sh names the APK VitaSharp-<VERSION>-android-arm64.apk
        string android = literal.Single(a => a.Contains("android", StringComparison.Ordinal));
        files.Add((android, "VitaSharp-ci-7-android-arm64.apk"));
        files.Add((literal.Single(a => a.Contains("libretro", StringComparison.Ordinal)), "vitasharp-libretro.zip"));
        return files;
    }

    /// <summary>Skipped without bash (Git for Windows on Windows).</summary>
    public sealed class BashFactAttribute : FactAttribute
    {
        public BashFactAttribute()
        {
            if (Bash() == null)
            {
                Skip = "no bash: install Git for Windows (its bin/bash.exe), or bash on Linux/macOS";
            }
        }
    }

    /// <summary>As <see cref="BashFactAttribute"/>, with data.</summary>
    public sealed class BashTheoryAttribute : TheoryAttribute
    {
        public BashTheoryAttribute()
        {
            Skip = new BashFactAttribute().Skip;
        }
    }

    [BashFact]
    public void TheReleaseCollectsEveryPackageTheCiUploadsTheApkIncluded()
    {
        string? bash = Bash();
        string root = Root();
        Assert.Contains("VitaSharp-${version}-${RID}.apk", File.ReadAllText(Path.Combine(root, "build", "build-android-apk.sh")));
        Assert.Contains("readonly RID=\"android-arm64\"", File.ReadAllText(Path.Combine(root, "build", "build-android-apk.sh")));
        string release = Path.Combine(root, ".github", "workflows", "release.yml");
        Assert.Contains("pattern: VitaSharp-*-packages", File.ReadAllText(release));
        (List<string> literal, List<string> rids) = UploadedPackages(Path.Combine(root, ".github", "workflows", "ci.yml"));
        Assert.Equal(["linux-x64", "osx-arm64", "win-x64"], rids.Order());
        string script = StepScript(release, "Collect the packages");

        (int code, string output) = Collect(bash!, script, CiPackages(literal, rids));
        Assert.True(code == 0, output);
        string[] collected = Directory.GetFiles(Path.Combine(_work, "release")).Select(Path.GetFileName).Order().ToArray()!;
        Assert.Contains("VitaSharp-1.2.3-android-arm64.apk", collected);
        Assert.Contains("VitaSharp-1.2.3-win-x64-setup.exe", collected);
        Assert.Contains("vitasharp-libretro.zip", collected);
        Assert.Equal(8, collected.Length);
    }

    /// <summary>build/libretro-zip packs the systems that were built, warns about the others, and keeps the Linux and macOS programs executable.</summary>
    [BashFact]
    public void TheLibretroZipHasEverySystemThatWasBuilt()
    {
        string files = Path.Combine(_work, "files");
        Directory.CreateDirectory(Path.Combine(files, "core", "ffmpeg"));
        string[] names = ["VitaSharp-Instalador-Windows.exe", "VitaSharp-Instalador-Linux", "core/vitasharp_libretro.dll", "core/vitasharp_libretro.so", "core/vitasharp_libretro.info", "core/ffmpeg/libavcodec.so.62"];
        foreach (string name in names)
        {
            File.WriteAllText(Path.Combine(files, name), name);
        }

        string zip = Path.Combine(_work, "release", "vitasharp-libretro.zip");
        string script = Path.Combine(Root(), "build", "libretro-zip.sh").Replace('\\', '/');
        (int code, string output) = Run(Bash()!, "bash \"$@\"\n", script, files.Replace('\\', '/'), zip.Replace('\\', '/'));
        Assert.True(code == 0, output);
        Assert.Contains("vitasharp-libretro.zip has no macOS", output);
        Assert.DoesNotContain("has no Linux", output);
        using (ZipArchive archive = ZipFile.OpenRead(zip))
        {
            var modes = archive.Entries.Where(e => e.Name.Length > 0).ToDictionary(e => e.FullName, e => (e.ExternalAttributes >> 16) & 0x1FF);
            Assert.Equal([.. names.Concat(["LICENSE", "LEIA-ME-README.txt"]).Select(n => "vitasharp-libretro/" + n).Order()], modes.Keys.Order());
            Assert.Equal(Convert.ToInt32("755", 8), modes["vitasharp-libretro/VitaSharp-Instalador-Linux"]);
            Assert.Equal(Convert.ToInt32("644", 8), modes["vitasharp-libretro/core/vitasharp_libretro.so"]);
        }

        (code, output) = Run(Bash()!, ReleaseStep("Check that no firmware is included"));
        Assert.True(code == 0, output);

        // what unzip gives: only entries made by Unix have those permissions
        (code, output) = Run(Bash()!, "unzip -Z release/vitasharp-libretro.zip");
        Assert.True(code == 0, output);
        Assert.Matches(@"-rwxr-xr-x\s+\S+ unx .*VitaSharp-Instalador-Linux", output);
    }

    private static string ReleaseStep(string name)
    {
        return StepScript(Path.Combine(Root(), ".github", "workflows", "release.yml"), name);
    }

    private void WriteZip(string package, string entry, string text)
    {
        Directory.CreateDirectory(Path.Combine(_work, "release"));
        using ZipArchive archive = ZipFile.Open(Path.Combine(_work, "release", package), ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(entry).Open());
        writer.Write(text);
    }

    /// <summary>The libretro zip has only the files of build/libretro-zip; no package has firmware, keys or licences.</summary>
    [BashTheory]
    [InlineData("vitasharp-libretro.zip", "vitasharp-libretro/core/libshaderc_shared.dylib", true)]
    [InlineData("vitasharp-libretro.zip", "vitasharp-libretro/core/vitasharp_libretro.so.dbg", false)]
    [InlineData("vitasharp-libretro.zip", "vitasharp-libretro/retroarch.cfg", false)]
    [InlineData("VitaSharp-1.2.3-win-x64.zip", "VitaSharp/anything", true)]
    [InlineData("VitaSharp-1.2.3-win-x64.zip", "VitaSharp/work.bin", false)]
    [InlineData("VitaSharp-1.2.3-win-x64.zip", "VitaSharp/os0/kd/a", false)]
    public void APackageWithFilesThatDoNotBelongInItIsNotPublished(string package, string entry, bool published)
    {
        WriteZip(package, entry, "");
        (int code, string output) = Run(Bash()!, ReleaseStep("Check that no firmware is included"));
        Assert.True(published == (code == 0), output);
    }

    /// <summary>The files of a system that name a person's folder leave the libretro zip; the runners' own folders are not personal.</summary>
    [BashTheory]
    [InlineData("core/vitasharp_libretro.dll", @"C:\Users\{0}\a", "someone", "*.dll")]
    [InlineData("core/ffmpeg/libavcodec.so.62", "/home/{0}/a", "someone", "*.so.*")]
    [InlineData("core/vitasharp_libretro.dll", @"C:\Users\{0}\a", "runneradmin", null)]
    [InlineData("core/vitasharp_libretro.so", "/home/{0}/a", "runner", null)]
    public void FilesThatNameAPersonalFolderLeaveTheLibretroZip(string entry, string path, string user, string? removed)
    {
        WriteZip("vitasharp-libretro.zip", "vitasharp-libretro/" + entry, "\0" + string.Format(path, user) + "\0");
        // Git for Windows has no zip: what it would be asked to remove is enough
        (int code, string output) = Run(Bash()!, "zip() { echo \"removed: $*\"; }\n" + ReleaseStep("Check that no personal folder is included"));
        Assert.True(code == 0, output);
        Assert.Equal(removed != null, output.Contains("removed: ", StringComparison.Ordinal));
        Assert.Contains(removed ?? "", output);
    }

    /// <summary>The AppImage's architecture name, as build/publish.sh's package_appimage gives it to appimagetool.</summary>
    private static string AppImageArch(string rid) => rid switch
    {
        "linux-x64" => "x86_64",
        "linux-arm64" => "aarch64",
        _ => throw new ArgumentException("no AppImage for " + rid, nameof(rid)),
    };

    /// <summary>The AppImage is named VitaSharp-&lt;version&gt;-x86_64.AppImage (the AppImage catalog warns about "linux"
    /// in the name): build/publish.sh names it so, and the release takes it under that name and no other; the other
    /// packages keep the rid.</summary>
    [BashFact]
    public void TheAppImageIsNamedByItsArchitecture()
    {
        string root = Root();
        string publish = File.ReadAllText(Path.Combine(root, "build", "publish.sh"));
        Assert.Contains("local img=\"${pkgs}/VitaSharp-${PUBLISH_VERSION}-${arch}.AppImage\"", publish);
        Assert.Contains("linux-x64) arch=x86_64 ;;", publish);
        (List<string> literal, List<string> rids) = UploadedPackages(Path.Combine(root, ".github", "workflows", "ci.yml"));
        string script = StepScript(Path.Combine(root, ".github", "workflows", "release.yml"), "Collect the packages");

        (int code, string output) = Collect(Bash()!, script, CiPackages(literal, rids));
        Assert.True(code == 0, output);
        string[] collected = Directory.GetFiles(Path.Combine(_work, "release")).Select(Path.GetFileName).Order().ToArray()!;
        Assert.Contains("VitaSharp-1.2.3-x86_64.AppImage", collected);
        Assert.Contains("VitaSharp-1.2.3-linux-x64.tar.gz", collected);
        Assert.DoesNotContain(collected, c => c.Contains("linux", StringComparison.OrdinalIgnoreCase) && c.EndsWith(".AppImage", StringComparison.Ordinal));
    }

    /// <summary>An AppImage under the old rid name (VitaSharp-&lt;v&gt;-linux-x64.AppImage) or in another system's
    /// artifact is not published.</summary>
    [BashTheory]
    [InlineData("VitaSharp-aot-linux-x64-packages", "VitaSharp-ci-7-linux-x64.AppImage")]
    [InlineData("VitaSharp-aot-win-x64-packages", "VitaSharp-ci-7-x86_64.AppImage")]
    public void AnAppImageWithAnotherNameIsRefused(string artifact, string file)
    {
        string script = StepScript(Path.Combine(Root(), ".github", "workflows", "release.yml"), "Collect the packages");
        (int code, string output) = Collect(Bash()!, script, [(artifact, file)]);
        Assert.NotEqual(0, code);
        Assert.Contains("unexpected file", output);
    }

    [BashTheory]
    [InlineData("VitaSharp-ci-7-android-arm64.apk", "VitaSharp-1.2.3-android-arm64.apk")]
    [InlineData("vitasharp-libretro.zip", "vitasharp-libretro.zip")]
    [InlineData("VitaSharp-ci-7-x86_64.AppImage", "VitaSharp-1.2.3-x86_64.AppImage")]
    [InlineData("VitaSharp-ci-7-linux-x64.tar.gz", "VitaSharp-1.2.3-linux-x64.tar.gz")]
    public void AReleaseWithoutTheApkOrTheLibretroZipFails(string missing, string named)
    {
        string? bash = Bash();
        string root = Root();
        (List<string> literal, List<string> rids) = UploadedPackages(Path.Combine(root, ".github", "workflows", "ci.yml"));
        string script = StepScript(Path.Combine(root, ".github", "workflows", "release.yml"), "Collect the packages");
        List<(string, string)> files = CiPackages(literal, rids);
        files.RemoveAll(f => f.Item2 == missing);
        (int code, string output) = Collect(bash!, script, files);
        Assert.NotEqual(0, code);
        Assert.Contains("missing package " + named, output);
    }
}
