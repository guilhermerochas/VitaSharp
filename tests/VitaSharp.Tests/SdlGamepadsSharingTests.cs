using Avalonia.Controls;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher;
using VitaSharp.Desktop.Launcher.Shell;

namespace VitaSharp.Tests;

/// <summary>
/// CI (macOS, run 47671128202): the launcher aborted with "pointer being freed was not allocated" inside SDL's
/// SDL_NumJoysticks on an "SDL input" thread while a second "SDL input" thread was alive. The home screen's controller
/// navigation (<see cref="ShellView"/>) and the Controls page (<see cref="ControllerSettingsPanel"/> without a backend
/// handed in, as the main window's settings page builds it) each started their own <see cref="SdlGamepads"/>. SDL's
/// joystick subsystem is process wide, so two threads polling it race on its device list. One backend per process,
/// shared by every launcher view, with a use count: the last one to leave closes it. Same code on Windows, Linux and
/// macOS (headless Avalonia, scratch data folder, no window on screen).
/// </summary>
[Collection("launcher")]
public sealed class SdlGamepadsSharingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-sdlshare-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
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

    private string PrepareData()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(Path.Combine(_root, "fs"));
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        return data;
    }

    [Fact]
    public void TheHomeScreenAndTheControlsPageShareOneSdlInputThread()
    {
        string data = PrepareData();
        int before = SdlGamepads.LiveInstances;
        var shell = new ShellView(new LauncherSettings(), Path.Combine(_root, "fs"));
        try
        {
            SdlGamepads shellPads = shell.EnsureController();
            var panel = new ControllerSettingsPanel(data);
            var window = new Window { Content = panel, Width = 900, Height = 600 };
            window.Show();
            try
            {
                Assert.Equal(1, SdlGamepads.LiveInstances - before);
            }
            finally
            {
                // leaving the Controls page releases its use of the backend
                window.Close();
            }

            Assert.False(shellPads.IsDisposed);
            Assert.Equal(1, SdlGamepads.LiveInstances - before);
            Assert.Same(shellPads, shell.EnsureController());
        }
        finally
        {
            shell.Dispose();
        }

        Assert.Equal(0, SdlGamepads.LiveInstances - before);
    }

    [Fact]
    public void ClosingTheHomeScreenFirstKeepsTheControlsPagesBackendRunning()
    {
        string data = PrepareData();
        int before = SdlGamepads.LiveInstances;
        var panel = new ControllerSettingsPanel(data);
        var window = new Window { Content = panel, Width = 900, Height = 600 };
        window.Show();
        try
        {
            var shell = new ShellView(new LauncherSettings(), Path.Combine(_root, "fs"));
            SdlGamepads shellPads = shell.EnsureController();
            Assert.Equal(1, SdlGamepads.LiveInstances - before);
            shell.Dispose();
            Assert.False(shellPads.IsDisposed);
            Assert.Equal(1, SdlGamepads.LiveInstances - before);
        }
        finally
        {
            window.Close();
        }

        Assert.Equal(0, SdlGamepads.LiveInstances - before);
    }

    /// <summary>A backend handed in by the caller (the snapshot script, tests) stays the caller's: the page never closes it.</summary>
    [Fact]
    public void ABackendHandedToTheControlsPageIsNotClosedByIt()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        int before = SdlGamepads.LiveInstances;
        var panel = new ControllerSettingsPanel(data, pads);
        var window = new Window { Content = panel, Width = 900, Height = 600 };
        window.Show();
        Assert.Equal(0, SdlGamepads.LiveInstances - before);
        window.Close();
        Assert.False(pads.IsDisposed);
    }

    /// <summary>The launcher log says how many SDL input threads are alive, so a capture shows a second one.</summary>
    [Fact]
    public void TheLogSaysHowManySdlInputThreadsAreAliveAndHowManyViewsShareThem()
    {
        string data = PrepareData();
        int before = SdlGamepads.LiveInstances;
        ILogSink? saved = Log.Sink;
        var sink = new CollectingSink(saved);
        Log.Sink = sink;
        var shell = new ShellView(new LauncherSettings(), Path.Combine(_root, "fs"));
        var window = new Window { Width = 900, Height = 600 };
        try
        {
            shell.EnsureController();
            window.Content = new ControllerSettingsPanel(data);
            window.Show();
            window.Close();
            shell.Dispose();
        }
        finally
        {
            Log.Sink = saved;
        }

        Assert.True(sink.Contains($"Input: SDL input thread started ({before + 1} alive in this process)"), "no line for the shared thread");
        Assert.False(sink.Contains($"Input: SDL input thread started ({before + 2} alive in this process)"), "a second SDL input thread");
        Assert.True(sink.Contains("Input: SDL controller backend in use by 2 launcher view(s)"), "no line for the second view");
        Assert.True(sink.Contains($"Input: SDL input thread stopped ({before} alive in this process)"), "the shared thread was not stopped");
    }

    private sealed class CollectingSink(ILogSink? next) : ILogSink
    {
        private readonly List<string> _messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            next?.Write(level, thread, message);
        }

        public bool Contains(string text)
        {
            lock (_messages)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }
    }
}
