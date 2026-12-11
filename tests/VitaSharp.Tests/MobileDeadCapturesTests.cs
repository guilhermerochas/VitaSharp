using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Capture;

namespace VitaSharp.Tests;

/// <summary>
/// The Android game start closes the "Gravar tudo" capture a dead game process left open (DeadCaptures, called by
/// EmulationSession before its session log): the folder gets log.txt, crash.txt, session.txt, report.txt and the zip.
/// Before, the phone never closed it (only the cut files stayed). The neighbours that cannot change: a capture of this
/// (live) process is left alone, a folder that cannot be read starts the game as before, and the session log says how
/// many captures the start collected.
/// </summary>
public sealed class MobileDeadCapturesTests : IDisposable
{
    // no process has this id (process ids are multiples of 4 on Windows and far below this elsewhere)
    private const int DeadPid = 0x3FFFFFF1;

    private static readonly CapturePrivacy s_noPersonalData = new(null, null, null, null);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-mobiledeadcaptures-" + Guid.NewGuid().ToString("N"));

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

    /// <summary>A capture folder and its control file as a game process that died while recording left them.</summary>
    private string OpenCapture(string name, int pid)
    {
        string folder = Path.Combine(Root, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "input.tsv"), InputEvent.Header + "\n" + new InputEvent("mark", 1, 0, 0, "start test") + "\n");
        string logs = Path.Combine(_dir, "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, name + ".log");
        File.WriteAllText(log, "before the recording\n");
        long offset = new FileInfo(log).Length;
        File.AppendAllText(log, "[capture] recording\nframe line\n");
        var record = new OpenCaptureRecord(pid, null, folder, log, offset, DateTime.UtcNow, "TEST00000", "F8", CaptureCrashSafety.FlushIntervalMs);
        CaptureCrashSafety.WriteControl(record);
        return folder;
    }

    /// <summary>
    /// The phone died while recording; the next game start closes the capture: log.txt from the start of the recording,
    /// crash.txt, session.txt and report.txt that say it was salvaged, the zip, and no control file left.
    /// </summary>
    [Fact]
    public void TheNextGameStartClosesTheCaptureOfADeadGame()
    {
        string folder = OpenCapture("TEST00000_phone_tudo", DeadPid);

        List<CaptureCrashSalvage.Claimed> collected = DeadCaptures.Collect(Root);
        DeadCaptures.Finish(collected, s_noPersonalData);

        CaptureCrashSalvage.Claimed claimed = Assert.Single(collected);
        Assert.Equal(folder, claimed.Folder);
        Assert.StartsWith("[capture] recording", File.ReadAllText(Path.Combine(folder, "log.txt")));
        string crash = File.ReadAllText(Path.Combine(folder, CaptureCrashSalvage.CrashFile));
        Assert.Contains(CaptureCrashSalvage.SalvagedWords + " by " + DeadCaptures.Closer, crash);
        Assert.Contains(CaptureCrashSalvage.SalvagedWords, File.ReadAllText(Path.Combine(folder, "session.txt")));
        Assert.Contains(CaptureCrashSalvage.SalvagedWords, File.ReadAllText(Path.Combine(folder, "report.txt")));
        Assert.True(File.Exists(folder + ".zip"), "no zip");
        Assert.Empty(Directory.GetFiles(Root, "*" + CaptureCrashSafety.ControlSuffix));
        Assert.Empty(Directory.GetFiles(Root, "*" + CaptureCrashSalvage.ClaimSuffix));
    }

    /// <summary>A capture this process is recording (alive) is never touched by the start.</summary>
    [Fact]
    public void ACaptureOfThisLiveProcessIsLeftAlone()
    {
        string dead = OpenCapture("TEST00000_dead_tudo", DeadPid);
        string live = OpenCapture("TEST00000_live_tudo", Environment.ProcessId);

        List<CaptureCrashSalvage.Claimed> collected = DeadCaptures.Collect(Root);
        DeadCaptures.Finish(collected, s_noPersonalData, zip: false);

        Assert.Equal(dead, Assert.Single(collected).Folder);
        Assert.False(File.Exists(Path.Combine(live, CaptureCrashSalvage.CrashFile)));
        Assert.True(File.Exists(CaptureCrashSafety.ControlPath(live)));
        Assert.False(File.Exists(live + ".zip"));
    }

    /// <summary>No captures folder yet (first start) or none open: nothing collected, the game starts as before.</summary>
    [Fact]
    public void NoFolderOrNoOpenCaptureCollectsNothing()
    {
        Assert.Empty(DeadCaptures.Collect(Path.Combine(_dir, "missing")));
        Directory.CreateDirectory(Path.Combine(Root, "TEST00000_closed_tudo"));
        Assert.Empty(DeadCaptures.Collect(Root));
    }

    /// <summary>The F8's own trace: the session log says how many dead captures the start collected, 0 included.</summary>
    [Fact]
    public void TheSessionLogSaysHowManyCapturesWereCollected()
    {
        Assert.Equal("[capture] dead captures collected: 0", DeadCaptures.Summary(0));
        Assert.Equal("[capture] dead captures collected: 2", DeadCaptures.Summary(2));
    }
}
