using VitaSharp.Core.Gpu;
using VitaSharp.Core.Host;
using VitaSharp.Desktop.Host;
using VitaSharp.HostDevices;

namespace VitaSharp.Desktop.Launcher;

/// <summary>The devices of this computer that the launcher's menus offer: sound outputs, microphones, webcams and GPUs.</summary>
internal sealed class LauncherDeviceLists(Func<IReadOnlyList<string>> outputs, Func<IReadOnlyList<string>> microphones,
    Func<IReadOnlyList<string>> webcams, Func<IReadOnlyList<GpuDeviceSummary>> gpus)
{
    /// <summary>The lists the pages use (tests put their own).</summary>
    public static LauncherDeviceLists Current { get; set; } = OfThisComputer();

    public Func<IReadOnlyList<string>> Outputs { get; } = outputs;

    public Func<IReadOnlyList<string>> Microphones { get; } = microphones;

    public Func<IReadOnlyList<string>> Webcams { get; } = webcams;

    public Func<IReadOnlyList<GpuDeviceSummary>> Gpus { get; } = gpus;

    /// <summary>What was asked and has not ended (tests wait for it).</summary>
    public Task Work => Task.CompletedTask;

    public static LauncherDeviceLists OfThisComputer()
    {
        return new LauncherDeviceLists(
            static () => OpenAlAudio.ListOutputs().Outputs,
            static () => DesktopMicrophone.TryCreate(MicrophoneSpec.Default)?.DeviceNames ?? [],
            static () => FlashCapCamera.ListDevices().Select(static device => device.Name).ToList(),
            static () => LauncherGpuDevices.Devices);
    }
}
