using SkiaSharp;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Localization;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The system's power menu over the game (Kernel/SystemPowerMenu.cs: POWER held 2 s with a game booted without the
/// firmware's shell, where the system opens the menu the shell opens): "Cancel" and "Power Off" (red, with its
/// sign) side by side, 340 x 92 each and 40 apart on the console's 960 x 544 screen, the highlighted one outlined.
/// Drawn on the CPU (SkiaSharp) and shown through the renderer's center overlay while the
/// menu is open; the controller drives it (the system reads the buttons, not the window).
/// </summary>
public static class PowerMenuOverlay
{
    private static readonly PowerMenuItem[] s_items = [PowerMenuItem.Cancel, PowerMenuItem.PowerOff];

    /// <summary>The menu (its highlighted choice, in the system language) as opaque BGRA bytes, scaled to a window
    /// <paramref name="windowHeight"/> pixels high.</summary>
    public static (byte[] Bgra, int Width, int Height) Render(SystemPowerMenu menu, int windowHeight)
    {
        float scale = Math.Clamp(windowHeight / 544f, 1f, 3f);
        float pad = 14 * scale;
        float gap = 40 * scale;
        float buttonWidth = 340 * scale;
        float buttonHeight = 92 * scale;
        int width = (int)(pad * 2 + buttonWidth * s_items.Length + gap * (s_items.Length - 1));
        int height = (int)(pad * 2 + buttonHeight);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x1B, 0x1F, 0x27));
            using var plain = new SKPaint { Color = new SKColor(0x2A, 0x30, 0x3B), IsAntialias = true };
            using var red = new SKPaint { Color = new SKColor(0xC6, 0x28, 0x28), IsAntialias = true };
            using var line = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 3 * scale, StrokeCap = SKStrokeCap.Round };
            for (int index = 0; index < s_items.Length; index++)
            {
                PowerMenuItem item = s_items[index];
                var rect = SKRect.Create(pad + index * (buttonWidth + gap), pad, buttonWidth, buttonHeight);
                canvas.DrawRoundRect(rect, 10 * scale, 10 * scale, item == PowerMenuItem.PowerOff ? red : plain);
                if (item == menu.Selected)
                {
                    canvas.DrawRoundRect(rect, 10 * scale, 10 * scale, line);
                }

                string text = menu.Text(item);
                using SKTypeface typeface = TypefaceFor(text);
                using var words = new SKPaint { Color = SKColors.White, IsAntialias = true, Typeface = typeface, TextSize = 24 * scale };
                float sign = item == PowerMenuItem.PowerOff ? 40 * scale : 0;
                float room = buttonWidth - 32 * scale - sign;
                float measured = words.MeasureText(text);
                if (measured > room)
                {
                    words.TextSize *= room / measured; // a long word in some language: smaller, never cut
                    measured = room;
                }

                float left = rect.MidX - (measured + sign) / 2;
                if (sign > 0)
                {
                    DrawPowerSign(canvas, left + 12 * scale, rect.MidY, 11 * scale, line);
                }

                canvas.DrawText(text, left + sign, rect.MidY + words.TextSize * 0.36f, words);
            }
        }

        return (bitmap.Bytes, width, height);
    }

    /// <summary>The host's default typeface, or one with the letters of <paramref name="text"/> when it has none for
    /// them (the console's languages include Japanese, Korean, Chinese and Russian).</summary>
    private static SKTypeface TypefaceFor(string text)
    {
        SKTypeface normal = SKTypeface.FromFamilyName(null, SKFontStyle.Normal);
        foreach (System.Text.Rune letter in text.EnumerateRunes())
        {
            if (!normal.ContainsGlyph(letter.Value) && SKFontManager.Default.MatchCharacter(letter.Value) is { } other)
            {
                normal.Dispose();
                return other;
            }
        }

        return normal;
    }

    /// <summary>The power sign: an open ring with a bar at its top.</summary>
    private static void DrawPowerSign(SKCanvas canvas, float x, float y, float radius, SKPaint line)
    {
        using var ring = new SKPath();
        ring.AddArc(new SKRect(x - radius, y - radius, x + radius, y + radius), -50, 280);
        canvas.DrawPath(ring, line);
        canvas.DrawLine(x, y - radius * 1.2f, x, y - radius * 0.1f, line);
    }
}
