using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host.Mtp;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The firmware's own Content Manager against the scripted PC, on 127.0.0.1 only: the shell with libmtp and NPXS10026
/// run in a child process without a window, on a copy of the firmware of <see cref="EnvVars.TestInstalledData"/>, and
/// the steps (search, pair, list, copy the test game with its save to the PC and back; or make a system backup, delete
/// it and restore it) are walked by the text on the screen. Only for a person to run (build/content-manager-run.sh / .ps1): it needs the firmware, the test game's
/// package and port 9309, and prints after each step the first refused call or function with no implementation.
/// </summary>
[Collection("guest")]
public sealed partial class ContentManagerRealRun
{
    private const int SearchPort = 9309, ConsolePort = 999;
    private const string TestGame = "VSTEST001", TestGameTitle = "VitaSharp Test", ContentManager = "NPXS10026";

    /// <summary>Everything, the preparation included, ends in this time.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(9.5);

    /// <summary>Functions a backup or the promoter may call whose answer is a fixed one today: they are traced, as they
    /// say nothing in the log by themselves.</summary>
    private static readonly string[] s_fixedAnswers =
    [
        "_sceNpDrmPackageCheck", "_sceNpDrmPackageDecrypt", "_sceNpDrmPackageTransform", "_sceNpDrmCheckActData", "_sceNpDrmCheckDrmReset",
        "_sceNpDrmPresetRifProvisionalFlag", "_vshSblSsEncryptWithPortability", "_vshNpDrmEbootSigConvert", "_vshNpDrmPspEbootSigGen",
        "sceAppMgrInstallDirMount", "sceAppMgrAcidDirSet", "_vshAppMgrLocalBackupVerifyOfflineHeader", "_vshSblSsGenerateAppKey",
    ];

    /// <summary>The calls that end an application, also in the log: a backup begins by ending the other ones.</summary>
    private static readonly string[] s_endingCalls =
    [
        "sceAppMgrDestroyOtherApp", "sceAppMgrDestroyOtherAppByPidForShell", "sceAppMgrDestroyOtherAppByAppIdForShell", "sceAppMgrDestroyAppByName", "sceAppMgrQuitApp",
    ];

    private readonly List<string> _log = [];
    private readonly HashSet<ushort> _answered = [];
    private readonly StringBuilder _report = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ContentManagerScreens _way = new(ScriptedContentManagerPc.PcName, TestGameTitle, ScriptedContentManagerPc.PairingCode);
    private int _readLines;

    [GeneratedRegex(@"Unimplemented HLE function|\[Error\]|\[MTP [^\]]*\].*(failed|err\])|failed 0x8|answered (?!200|210)\d+|refused port|crashed in thread")]
    private static partial Regex Refusal();

    /// <summary>The test game goes to the PC and comes back over itself. A file of its save is deleted in between: the console
    /// has to write it again as it was, and not only to receive it.</summary>
    [ContentManagerRunFact]
    [Trait("Category", "Slow")]
    public Task TheContentManagerCopiesTheTestGameWithItsSaveBothWays() => RunAsync((run, pc) =>
    {
        string applications = Path.Combine(run.PcFolder, "APP", TestGame), save = SaveOfTheTestGame(run.Data);
        if (!Directory.Exists(save))
        {
            return false;
        }

        SortedDictionary<string, string> saved = ContentManagerStorage.Tree(save);
        bool ready = Connected(run, pc)
            && run.Step("copy to the PC", () => Answered(MtpInitiator.EventExport), ContentManagerGoal.CopyToThePc)
            && Forget(MtpInitiator.EventList, MtpInitiator.EventCount)
            && run.Step("list", () => Answered(MtpInitiator.EventList) || Answered(MtpInitiator.EventCount), ContentManagerGoal.CopyToTheConsole)
            && LoseTheLargestFile(save)
            && run.Step("copy to the console", () => IsAsBefore(save, saved), ContentManagerGoal.CopyToTheConsole);
        Say($"files on the PC: {(Directory.Exists(applications) ? ContentManagerStorage.Tree(applications).Count : 0)}");
        return ready;
    });

    /// <summary>The Backup Utility: a backup is made, deleted by the console, put back in the PC's folder by this test and
    /// restored. Before that, a file of the test game's save is deleted from the copied data: the restoration has to bring
    /// it back as it was. Two files made after the backup, which it does not have, stay as they are: the memory card is not
    /// formatted first as on a PS Vita (docs/notes/system-apps.md). A console restarts after it and the emulator restarts the System the same way, so the request, or the text of
    /// the end, ends the step and the session.</summary>
    [ContentManagerRunFact]
    [Trait("Category", "Slow")]
    public Task TheContentManagerBacksUpTheConsoleDeletesTheBackupAndRestoresIt() => RunAsync((run, pc) =>
    {
        string backups = Path.Combine(run.PcFolder, "SYSTEM"), aside = Path.Combine(Path.GetDirectoryName(run.PcFolder)!, "backup-aside");
        string save = SaveOfTheTestGame(run.Data);
        if (!Directory.Exists(save))
        {
            return false;
        }

        if (!Connected(run, pc) || !run.Step("back up", () => WholeBackup(backups) != null, ContentManagerGoal.BackUp))
        {
            return false;
        }

        string backup = WholeBackup(backups)!;
        SortedDictionary<string, string> saved = ContentManagerStorage.Tree(save);
        Say($"files of the backup: {string.Join(", ", Directory.GetFiles(backup).Select(file => $"{Path.GetExtension(file)} {new FileInfo(file).Length}").Order(StringComparer.Ordinal))}");
        CopyFolder(backup, Path.Combine(aside, Path.GetFileName(backup)));
        if (!run.Step("list the backup", () => _way.BackupListed, ContentManagerGoal.RestoreBackup)
            || !run.Step("delete the backup", () => !Directory.Exists(backup), ContentManagerGoal.DeleteBackup))
        {
            return false;
        }

        CopyFolder(aside, backups);
        LoseTheLargestFile(save);
        Dictionary<string, byte[]> notInTheBackup = WriteFilesTheBackupDoesNotHave(run.Data, save);
        bool restored = run.Step("restore", () => _way.Restored || LogContains("ColdReset"), ContentManagerGoal.RestoreBackup);
        SortedDictionary<string, string> after = ContentManagerStorage.Tree(save);
        after.Remove(KeptInTheSave);
        bool same = saved.SequenceEqual(after);
        Say($"the save after the restoration: {(same ? "as it was" : "NOT as it was")}");
        bool kept = KeptAsTheyWere(notInTheBackup);
        Say($"the files the backup does not have: {(kept ? "still there, as they were" : "NOT as they were")}");
        return restored && same && kept;
    });

    /// <summary>The name, in the test game's save, of a file made after the backup.</summary>
    private const string KeptInTheSave = "made-after-the-backup.bin";

    /// <summary>Files the user has and the backup does not, made after it: one in a folder the backup has (the test game's
    /// save) and one in a folder it does not. A PS Vita formats its memory card before a restoration; VitaSharp never
    /// deletes what the user has, so both have to stay as they are. Their paths and contents.</summary>
    private static Dictionary<string, byte[]> WriteFilesTheBackupDoesNotHave(string data, string save)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [Path.Combine(save, KeptInTheSave)] = Encoding.ASCII.GetBytes("a file made after the backup, in the save"),
            [Path.Combine(data, "fs", "ux0", "data", "made-after-the-backup", "kept.bin")] = Encoding.ASCII.GetBytes("a file made after the backup, in a new folder"),
        };
        foreach ((string path, byte[] content) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, content);
        }

        return files;
    }

    /// <summary>Whether each file is still there with the same bytes.</summary>
    private static bool KeptAsTheyWere(Dictionary<string, byte[]> files) =>
        files.All(file => File.Exists(file.Key) && File.ReadAllBytes(file.Key).AsSpan().SequenceEqual(file.Value));

    private static bool LoseTheLargestFile(string folder)
    {
        string? lost = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).MaxBy(file => new FileInfo(file).Length);
        if (lost == null)
        {
            return false;
        }

        File.Delete(lost);
        return true;
    }

    /// <summary>Whether the folder is the saved one again; false while the console still writes in it.</summary>
    private static bool IsAsBefore(string folder, SortedDictionary<string, string> saved)
    {
        try
        {
            return Directory.Exists(folder) && saved.SequenceEqual(ContentManagerStorage.Tree(folder));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A backup with all its files, or null: it has the name "tmp" until the last one is written.</summary>
    private static string? WholeBackup(string backups) => !Directory.Exists(backups)
        ? null
        : Directory.GetDirectories(backups).FirstOrDefault(folder => Path.GetFileName(folder) != "tmp"
            && new[] { "*.psvimg", "*.psvmd", "*.psvinf" }.All(kind => Directory.GetFiles(folder, kind).Any(file => new FileInfo(file).Length > 0)));

    private static string SaveOfTheTestGame(string data) => Path.Combine(data, "fs", "ux0", "user", "00", "savedata", TestGame);

    private bool Connected(RunFolders run, ScriptedContentManagerPc pc) => run.Step("open", () => _way.IsOpen, ContentManagerGoal.Open)
        && run.Step("search", () => _way.PcChosen && pc.Saw("SRCH3"), ContentManagerGoal.Connect)
        && run.Step("pair", () => pc.Saw("CONNECT"), ContentManagerGoal.Connect)
        && run.Step("connect", () => Answered(MtpInitiator.SendHostStatus), ContentManagerGoal.Connect);

    /// <summary>The run's copied data, the PC's folder and what walks a step.</summary>
    private sealed record RunFolders(string Data, string PcFolder, Func<string, Func<bool>, ContentManagerGoal, bool> Step);

    private async Task RunAsync(Func<RunFolders, ScriptedContentManagerPc, bool> steps)
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable(EnvVars.TestContentManagerRun)!);
        string data = Path.Combine(output, "data"), pcFolder = Path.Combine(output, "pc"), shots = Path.Combine(output, "shots");
        string navigation = Path.Combine(output, "steps.nav"), logFile = Path.Combine(output, "vitasharp.log");
        Assert.False(Directory.Exists(data), $"{data} exists: give a new output folder");
        RequireFreePorts();
        Directory.CreateDirectory(pcFolder);
        Directory.CreateDirectory(shots);
        await File.WriteAllTextAsync(navigation, "wait 300\n");
        Prepare(data);

        using var pc = new ScriptedContentManagerPc(SearchPort);
        var pcSide = Task.Run(() => ServeAsync(pc, pcFolder));
        using Process console = StartConsole(data, navigation, shots, logFile);
        try
        {
            bool ready = steps(new RunFolders(data, pcFolder, Step), pc);
            if (pcSide.IsFaulted)
            {
                Say($"the PC's side ended: {pcSide.Exception!.GetBaseException().Message}");
            }

            Assert.True(ready, $"a step was not reached (its last screen is in {shots}):\n{_report}");
        }
        finally
        {
            Say($"the console connected {_connections} time(s)"); // more than one: it left the PC on its own and came back
            pc.Vanish();
            await File.AppendAllTextAsync(navigation, "quit\n");
            if (!console.WaitForExit(15_000))
            {
                console.Kill(true); // only what this test started
                console.WaitForExit(15_000);
            }

            await File.WriteAllTextAsync(Path.Combine(output, "report.txt"), _report.ToString());
        }

        bool Step(string name, Func<bool> reached, ContentManagerGoal goal) => Walk(name, reached, goal, () => pc.Saw("SRCH3"), console, navigation, shots);
    }

    /// <summary>A copy of the firmware (never the games or the saves of the folder it comes from), the test game
    /// installed and run once so it has a save, and the console set up in English.</summary>
    private void Prepare(string data)
    {
        string fs = TestDataIsolation.InstalledFsRoot!;
        foreach (string device in new[] { "os0", "vs0", "sa0", "pd0" })
        {
            if (Directory.Exists(Path.Combine(fs, device)))
            {
                CopyFolder(Path.Combine(fs, device), Path.Combine(data, "fs", device));
            }
        }

        string state = Path.Combine(data, "fs", "ux0", "data", "VSTEST");
        Directory.CreateDirectory(state);
        File.WriteAllText(Path.Combine(state, "exit_after_run"), "");
        File.WriteAllText(Path.Combine(state, "only_areas"), "files");
        Run(data, 60, "registry", "/CONFIG/SYSTEM/initialize=1", "/CONFIG/SYSTEM/language=1");
        Run(data, 60, "install", Environment.GetEnvironmentVariable(EnvVars.TestGameVpk)!);
        Run(data, 100, "run", TestGame, "--headless", "--vulkan", "--seconds=80", "--dialogs=auto");
        string save = SaveOfTheTestGame(data);
        Say($"prepared in {_clock.Elapsed.TotalSeconds:0} s; the test game {(Directory.Exists(save) ? "has a save" : "HAS NO SAVE (a copy has only the application, and a backup's run ends here)")}");
    }

    private static void Run(string data, int seconds, params string[] arguments)
    {
        DesktopProcess.Result result = DesktopProcess.Run(data, arguments, seconds * 1000, softwareVulkan: false);
        Assert.True(result.ExitCode == 0, $"{arguments[0]} ended with code {result.ExitCode}:\n{result.Output}");
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string folder in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
        }

        foreach (string file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
        }
    }

    /// <summary>A PC program of the user (QCMA) holds the same port: it is left alone, and this run does not start.</summary>
    private static void RequireFreePorts()
    {
        var ports = IPGlobalProperties.GetIPGlobalProperties();
        IPEndPoint[] connections = ports.GetActiveTcpListeners();
        Assert.False(connections.Concat(ports.GetActiveUdpListeners()).Any(listener => listener.Port == SearchPort),
            $"port {SearchPort} is in use (QCMA or another Content Manager program is open): close it and run again");
        Assert.False(connections.Any(listener => listener.Port == ConsolePort), $"port {ConsolePort} is in use: the console needs it");
    }

    private Process StartConsole(string data, string navigation, string shots, string logFile)
    {
        string[] arguments =
        [
            "run", ContentManager, "--headless", "--vulkan", $"--seconds={(int)Math.Max(60, (s_limit - _clock.Elapsed).TotalSeconds)}", "--net=real", "--net-allow=localhost",
            "--psn=on", $"--nav={navigation}", "--nav-live", $"--nav-out={shots}", $"--log={logFile}", $"--ime-text={ScriptedContentManagerPc.PairingCode}",
            $"--trace-hle-only={string.Join('+', [.. s_fixedAnswers, .. s_endingCalls])}",
        ];
        Process process = new() { StartInfo = DesktopProcess.StartInfo(data, arguments) };
        process.OutputDataReceived += (_, line) => Note(line.Data);
        process.ErrorDataReceived += (_, line) => Note(line.Data);
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;

        void Note(string? line)
        {
            if (line != null)
            {
                lock (_log)
                {
                    _log.Add(line);
                }
            }
        }
    }

    private int _connections;

    /// <summary>The PC's side: as QCMA, it serves one connection after the other, until the run ends.</summary>
    private async Task ServeAsync(ScriptedContentManagerPc pc, string folder)
    {
        while (true)
        {
            await pc.ConnectBackAsync(s_limit);
            Interlocked.Increment(ref _connections);
            try
            {
                await ServeConnectionAsync(pc, folder);
            }
            catch (Exception e) when (e is IOException or ChannelClosedException)
            {
                // the console closed the connection: it may choose the PC again
            }
        }
    }

    /// <summary>One connection: the session and then the console's requests.</summary>
    private async Task ServeConnectionAsync(ScriptedContentManagerPc pc, string folder)
    {
        string computer = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<initiatorInfo platformType=\"PC\" platformSubtype=\"Unknown\" osVersion=\"0.0\" version=\"1.0\" "
            + $"protocolVersion=\"01900010\" name=\"{ScriptedContentManagerPc.PcName}\" applicationType=\"5\" />\n";
        await pc.Initiator.StartSessionAsync(WithLength(computer), WithLength("<?xml version=\"1.0\" encoding=\"UTF-8\"?><capabilityInfo version=\"1.0\"></capabilityInfo>"));
        NoteAnswer(MtpInitiator.SendHostStatus);
        await new ContentManagerAttendant(pc.Initiator, new ContentManagerLibrary(folder)) { Answered = NoteAnswer }.ServeAsync(int.MaxValue);
    }

    private static byte[] WithLength(string text)
    {
        byte[] content = Encoding.UTF8.GetBytes(text + '\0');
        return [.. BitConverter.GetBytes(content.Length), .. content];
    }

    private void NoteAnswer(ushort request)
    {
        lock (_answered)
        {
            _answered.Add(request);
        }
    }

    private bool Answered(ushort request)
    {
        lock (_answered)
        {
            return _answered.Contains(request);
        }
    }

    /// <summary>The requests answered before a step are no proof of it.</summary>
    private bool Forget(params ushort[] requests)
    {
        lock (_answered)
        {
            _answered.ExceptWith(requests);
        }

        return true;
    }

    private IReadOnlyList<ScreenTextLine> _screen = [];
    private int _shots;

    /// <summary>Goes through the screens until the step is reached, at most 100 s (180 s for the start, for a code
    /// typed twice and for a whole backup). It ends before that when the
    /// application says that it cannot go on.</summary>
    private bool Walk(string name, Func<bool> reached, ContentManagerGoal goal, Func<bool> searched, Process console, string navigation, string shots)
    {
        TimeSpan end = _clock.Elapsed + TimeSpan.FromSeconds(name is "open" or "search" or "back up" or "restore" ? 180 : 100);
        ContentManagerMove move = new("no screen", []);
        bool done = false;
        while (!(done = reached()) && _clock.Elapsed < end && _clock.Elapsed < s_limit && !console.HasExited && !move.Failure)
        {
            if (!Look(navigation, shots, console))
            {
                break;
            }

            move = _way.Next(_screen, goal, searched());
            if (reached())
            {
                continue;
            }

            File.AppendAllText(navigation, $"log {_shots:000}: {move.Screen}\n");
            foreach (string command in move.Commands)
            {
                Send(navigation, command);
            }

            if (move.Commands.Count == 0)
            {
                File.AppendAllText(navigation, "wait 60\n");
            }
        }

        Say($"STEP {name}: {(done ? "reached" : console.HasExited ? "the emulator ended" : "NOT reached")} at {_clock.Elapsed.TotalSeconds:0} s");
        Say("  first refused: " + (FirstRefusal() ?? "none"));
        if (!done)
        {
            Say($"  last screen ({_shots:000}.png), taken as \"{move.Screen}\": " + string.Join(" | ", _screen.Select(line => line.Text)));
        }

        return done;
    }

    /// <summary>The first line of the log, since the last step, that tells a refused call, a function with no
    /// implementation or one of the functions with a fixed answer.</summary>
    private string? FirstRefusal()
    {
        lock (_log)
        {
            int first = _readLines;
            _readLines = _log.Count;
            return _log.Skip(first).FirstOrDefault(line => Refusal().IsMatch(line) || s_fixedAnswers.Any(line.Contains));
        }
    }

    /// <summary>A new picture of the screen and its text; false when the emulator gave none.</summary>
    private bool Look(string navigation, string shots, Process console)
    {
        string name = (++_shots).ToString("000", CultureInfo.InvariantCulture);
        string picture = Path.Combine(shots, name + ".png");
        File.AppendAllText(navigation, $"shot {name}\nlog taken {name}\n");
        string taken = $"log taken {name}";
        TimeSpan end = _clock.Elapsed + TimeSpan.FromSeconds(45);
        while (!LogHas(taken))
        {
            if (_clock.Elapsed > end || console.HasExited)
            {
                return false;
            }

            Thread.Sleep(100);
        }

        if (!File.Exists(picture))
        {
            return false;
        }

        (byte[] pixels, int width, int height, _) = ScreenText.LoadFrame(picture);
        ScreenTextResult text = ScreenText.Recognize(pixels, width, height, "en");
        Assert.True(text.Ok, $"the text of the screen cannot be read: {text.Unavailable}");
        _screen = text.Lines;
        return true;
    }

    private bool LogHas(string text)
    {
        lock (_log)
        {
            return _log.FindLastIndex(line => line.EndsWith(text, StringComparison.Ordinal)) >= 0;
        }
    }

    private bool LogContains(string text)
    {
        lock (_log)
        {
            return _log.Any(line => line.Contains(text, StringComparison.Ordinal));
        }
    }

    private static void Send(string navigation, string command) => File.AppendAllText(navigation, command + "\nwait 90\n");

    private void Say(string line)
    {
        _report.AppendLine(line);
        Console.WriteLine(line);
    }
}

/// <summary>[Fact] of the Content Manager's real run: skipped unless a person asked for it (an output folder in
/// VITASHARP_TEST_CONTENT_MANAGER_RUN) and gave the firmware and the test game.</summary>
public sealed class ContentManagerRunFactAttribute : FactAttribute
{
    public ContentManagerRunFactAttribute()
    {
        string? package = Environment.GetEnvironmentVariable(EnvVars.TestGameVpk);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVars.TestContentManagerRun)))
        {
            Skip = "only on request (build/content-manager-run.sh or .ps1)";
        }
        else if (TestDataIsolation.InstalledFsRoot is not { } fs || !Directory.Exists(Path.Combine(fs, "vs0")))
        {
            Skip = $"no firmware: set {EnvVars.TestInstalledData} to a VitaSharp data folder with it installed";
        }
        else if (string.IsNullOrEmpty(package) || !File.Exists(package))
        {
            Skip = $"no test game: set {EnvVars.TestGameVpk} to VitaSharpTest.vpk";
        }
    }
}
