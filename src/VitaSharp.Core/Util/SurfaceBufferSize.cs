using System.Globalization;

namespace VitaSharp.Core.Util;

/// <summary>The size <see cref="EnvVars.AndroidSurfaceSize"/> asks for the game surface's buffers: "game" (the height of
/// the Vita's screen), "half" (of the view) or a height in pixels, in the view's proportions.</summary>
public static class SurfaceBufferSize
{
    private const int GameHeight = 544;

    /// <summary>The value in effect for <see cref="EnvVars.AndroidSurfaceSize"/> set to <paramref name="value"/>.</summary>
    /// <param name="value">The variable's value; null: unset.</param>
    /// <param name="phone">Whether the program runs on Android.</param>
    public static string? Asked(string? value, bool phone)
    {
        return value;
    }

    /// <summary>False = the buffers keep the view's size: no key, a value that is none of them, or a height that is not
    /// below the view's.</summary>
    public static bool TryChoose(string? asked, int viewWidth, int viewHeight, out int width, out int height)
    {
        width = viewWidth;
        height = viewHeight;
        string value = asked?.Trim().ToLowerInvariant() ?? "";
        int wanted = value switch
        {
            "game" => GameHeight,
            "half" => viewHeight / 2,
            _ => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pixels) ? pixels : 0,
        };
        if (wanted <= 0 || wanted >= viewHeight || viewWidth <= 0)
        {
            return false;
        }

        width = (int)Math.Round((double)viewWidth * wanted / viewHeight);
        height = wanted;
        return true;
    }
}
