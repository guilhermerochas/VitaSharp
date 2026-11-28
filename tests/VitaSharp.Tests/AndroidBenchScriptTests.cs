using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// build/android-bench.sh and .ps1 check their arguments before anything talks to the phone: --help, a call without
/// arguments and "--matrix" without a file never run adb nor the screen watchdog (build/android-awake.*). A copy of
/// the scripts runs in a scratch folder next to fake android-awake scripts, with a fake adb first on the PATH; both
/// fakes only record that they ran. The call with arguments is the control: there the fakes are reached.
/// </summary>
public sealed class AndroidBenchScriptTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vs_benchscript_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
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

    private static void WriteSh(string path, string text)
    {
        File.WriteAllText(path, text.ReplaceLineEndings("\n"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>Runs the copied script with <paramref name="args"/>; the exit code and the fake commands that ran.</summary>
    private (int Exit, string[] Calls) Run(string script, params string[] args)
    {
        string build = Path.Combine(_root, "build");
        string bin = Path.Combine(_root, "bin");
        string calls = Path.Combine(_root, "calls.txt");
        Directory.CreateDirectory(build);
        Directory.CreateDirectory(bin);
        File.Delete(calls);
        string source = Path.Combine(RepoRoot(), "build");
        File.Copy(Path.Combine(source, "android-bench." + script), Path.Combine(build, "android-bench." + script), true);
        File.Copy(Path.Combine(source, "android-data-root.txt"), Path.Combine(build, "android-data-root.txt"), true);
        string bash = PrepushCheckTests.Bash() ?? throw new InvalidOperationException("no bash");
        string callsSh = calls.Replace('\\', '/');
        WriteSh(Path.Combine(build, "android-awake.sh"), $"#!/usr/bin/env bash\necho \"awake $*\" >> '{callsSh}'\nexit 0\n");
        File.WriteAllText(Path.Combine(build, "android-awake.ps1"), $"Add-Content -Path '{calls}' -Value \"awake $args\"\r\nexit 0\r\n");
        WriteSh(Path.Combine(bin, "adb"), $"#!/usr/bin/env bash\necho \"adb $*\" >> '{callsSh}'\nexit 0\n");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(bin, "adb.cmd"), $"@echo adb %*>>\"{calls}\"\r\n@exit /b 0\r\n");
        }

        string shell = script == "sh" ? bash : PrepushCheckTests.PowerShell() ?? throw new InvalidOperationException("no PowerShell");
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _root,
        };
        if (script == "ps1")
        {
            foreach (string arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File" })
            {
                psi.ArgumentList.Add(arg);
            }
        }

        psi.ArgumentList.Add(Path.Combine(build, "android-bench." + script));
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        // should a real adb ever be reached instead of the fake, it finds no such device: no phone is touched
        psi.Environment["ANDROID_SERIAL"] = "vitasharp-test-no-device";
        using Process process = Process.Start(psi)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        error.Wait();
        process.WaitForExit();
        return (process.ExitCode, File.Exists(calls) ? File.ReadAllLines(calls) : []);
    }

    [PrepushTheory("sh")]
    [InlineData("--help")]
    [InlineData]
    [InlineData("--matrix")]
    [InlineData("only-fixtures")]
    public void Sh_AWrongCallOrHelpNeverTalksToThePhone(params string[] args)
    {
        (int exit, string[] calls) = Run("sh", args);
        Assert.Empty(calls);
        Assert.Equal(args is ["--help"] ? 0 : 1, exit);
    }

    [PrepushTheory("sh")]
    [InlineData("nofixture")]
    public void Sh_ARealCallReachesTheFakes(string fixture)
    {
        // the control: with fixtures and variants the script asks the phone (and stops at the missing fixture)
        (_, string[] calls) = Run("sh", fixture, "base");
        Assert.Contains(calls, c => c.StartsWith("adb ", StringComparison.Ordinal));
    }

    [PrepushTheory("ps1")]
    [InlineData]
    [InlineData("-Fixtures", "only-fixtures")]
    public void Ps1_AWrongCallNeverTalksToThePhone(params string[] args)
    {
        (int exit, string[] calls) = Run("ps1", args);
        Assert.Empty(calls);
        Assert.NotEqual(0, exit);
    }

    [PrepushTheory("ps1")]
    [InlineData("nofixture")]
    public void Ps1_ARealCallReachesTheFakes(string fixture)
    {
        (_, string[] calls) = Run("ps1", fixture, "base");
        Assert.Contains(calls, c => c.StartsWith("adb ", StringComparison.Ordinal) || c.StartsWith("awake ", StringComparison.Ordinal));
    }
}
