using VitaSharp.Core.Capture;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// Closing a "Gravar tudo" capture whose process died while it recorded (CaptureCrashSalvage), from another process:
/// the folder as the crash left it (frames.vsfr and gpu.vsgd cut, input.tsv appended, no file of the stop) plus its
/// control file and the session log. The salvage writes log.txt (the log from the start of the recording), crash.txt,
/// session.txt, report.txt with a Crash section and the zip, and removes the control file; a capture is closed once
/// when two closers find it, and a capture of a process still alive is left alone.
/// </summary>
public sealed class CaptureCrashSalvageTests : IDisposable
{
    private const int Frames = 6;
    // no process has this id (process ids are multiples of 4 on Windows and far below this elsewhere)
    private const int DeadPid = 0x3FFFFFF1;
    private const string FatalLine = "[native crash reporter] FATAL native exception 0xC0000005 at test.dll+0x1234 in thread 'Main'";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-capturesalvage-" + Guid.NewGuid().ToString("N"));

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

    private string Root => Path.Combine(_dir, "captures");

    private static readonly CapturePrivacy s_noPersonalData = new(null, null, null, null);

    /// <summary>A capture folder and its control file as a process that died while recording left them.</summary>
    private string OpenCapture(string name, int pid)
    {
        string folder = Path.Combine(Root, name);
        Directory.CreateDirectory(folder);
        byte[] frames = CaptureCrashReportTests.FramesBytes(Frames + 1);
        int seventh = CaptureCrashReportTests.FramesBytes(Frames).Length;
        File.WriteAllBytes(Path.Combine(folder, "frames.vsfr"), frames[..(seventh + 5)]);
        File.WriteAllBytes(Path.Combine(folder, "gpu" + GpuDumpFormat.Extension), CaptureCrashReportTests.DumpBytesCutInsideAChunk(Frames));
        File.WriteAllText(Path.Combine(folder, "input.tsv"), InputEvent.Header + "\n" + new InputEvent("mark", 1, 0, 0, "start test") + "\n");

        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, name + ".log");
        File.WriteAllText(log, "before the recording\n");
        long offset = new FileInfo(log).Length;
        File.AppendAllText(log, "[capture] recording\nframe line\n" + FatalLine + "\n");
        var record = new OpenCaptureRecord(pid, null, folder, log, offset, DateTime.UtcNow, "TEST00000", "F8", CaptureCrashSafety.FlushIntervalMs);
        CaptureCrashSafety.WriteControl(record);
        return folder;
    }

    /// <summary>
    /// The launcher saw the game process end with a crash while it recorded: the folder gets log.txt from the start of
    /// the recording, crash.txt (exit code, the crash reporter's line, where), session.txt and report.txt that say the
    /// capture was salvaged, with the complete frames, and the zip; no control file is left. Before (no salvage) the
    /// folder kept only the cut files.
    /// </summary>
    [Fact]
    public void TheLauncherClosesTheCaptureOfAProcessThatCrashed()
    {
        string folder = OpenCapture("TEST00000_crash_tudo", DeadPid);
        int code = OperatingSystem.IsWindows() ? unchecked((int)0xC0000005) : 139;

        CaptureCrashSalvage.Claimed? claimed = CaptureCrashSalvage.SalvageProcess(Root, DeadPid, code, "the launcher", s_noPersonalData);

        Assert.NotNull(claimed);
        Assert.Empty(claimed.Notes);
        string log = File.ReadAllText(Path.Combine(folder, "log.txt"));
        Assert.StartsWith("[capture] recording", log);
        Assert.DoesNotContain("before the recording", log);
        string crash = File.ReadAllText(Path.Combine(folder, "crash.txt"));
        Assert.Contains("exit: exit code " + NativeCrashRecord.DescribeExitCode(code, NativeCrashRecord.HostOs, setContextDenied: false), crash);
        Assert.Contains("reason: native exception 0xC0000005 at test.dll+0x1234", crash);
        Assert.Contains("where: test.dll+0x1234", crash);
        string session = File.ReadAllText(Path.Combine(folder, "session.txt"));
        Assert.Contains("salvaged after a crash", session);
        Assert.Contains($"frames: {Frames} presented", session);
        string report = File.ReadAllText(Path.Combine(folder, "report.txt"));
        Assert.Contains("Crash (salvaged after a crash", report);
        Assert.Contains($"frames: {Frames} presented", report);
        Assert.Contains($"GPU dump: {Frames} frames", report);
        Assert.True(File.Exists(folder + ".zip"), "no zip");
        Assert.Equal(folder + ".zip", claimed.Zip);
        Assert.Empty(Directory.GetFiles(Root, "*" + CaptureCrashSafety.ControlSuffix));
        Assert.Empty(Directory.GetFiles(Root, "*" + CaptureCrashSalvage.ClaimSuffix));
    }

    /// <summary>Two closers (the launcher and a new game process) find the same capture: it is closed once.</summary>
    [Fact]
    public void ACaptureIsSalvagedOnce()
    {
        OpenCapture("TEST00000_twice_tudo", DeadPid);

        Assert.NotNull(CaptureCrashSalvage.SalvageProcess(Root, DeadPid, 1, "the launcher", s_noPersonalData, zip: false));
        Assert.Null(CaptureCrashSalvage.SalvageProcess(Root, DeadPid, 1, "the launcher", s_noPersonalData, zip: false));
        Assert.Empty(CaptureCrashSalvage.SalvageOrphans(Root, "the next start", s_noPersonalData, zip: false));
    }

    /// <summary>
    /// The neighbours that cannot change: a process that ended without a capture open (none, or another process'),
    /// and a capture of a process still alive at the next start, are left as they are.
    /// </summary>
    [Fact]
    public void ACaptureOfAnotherOrALiveProcessIsLeftAlone()
    {
        string other = OpenCapture("TEST00000_other_tudo", DeadPid);
        string live = OpenCapture("TEST00000_live_tudo", Environment.ProcessId);

        Assert.Null(CaptureCrashSalvage.SalvageProcess(Root, DeadPid - 2, 1, "the launcher", s_noPersonalData, zip: false));
        Assert.False(File.Exists(Path.Combine(other, "crash.txt")));
        Assert.True(File.Exists(CaptureCrashSafety.ControlPath(other)));

        List<CaptureCrashSalvage.Claimed> closed = CaptureCrashSalvage.SalvageOrphans(Root, "the next start", s_noPersonalData, zip: false);

        CaptureCrashSalvage.Claimed only = Assert.Single(closed);
        Assert.Equal(other, only.Folder);
        Assert.Contains("exit: exit code unknown", File.ReadAllText(Path.Combine(other, "crash.txt")));
        Assert.False(File.Exists(Path.Combine(live, "crash.txt")));
        Assert.True(File.Exists(CaptureCrashSafety.ControlPath(live)));
    }

    /// <summary>
    /// The launcher, once the game process ended: it closes the capture that process left open and its log says where
    /// the recording went; a process that left none gives no line (the neighbour: a game closed in order, or one that
    /// was not recording). Before, the launcher left the capture open: a folder with only the cut files.
    /// </summary>
    [Fact]
    public void TheLauncherSaysWhereTheCaptureOfItsCrashedGameWent()
    {
        string folder = OpenCapture("TEST00000_launcher_tudo", DeadPid);

        Assert.Null(VitaSharp.Desktop.Launcher.MainWindow.SalvageCaptureOf(Root, DeadPid - 2, 1));
        string? line = VitaSharp.Desktop.Launcher.MainWindow.SalvageCaptureOf(Root, DeadPid, 1);

        Assert.Equal(VitaSharp.Desktop.Launcher.Ui.Strings.CaptureSalvaged(folder + ".zip"), line);
        Assert.True(File.Exists(Path.Combine(folder, "crash.txt")), "no crash.txt");
        Assert.True(File.Exists(Path.Combine(folder, "report.txt")), "no report.txt");
        Assert.True(File.Exists(folder + ".zip"), "no zip");
        Assert.Empty(Directory.GetFiles(Root, "*" + CaptureCrashSafety.ControlSuffix));
    }

    /// <summary>
    /// The libretro core, at the next game it loads: the frontend was the process that died with the core inside it, so
    /// nothing closed the recording before; the core closes every capture a dead process left open in its captures
    /// folder and leaves a live one. Before, the recording stayed open.
    /// </summary>
    [Fact]
    public void TheLibretroCoreClosesTheCapturesOfADeadFrontendAtTheNextLoad()
    {
        string dead = OpenCapture("TEST00000_core_tudo", DeadPid);
        string live = OpenCapture("TEST00000_corelive_tudo", Environment.ProcessId);

        Assert.Equal(1, VitaSharp.Libretro.CoreCapture.SalvageDeadCaptures(Root));

        Assert.Contains("Crash (salvaged after a crash", File.ReadAllText(Path.Combine(dead, "report.txt")));
        Assert.True(File.Exists(dead + ".zip"), "no zip");
        Assert.False(File.Exists(CaptureCrashSafety.ControlPath(dead)));
        Assert.False(File.Exists(Path.Combine(live, "crash.txt")));
        Assert.True(File.Exists(CaptureCrashSafety.ControlPath(live)));
    }
}
