using System.Diagnostics;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="DesktopProcess.Collect"/>, the wait of every front-end child process test: each of its waits is bounded,
/// so a child that does not end, or one whose output a process it started keeps open, fails its own test with the end
/// of its output instead of hanging the test host until the CI's blame collector aborts the whole run (macOS CI,
/// DesktopCliTests.LauncherStartsTheTitleAndRecordsItsPlayTime: 20 min without output).
/// </summary>
public sealed class DesktopProcessTests
{
    /// <summary>How long the test waits for <see cref="DesktopProcess.Collect"/> to give an answer: far above the
    /// limits the tests pass to it (1 s and 10 s), below the life of the process holding the output (120 s).</summary>
    private static readonly TimeSpan s_answerLimit = TimeSpan.FromSeconds(60);

    /// <summary>A shell that starts a process holding its stdout and stderr for 120 s, writes that process's id to
    /// <paramref name="pidFile"/> and ends at once.</summary>
    private static ProcessStartInfo ShellLeavingAHolder(string pidFile)
    {
        ProcessStartInfo psi;
        if (OperatingSystem.IsWindows())
        {
            // Start-Process -NoNewWindow starts the child with this process's standard handles (the redirected pipes)
            psi = new ProcessStartInfo("powershell");
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                         $"$c = Start-Process powershell -ArgumentList '-NoProfile','-Command','Start-Sleep 120' -NoNewWindow -PassThru; Set-Content -Encoding ascii -Path '{pidFile}' -Value $c.Id; 'started'" })
            {
                psi.ArgumentList.Add(arg);
            }
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add($"sleep 120 & echo $! > '{pidFile}'; echo started");
        }

        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        return psi;
    }

    /// <summary>Runs <see cref="DesktopProcess.Collect"/> on another thread and returns how it failed; fails when it
    /// gives no answer in <see cref="s_answerLimit"/> (the hang this guards against).</summary>
    private static string FailureOf(Process process, int timeoutMs)
    {
        // 10 s: the bounded waits of the test (the life of the holder is 120 s)
        Task<DesktopProcess.Result> collect = Task.Run(() => DesktopProcess.Collect(process, "the shell", timeoutMs, true, TimeSpan.FromSeconds(10)));
        Assert.True(((IAsyncResult)collect).AsyncWaitHandle.WaitOne(s_answerLimit), "the wait for the process's output did not end: it is unbounded");
        Exception failure = Assert.ThrowsAny<Exception>(() => collect.GetAwaiter().GetResult());
        return failure.Message;
    }

    private static void KillHolder(string pidFile)
    {
        if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), out int pid))
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(true);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    [Fact]
    public void AnOutputAProcessItStartedKeepsOpenFailsTheTestWithTheOutput()
    {
        string pidFile = Path.Combine(Path.GetTempPath(), "vitasharp-holder-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            using Process shell = Process.Start(ShellLeavingAHolder(pidFile))!;
            string message = FailureOf(shell, 60_000);
            Assert.Contains("ended with code 0, but its output was still open", message);
        }
        finally
        {
            KillHolder(pidFile);
            File.Delete(pidFile);
        }
    }

    [Fact]
    public void AProcessThatDoesNotEndIsKilledAndFailsTheTest()
    {
        ProcessStartInfo psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"'started'; Start-Sleep 120\"")
            : new ProcessStartInfo("/bin/sh", "-c \"echo started; sleep 120\"");
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using Process process = Process.Start(psi)!;
        string message = FailureOf(process, 1000);
        Assert.Contains("did not end in 1 s", message);
        Assert.DoesNotContain("did not end after it was killed", message);
        Assert.True(process.HasExited);
    }

    [Fact]
    public void AProcessThatEndsGivesItsCodeAndAllItsOutput()
    {
        ProcessStartInfo psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd", "/c \"echo one& echo two 1>&2& exit 3\"")
            : new ProcessStartInfo("/bin/sh", "-c \"echo one; echo two 1>&2; exit 3\"");
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        using Process process = Process.Start(psi)!;
        DesktopProcess.Result result = DesktopProcess.Collect(process, "the shell", 60_000, true, TimeSpan.FromSeconds(30));
        Assert.Equal(3, result.ExitCode);
        Assert.Contains("one", result.Output);
        Assert.Contains("two", result.Output);
    }
}
