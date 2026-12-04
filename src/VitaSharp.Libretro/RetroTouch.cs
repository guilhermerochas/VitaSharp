using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's pointer as the Vita's two touch panels. Fingers (or the left mouse button) are on the screen; they are on
/// the rear panel while the pad's R2 is held, which the handheld does not have, and so is the pointer while the right
/// mouse button is held, as in the desktop app.
/// </summary>
internal sealed unsafe class RetroTouch
{
    private readonly TouchSampler _front = new();
    private readonly TouchSampler _back = new();
    private int _frontCount, _backCount;

    /// <summary>R2 has the fingers on the rear panel, so it is not the game's.</summary>
    public bool HasR2 { get; private set; }

    /// <summary>The recent contacts of a panel.</summary>
    public TouchSampler Panel(bool back) => back ? _back : _front;

    /// <summary>Takes the fingers from the frontend (retro_input_state_t), once per retro_run, after everything else that is
    /// read of it: RetroArch on Windows (winraw_input.c) keeps the mouse's place on the screen only while the pointer is the
    /// device asked for last, and adds up movements otherwise.</summary>
    public void Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, SystemDialogs dialogs)
    {
        bool rightButton = input(0, RetroDeviceApi.DeviceMouse, 0, RetroDeviceApi.MouseRight) != 0;
        bool rear = input(0, RetroApi.DeviceJoypad, 0, (uint)RetroPadButton.R2) != 0;
        Span<TouchPoint> fingers = stackalloc TouchPoint[TouchSampler.MaxContacts];
        int count = 0;
        // a frontend with one pointer may answer every index with it: the count, where it has one, says how many there are
        int said = input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerCount);
        int most = said > 0 ? Math.Min(said, fingers.Length) : fingers.Length;
        while (count < most && input(0, RetroDeviceApi.DevicePointer, (uint)count, RetroDeviceApi.PointerPressed) != 0)
        {
            fingers[count] = Point(input, (uint)count);
            count++;
        }

        HasR2 = rear && count > 0;
        if (count == 0 && rightButton
            && input(0, RetroDeviceApi.DevicePointer, 0, RetroDeviceApi.PointerIsOffscreen) == 0)
        {
            fingers[0] = Point(input, 0);
            count = 1;
            rear = true;
        }

        if (dialogs.TakesTouch(rear ? [] : fingers[..count]))
        {
            count = 0;
        }

        Record(_front, rear ? [] : fingers[..count], ref _frontCount);
        Record(_back, rear ? fingers[..count] : [], ref _backCount);
    }

    private static void Record(TouchSampler panel, ReadOnlySpan<TouchPoint> fingers, ref int before)
    {
        if (fingers.Length > 0 || before > 0)
        {
            panel.Record(fingers);
        }

        before = fingers.Length;
    }

    /// <summary>-0x7fff..0x7fff across the picture to 0..1.</summary>
    public static TouchPoint Point(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, uint index)
    {
        float x = input(0, RetroDeviceApi.DevicePointer, index, RetroDeviceApi.PointerX);
        float y = input(0, RetroDeviceApi.DevicePointer, index, RetroDeviceApi.PointerY);
        return new TouchPoint((int)index, Math.Clamp((x + 0x7FFF) / 0xFFFE, 0, 1), Math.Clamp((y + 0x7FFF) / 0xFFFE, 0, 1));
    }
}
