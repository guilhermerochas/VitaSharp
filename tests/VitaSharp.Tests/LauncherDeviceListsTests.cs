using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher;
using S = VitaSharp.Desktop.Launcher.Ui.Strings;

namespace VitaSharp.Tests;

/// <summary>
/// The settings (and a game's page) open at once, whatever the computer's sound, camera and GPU drivers take to list
/// their devices: the lists are asked for off the window's thread and only fill the menus they belong to. The devices are
/// this test's, each held at a gate it opens; nothing here depends on how long anything takes.
/// </summary>
[Collection("launcher")]
public sealed class LauncherDeviceListsTests : IDisposable
{
    private const string MyOutput = "OpenAL Soft on My Headset";
    private const string MyMicrophone = "OpenAL Soft on My Microphone";
    private const string MyWebcam = "My Webcam";
    private const string MyGpu = "My GPU";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-devicelists-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly LanguageScope _language = new();
    private readonly LauncherDeviceLists _savedLists = LauncherDeviceLists.Current;
    private readonly int _windowThread = Environment.CurrentManagedThreadId;
    private readonly Devices<string> _outputs;
    private readonly Devices<string> _microphones;
    private readonly Devices<string> _webcams;
    private readonly Devices<GpuDeviceSummary> _gpus;
    private readonly LauncherSettings _settings;
    private int _saves;

    public LauncherDeviceListsTests()
    {
        string data = Path.Combine(_root, "data");
        string game = Path.Combine(data, "fs", "ux0", "app", "PCSB00000");
        Directory.CreateDirectory(Path.Combine(game, "sce_sys"));
        File.WriteAllBytes(Path.Combine(game, "eboot.bin"), new byte[64]);
        DesktopLogicTests.WriteSfo(Path.Combine(game, "sce_sys", "param.sfo"), ("APP_VER", "01.00"), ("CATEGORY", "gd"), ("TITLE", "Game 00"), ("TITLE_ID", "PCSB00000"));
        File.WriteAllText(Path.Combine(data, "launcher.json"), "{ \"CheckUpdates\": false }");
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        LauncherApp.SetupHeadless();
        _settings = LauncherSettings.Load();
        _settings.AudioDevice = MyOutput;
        _settings.Microphone = MyMicrophone;
        _settings.CameraFront = MyWebcam;
        _settings.GpuDevice = MyGpu;

        _outputs = new(_windowThread, "OpenAL Soft on Speakers", MyOutput);
        _microphones = new(_windowThread, "OpenAL Soft on Another Microphone", MyMicrophone);
        _webcams = new(_windowThread, "Another Webcam", MyWebcam);
        _gpus = new(_windowThread, Gpu("Another GPU"), Gpu(MyGpu));
        LauncherDeviceLists.Current = new(_outputs.List, _microphones.List, _webcams.List, _gpus.List);
    }

    public void Dispose()
    {
        OpenGates();
        LauncherDeviceLists.Current.Work.Wait();
        Dispatcher.UIThread.RunJobs();
        LauncherDeviceLists.Current = _savedLists;
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        TempFolder.DeleteQuietly(_root);
        _language.Dispose();
    }

    [Fact]
    public void OpeningTheSettingsListsNoDeviceOnTheWindowsThread()
    {
        Window window = Open(out SettingsPage page);
        Assert.Equal(0, CallsOnTheWindowsThread);

        // the menus are there with what is known: the choices of the player
        Assert.Equal("My Headset", Chosen(OutputMenu(page)));
        Assert.Equal(MyMicrophone, Chosen(MicrophoneMenu(page)));
        Assert.Equal(MyWebcam, Chosen(FrontCameraMenu(page)));
        Assert.Equal(MyGpu, Chosen(GpuMenu(page)));

        OpenGates();
        Arrive();
        Assert.Equal([S.AudioOutputDefault, "Speakers", "My Headset"], Items(OutputMenu(page)));
        Assert.Equal([S.CameraDefault, S.CameraNone, "Another Webcam", MyWebcam, S.CameraPickPicture], Items(FrontCameraMenu(page)));
        Assert.Contains(Items(GpuMenu(page)), static label => label.StartsWith("Another GPU", StringComparison.Ordinal));
        Assert.Contains("OpenAL Soft on Another Microphone", Items(MicrophoneMenu(page)));
        Assert.Equal(0, CallsOnTheWindowsThread);
        window.Close();
    }

    [Fact]
    public void OpeningAGamesPageListsNoGpuOnTheWindowsThread()
    {
        MainWindow main = new(_settings) { Width = 1440, Height = 900 };
        main.Show();
        try
        {
            main.Navigate(MainWindow.PageGame, main.Games.Single());
            Pump();
            Assert.Equal(0, _gpus.CallsOnTheWindowsThread);
            OpenGates();
            Arrive();
            Assert.Contains(main.GetVisualDescendants().OfType<ComboBox>(),
                static menu => Items(menu).Any(static label => label.StartsWith("Another GPU", StringComparison.Ordinal)));
            Assert.Equal(0, _gpus.CallsOnTheWindowsThread);
        }
        finally
        {
            main.Close();
        }
    }

    /// <summary>(a) The items of a menu are replaced around the choice, which has another place in the new list: it is
    /// neither changed nor written. What the player picks afterwards is written once, with the new list's value.</summary>
    [Fact]
    public void AListThatArrivesNeitherWritesNorChangesTheChoice()
    {
        Window window = Open(out SettingsPage page);
        int before = OutputMenu(page).SelectedIndex;
        OpenGates();
        Arrive();
        Assert.Equal(0, CallsOnTheWindowsThread);
        Assert.NotEqual(before, OutputMenu(page).SelectedIndex);
        Assert.Equal("My Headset", Chosen(OutputMenu(page)));
        Assert.Equal(MyMicrophone, Chosen(MicrophoneMenu(page)));
        Assert.Equal(MyWebcam, Chosen(FrontCameraMenu(page)));
        Assert.StartsWith(MyGpu, Chosen(GpuMenu(page)));
        Assert.Equal((MyOutput, MyMicrophone, MyWebcam, "", MyGpu),
            (_settings.AudioDevice, _settings.Microphone, _settings.CameraFront, _settings.CameraBack, _settings.GpuDevice));
        Assert.Equal(0, _saves);

        OutputMenu(page).SelectedIndex = 1;
        FrontCameraMenu(page).SelectedIndex = 2;
        Assert.Equal(("OpenAL Soft on Speakers", "Another Webcam"), (_settings.AudioDevice, _settings.CameraFront));
        Assert.Equal(2, _saves);
        window.Close();
    }

    /// <summary>(b) A device is only called disconnected by a list that came without it: not before the first one, and not
    /// by the last opening's list while the new one has not come.</summary>
    [Fact]
    public void AChoiceIsOnlyDisconnectedOnceTheListCameWithoutIt()
    {
        _outputs.Answer = [];
        _microphones.Answer = [];
        _webcams.Answer = [];
        _gpus.Answer = [];
        for (int opening = 0; opening < 2; opening++)
        {
            Window window = Open(out SettingsPage page);
            Assert.Equal("My Headset", Chosen(OutputMenu(page)));
            Assert.Equal(MyMicrophone, Chosen(MicrophoneMenu(page)));
            Assert.Equal(MyWebcam, Chosen(FrontCameraMenu(page)));
            Assert.Equal(MyGpu, Chosen(GpuMenu(page)));

            OpenGates();
            Arrive();
            Assert.Equal(S.CameraDisconnected("My Headset"), Chosen(OutputMenu(page)));
            Assert.Equal(S.CameraDisconnected(MyMicrophone), Chosen(MicrophoneMenu(page)));
            Assert.Equal(S.CameraDisconnected(MyWebcam), Chosen(FrontCameraMenu(page)));
            Assert.Equal(Core.Localization.Loc.Format("GpuNotFound", MyGpu), Chosen(GpuMenu(page)));
            Assert.Equal(0, _saves);
            window.Close();
            CloseGates();
        }
    }

    /// <summary>(c) A menu the player has open when its list comes stays open, with its items and its choice; the new items
    /// come once it closes. What was picked in it is what is written.</summary>
    [Fact]
    public void AMenuThatIsOpenWhenItsListComesStaysAsItIsUntilItCloses()
    {
        Window window = Open(out SettingsPage page);
        ComboBox menu = OutputMenu(page);
        menu.IsDropDownOpen = true;
        Pump();
        string[] items = Items(menu);
        OpenGates();
        Arrive();
        Assert.Equal(0, CallsOnTheWindowsThread);
        Assert.True(menu.IsDropDownOpen);
        Assert.Equal(items, Items(menu));
        Assert.Equal("My Headset", Chosen(menu));
        // the others are not held by it
        Assert.Contains("OpenAL Soft on Another Microphone", Items(MicrophoneMenu(page)));

        menu.SelectedIndex = 0;
        menu.IsDropDownOpen = false;
        Pump();
        Assert.Equal([S.AudioOutputDefault, "Speakers", "My Headset"], Items(menu));
        Assert.Equal(S.AudioOutputDefault, Chosen(menu));
        Assert.Equal("", _settings.AudioDevice);
        Assert.Equal(1, _saves);
        window.Close();
    }

    /// <summary>(d) The page is closed, or built again in another language, before its lists come: the old one is left as it
    /// was, the new one gets the lists, and nothing is left running.</summary>
    [Fact]
    public void APageThatLeftBeforeItsListsCameIsLeftAloneAndTheNextOneGetsThem()
    {
        Window window = Open(out SettingsPage first);
        ComboBox old = OutputMenu(first);
        string[] items = Items(old);
        SettingsPage second = OpenIn(window);
        OpenGates();
        Arrive();
        Assert.Equal(0, CallsOnTheWindowsThread);
        Assert.Equal(items, Items(old));
        Assert.Equal([S.AudioOutputDefault, "Speakers", "My Headset"], Items(OutputMenu(second)));

        Assert.Equal(0, _saves);

        CloseGates();
        OpenIn(window);
        window.Close();
        OpenGates();
        Arrive();
        Assert.True(LauncherDeviceLists.Current.Work.IsCompletedSuccessfully);
        Assert.Equal(0, _saves);
    }

    /// <summary>(e) OpenAL answers with a buffer of its own: its two lists are never asked for at the same time, whatever
    /// the number of pages opened meanwhile.</summary>
    [Fact]
    public void TheTwoListsOfOpenAlAreAskedForOneAtATime()
    {
        int inside = 0;
        int together = 0;
        IReadOnlyList<string> Alone(Func<IReadOnlyList<string>> list)
        {
            if (Interlocked.Increment(ref inside) > 1)
            {
                Interlocked.Increment(ref together);
            }

            IReadOnlyList<string> answer = list();
            Interlocked.Decrement(ref inside);
            return answer;
        }

        LauncherDeviceLists.Current = new(() => Alone(_outputs.List), () => Alone(_microphones.List), _webcams.List, _gpus.List);
        Window window = Open(out _);
        // held inside the first of the two: the second has not begun (the other devices do not wait for them)
        Assert.Equal(0, CallsOnTheWindowsThread);
        _outputs.Called.Wait();
        _webcams.Called.Wait();
        _gpus.Called.Wait();
        Assert.Equal(0, _microphones.Calls);
        OpenIn(window);
        OpenGates();
        Arrive();
        Assert.True(_microphones.Calls > 0);
        Assert.Equal(0, together);
        window.Close();
    }

    /// <summary>(f) A webcam that does not answer and a sound output that fails: the page is up, the other menus have their
    /// lists, and the two that did not come keep the choice under its own name.</summary>
    [Fact]
    public void ADeviceThatFailsOrDoesNotAnswerHoldsNoOther()
    {
        _outputs.Failure = new InvalidOperationException("the sound driver failed");
        _outputs.Gate.Set();
        _microphones.Gate.Set();
        _gpus.Gate.Set();
        Window window = Open(out SettingsPage page);
        Assert.Equal(0, CallsOnTheWindowsThread);
        _webcams.Called.Wait();
        // the webcams are still held: the wait is for the others alone
        PumpUntil(() => Items(MicrophoneMenu(page)).Contains("OpenAL Soft on Another Microphone") && Items(GpuMenu(page)).Length > 2);
        Assert.Equal("My Headset", Chosen(OutputMenu(page)));
        Assert.Equal(MyWebcam, Chosen(FrontCameraMenu(page)));

        _webcams.Gate.Set();
        Arrive();
        Assert.Contains("Another Webcam", Items(FrontCameraMenu(page)));
        Assert.Equal("My Headset", Chosen(OutputMenu(page)));
        Assert.Equal(0, _saves);
        window.Close();
    }

    /// <summary>(g) A device plugged in between two openings is in the second one's menus, also when the first opening's
    /// list was still being made when it was plugged in; one taken out is gone.</summary>
    [Fact]
    public void ADevicePluggedInBetweenTwoOpeningsIsInTheNext()
    {
        Window window = Open(out _);
        Assert.Equal(0, CallsOnTheWindowsThread);
        _webcams.Called.Wait();
        window.Close();
        _webcams.Answer = [MyWebcam, "New Webcam"]; // the list under way was made without it
        window = Open(out SettingsPage page);
        OpenGates();
        Arrive();
        Assert.Equal([S.CameraDefault, S.CameraNone, MyWebcam, "New Webcam", S.CameraPickPicture], Items(FrontCameraMenu(page)));
        window.Close();
    }

    private int CallsOnTheWindowsThread => _outputs.CallsOnTheWindowsThread + _microphones.CallsOnTheWindowsThread
        + _webcams.CallsOnTheWindowsThread + _gpus.CallsOnTheWindowsThread;

    private static GpuDeviceSummary Gpu(string name) => new(name, GpuDeviceKind.Discrete, GpuDeviceSummary.Vulkan13);

    private Window Open(out SettingsPage page)
    {
        var window = new Window { Width = 1100, Height = 800 };
        window.Show();
        page = OpenIn(window);
        return window;
    }

    /// <summary>Opens the settings in a window, and counts what is written from then on: the page's text fields write as
    /// they are first drawn, which is not what is checked here.</summary>
    private SettingsPage OpenIn(Window window)
    {
        var page = new SettingsPage(_settings, () => _saves++);
        window.Content = page;
        Pump();
        _saves = 0;
        return page;
    }

    private void OpenGates()
    {
        _outputs.Gate.Set();
        _microphones.Gate.Set();
        _webcams.Gate.Set();
        _gpus.Gate.Set();
    }

    private void CloseGates()
    {
        _outputs.Gate.Reset();
        _microphones.Gate.Reset();
        _webcams.Gate.Reset();
        _gpus.Gate.Reset();
    }

    /// <summary>Waits for what was asked (the gates are open) and lets the window take it, until nothing more is asked.</summary>
    private static void Arrive()
    {
        do
        {
            LauncherDeviceLists.Current.Work.Wait();
            Pump();
        }
        while (!LauncherDeviceLists.Current.Work.IsCompleted);
    }

    private static void PumpUntil(Func<bool> done)
    {
        while (!done())
        {
            Pump();
            Thread.Yield();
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

    private static ComboBox OutputMenu(SettingsPage page) => MenuOf(page, S.AudioOutput);

    private static ComboBox MicrophoneMenu(SettingsPage page) => MenuOf(page, S.Microphone);

    private static ComboBox FrontCameraMenu(SettingsPage page) => MenuOf(page, S.CameraFront);

    private static ComboBox GpuMenu(SettingsPage page) => MenuOf(page, S.GpuDevice);

    /// <summary>The menu of the row titled <paramref name="title"/>: the first one after its title.</summary>
    private static ComboBox MenuOf(SettingsPage page, string title) => page.GetVisualDescendants()
        .SkipWhile(visual => visual is not TextBlock text || text.Text != title)
        .OfType<ComboBox>().First();

    private static string[] Items(ComboBox menu) => menu.ItemsSource!.Cast<string>().ToArray();

    private static string Chosen(ComboBox menu) => (string)menu.SelectedItem!;

    /// <summary>The devices of one kind: a list that is held at <see cref="Gate"/> when it is made off the window's thread
    /// (on it, the test itself would hang), and answers what there was when it was asked.</summary>
    private sealed class Devices<T>(int windowThread, params T[] answer)
    {
        private int _calls;
        private int _callsOnTheWindowsThread;

        public ManualResetEventSlim Gate { get; } = new();

        public ManualResetEventSlim Called { get; } = new();

        public T[] Answer { get; set; } = answer;

        public Exception? Failure { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public int CallsOnTheWindowsThread => Volatile.Read(ref _callsOnTheWindowsThread);

        public IReadOnlyList<T> List()
        {
            T[] now = Answer;
            Interlocked.Increment(ref _calls);
            if (Environment.CurrentManagedThreadId == windowThread)
            {
                Interlocked.Increment(ref _callsOnTheWindowsThread);
                return now;
            }

            Called.Set();
            Gate.Wait();
            return Failure == null ? now : throw Failure;
        }
    }
}
