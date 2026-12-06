using System.Runtime.InteropServices;

namespace VitaSharp.Desktop.Host;

/// <summary>Windows: the keyboard's lock states, for the F8 capture's host key lines (GLFW passes NumLock only as a
/// modifier bit that Silk.NET drops).</summary>
static partial class WindowsKeyState
{
    const int VirtualKeyNumLock = 0x90;

    [LibraryImport("user32.dll")]
    private static partial short GetKeyState(int virtualKey);

    /// <summary>Whether NumLock is on (VK_NUMLOCK's toggle bit); false off Windows.</summary>
    public static bool IsNumLockOn() => OperatingSystem.IsWindows() && (GetKeyState(VirtualKeyNumLock) & 1) != 0;
}
