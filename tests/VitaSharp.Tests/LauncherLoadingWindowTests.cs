using Avalonia.Headless;
using Avalonia.Threading;
using System.Diagnostics;
using VitaSharp.Core.Boot;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.Tests;

/// <summary>
/// The launcher's loading window (<see cref="GameLoadingWindow"/>, Avalonia's headless platform, a scratch data folder
/// with one game): the click opens it before the game process is even started, the game process gets the options
/// that keep its own window hidden behind it, the window follows the steps the game's log reports, "Cancelar" reaches
/// the game process's input, a second click brings the same window back with one process only, its X stops the game,
/// the process's end closes it, and a start that fails leaves the reason and the log's place on it. The game process is
/// a stand-in: <c>sort</c> (on Windows, Linux and macOS), which reads its input until it closes and then writes it
/// back, so what the launcher sends to the game comes back on the game's output.
/// </summary>
[Collection("launcher")]
public sealed class LauncherLoadingWindowTests : IDisposable
{
    private const string TitleId = "PCSB00777";
    private const string GameTitle = "A Loading Game";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-loadwin-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly LanguageScope _language = new();
    private readonly List<Process> _standIns = [];
    private readonly List<ProcessStartInfo> _asked = [];
    private MainWindow? _main;
    private Action<Process>? _onStandInStarted;

    public LauncherLoadingWindowTests()
    {
        string data = Path.Combine(_root, "data");
        string game = Path.Combine(data, "fs", "ux0", "app", TitleId);
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"),
            ("TITLE", GameTitle), ("TITLE_ID", TitleId));
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
    }

    public void Dispose()
    {
        _main?.Close();
        foreach (Process standIn in _standIns)
        {
            try
            {
                if (!standIn.HasExited)
                {
                    standIn.Kill(true);
                }
            }
            catch (InvalidOperationException)
            {
            }

            standIn.Dispose();
        }

        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>Runs the launcher's jobs until <paramref name="done"/> (the stand-in's output and exit come as posted
    /// jobs); the limit only ends a test that would otherwise hang, it decides nothing.</summary>
    private static void PumpUntil(Func<bool> done, string what)
    {
        var limit = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(limit.Elapsed < TimeSpan.FromMinutes(2), "never happened: " + what);
            Pump();
            Thread.Sleep(5);
        }

        Pump();
    }

    /// <summary>The launcher with the stand-in as its game process. The loading window must already be open and on
    /// screen when the process is asked for.</summary>
    private MainWindow NewLauncher(string language)
    {
        var settings = LauncherSettings.Load();
        settings.Language = language;
        settings.RecreatedHome = true;
        MainWindow main = _main = new MainWindow(settings) { Width = 1280, Height = 760 };
        main.StartProcess = psi =>
        {
            GameLoadingWindow? loading = main.LoadingWindowForTests;
            Assert.NotNull(loading);
            Assert.True(loading.IsVisible, "the loading window opens before the game process starts");
            _asked.Add(psi);
            var standIn = new ProcessStartInfo("sort")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            Process process = Process.Start(standIn)!;
            _standIns.Add(process);
            // before the launcher's own handlers: the test's come first in the events' order
            _onStandInStarted?.Invoke(process);
            return process;
        };
        main.Show();
        Pump();
        return main;
    }

    private static GameLoadingWindow Loading(MainWindow main) => main.LoadingWindowForTests ?? throw new Xunit.Sdk.XunitException("no loading window");

    [Theory]
    [InlineData("{ \"CheckUpdates\": false, \"ResScale\": 2 }", 2)] // no choice of its own: the global one
    [InlineData("{ \"CheckUpdates\": false, \"ResScale\": 2, \"Games\": { \"" + TitleId + "\": { \"ResScale\": 1 } } }", 1)] // its own native
    [InlineData("{ \"CheckUpdates\": false, \"ResScale\": 1, \"Games\": { \"" + TitleId + "\": { \"ResScale\": 3 } } }", 3)] // its own 3x
    public void TheLoadingWindowShowsAndTheGameGetsTheResolutionItStartsWith(string launcherJson, int expected)
    {
        File.WriteAllText(Path.Combine(_root, "data", "launcher.json"), launcherJson);
        MainWindow main = NewLauncher(Loc.English);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        Assert.Equal(LoadingScreen.ResolutionDetail(expected), loading.DetailTextShown);
        string[] arguments = [.. Assert.Single(_asked).ArgumentList];
        if (expected == 1)
        {
            Assert.DoesNotContain(arguments, a => a.StartsWith("--res-scale", StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains($"--res-scale={expected}", arguments);
        }

        // the stand-in ends when its input closes
        main.RunningProcessForTests!.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");
    }

    [Fact]
    public void TheClickOpensTheLoadingWindowFirstAndItFollowsTheStepsAndCancel()
    {
        MainWindow main = NewLauncher(Loc.English);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        Assert.Single(_asked);
        // the game's own window waits hidden at the loading window's place
        string[] arguments = [.. _asked[0].ArgumentList];
        Assert.Contains(BootProgress.LauncherScreenOption, arguments);
        Assert.All(arguments.Where(a => a.StartsWith("--window-pos=", StringComparison.Ordinal)),
            a => Assert.Matches(@"^--window-pos=-?\d+,-?\d+$", a));
        Assert.Equal(Strings.LoadingWindowTitle(GameTitle), loading.Title);
        Assert.Equal(Loc.Get("BootStepStarting"), loading.StepTextShown);
        Assert.Null(loading.BarShown);
        Assert.False(loading.CancelShown);

        main.OnGameOutputForTests("[12:00:00.000] [Info ] [2] [boot-step] firmware");
        Pump();
        Assert.Equal(Loc.Get("BootStepFirmware"), loading.StepTextShown);
        main.OnGameOutputForTests("[12:00:01.000] [Info ] [2] [boot-step] gpu");
        main.OnGameOutputForTests("[12:00:02.000] [Info ] [2] [boot-step] game");
        main.OnGameOutputForTests("[12:00:02.001] [Info ] [2] [boot-step] shader-cache");
        main.OnGameOutputForTests("[12:00:03.000] [Info ] [2] " + ShaderCacheLoad.Format(new ShaderCacheLoadProgress(50, 100, false)));
        Pump();
        Assert.Equal(0.5, loading.BarShown);
        Assert.True(loading.CancelShown);
        Assert.StartsWith(Loc.Get("BootStepShaderCache") + ":", loading.StepTextShown, StringComparison.Ordinal);

        // "Cancelar": the button goes at once and the game process gets the shader cache's cancel command
        loading.ClickCancelForTests();
        Pump();
        Assert.False(loading.CancelShown);

        // a second click on the game: the same loading window comes to the front, no second process
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        Assert.Same(loading, main.LoadingWindowForTests);
        Assert.Equal(1, loading.BroughtToFrontCount);
        Assert.Single(_asked);
        Assert.Equal("focus: loading window", main.LastFocusResultForTests);

        // the stand-in ends when its input closes and writes back what it got: the cancel command reached it, and
        // the process's end closes the loading window
        Process standIn = main.RunningProcessForTests!;
        standIn.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");
        Assert.Contains(main.LogLines, line => line.Trim() == ShaderCacheLoad.CancelCommand);
        Assert.Null(main.LoadingWindowForTests);
        Assert.False(loading.IsVisible);
    }

    /// <summary>The process's end is handled only after everything it printed: the process ends as soon as its last
    /// line is in the pipe, before the launcher read it, and its last lines are the ones that say why it ended (the
    /// failure reason the end reads from the last error line). The order is forced: the stand-in's last line is held in
    /// the output reader (a handler of the test's, ahead of the launcher's) until the launcher's Exited handler ran, the
    /// order a loaded machine gave on CI (the cancel command missing from the log when the end was handled).</summary>
    [Fact]
    public void TheGameEndIsHandledAfterItsLastOutputLine()
    {
        const string Last = "zz the last line";
        using var launcherSawTheExit = new ManualResetEventSlim();
        _onStandInStarted = process => process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == Last)
            {
                // the limit only ends a test that would otherwise hang (the Exited handlers always run)
                launcherSawTheExit.Wait(TimeSpan.FromMinutes(2));
            }
        };
        MainWindow main = NewLauncher(Loc.English);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        Process standIn = main.RunningProcessForTests!;
        // after the launcher's handler (the events' order): set once it handled the exit its way
        standIn.Exited += (_, _) => launcherSawTheExit.Set();
        string? lastSeenAtTheEnd = null;
        main.EmulatorExited += _ => lastSeenAtTheEnd = main.LogLines.LastOrDefault();
        standIn.StandardInput.WriteLine("a first line");
        standIn.StandardInput.WriteLine(Last);
        standIn.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");
        Assert.Equal(Last, lastSeenAtTheEnd);
    }

    [Fact]
    public void TheReadyStepClosesTheLoadingWindowAndTheGameGoesOn()
    {
        MainWindow main = NewLauncher(Loc.English);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        // the ready line comes back on the stand-in's output, through the launcher's real output path
        Process standIn = main.RunningProcessForTests!;
        standIn.StandardInput.WriteLine("[12:00:05.000] [Info ] [2] [boot-step] ready");
        standIn.StandardInput.Flush();
        standIn.StandardInput.Close();
        PumpUntil(() => main.LoadingWindowForTests == null, "the ready step");
        Assert.False(loading.IsVisible);
        Assert.True(loading.Screen.IsDone);
        Assert.False(loading.Screen.IsFailed);
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");
    }

    /// <summary>
    /// The game loses the focus after the load (keyboard and controller off the game until a click): the game process
    /// shows its window at the ready step and asks for the focus, which Windows refuses while the launcher's loading
    /// window is in front, and closing the active loading window activated the launcher. The launcher must activate
    /// the game while the loading window is still open (and has the focus), and close it only after. The activator is a
    /// fake that records the order (no real window); the focus line reaches the game's log through its input.
    /// </summary>
    [Fact]
    public void TheReadyStepActivatesTheGameBeforeTheLoadingWindowCloses()
    {
        MainWindow main = NewLauncher(Loc.English);
        var calls = new List<string>();
        int foreground = 0;
        main.ForegroundProcessId = () => foreground;
        main.LauncherHasFocusForTests = () => true;
        main.ActivateGameWindow = game =>
        {
            GameLoadingWindow? open = main.LoadingWindowForTests;
            calls.Add(open is { IsVisible: true } ? "activate: loading window open" : "activate: loading window closed");
            foreground = game.Id;
            return $"focus: pid {game.Id} window 0x1 Front: shown -> shown, foreground (SetForegroundWindow ok)";
        };
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        loading.Closed += (_, _) => calls.Add("loading window closed");
        Process standIn = main.RunningProcessForTests!;
        int gamePid = standIn.Id;
        foreground = Environment.ProcessId; // the loading window (the launcher) is in front
        main.OnGameOutputForTests("[12:00:05.000] [Info ] [2] [boot-step] ready");
        Pump();
        string[] order = [.. calls];
        bool loadingGone = main.LoadingWindowForTests == null;
        string? handOff = main.LastHandOffForTests;
        // the stand-in writes back its input at its end (the launcher sent the focus line to the game's log); it ends
        // before any assertion, so a failure here leaves no process whose end would land in the next test
        standIn.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");

        Assert.Equal(["activate: loading window open", "loading window closed"], order);
        Assert.True(loadingGone);
        Assert.NotNull(handOff);
        string line = handOff;
        Assert.StartsWith("focus: ready, the loading window still open with the focus; in front before: the launcher;", line, StringComparison.Ordinal);
        Assert.Contains($"focus: pid {gamePid} window 0x1", line, StringComparison.Ordinal);
        Assert.Contains("in front after: the game; then the loading window closes", line, StringComparison.Ordinal);
        Assert.Contains(line, main.LogLines);
        Assert.Contains(main.LogLines, l => l.Trim() == BootProgress.FormatLauncherLog(line).Trim());
    }

    /// <summary>The neighbour that must not change: another program in front at the ready step (the user went
    /// elsewhere during the load) keeps the focus; the loading window still closes; a process that ends before the
    /// ready step activates nothing.</summary>
    [Fact]
    public void TheReadyStepTakesNothingFromAnotherProgramInFront()
    {
        MainWindow main = NewLauncher(Loc.English);
        int activations = 0;
        main.ForegroundProcessId = () => 4242;
        main.LauncherHasFocusForTests = () => false;
        main.ActivateGameWindow = _ =>
        {
            activations++;
            return "focus: fake";
        };
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        main.OnGameOutputForTests("[12:00:05.000] [Info ] [2] [boot-step] ready");
        Pump();
        bool loadingGone = main.LoadingWindowForTests == null && !loading.IsVisible;
        string? handOff = main.LastHandOffForTests;
        main.RunningProcessForTests!.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the stand-in's exit");
        Assert.Equal(0, activations);
        Assert.True(loadingGone);
        Assert.Equal("focus: ready, the loading window still open without the focus (in front: another program (pid 4242)); the game is not brought to the front, then the loading window closes",
            handOff);

        // a start that ends before the ready step: its loading window goes (or shows the failure), nothing is activated
        main.LauncherHasFocusForTests = () => true;
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        main.RunningProcessForTests!.StandardInput.Close();
        PumpUntil(() => !main.IsRunning, "the second stand-in's exit");
        Assert.Equal(0, activations);
    }

    [Fact]
    public void ClosingTheLoadingWindowStopsTheGameBeingStarted()
    {
        MainWindow main = NewLauncher(Loc.English);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        // a handle of the test's own: the launcher disposes its process object once it ended
        using var standIn = Process.GetProcessById(main.RunningProcessForTests!.Id);
        int? exitCode = null;
        main.EmulatorExited += code => exitCode = code;
        loading.Close(); // its X
        PumpUntil(() => !main.IsRunning, "the game's stop");
        Assert.True(standIn.WaitForExit(60_000), "the stand-in was not stopped");
        Assert.NotNull(exitCode);
        Assert.Null(main.LoadingWindowForTests);
        Assert.Single(_asked);
    }

    /// <summary>A game process that ends with a fast fail's code (elsewhere: by a signal) after it said where its log is: the
    /// launcher writes into that log how the process ended and its last lines.</summary>
    [Fact]
    public void AGameProcessThatDiesLeavesItsExitCodeAndItsLastLinesInItsLog()
    {
        MainWindow main = NewLauncher(Loc.Portuguese);
        string logs = Path.Combine(_root, "data", "logs");
        Directory.CreateDirectory(logs);
        string log = Path.Combine(logs, "last.log");
        File.WriteAllLines(log, ["[12:00:00.000] [Info ] [1] Host process CET: not readable on this Windows", "[12:00:01.000] [Info ] [1] the last line"]);
        main.StartProcess = _ =>
        {
            var dying = new ProcessStartInfo
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            if (OperatingSystem.IsWindows())
            {
                dying.FileName = "cmd.exe";
                dying.Arguments = $"/d /c echo {BootProgress.LogFileTag}{log}& exit -1073740791";
            }
            else
            {
                dying.FileName = "/bin/sh";
                dying.ArgumentList.Add("-c");
                dying.ArgumentList.Add($"echo '{BootProgress.LogFileTag}{log}'; kill -9 $$");
            }

            Process process = Process.Start(dying)!;
            _standIns.Add(process);
            return process;
        };
        Assert.True(main.LaunchForTests(TitleId));
        PumpUntil(() => !main.IsRunning, "the end of the game process");

        string code = OperatingSystem.IsWindows() ? "0xC0000409 (fast fail)" : "137 (SIGKILL)";
        string[] end = File.ReadAllLines(log)[3..];
        Assert.Equal("FATAL the game process ended without \"Process exit\": exit code " + code, end[0]);
        Assert.Equal("Host process CET: not readable on this Windows", end[1]);
        Assert.Equal("  | [12:00:01.000] [Info ] [1] the last line", end[^1]);
    }

    /// <summary>The title cannot be loaded (<see cref="VitaSharp.Core.TitleLaunchFailure.ExitCode"/>, its reason as the
    /// last error line): the loading window stays with the reason and the session's log, in place of the steps, and
    /// "Fechar" closes it; the status bar says the same. Other failures (a missing license, an exit code) too.</summary>
    [Theory]
    [InlineData(VitaSharp.Core.TitleLaunchFailure.ExitCode)]
    [InlineData(VitaSharp.Core.Package.TitleLicense.ExitCode)]
    [InlineData(-1073741819)]
    public void AFailedStartShowsTheReasonAndTheLogOnTheLoadingWindow(int exitCode)
    {
        MainWindow main = NewLauncher(Loc.Portuguese);
        Assert.True(main.LaunchForTests(TitleId));
        Pump();
        GameLoadingWindow loading = Loading(main);
        string log = Path.Combine(_root, "data", "logs", "last.log");
        main.OnGameOutputForTests("[12:00:00.000] [Info ] [2] " + BootProgress.LogFileTag + log);
        main.OnGameOutputForTests("[12:00:00.001] [Info ] [2] [boot-step] firmware");
        main.OnGameOutputForTests("[12:00:00.002] [Info ] [2] [boot-step] game");
        string reason = VitaSharp.Core.TitleLaunchFailure.Message(TitleId, new InvalidDataException("Not a SELF/ELF file"), log);
        main.OnGameErrorForTests(reason);
        // the stand-in cannot end with the emulator's codes: the launcher gets the end as the process's exit gives it
        main.OnGameExited(exitCode);
        Pump();

        Assert.Same(loading, main.LoadingWindowForTests);
        Assert.True(loading.IsVisible);
        string expected = exitCode switch
        {
            VitaSharp.Core.TitleLaunchFailure.ExitCode => reason,
            VitaSharp.Core.Package.TitleLicense.ExitCode => Strings.LicenseMissing(TitleId),
            _ => Strings.StoppedWithCode(GameTitle, exitCode),
        };
        Assert.Equal(expected, loading.StepTextShown);
        Assert.Equal("Log completo: " + log, loading.LogTextShown);
        Assert.True(loading.CloseShown);
        Assert.False(loading.CancelShown);
        Assert.False(loading.BarVisible);
        Assert.False(main.IsRunning);

        loading.ClickCloseForTests();
        Pump();
        Assert.Null(main.LoadingWindowForTests);
        Assert.False(loading.IsVisible);
    }
}
