using VitaSharp.Core.Hle.Font;
using VitaSharp.Core.Localization;

namespace VitaSharp.Core.Firmware;

/// <summary>
/// What the screens say while the system fonts are missing. They always offer the font package; where a font of this
/// device stands in for the PVF fonts (<see cref="HostFontCatalog"/>) the Vita system has its text, so they do not say
/// that nothing is shown.
/// </summary>
public static class FontNotices
{
    /// <summary>sa0 has no PVF fonts and a font of this device draws the Vita system's text instead.</summary>
    public static bool DeviceFontInUse(string fsRoot) => DeviceFontInUse(fsRoot, null);

    internal static bool DeviceFontInUse(string fsRoot, HostFontCatalog? device) =>
        FirmwareInfo.MissingSystemFonts(fsRoot).Contains("pvf")
        && (device ?? HostFontCatalog.ThisDevice).Find(HostFontGroup.Latin, false, false, false, out _) != null;

    /// <summary>The explanation beside "Install font package".</summary>
    public static string Needed(string fsRoot) => Loc.Get(DeviceFontInUse(fsRoot) ? "FwFontsNeededDevice" : "FwFontsNeeded");

    /// <summary>The line of the Vita system's card in the phone's library.</summary>
    public static string ShellCard(string fsRoot) => Loc.Get(DeviceFontInUse(fsRoot) ? "MShellFontsDevice" : "MShellFontsMissing");

    /// <summary>The note under the launcher's "Open Vita System" button.</summary>
    public static string Short(string fsRoot) => Loc.Get(DeviceFontInUse(fsRoot) ? "FontsNeededShortDevice" : "FontsNeededShort");

    /// <summary>The message when the app opens straight into the Vita system.</summary>
    public static string Toast(string fsRoot) => Loc.Get(DeviceFontInUse(fsRoot) ? "MFontsDeviceToast" : "MFontsMissingToast");

    /// <summary>The launcher's status line and its "System fonts" row.</summary>
    public static string Missing(string fsRoot) => Loc.Get(DeviceFontInUse(fsRoot) ? "FontsMissingDevice" : "FontsMissing");
}
