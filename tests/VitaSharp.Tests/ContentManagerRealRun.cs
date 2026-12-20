using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.RegularExpressions;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Host.Mtp;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The firmware's own Content Manager against the scripted PC, on 127.0.0.1 only: the shell with libmtp and NPXS10026
/// run in a child process without a window, on a copy of the firmware of <see cref="EnvVars.TestInstalledData"/>, and
/// the steps (search, pair, list, copy the test game with its save to the PC and back) are walked by the text on the
/// screen. Only for a person to run (build/content-manager-run.sh / .ps1): it needs the firmware, the test game's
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

    private readonly List<string> _log = [];
    private readonly HashSet<ushort> _answered = [];
    private readonly StringBuilder _report = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private int _readLines;

    [GeneratedRegex(@"Unimplemented HLE function|\[Error\]|\[MTP [^\]]*\].*(failed|err\])|failed 0x8|answered (?!200|210)\d+|refused port|crashed in thread")]
    private static partial Regex Refusal();

    /// <summary>A text to touch when it is on the screen.</summary>
    /// <param name="Text">The text to look for on the screen.</param>
    /// <param name="Whole">Whether the line must be only this text.</param>
    /// <param name="At">Where to touch instead of on the text, as parts of the screen.</param>
    private sealed record Touch(string Text, bool Whole = false, (double X, double Y)? At = null);

    /// <summary>The PC's button on the page of the devices: its small label is not always read, and a press of the
    /// cross there takes the PS3.</summary>
    private static readonly Touch s_pcOfTheDevices = new("Select the device to connect", At: (0.823, 0.68));

    [ContentManagerRunFact]
    [Trait("Category", "Slow")]
    public async Task TheContentManagerCopiesTheTestGameWithItsSaveBothWays()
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
            string applications = Path.Combine(pcFolder, "APP", TestGame);
            bool ready = Step("open", () => ScreenHas("Copy Content"), [new Touch("Start", true), new Touch("Continue", true)])
                && Step("search", () => pc.Saw("SRCH3"), [new Touch("Copy Content"), new Touch("PC", true), new Touch("Wi-Fi"), new Touch("Cancel", true), s_pcOfTheDevices])
                && Step("pair", () => pc.Saw("CONNECT"),
                    [new Touch(ScriptedContentManagerPc.PcName), new Touch("Add Device"), new Touch("Register"), new Touch("Next", true), new Touch("OK", true)],
                    () => pc.Saw("SHOWPIN") && !pc.Saw("REGISTER"))
                && Step("connect", () => Answered(MtpInitiator.SendHostStatus), [new Touch("OK", true)])
                && Step("copy to the PC", () => Answered(MtpInitiator.EventExport),
                    [new Touch(TestGameTitle), new Touch("Applications"), new Touch("PS Vita System"), new Touch("Copy", true), new Touch("OK", true)])
                && Step("list", () => Answered(MtpInitiator.EventList) || Answered(MtpInitiator.EventCount),
                    [new Touch("OK", true), new Touch("PC ->"), new Touch("PC to"), new Touch("Applications")], back: true)
                && Step("copy to the console", () => Answered(MtpInitiator.EventImport),
                    [new Touch(TestGameTitle), new Touch("Applications"), new Touch("PS Vita", true), new Touch("Copy", true), new Touch("OK", true)]);
            Say($"files on the PC: {(Directory.Exists(applications) ? ContentManagerStorage.Tree(applications).Count : 0)}");
            if (pcSide.IsFaulted)
            {
                Say($"the PC's side ended: {pcSide.Exception!.GetBaseException().Message}");
            }

            Assert.True(ready, $"a step was not reached (its last screen is in {shots}):\n{_report}");
        }
        finally
        {
            pc.Vanish();
            await File.AppendAllTextAsync(navigation, "quit\n");
            if (!console.WaitForExit(15_000))
            {
                console.Kill(true); // only what this test started
                console.WaitForExit(15_000);
            }

            await File.WriteAllTextAsync(Path.Combine(output, "report.txt"), _report.ToString());
        }

        bool Step(string name, Func<bool> reached, Touch[] touches, Func<bool>? typeTheCode = null, bool back = false) =>
            Walk(name, reached, touches, typeTheCode, back, console, navigation, shots);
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
        string save = Path.Combine(data, "fs", "ux0", "user", "00", "savedata", TestGame);
        Say($"prepared in {_clock.Elapsed.TotalSeconds:0} s; the test game {(Directory.Exists(save) ? "has a save" : "HAS NO SAVE (the copy has only the application)")}");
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
            $"--trace-hle-only={string.Join('+', s_fixedAnswers)}",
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

    /// <summary>The PC's side: the pairing's connection back, the session and then the console's requests.</summary>
    private async Task ServeAsync(ScriptedContentManagerPc pc, string folder)
    {
        await pc.ConnectBackAsync(s_limit);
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

    private IReadOnlyList<ScreenTextLine> _screen = [];
    private int _shots;

    private bool ScreenHas(string text) => _screen.Any(line => line.Text.Contains(text, StringComparison.OrdinalIgnoreCase));

    /// <summary>Touches what the step knows on the screen until the step is reached, at most 100 s.</summary>
    private bool Walk(string name, Func<bool> reached, Touch[] touches, Func<bool>? typeTheCode, bool back, Process console, string navigation, string shots)
    {
        TimeSpan end = _clock.Elapsed + TimeSpan.FromSeconds(name == "open" ? 180 : 100);
        bool done = false, typed = false;
        int idle = 0;
        while (!(done = reached()) && _clock.Elapsed < end && _clock.Elapsed < s_limit && !console.HasExited)
        {
            if (!Look(navigation, shots, console))
            {
                break;
            }

            if (typeTheCode != null && typeTheCode() && !typed)
            {
                typed = TypeTheCode(navigation);
                continue;
            }

            if (reached())
            {
                continue;
            }

            if (Find(touches) is { } place)
            {
                Tap(navigation, place.X, place.Y);
                idle = 0;
                continue;
            }

            // nothing known: on the way in, the lock screen; on the way back, the screen before
            string unknown = back ? "press circle" : (idle % 3) switch
            {
                0 => "wait 60",
                1 => "press cross",
                _ => name == "open" ? "swipe 0.93 0.12 0.3 0.7 30" : "wait 60",
            };
            Send(navigation, unknown);
            idle++;
        }

        Say($"STEP {name}: {(done ? "reached" : console.HasExited ? "the emulator ended" : "NOT reached")} at {_clock.Elapsed.TotalSeconds:0} s");
        Say("  first refused: " + (FirstRefusal() ?? "none"));
        if (!done)
        {
            Say($"  text on the last screen ({_shots:000}.png): " + string.Join(" | ", _screen.Select(line => line.Text)));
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

    private (double X, double Y)? Find(Touch[] touches)
    {
        foreach (Touch touch in touches)
        {
            foreach (ScreenTextLine line in _screen)
            {
                if (touch.Whole ? line.Text.Trim().Equals(touch.Text, StringComparison.OrdinalIgnoreCase) : line.Text.Contains(touch.Text, StringComparison.OrdinalIgnoreCase))
                {
                    return touch.At ?? (line.CenterX, line.CenterY);
                }
            }
        }

        return null;
    }

    /// <summary>The pairing code on the number keys the screen shows; without them, a touch in the middle opens the
    /// keyboard, which --ime-text answers.</summary>
    private bool TypeTheCode(string navigation)
    {
        List<ScreenTextLine> keys = [];
        foreach (char digit in ScriptedContentManagerPc.PairingCode)
        {
            if (_screen.FirstOrDefault(line => line.Text.Trim() == digit.ToString()) is { } key)
            {
                keys.Add(key);
            }
        }

        if (keys.Count < ScriptedContentManagerPc.PairingCode.Length)
        {
            Send(navigation, "tap 0.5 0.5");
            return false;
        }

        foreach (ScreenTextLine key in keys)
        {
            Tap(navigation, key.CenterX, key.CenterY);
        }

        return true;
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

    private static void Tap(string navigation, double x, double y) =>
        Send(navigation, string.Create(CultureInfo.InvariantCulture, $"tap {x:0.000} {y:0.000}"));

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
