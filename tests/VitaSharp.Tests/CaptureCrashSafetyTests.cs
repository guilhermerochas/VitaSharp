using System.Diagnostics;
using VitaSharp.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>
/// The capture-in-progress control file (<see cref="CaptureCrashSafety"/>): what the launcher and the next start read
/// to close a capture whose process died (docs/notes/session-capture.md).
/// </summary>
public sealed class CaptureCrashSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-capturesafety-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The control file round trips (paths with spaces, a title with a line break kept on one line), is found
    /// under the captures root, and only another process' file whose process is gone is an orphan.</summary>
    [Fact]
    public void TheControlFileRoundTripsAndOnlyADeadProcessLeavesAnOrphan()
    {
        string folder = Path.Combine(_dir, "captures", "PCSA00000_20261206_020000_tudo");
        Directory.CreateDirectory(folder);
        string log = Path.Combine(_dir, "logs", "session log.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "line 1\nline 2\n");
        OpenCaptureRecord mine = CaptureCrashSafety.ForThisProcess(folder, log, "PCSA00000", "hotkey\nsecond line");
        Assert.Equal(14, mine.LogOffset);
        string path = CaptureCrashSafety.WriteControl(mine);
        Assert.Equal(folder + CaptureCrashSafety.ControlSuffix, path);
        Assert.False(File.Exists(path + ".tmp"));

        OpenCaptureRecord read = Assert.IsType<OpenCaptureRecord>(CaptureCrashSafety.ReadControl(path));
        Assert.Equal(Environment.ProcessId, read.Pid);
        Assert.Equal(folder, read.Folder);
        Assert.Equal(log, read.LogPath);
        Assert.Equal(14, read.LogOffset);
        Assert.Equal("PCSA00000", read.TitleId);
        Assert.Equal("hotkey second line", read.Reason);
        Assert.Equal(CaptureCrashSafety.FlushIntervalMs, read.FlushIntervalMs);
        Assert.Equal(path, read.ControlFile);
        Assert.NotNull(read.ProcessStartUtc);
        // this process' own recording is never an orphan
        Assert.False(CaptureCrashSafety.IsOrphan(read));
        Assert.Empty(CaptureCrashSafety.FindOrphans(Path.Combine(_dir, "captures")));

        // a process that ended: its file is an orphan
        string otherFolder = Path.Combine(_dir, "captures", "PCSA00000_20261206_020100_tudo");
        Directory.CreateDirectory(otherFolder);
        int deadPid = DeadProcessId();
        CaptureCrashSafety.WriteControl(mine with { Pid = deadPid, Folder = otherFolder });
        // an id given to a new process (another start time) is an orphan too
        string reusedFolder = Path.Combine(_dir, "captures", "PCSA00000_20261206_020200_tudo");
        Directory.CreateDirectory(reusedFolder);
        using var self = Process.GetCurrentProcess();
        CaptureCrashSafety.WriteControl(mine with { Folder = reusedFolder, Pid = self.Id, ProcessStartUtc = mine.ProcessStartUtc!.Value.AddHours(-1) });

        List<OpenCaptureRecord> open = CaptureCrashSafety.FindOpen(Path.Combine(_dir, "captures"));
        Assert.Equal(3, open.Count);
        List<OpenCaptureRecord> orphans = CaptureCrashSafety.FindOrphans(Path.Combine(_dir, "captures"));
        OpenCaptureRecord orphan = Assert.Single(orphans);
        Assert.Equal(otherFolder, orphan.Folder);
        Assert.Equal(deadPid, orphan.Pid);

        Assert.True(CaptureCrashSafety.RemoveControl(folder));
        Assert.False(File.Exists(path));
        Assert.Null(CaptureCrashSafety.ReadControl(path));
        File.WriteAllText(path, "something else\npid: 1\nfolder: x\n");
        Assert.Null(CaptureCrashSafety.ReadControl(path));
    }

    /// <summary>The id of a process that ran and ended (a short child: the dotnet host that runs the tests).</summary>
    private static int DeadProcessId()
    {
        string dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";
        var info = new ProcessStartInfo(dotnet, "--version")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using Process child = Process.Start(info)!;
        child.StandardOutput.ReadToEnd();
        child.StandardError.ReadToEnd();
        child.WaitForExit();
        return child.Id;
    }
}
