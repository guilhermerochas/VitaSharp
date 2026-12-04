using System.Numerics;
using System.Runtime.InteropServices;
using VitaSharp.Core.Host;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>A Vita tilted with the keypad or the mouse, where the frontend has no motion sensors.</summary>
public sealed unsafe partial class LibretroDevicesTests
{
    private const uint Keypad1 = 257, Keypad4 = 260, Keypad8 = 264;

    /// <summary>Also in a frontend with no sensor interface at all.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheKeypadTiltsAVitaWithoutSensors(bool hasInterface)
    {
        s_hasDevices = hasInterface;
        s_hasGyroscope = false;
        IMotionSource motion = Load().Motion!;
        Assert.False(motion.HasSensors);
        Call("retro_run");
        s_key(1, Keypad1, 0, 0); // tilts nothing
        s_key(1, 'f', 'f', 0); // RetroArch's full screen: the desktop's letters are its hotkeys
        Assert.False(motion.HasSensors);

        s_key(1, Keypad4, 0, 0); // the left edge down
        ReadUntil(motion, sample => sample.Acceleration.X < -0.4f);
        s_key(1, Keypad8, 0, 0); // the top edge too
        ReadUntil(motion, sample => sample.Acceleration is { X: < -0.4f, Y: > 0.3f });
        s_key(0, Keypad8, 0, 0);
        s_key(0, Keypad4, 0, 0);
        ReadUntil(motion, IsFlat);
        Assert.Single(s_log, line => line.Contains("libretro: motion: the tilt keys", StringComparison.Ordinal));
    }

    /// <summary>As on the desktop.</summary>
    [Fact]
    public void AControllersSensorsWinOverTheKeypad()
    {
        s_sensors[RetroDeviceApi.AccelerometerX + 2] = 1;
        IMotionSource motion = Load().Motion!;
        Assert.False(motion.HasSensors); // asks for them
        s_key(1, Keypad4, 0, 0);
        Call("retro_run");
        var samples = new MotionSample[8];
        Assert.Equal(1, motion.ReadSamples(samples));
        Assert.True(IsFlat(samples[0]), samples[0].ToString());
        Assert.Equal(0, motion.ReadSamples(samples));
    }

    /// <summary>A key typed in a dialog tilts nothing, and one released in it does not stay held.</summary>
    [Fact]
    public void ADialogHasTheKeypad()
    {
        s_hasGyroscope = false;
        HostServices host = Load();
        host.ImeDialog!.Open(new ImeDialogRequest("", "", 4, 0, false, 0), _ => { });
        s_key(1, Keypad4, '4', 0);
        s_key(0, Keypad4, 0, 0);
        Assert.False(host.Motion!.HasSensors);

        host.ImeDialog.Close();
        s_key(1, Keypad4, '4', 0);
        ReadUntil(host.Motion, sample => sample.Acceleration.X < -0.4f);
        host.ImeDialog.Open(new ImeDialogRequest("", "", 4, 0, false, 0), _ => { });
        s_key(0, Keypad4, 0, 0);
        ReadUntil(host.Motion, IsFlat);
    }

    /// <summary>The keys are the player's, not the game's: they are in no state. One held in the frontend's menu is let go.</summary>
    [Fact]
    public void AHeldKeyStillTiltsAfterAStateIsLoaded()
    {
        s_hasGyroscope = false;
        IMotionSource motion = Load().Motion!;
        Call("retro_run");
        s_key(1, Keypad4, 0, 0);
        nuint size = ((delegate* unmanaged[Cdecl]<nuint>)Function("retro_serialize_size"))();
        void* state = NativeMemory.Alloc(size);
        try
        {
            Assert.Equal(1, ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_serialize"))(state, size));
            Assert.Equal(1, ((delegate* unmanaged[Cdecl]<void*, nuint, byte>)Function("retro_unserialize"))(state, size));
        }
        finally
        {
            NativeMemory.Free(state);
        }

        ReadUntil(motion, sample => sample.Acceleration.X < -0.4f);
        s_key(0, Keypad4, 0, 0);
        ReadUntil(motion, IsFlat);
    }

    /// <summary>The middle button held, as on the desktop; the pointer alone and the left button tilt nothing.</summary>
    [Fact]
    public void TheMiddleButtonTiltsAVitaWithoutSensors()
    {
        s_hasGyroscope = false;
        HostServices host = Load();
        s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerPressed)] = 1;
        PointDown(0);
        Call("retro_run");
        PointDown(0x2000);
        Call("retro_run");
        Assert.False(host.Motion!.HasSensors);
        Assert.Single(host.Input!.GetTouches(false));

        s_input.Clear();
        s_input[(RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseMiddle)] = 1;
        PointDown(0x100); // a jump to (0, 0) is a pointer outside the picture (RetroInput)
        Call("retro_run");
        PointDown(0x100 - 0x3FFF); // 136 of the picture's 544 lines up: the top edge by 27 degrees
        Call("retro_run");
        ReadUntil(host.Motion, sample => sample.Acceleration.Y < -0.4f);
        Assert.Empty(host.Input.GetTouches(false));
        Assert.Equal(RetroDeviceApi.DevicePointer, s_lastDevice);
    }

    private static void PointDown(short y) => s_input[(RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerY)] = y;

    private static bool IsFlat(MotionSample sample) => Vector3.Distance(new Vector3(0, 0, -1), sample.Acceleration) < 1e-2f;

    /// <summary>The Vita takes a moment to tilt.</summary>
    private static void ReadUntil(IMotionSource motion, Func<MotionSample, bool> expected)
    {
        Assert.True(motion.HasSensors);
        var samples = new MotionSample[64];
        MotionSample last = default;
        Assert.True(SpinWait.SpinUntil(() =>
        {
            int count = motion.ReadSamples(samples);
            last = count > 0 ? samples[count - 1] : last;
            return count > 0 && expected(last);
        }, TimeSpan.FromMinutes(3)), last.ToString());
    }
}
