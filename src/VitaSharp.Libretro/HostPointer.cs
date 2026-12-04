using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>What the frontend does not say of the computer's mouse. Windows only: elsewhere nothing is known.</summary>
internal static partial class HostPointer
{
    private const int RightKey = 2, MiddleKey = 4; // VK_RBUTTON, VK_MBUTTON
    private const int SwappedButtons = 23; // SM_SWAPBUTTON

    /// <summary>The system shows its own pointer: RetroArch hides it in full screen (tests answer for it).</summary>
    internal static Func<bool> IsShown { get; set; } = IsShownByWindows;

    /// <summary>The button (RETRO_DEVICE_ID_MOUSE_*) is held in the frontend's window (tests answer for it). RetroArch's dinput driver
    /// gives no mouse button to a player whose "mouse index" is not 0.</summary>
    internal static Func<uint, bool> IsHeld { get; set; } = IsHeldInWindows;

    /// <summary>For the log: where the system has the pointer, in the pixels of the frontend's window, and whether it shows it.</summary>
    internal static Func<string> Place { get; set; } = PlaceInWindows;

    private static string PlaceInWindows()
    {
        nint window = OperatingSystem.IsWindows() ? GetForegroundWindow() : 0;
        if (window == 0 || !GetCursorPos(out Point cursor) || !ScreenToClient(window, ref cursor) || !GetClientRect(window, out Rectangle client))
        {
            return "the system's is not known";
        }

        return $"the system's {cursor.X}, {cursor.Y} in a window of {client.Right}x{client.Bottom}, {(IsShown() ? "shown" : "hidden")}";
    }

    private static bool IsShownByWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
        return GetCursorInfo(ref cursor) && cursor.Flags != 0; // shown, or suppressed because a finger is in use
    }

    private static bool IsHeldInWindows(uint button)
    {
        if (!OperatingSystem.IsWindows() || button is not (RetroDeviceApi.MouseRight or RetroDeviceApi.MouseMiddle))
        {
            return false;
        }

        int key = button == RetroDeviceApi.MouseMiddle ? MiddleKey : RightKey - (GetSystemMetrics(SwappedButtons) != 0 ? 1 : 0);
        if (GetAsyncKeyState(key) >= 0)
        {
            return false;
        }

        _ = GetWindowThreadProcessId(GetForegroundWindow(), out uint process);
        return process == (uint)Environment.ProcessId;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorInfo(ref CursorInfo cursor);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ScreenToClient(nint window, ref Point point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(nint window, out Rectangle rectangle);

    /// <summary>POINT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    /// <summary>RECT.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>CURSORINFO.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public nint Cursor;
        public int X;
        public int Y;
    }
}
