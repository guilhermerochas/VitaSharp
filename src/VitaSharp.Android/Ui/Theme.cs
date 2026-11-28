using MauiReactor;
using AppColors = VitaSharp.Mobile.Core.Ui.AppColors;

namespace VitaSharp.Android.Ui;

/// <summary>The palette of docs/android/mockups: dark surfaces, one blue accent (the values: Mobile.Core AppColors,
/// shared with the game screen's Android views).</summary>
public static class Palette
{
    public static readonly Color Background = Color.FromArgb(AppColors.Background);
    public static readonly Color Surface = Color.FromArgb(AppColors.Surface);
    public static readonly Color SurfaceHigh = Color.FromArgb(AppColors.SurfaceHigh);
    public static readonly Color Highlight = Color.FromArgb(AppColors.Highlight);
    public static readonly Color HighlightBorder = Color.FromArgb(AppColors.HighlightBorder);
    public static readonly Color Border = Color.FromArgb(AppColors.Border);
    public static readonly Color BorderStrong = Color.FromArgb(AppColors.BorderStrong);
    public static readonly Color Text = Color.FromArgb(AppColors.Text);
    public static readonly Color TextSoft = Color.FromArgb(AppColors.TextSoft);
    public static readonly Color Muted = Color.FromArgb(AppColors.Muted);
    public static readonly Color Faint = Color.FromArgb(AppColors.Faint);
    public static readonly Color Accent = Color.FromArgb(AppColors.Accent);
    public static readonly Color AccentSoft = Color.FromArgb(AppColors.AccentSoft);
    public static readonly Color OnAccent = Color.FromArgb(AppColors.OnAccent);
    public static readonly Color Track = Color.FromArgb(AppColors.Track);
    public static readonly Color Gold = Color.FromArgb(AppColors.Gold);
    public static readonly Color Danger = Color.FromArgb(AppColors.Danger);
    public static readonly Color Ok = Color.FromArgb(AppColors.Ok);
}

/// <summary>Font aliases registered in MauiProgram (Sora for headings, Inter for text).</summary>
public static class Fonts
{
    public const string Inter = "Inter", InterMedium = "InterMedium", InterSemiBold = "InterSemiBold";
    public const string SoraSemiBold = "SoraSemiBold", SoraBold = "SoraBold";
}

/// <summary>Default styles: every page dark, every label Inter in the text colour.</summary>
public sealed class VitaTheme : Theme
{
    protected override void OnApply()
    {
        ContentPageStyles.Default = _ => _.BackgroundColor(Palette.Background);
        NavigationPageStyles.Default = _ => _.BarBackgroundColor(Palette.Background).BarTextColor(Palette.Text);
        LabelStyles.Default = _ => _.FontFamily(Fonts.Inter).TextColor(Palette.Text).FontSize(14);
        ButtonStyles.Default = _ => _.FontFamily(Fonts.InterSemiBold).FontSize(15).CornerRadius(16)
            .BackgroundColor(Palette.Accent).TextColor(Palette.OnAccent).Padding(18, 12);
        EntryStyles.Default = _ => _.FontFamily(Fonts.Inter).FontSize(15).TextColor(Palette.Text).PlaceholderColor(Palette.Muted);
        SwitchStyles.Default = _ => _.OnColor(Palette.Accent).ThumbColor(Palette.Text);
        ProgressBarStyles.Default = _ => _.ProgressColor(Palette.Accent);
        ActivityIndicatorStyles.Default = _ => _.Color(Palette.Accent);
    }
}
