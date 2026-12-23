using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using VitaSharp.Core.Boot;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Shell;

namespace VitaSharp.Tests;

/// <summary>
/// Closing a LiveArea from the launcher's shell (Avalonia's headless platform, a scratch data folder with one game):
/// the controller's Circle, the LiveArea's own Back and the Esc key all end in the same place. The shell tells the
/// launcher once (<see cref="ShellView.LiveAreaClosed"/>), so the launcher takes its overlay off the screen, and the log
/// says how it was closed. The Circle used to close the LiveArea without telling the launcher, which left the empty
/// overlay on the screen until Esc or the X button.
/// </summary>
[Collection("launcher")]
public sealed class LauncherLiveAreaCloseTests : IDisposable
{
    private const string TitleId = "PCSB00888";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-livearea-close-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly LanguageScope _language = new();
    private MainWindow? _main;

    public LauncherLiveAreaCloseTests()
    {
        string data = Path.Combine(_root, "data");
        string game = Path.Combine(data, "fs", "ux0", "app", TitleId);
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"),
            ("TITLE", "A Close Game"), ("TITLE_ID", TitleId));
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
    }

    public void Dispose()
    {
        _main?.Close();
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        TempFolder.DeleteQuietly(_root);
    }

    private static void Pump()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>The launcher with the game's LiveArea open in its overlay, and a counter of what the shell tells the
    /// launcher.</summary>
    private (MainWindow Main, ShellView Shell, Func<int> Closed) OpenLiveArea()
    {
        var settings = LauncherSettings.Load();
        settings.RecreatedHome = true;
        MainWindow main = _main = new MainWindow(settings) { Width = 1280, Height = 760 };
        main.Show();
        Pump();
        GameEntry game = main.Games.First(g => g.TitleId == TitleId);
        main.OpenLiveAreaForTests(game);
        Pump();
        ShellView shell = main.ShellView!;
        int closed = 0;
        shell.LiveAreaClosed += () => closed++;
        Assert.NotNull(shell.LiveArea);
        Assert.True(main.LiveAreaOverlayVisibleForTests);
        return (main, shell, () => closed);
    }

    [Fact]
    public void CircleClosesTheLiveAreaAndTellsTheLauncherOnce()
    {
        (MainWindow main, ShellView shell, Func<int> closed) = OpenLiveArea();
        List<string> lines = InfoLinesOnce(() => shell.PressCircle());
        Pump();

        Assert.Null(shell.LiveArea);
        Assert.Equal(1, closed());
        Assert.False(main.LiveAreaOverlayVisibleForTests);
        Assert.Single(lines, l => l == $"shell: LiveArea closed via=pad-circle app={TitleId} overlay=True");
    }

    [Fact]
    public void TheCloseLineIsReadEvenWhenAnotherTestSwapsTheLogSinkMeanwhile()
    {
        // another test class may put its own sink in (forwarding to ours) while the LiveArea closes: closing a LiveArea
        // happens once, so the capture must not run it again to be sure of its lines (the other test swaps only once)
        (_, ShellView shell, Func<int> closed) = OpenLiveArea();
        bool swapped = false;
        List<string> lines = InfoLinesOnce(() =>
        {
            if (swapped)
            {
                shell.PressCircle();
                return;
            }

            swapped = true;
            ILogSink? ours = Log.Sink;
            Log.Sink = new PassThroughSink(ours);
            shell.PressCircle();
            Log.Sink = ours;
        });
        Pump();

        Assert.Equal(1, closed());
        Assert.Single(lines, l => l == $"shell: LiveArea closed via=pad-circle app={TitleId} overlay=True");
    }

    /// <summary>The Info lines logged while <paramref name="action"/> runs, the action run exactly once (closing a
    /// LiveArea can't be repeated, which <see cref="LogCapture.Lines"/> does when the sink was swapped meanwhile). The
    /// capture takes its turn with the other captures; a sink put in meanwhile that forwards to ours loses nothing.</summary>
    private static List<string> InfoLinesOnce(Action action)
    {
        var lines = new List<string>();
        LogCapture.InTurn(() =>
        {
            ILogSink? saved = Log.Sink;
            var sink = new InfoLineSink(saved, lines);
            Log.Sink = sink;
            try
            {
                action();
            }
            finally
            {
                if (ReferenceEquals(Log.Sink, sink))
                {
                    Log.Sink = saved;
                }
            }
        });
        lock (lines)
        {
            return [.. lines];
        }
    }

    private sealed class InfoLineSink(ILogSink? next, List<string> lines) : ILogSink
    {
        public void Write(LogLevel level, string thread, string message)
        {
            next?.Write(level, thread, message);
            if (level == LogLevel.Info)
            {
                lock (lines)
                {
                    lines.Add(message);
                }
            }
        }
    }

    private sealed class PassThroughSink(ILogSink? next) : ILogSink
    {
        public void Write(LogLevel level, string thread, string message) => next?.Write(level, thread, message);
    }

    [Fact]
    public void BackClosesTheLiveAreaAndTellsTheLauncherOnce()
    {
        (MainWindow main, ShellView shell, Func<int> closed) = OpenLiveArea();
        List<string> lines = InfoLinesOnce(() => shell.LiveArea!.Back());
        Pump();

        Assert.Null(shell.LiveArea);
        Assert.Equal(1, closed());
        Assert.False(main.LiveAreaOverlayVisibleForTests);
        Assert.Single(lines, l => l == $"shell: LiveArea closed via=back app={TitleId} overlay=True");
    }

    [Fact]
    public void EscWithTheOverlayOpenClosesTheLiveAreaAndTheOverlay()
    {
        // the launcher's window sees Esc first (a tunnelling handler) and takes its overlay down with the LiveArea
        // (the shell is not asked: no LiveAreaClosed, no sound, as before); the log says it closed and how
        (MainWindow main, ShellView shell, Func<int> closed) = OpenLiveArea();
        LiveAreaView liveArea = shell.LiveArea!;
        List<string> lines = InfoLinesOnce(() => liveArea.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Source = liveArea,
            Key = Key.Escape,
        }));
        Pump();

        Assert.Null(shell.LiveArea);
        Assert.False(main.LiveAreaOverlayVisibleForTests);
        Assert.Equal(0, closed());
        Assert.Single(lines, l => l == $"shell: LiveArea closed via=overlay-esc app={TitleId} overlay=True");
    }

    [Fact]
    public void TheOverlayCloseButtonClosesTheLiveAreaAndSaysSo()
    {
        (MainWindow main, ShellView shell, Func<int> closed) = OpenLiveArea();
        Button button = main.LiveAreaOverlayCloseButtonForTests!;
        List<string> lines = InfoLinesOnce(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
        Pump();

        Assert.Null(shell.LiveArea);
        Assert.False(main.LiveAreaOverlayVisibleForTests);
        Assert.Equal(0, closed());
        Assert.Single(lines, l => l == $"shell: LiveArea closed via=overlay-x app={TitleId} overlay=True");
    }

    [Fact]
    public void TheLiveAreaViewSaysHowItWasClosed()
    {
        (_, ShellView shell, _) = OpenLiveArea();
        var app = new ShellApp(TitleId, "A Close Game", "01.00", "", null, false, null);
        var liveArea = new LiveAreaView(shell.Visuals, app);
        int closed = 0;
        liveArea.Closed += () => closed++;

        liveArea.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Source = liveArea,
            Key = Key.Escape,
        });
        Assert.Equal(1, closed);
        Assert.Equal("esc", liveArea.CloseVia);

        liveArea.Back();
        Assert.Equal(2, closed);
        Assert.Equal("back", liveArea.CloseVia);
    }

    [Fact]
    public void CircleWithoutALiveAreaTellsNobody()
    {
        (MainWindow main, ShellView shell, Func<int> closed) = OpenLiveArea();
        shell.LiveArea!.Back();
        Pump();
        Assert.Equal(1, closed());

        List<string> lines = InfoLinesOnce(() => shell.PressCircle());
        Pump();

        Assert.Equal(1, closed());
        Assert.DoesNotContain(lines, l => l.StartsWith("shell: LiveArea closed", StringComparison.Ordinal));
        Assert.False(main.LiveAreaOverlayVisibleForTests);
    }
}
