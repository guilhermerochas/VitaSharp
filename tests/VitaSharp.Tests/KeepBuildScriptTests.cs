using System.Diagnostics;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// build/keep-build.sh and build/keep-build.ps1 (the desktop executable kept by commit outside the repository) in a
/// scratch git repository with a fake dotnet first on the PATH: a commit is published into &lt;store&gt;/&lt;full hash&gt;/
/// with a build.txt that <see cref="KeptBuilds.Find"/> accepts, a commit already kept is not published again, the
/// oldest builds past --keep are removed, a failed publish keeps nothing (no folder, no index line), a work tree with
/// changes is refused, and the store comes from VITASHARP_KEPT_BUILDS when no --store is given; the same from both
/// scripts.
/// </summary>
public abstract class KeepBuildScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-keep-build-" + Guid.NewGuid().ToString("N"));

    protected KeepBuildScriptTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            foreach (string file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git's object files are read-only
            }

            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Every case, for both scripts.</summary>
    public static TheoryData<string> Cases => new()
    {
        "keep", "again", "prune", "fail", "dirty", "env",
    };

    /// <summary>The fake dotnet: "publishes" an executable into the -o folder, or fails when fail.txt is next to it;
    /// each call is a line of calls.txt.</summary>
    private const string FakeDotnet = """
        #!/usr/bin/env bash
        # fake dotnet of KeepBuildScriptTests
        dir="$(dirname "$0")"
        echo "$1" >> "${dir}/calls.txt"
        if [[ -f "${dir}/fail.txt" ]]; then
          echo "error: the build failed" >&2
          exit 1
        fi
        out=""
        while (($# > 0)); do
          if [[ "$1" == "-o" ]]; then
            out="$2"
          fi
          shift
        done
        mkdir -p "${out}"
        echo "executable" > "${out}/VitaSharp.Desktop"
        exit 0

        """;

    private string Repo => Path.Combine(_root, "repo");

    private string Store => Path.Combine(_root, "store");

    private string Lib => Path.Combine(_root, "fakelib");

    /// <summary>Runs one case with <paramref name="script"/> ("sh" or "ps1") and checks its result.</summary>
    protected void Check(string script, string testCase)
    {
        string first = NewRepo(script);
        switch (testCase)
        {
            case "keep":
            {
                Result result = Run(script, "--keep", "3");
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains($"keep-build: kept {first}", result.Output);
                string kept = Path.Combine(Store, first);
                Assert.True(File.Exists(Path.Combine(kept, "VitaSharp.Desktop")), result.Output);
                string[] build = File.ReadAllLines(Path.Combine(kept, "build.txt"));
                Assert.Contains($"commit={first}", build);
                Assert.Contains("rid=linux-x64", build);
                Assert.Contains("subject=commit 1", build);
                Assert.False(Directory.Exists(kept + ".partial"));
                Assert.Equal(first, Index().Single().Split(' ')[0]);
                // the emulator's STALL line finds it by the version's short hash
                Assert.Equal(kept, KeptBuilds.Find(Store, "1.0.0+" + first[..8]));
                break;
            }
            case "again":
            {
                Assert.Equal(0, Run(script).ExitCode);
                Result again = Run(script);
                Assert.True(again.ExitCode == 0, again.Output);
                Assert.Contains($"keep-build: {first} is already kept", again.Output);
                Assert.Single(File.ReadAllLines(Path.Combine(Lib, "calls.txt")));
                Assert.Single(Index());
                break;
            }
            case "prune":
            {
                Assert.Equal(0, Run(script, "--keep", "2").ExitCode);
                string second = Commit("commit 2");
                Assert.Equal(0, Run(script, "--keep", "2").ExitCode);
                string third = Commit("commit 3");
                Result result = Run(script, "--keep", "2");
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.Contains($"keep-build: removed {first}", result.Output);
                Assert.False(Directory.Exists(Path.Combine(Store, first)));
                Assert.True(Directory.Exists(Path.Combine(Store, second)));
                Assert.True(Directory.Exists(Path.Combine(Store, third)));
                Assert.Equal([second, third], Index().Select(line => line.Split(' ')[0]));
                break;
            }
            case "fail":
            {
                Directory.CreateDirectory(Lib);
                File.WriteAllText(Path.Combine(Lib, "fail.txt"), "");
                Result result = Run(script);
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("keep-build: dotnet publish failed: nothing kept", result.Output);
                Assert.False(Directory.Exists(Path.Combine(Store, first)));
                Assert.False(Directory.Exists(Path.Combine(Store, first + ".partial")));
                Assert.Empty(Index());
                break;
            }
            case "dirty":
            {
                File.AppendAllText(Path.Combine(Repo, "file.txt"), "changed\n");
                Result result = Run(script);
                Assert.True(result.ExitCode != 0, result.Output);
                Assert.Contains("keep-build: the work tree has changes to tracked files", result.Output);
                Assert.False(File.Exists(Path.Combine(Lib, "calls.txt")));
                break;
            }
            case "env":
            {
                Result result = Run(script, useEnvironment: true);
                Assert.True(result.ExitCode == 0, result.Output);
                Assert.True(File.Exists(Path.Combine(Store, first, "build.txt")), result.Output);
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(testCase), testCase, null);
        }
    }

    protected sealed record Result(int ExitCode, string Output);

    private string[] Index()
    {
        string path = Path.Combine(Store, "kept.txt");
        return File.Exists(path) ? File.ReadAllLines(path).Where(line => line.Length > 0).ToArray() : [];
    }

    private static void WriteScript(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
        }
    }

    /// <summary>A scratch repository with the real script and one commit; its full hash.</summary>
    private string NewRepo(string script)
    {
        Directory.CreateDirectory(Path.Combine(Repo, "build"));
        string name = "keep-build." + script;
        File.WriteAllText(Path.Combine(Repo, "build", name), File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "build", name)));
        Git("init", "-q");
        return Commit("commit 1");
    }

    /// <summary>Commits a change of file.txt; the new full hash.</summary>
    private string Commit(string subject)
    {
        File.AppendAllText(Path.Combine(Repo, "file.txt"), subject + "\n");
        Git("add", "-A");
        Git("-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", subject);
        return Git("rev-parse", "HEAD").Trim();
    }

    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Repo,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', args)}: {output}{error.Result}");
        return output;
    }

    /// <summary>The fake dotnet first on the PATH. Windows: a bash script for Git Bash and a .cmd wrapper for
    /// PowerShell, in separate folders.</summary>
    private string FakeTools(string bash, bool forPowerShell)
    {
        Directory.CreateDirectory(Lib);
        WriteScript(Path.Combine(Lib, "dotnet"), FakeDotnet);
        if (!OperatingSystem.IsWindows() || !forPowerShell)
        {
            return Lib;
        }

        string bin = Path.Combine(_root, "fakecmd");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "dotnet.cmd"), $"@\"{bash}\" \"{Path.Combine(Lib, "dotnet")}\" %*\r\n");
        return bin;
    }

    /// <summary>Runs the script for linux-x64 with the store as --store (or as VITASHARP_KEPT_BUILDS).</summary>
    private Result Run(string script, params string[] extra)
    {
        return Run(script, false, extra);
    }

    private Result Run(string script, bool useEnvironment, params string[] extra)
    {
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        string path = Path.Combine(Repo, "build", "keep-build." + script);

        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Repo,
        };
        var args = new List<string>();
        if (script == "sh")
        {
            args.AddRange([path, "--rid", "linux-x64"]);
            if (!useEnvironment)
            {
                args.AddRange(["--store", Store]);
            }

            args.AddRange(extra);
        }
        else
        {
            args.AddRange(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", path, "-Rid", "linux-x64"]);
            if (!useEnvironment)
            {
                args.AddRange(["-Store", Store]);
            }

            foreach (string arg in extra)
            {
                args.Add(arg == "--keep" ? "-Keep" : arg);
            }
        }

        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["PATH"] = FakeTools(bash, script == "ps1") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        if (useEnvironment)
        {
            psi.Environment[EnvVars.KeptBuilds] = Store;
        }
        else
        {
            psi.Environment.Remove(EnvVars.KeptBuilds);
        }

        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return new Result(process.ExitCode, (output + error.Result).ReplaceLineEndings("\n"));
    }
}

/// <summary>build/keep-build.sh (Git Bash on Windows).</summary>
public sealed class KeepBuildShTests : KeepBuildScriptTests
{
    [PrepushTheory("sh")]
    [MemberData(nameof(Cases))]
    public void Sh(string testCase)
    {
        Check("sh", testCase);
    }
}

/// <summary>build/keep-build.ps1 (Windows PowerShell on Windows, pwsh on Linux and macOS).</summary>
public sealed class KeepBuildPs1Tests : KeepBuildScriptTests
{
    [PrepushTheory("ps1")]
    [MemberData(nameof(Cases))]
    public void Ps1(string testCase)
    {
        Check("ps1", testCase);
    }
}
