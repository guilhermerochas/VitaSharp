using Avalonia.Controls;
using Avalonia.Threading;
using VitaSharp.Core.Input;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// The launcher's Controls screen on Avalonia's headless platform, with a scratch data folder (never the user's): the
/// mapping has a visible Save button and a "saved" / "unsaved changes" note, and saving on leaving the screen still
/// works.
/// </summary>
[Collection("launcher")]
public sealed class ControlsScreenTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-controls-" + Guid.NewGuid().ToString("N"));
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
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        return data;
    }

    /// <summary>The game window's input: L2 from the saved mapping, for a PS TV's port and for port 0.</summary>
    [Fact]
    public void TheGameWindowsInputHasL2AsThePlayerBoundIt()
    {
        string data = PrepareData();
        var store = InputProfileStore.Load(HostInput.ConfigPath(data));
        ControllerProfile keyboard = DefaultMappings.Keyboard();
        keyboard.Set(VitaControl.L2, InputBinding.OfKey("F20"));
        store.Put(keyboard);
        store.Save();

        using var input = new HostInput(data, controllers: false);
        input.KeyChanged("F20", true);
        Assert.Equal((Core.Host.VitaButtons.L2, 255), Pressed(input.GetPad(0)));
        Assert.Equal((Core.Host.VitaButtons.L2, 255), Pressed(input.Poll().State));
        Assert.Equal((Core.Host.VitaButtons.None, 0), Pressed(input.GetPad(1)));

        static (Core.Host.VitaButtons, int) Pressed(Core.Host.ControllerState state) => (state.Buttons, state.L2Pressure);
    }

    [Fact]
    public void TheSaveButtonWritesTheMappingAndTheNoteFollowsTheChanges()
    {
        string data = PrepareData();
        string config = HostInput.ConfigPath(data);
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
        Assert.Equal(Loc.Get("CsSaveSaved"), panel.SaveStateText);
        Assert.False(panel.CanSave);

        panel.EditProfile(p => p.Set(VitaControl.Cross, InputBinding.OfKey("B")));
        Assert.Equal(Loc.Get("CsSaveUnsaved"), panel.SaveStateText);
        Assert.True(panel.CanSave);
        Assert.False(File.Exists(config));

        panel.SaveNow();
        Assert.Equal(Loc.Get("CsSaveSaved"), panel.SaveStateText);
        Assert.False(panel.CanSave);
        Assert.False(panel.HasChanges);
        Assert.Equal([InputBinding.OfKey("B")], InputProfileStore.Load(config).KeyboardProfile().Get(VitaControl.Cross));
    }

    [Fact]
    public void LeavingTheScreenStillSavesAndARestoreIsAnUnsavedChange()
    {
        string data = PrepareData();
        string config = HostInput.ConfigPath(data);
        using var pads = new SdlGamepads(null);
        var settings = LauncherSettings.Load();
        var page = new SettingsPage(settings, () => { }, pads);
        page.ShowSection(SettingsPage.SectionControls);
        ControllerSettingsPanel panel = page.Controls!;
        Assert.True(panel.SelectDevice(ControllerProfile.KeyboardId));
        panel.EditProfile(p => p.Set(VitaControl.Circle, InputBinding.OfKey("N")));
        Assert.Equal(Loc.Get("CsSaveUnsaved"), panel.SaveStateText);

        // what the launcher calls when the page is left
        page.SaveControls();
        Assert.Equal(Loc.Get("CsSaveSaved"), panel.SaveStateText);
        Assert.Equal([InputBinding.OfKey("N")], InputProfileStore.Load(config).KeyboardProfile().Get(VitaControl.Circle));
    }

    /// <summary>
    /// CI (macOS, a loaded runner): <c>ui-render</c> hung forever on the Controls page. Its live preview polls every 16 ms
    /// and each tick invalidates the picture; when drawing that frame took longer than 16 ms, the plain DispatcherTimer
    /// was due again as soon as the frame was done, so <see cref="Dispatcher.RunJobs()"/> never found the queue empty.
    /// Here every tick queues a 20 ms "frame" (a render-priority job): one drain of the dispatcher must still end, with
    /// the poll re-armed for later. The cut-off is a tick count, not a time limit.
    /// </summary>
    [Fact]
    public void TheLivePreviewLetsTheDispatcherDrainWhenAFrameIsSlowerThanItsPoll()
    {
        string data = PrepareData();
        using var pads = new SdlGamepads(null);
        var panel = new ControllerSettingsPanel(data, pads);
        const int LivelockTicks = 50;
        int ticks = 0;
        panel.TickedForTests = () =>
        {
            ticks++;
            if (ticks >= LivelockTicks)
            {
                // the old timer would tick forever inside one RunJobs: stop it so the test can report the failure
                throw new InvalidOperationException("live preview livelock");
            }

            Dispatcher.UIThread.Post(() => Thread.Sleep(20), DispatcherPriority.Render);
        };
        var window = new Window { Content = panel, Width = 960, Height = 600 };
        window.Show();
        try
        {
            for (int drain = 0; drain < 4; drain++)
            {
                int before = ticks;
                // the poll is due (20 ms > 16 ms); a drain promotes due timers after each job it runs, so give it one
                Thread.Sleep(20);
                Dispatcher.UIThread.Post(() => { }, DispatcherPriority.Default);
                Dispatcher.UIThread.RunJobs();
                Assert.True(ticks - before <= 2, $"drain {drain}: {ticks - before} ticks in one RunJobs (the poll re-armed before its frame was drawn)");
                Assert.True(ticks - before >= 1, $"drain {drain}: the live preview stopped polling");
            }
        }
        finally
        {
            panel.TickedForTests = null;
            window.Close();
        }
    }
}
