using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using VitaSharp.Mobile.Core.Ui;

namespace VitaSharp.Tests;

/// <summary>
/// The app's colours live in one place (<see cref="AppColors"/>): the MAUI pages' palette (Ui/Theme.cs) and the game
/// screen's loading screen read them, so the loading screen of the ARM code precompilation and the shader cache looks
/// like the other screens (it had colours of its own, the platform's grey button and its default bar). The Android
/// project does not build on the desktop: its sources are read.
/// </summary>
public sealed partial class AndroidThemeColorsTests
{
    private static string Root([CallerFilePath] string source = "")
    {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitaSharp.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("VitaSharp.sln not found above " + source);
    }

    private static string AndroidSource(params string[] parts) => File.ReadAllText(Path.Combine([Root(), "src", "VitaSharp.Android", .. parts]));

    [GeneratedRegex("\"#[0-9A-Fa-f]{6,8}\"")]
    private static partial Regex ColourLiteral();

    [Fact]
    public void LoadingScreenHasNoColourOfItsOwnNorPlatformDefaultWidgets()
    {
        string source = AndroidSource("Platforms", "Android", "Game", "GameActivity.LoadingScreen.cs");
        Assert.Empty(ColourLiteral().Matches(source));
        Assert.DoesNotContain("Color.Black", source, StringComparison.Ordinal);
        // the platform's grey button and its default-coloured bar are not the app's components
        Assert.DoesNotContain("new Button(", source, StringComparison.Ordinal);
        Assert.Contains("ProgressTintList", source, StringComparison.Ordinal);
        // the app's fonts (the pause menu's typefaces)
        Assert.Contains("Sora", source, StringComparison.Ordinal);
        Assert.Contains("Inter", source, StringComparison.Ordinal);
    }

    [Fact]
    public void MauiPaletteReadsTheSharedColours()
    {
        string theme = AndroidSource("Ui", "Theme.cs");
        string palette = theme[theme.IndexOf("public static class Palette", StringComparison.Ordinal)..theme.IndexOf("public static class Fonts", StringComparison.Ordinal)];
        Assert.Empty(ColourLiteral().Matches(palette));
        foreach (System.Reflection.FieldInfo field in typeof(AppColors).GetFields())
        {
            if (field.FieldType == typeof(string) && !field.Name.StartsWith("Panel", StringComparison.Ordinal) && field.Name != nameof(AppColors.Backdrop))
            {
                Assert.Contains($"AppColors.{field.Name})", palette, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void SharedColoursAreValidHexColours()
    {
        foreach (System.Reflection.FieldInfo field in typeof(AppColors).GetFields())
        {
            if (field.GetValue(null) is string value)
            {
                Assert.Matches("^#([0-9A-F]{6}|[0-9A-F]{8})$", value);
            }
        }

        Assert.InRange(AppColors.PictureOpacity, 0.1f, 0.9f);
    }
}
