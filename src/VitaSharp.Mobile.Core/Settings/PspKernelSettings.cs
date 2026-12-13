using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Localization;

namespace VitaSharp.Mobile.Core.Settings;

/// <summary>
/// "Kernel do PSP" in Ajustes (<see cref="AppPreferences.PspKernel"/>), the desktop launcher's option of the same name
/// with the desktop's values and texts (<see cref="PspKernelChoice"/>).
/// </summary>
public static class PspKernelSettings
{
    /// <summary>The default: the console's firmware when the user's file is there, else the reimplementation.</summary>
    public const string Auto = "auto";

    /// <summary>The picker's choices, in the desktop's order.</summary>
    public static IReadOnlyList<Choice> Choices =>
    [
        new(Auto, Loc.Get("PspKernelAuto")),
        new(PspKernelChoice.SettingName(PspKernelSetting.Firmware), Loc.Get("PspKernelFirmware")),
        new(PspKernelChoice.SettingName(PspKernelSetting.Reimplementation), Loc.Get("PspKernelReimplementation")),
    ];

    /// <summary>The row's text for a setting; a value this build does not know runs as automatic.</summary>
    public static string Label(string? value)
    {
        return SettingsChoices.LabelOf(Choices, PspKernelChoice.SettingName(Parse(value)));
    }

    /// <summary>EmulatorOptions.PspKernel for a setting: automatic is no choice (null), so that VITASHARP_PSP_KERNEL in
    /// config/env.txt still works, as it did before the option existed; a chosen source wins over it.</summary>
    public static PspKernelSetting? Option(string? value)
    {
        PspKernelSetting setting = Parse(value);
        return setting == PspKernelSetting.Auto ? null : setting;
    }

    /// <summary>The line under the row, as the desktop's: the source in use and why, or what the chosen firmware is
    /// missing (<paramref name="fsRoot"/>: the data folder's fs, next to keys).</summary>
    public static string Status(string? value, string fsRoot)
    {
        PspKernelChoice choice;
        try
        {
            choice = PspKernelChoice.Resolve(Parse(value), fsRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message; // the user's file is there but cannot be read: the settings page still opens
        }

        if (choice.IsError)
        {
            return Loc.Format("PspKernelMissing", choice.Reason);
        }

        string source = Loc.Get(choice.Source == PspKernelSourceKind.Firmware ? "PspKernelFirmware" : "PspKernelReimplementation");
        return Loc.Format("PspKernelInUse", source, choice.Reason);
    }

    private static PspKernelSetting Parse(string? value) => PspKernelChoice.ParseSetting(value) ?? PspKernelSetting.Auto;
}
