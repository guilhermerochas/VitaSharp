using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The frontend's retro_input_state_t as the core asks it: with the mouse's buttons it may keep to itself
/// (<see cref="HostPointer"/>), and the first presses of each button in the log, to tell a button that does not arrive from one the
/// game does not use. A key has no name there: it may be a text's.
/// <para>A pointer outside the picture is (0, 0) in RetroArch 1.15, which is also the picture's middle, and it does not say that it is
/// outside: a jump there is an answer of <see cref="RetroDeviceApi.PointerIsOffscreen"/> here.</para></summary>
internal static unsafe class RetroInput
{
    /// <summary>How many presses of each button are in the log.</summary>
    internal const int LoggedPresses = 3;

    /// <summary>A pointer farther from the middle than this does not get there in one frame.</summary>
    private const int Jump = 0x800;

    private static readonly Dictionary<(uint Port, uint Device, uint Index, uint Id), (int Presses, bool IsHeld)> s_buttons = [];
    private static delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> s_frontend;
    private static int s_keys;

    /// <summary>The pointer was last seen near the picture's middle.</summary>
    private static bool s_isNearMiddle = true;

    /// <summary>The callback the core uses; null when the frontend gave none.</summary>
    public static delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> Over(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> frontend)
    {
        s_frontend = frontend;
        return frontend == null ? null : &State;
    }

    /// <summary>Another game: its first presses are in the log again.</summary>
    public static void Forget()
    {
        s_buttons.Clear();
        s_keys = 0;
        s_isNearMiddle = true;
    }

    /// <summary>A key went down.</summary>
    public static void KeyPressed()
    {
        if (s_keys < LoggedPresses)
        {
            s_keys++;
            Log.Info("libretro: input: keyboard: a key");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static short State(uint port, uint device, uint index, uint id)
    {
        short value = s_frontend(port, device, index, id);
        switch (device)
        {
            case RetroDeviceApi.DeviceMouse when id is not (RetroDeviceApi.MouseX or RetroDeviceApi.MouseY):
                if (value == 0 && port == 0 && HostPointer.IsHeld(id))
                {
                    value = 1;
                }

                Note(port, device, index, id, value != 0);
                break;
            case RetroDeviceApi.DevicePointer when id == RetroDeviceApi.PointerIsOffscreen && index == 0 && value == 0:
                value = IsOutside() ? (short)1 : (short)0;
                break;
            case RetroApi.DeviceJoypad:
                Note(port, device, index, id, value != 0);
                break;
            case RetroApi.DeviceAnalog when index != RetroApi.AnalogButton:
                Note(port, device, index, id, Math.Abs((int)value) > 0x4000);
                break;
        }

        return value;
    }

    private static bool IsOutside()
    {
        int x = s_frontend(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerX);
        int y = s_frontend(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerY);
        if (x == 0 && y == 0 && s_frontend(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerPressed) == 0)
        {
            return !s_isNearMiddle;
        }

        s_isNearMiddle = Math.Max(Math.Abs(x), Math.Abs(y)) <= Jump;
        return false;
    }

    private static void Note(uint port, uint device, uint index, uint id, bool isHeld)
    {
        (int Presses, bool IsHeld) before = s_buttons.GetValueOrDefault((port, device, index, id));
        if (before.IsHeld == isHeld)
        {
            return;
        }

        s_buttons[(port, device, index, id)] = (before.Presses + (isHeld ? 1 : 0), isHeld);
        if (isHeld && before.Presses < LoggedPresses)
        {
            string source = device == RetroDeviceApi.DeviceMouse ? "mouse" : $"controller {port + 1}";
            string button = device switch
            {
                RetroDeviceApi.DeviceMouse => $"button {id}",
                RetroApi.DeviceAnalog => $"{(index == RetroApi.AnalogLeft ? "left" : "right")} stick {(id == RetroApi.AnalogX ? "X" : "Y")}",
                _ => ((RetroPadButton)id).ToString(),
            };
            Log.Info($"libretro: input: {source}: {button}");
        }
    }
}
