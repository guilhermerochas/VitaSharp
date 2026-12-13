using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Mobile.Core.Settings;

/// <summary>
/// "Kernel do PSP" in Ajustes (<see cref="AppPreferences.PspKernel"/>), the desktop launcher's option of the same name
/// with the desktop's values and texts (<see cref="PspKernelChoice"/>).
/// </summary>
public static class PspKernelSettings
{
    /// <summary>The picker's choices, in the desktop's order.</summary>
    public static IReadOnlyList<Choice> Choices => [];

    /// <summary>The row's text for a setting.</summary>
    public static string Label(string? value)
    {
        return value ?? "";
    }

    /// <summary>EmulatorOptions.PspKernel for a setting.</summary>
    public static PspKernelSetting? Option(string? value)
    {
        return null;
    }

    /// <summary>The line under the row: the source in use, or what is missing.</summary>
    public static string Status(string? value, string fsRoot)
    {
        return "";
    }
}
