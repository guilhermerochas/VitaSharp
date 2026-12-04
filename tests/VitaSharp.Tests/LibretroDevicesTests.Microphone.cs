using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The computer's microphone, for a frontend that gives none. Its OpenAL is made up.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const int AlcCaptureSamples = 0x312;

    /// <summary>"Somebody's headset", as alcGetString lists it.</summary>
    private static readonly byte* s_captureDevices = (byte*)Marshal.StringToCoTaskMemUTF8("Somebody's headset\0");

    /// <summary>On from the port's opening to its closing, or the game's end; the device's name is in no log.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheComputersMicrophoneIsOnOnlyWhileTheGameListens(bool gameCloses)
    {
        s_hasDevices = false;
        CoreDevices.LoadOpenAl = static () => CaptureFunction;
        Option(CoreOptions.Microphone, CoreOptions.ComputerMicrophone);
        HostServices host = Load();
        Call("retro_run");
        Assert.Empty(s_calls);
        Assert.Contains(s_log, line => line.Contains("microphone from the computer (OpenAL)", StringComparison.Ordinal));

        IMicrophoneStream port = host.Microphone!.Open(16000)!;
        Assert.Equal(["al open 16000", "al start"], s_calls);
        short[] heard = new short[400];
        Assert.Equal(3, port.Read(heard));
        Assert.Equal([7, 7, 7, 0], heard.Take(4).Select(sample => (int)sample));

        s_calls.Clear();
        if (gameCloses)
        {
            port.Dispose();
            Assert.Equal(["al stop", "al close"], s_calls);
        }

        Call("retro_unload_game");
        Assert.Equal(["al stop", "al close"], s_calls);
        Assert.Equal(0, port.Read(heard));
        Assert.Null(host.Microphone.Open(16000));
        Assert.DoesNotContain(s_log, line => line.Contains("Somebody", StringComparison.Ordinal));
    }

    /// <summary>The frontend's comes first.</summary>
    [Fact]
    public void TheFrontendsMicrophoneComesBeforeTheComputers()
    {
        Option(CoreOptions.Microphone, CoreOptions.ComputerMicrophone);
        HostServices host = Load();
        host.Microphone!.Open(16000);
        Call("retro_run");
        Assert.Contains("mic open 16000", s_calls);
        Assert.Contains(s_log, line => line.Contains("microphone from the frontend", StringComparison.Ordinal));
    }

    /// <summary>RetroArch answers "none" also when the player turned the microphone off there: the computer's is used only when
    /// the player chose it (the constructor's OpenAL fails the test when it is asked for).</summary>
    [Theory]
    [InlineData("default")]
    [InlineData("none")]
    public void AMicrophoneTurnedOffInTheFrontendStaysOff(string choice)
    {
        s_hasDevices = false;
        Option(CoreOptions.Microphone, choice);
        Assert.Null(Load().Microphone);
    }

    [Theory]
    [InlineData(false, "this computer has no OpenAL")]
    [InlineData(true, "this computer's OpenAL cannot capture")]
    public void WithoutOpenAlTheMicrophoneIsSilentAndTheLogSaysWhy(bool hasOpenAl, string reason)
    {
        s_hasDevices = false;
        CoreDevices.LoadOpenAl = () => hasOpenAl ? static _ => 0 : null;
        Option(CoreOptions.Microphone, CoreOptions.ComputerMicrophone);
        Assert.Null(Load().Microphone);
        Assert.Contains(s_log, line => line.Contains(reason, StringComparison.Ordinal));
    }

    private static nint CaptureFunction(string name) => name switch
    {
        "alcGetString" => (nint)(delegate* unmanaged[Cdecl]<void*, int, byte*>)&AlcGetString,
        "alcCaptureOpenDevice" => (nint)(delegate* unmanaged[Cdecl]<byte*, uint, int, int, void*>)&AlcCaptureOpenDevice,
        "alcCaptureCloseDevice" => (nint)(delegate* unmanaged[Cdecl]<void*, byte>)&AlcCaptureCloseDevice,
        "alcCaptureStart" => (nint)(delegate* unmanaged[Cdecl]<void*, void>)&AlcCaptureStart,
        "alcCaptureStop" => (nint)(delegate* unmanaged[Cdecl]<void*, void>)&AlcCaptureStop,
        "alcCaptureSamples" => (nint)(delegate* unmanaged[Cdecl]<void*, void*, int, void>)&AlcCaptureSamplesRead,
        "alcGetIntegerv" => (nint)(delegate* unmanaged[Cdecl]<void*, int, int, int*, void>)&AlcGetInteger,
        _ => 0,
    };

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte* AlcGetString(void* device, int name) => s_captureDevices;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* AlcCaptureOpenDevice(byte* name, uint rate, int format, int samples)
    {
        s_calls.Add($"al open {rate}");
        return (void*)0x4321;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte AlcCaptureCloseDevice(void* device)
    {
        s_calls.Add("al close");
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AlcCaptureStart(void* device) => s_calls.Add("al start");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AlcCaptureStop(void* device) => s_calls.Add("al stop");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AlcCaptureSamplesRead(void* device, void* samples, int count) => new Span<short>(samples, count).Fill(7);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void AlcGetInteger(void* device, int name, int size, int* value) => *value = name == AlcCaptureSamples ? 3 : 0;
}
