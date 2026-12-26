using Avalonia.Threading;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Host;
using VitaSharp.HostDevices;

namespace VitaSharp.Desktop.Launcher;

/// <summary>
/// The devices of this computer that the launcher's menus offer: sound outputs, microphones, webcams and GPUs. Their
/// drivers take from milliseconds to seconds to list them (a webcam asleep, the first Vulkan instance, macOS asking for
/// camera access), so a page is built with the last lists known and asks for new ones off the window's thread; each menu
/// (<see cref="DeviceMenu"/>) takes its own list when it comes. Used on the window's thread only.
/// </summary>
internal sealed class LauncherDeviceLists
{
    /// <summary>The end of the OpenAL line: its lists are asked for one at a time, as it answers with a buffer of its
    /// own.</summary>
    private Task _openAl = Task.CompletedTask;

    public LauncherDeviceLists(Func<IReadOnlyList<string>> outputs, Func<IReadOnlyList<string>> microphones,
        Func<IReadOnlyList<string>> webcams, Func<IReadOnlyList<GpuDeviceSummary>> gpus)
    {
        Outputs = new DeviceList<string>("sound outputs", outputs, AfterOpenAl);
        Microphones = new DeviceList<string>("microphones", microphones, AfterOpenAl);
        Webcams = new DeviceList<string>("webcams", webcams, OnItsOwn);
        Gpus = new DeviceList<GpuDeviceSummary>("GPUs", gpus, OnItsOwn);
    }

    /// <summary>The lists the pages use (tests put their own).</summary>
    public static LauncherDeviceLists Current { get; set; } = OfThisComputer();

    public DeviceList<string> Outputs { get; }

    public DeviceList<string> Microphones { get; }

    public DeviceList<string> Webcams { get; }

    public DeviceList<GpuDeviceSummary> Gpus { get; }

    /// <summary>What was asked and has not ended (tests wait for it).</summary>
    public Task Work => Task.WhenAll(Outputs.Work, Microphones.Work, Webcams.Work, Gpus.Work);

    public static LauncherDeviceLists OfThisComputer()
    {
        return new LauncherDeviceLists(
            static () => OpenAlAudio.ListOutputs().Outputs,
            static () => DesktopMicrophone.TryCreate(MicrophoneSpec.Default)?.DeviceNames ?? [],
            static () => FlashCapCamera.ListDevicesWhenAnswered().Select(static device => device.Name).ToList(),
            LauncherGpuDevices.List);
    }

    /// <summary>The settings were opened: everything is listed again (a device plugged in or out since the last time).</summary>
    public void Refresh()
    {
        Outputs.Refresh();
        Microphones.Refresh();
        Webcams.Refresh();
        Gpus.Refresh();
    }

    private Task AfterOpenAl(Action work)
    {
        _openAl = _openAl.ContinueWith(_ => work(), CancellationToken.None, TaskContinuationOptions.LongRunning, TaskScheduler.Default);
        return _openAl;
    }

    private static Task OnItsOwn(Action work)
    {
        return Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}

/// <summary>The devices of one kind: the last list, and the next one on its way. Used on the window's thread only; only
/// the drivers are asked off it.</summary>
/// <param name="kind">What the log calls them.</param>
/// <param name="list">Asks the drivers.</param>
/// <param name="start">Runs that off the window's thread.</param>
internal sealed class DeviceList<T>(string kind, Func<IReadOnlyList<T>> list, Func<Action, Task> start)
{
    private bool _again;

    /// <summary>The last list that came (empty before the first).</summary>
    public IReadOnlyList<T> Known { get; private set; } = [];

    /// <summary><see cref="Known"/> is what the drivers answered to the last question: a device that is not in it is not
    /// there. False while an answer is on its way, and when it failed.</summary>
    public bool Answered { get; private set; }

    /// <summary>The question under way, or the last one.</summary>
    public Task Work { get; private set; } = Task.CompletedTask;

    private bool Asking { get; set; }

    /// <summary>A list came, or failed to.</summary>
    public event Action? Changed;

    /// <summary>Asks again. While a question is under way it is made once more after it: what is under way may have
    /// passed by a device plugged in just now.</summary>
    public void Refresh()
    {
        Answered = false;
        if (Asking)
        {
            _again = true;
            return;
        }

        Asking = true;
        Work = start(Ask);
    }

    /// <summary>Asks when there is no list of these devices yet, nor one on its way.</summary>
    public void RefreshIfUnknown()
    {
        if (!Answered && !Asking)
        {
            Refresh();
        }
    }

    private void Ask()
    {
        IReadOnlyList<T>? answer = null;
        try
        {
            answer = list();
        }
        catch (Exception e)
        {
            // (its message can carry a device's name)
            Log.Warn($"The {kind} could not be listed: {e.GetType().Name}");
        }

        Dispatcher.UIThread.Post(() => Take(answer));
    }

    private void Take(IReadOnlyList<T>? answer)
    {
        Asking = false;
        Known = answer ?? Known;
        if (_again)
        {
            _again = false;
            Refresh();
        }
        else
        {
            Answered = answer != null;
        }

        Changed?.Invoke();
    }
}
