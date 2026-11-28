namespace VitaSharp.Mobile.Core.Ui;

/// <summary>
/// The app's colours (docs/android/mockups: dark surfaces, one blue accent), in one place: the MAUI pages' palette
/// (src/VitaSharp.Android/Ui/Theme.cs) and the game screen's Android views (pause menu, loading screen) both read them,
/// so a screen cannot drift from the others with a colour of its own. "#RRGGBB" or "#AARRGGBB".
/// </summary>
public static class AppColors
{
    public const string Background = "#0E1116";
    public const string Surface = "#171B22";
    public const string SurfaceHigh = "#1E2A40";
    public const string Highlight = "#1A2233";
    public const string HighlightBorder = "#2B3A55";
    public const string Border = "#232A35";
    public const string BorderStrong = "#2A313D";
    public const string Text = "#E8ECF2";
    public const string TextSoft = "#C9D1DC";
    public const string Muted = "#9AA4B2";
    public const string Faint = "#6B7584";
    public const string Accent = "#6E9BFF";
    public const string AccentSoft = "#9DB4E8";
    public const string OnAccent = "#0B1220";
    public const string Track = "#2A3550";
    public const string Gold = "#E2B13C";
    public const string Danger = "#FF8A8A";
    public const string Ok = "#7FD6A4";

    /// <summary>The game screen's panels over the game (pause menu, loading screen) and their outline.</summary>
    public const string Panel = "#12161C";
    public const string PanelBorder = "#262E3A";

    /// <summary>The dimmed game behind a panel.</summary>
    public const string Backdrop = "#A6060810";

    /// <summary>The game's start-up picture behind the loading screen's panel: dimmed to this opacity (0-1), so the
    /// panel's text stays readable over any picture.</summary>
    public const float PictureOpacity = 0.38f;
}
