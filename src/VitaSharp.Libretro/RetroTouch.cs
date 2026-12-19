using VitaSharp.Core.Host;
using VitaSharp.Core.Input;

namespace VitaSharp.Libretro;

/// <summary>
/// The frontend's pointer as the Vita's two touch panels. Fingers (or the left mouse button) are on the screen; they are on
/// the rear panel while the pad's R2 is held, which the handheld does not have, and so is the pointer while the right
/// mouse button is held, as in the desktop app. The fingers on the controller's touch pad (<see cref="CoreTouchpad"/>) are added.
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
    /// <param name="input">The frontend's function.</param>
    /// <param name="dialogs">The system's dialogs: they have the fingers first.</param>
    /// <param name="touchpad">The controller's touch pad, on the panels it touches.</param>
    /// <returns>Whether the fingers are a dialog's.</returns>
    public bool Read(delegate* unmanaged[Cdecl]<uint, uint, uint, uint, short> input, SystemDialogs dialogs, in MappedInput touchpad)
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

        Span<TouchPoint> front = stackalloc TouchPoint[TouchSampler.MaxContacts], back = stackalloc TouchPoint[TouchSampler.MaxContacts];
        int frontCount = Join(rear ? [] : fingers[..count], touchpad.Front, touchpad.FrontCount, front);
        int backCount = Join(rear ? fingers[..count] : [], touchpad.Back, touchpad.BackCount, back);
        bool areDialogs = dialogs.TakesTouch(front[..frontCount]);
        if (areDialogs)
        {
            frontCount = backCount = 0;
        }

        Record(_front, front[..frontCount], ref _frontCount);
        Record(_back, back[..backCount], ref _backCount);
        return areDialogs;
    }

    /// <summary>The pointer's fingers and then the touch pad's, as many as fit.</summary>
    private static int Join(ReadOnlySpan<TouchPoint> pointer, in TouchContacts touchpad, int touchpadCount, Span<TouchPoint> all)
    {
        pointer.CopyTo(all);
        int count = pointer.Length;
        for (int index = 0; index < touchpadCount && count < all.Length; index++)
        {
            all[count++] = touchpad[index];
        }

        return count;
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
