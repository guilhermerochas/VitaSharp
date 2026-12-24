using SkiaSharp;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The system's volume bar over the game (VitaSystem.SystemVolume.cs: a game booted without the firmware's shell, where
/// the system does what the shell does for the volume buttons): a speaker, the 30 steps of the volume filled up to the
/// current one and the number, or the speaker crossed out while muted. Drawn on the CPU (SkiaSharp) and shown through the
/// renderer's status overlay while the bar is open (2 s after the last step, as the shell keeps it).
/// </summary>
public static class VolumeBar
{
    private const int Steps = 30;

    /// <summary>The bar of <paramref name="indicator"/> as BGRA bytes (opaque), scaled to a window
    /// <paramref name="windowHeight"/> pixels high.</summary>
    public static (byte[] Bgra, int Width, int Height) Render(SystemVolumeIndicator indicator, int windowHeight)
    {
        float scale = Math.Clamp(windowHeight / 544f, 1f, 3f);
        int width = (int)(300 * scale);
        int height = (int)(36 * scale);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x20, 0x20, 0x24));
            float pad = 8 * scale;
            using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var dim = new SKPaint { Color = new SKColor(0x58, 0x5C, 0x66), IsAntialias = true };
            DrawSpeaker(canvas, pad, height / 2f, 10 * scale, white, indicator.Muted);
            float barLeft = pad + 26 * scale;
            float barRight = width - pad - 28 * scale;
            float stepWidth = (barRight - barLeft) / Steps;
            float top = height / 2f - 5 * scale;
            float bottom = height / 2f + 5 * scale;
            int filled = indicator.Muted ? 0 : Math.Clamp(indicator.Volume, 0, Steps);
            for (int step = 0; step < Steps; step++)
            {
                float left = barLeft + step * stepWidth;
                canvas.DrawRect(left, top, stepWidth - Math.Max(1f, scale), bottom - top, step < filled ? white : dim);
            }

            using var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), 14 * scale);
            string number = indicator.Muted ? "0" : Math.Clamp(indicator.Volume, 0, Steps).ToString(System.Globalization.CultureInfo.InvariantCulture);
            float numberWidth;
            using (var measure = new SKPaint { Typeface = font.Typeface, TextSize = font.Size })
            {
                numberWidth = measure.MeasureText(number);
            }

            canvas.DrawText(number, width - pad - numberWidth, height / 2f + 5 * scale, font, white);
        }

        return (bitmap.Bytes, width, height);
    }

    private static void DrawSpeaker(SKCanvas canvas, float left, float middle, float size, SKPaint paint, bool muted)
    {
        using var path = new SKPath();
        path.MoveTo(left, middle - size * 0.4f);
        path.LineTo(left + size * 0.5f, middle - size * 0.4f);
        path.LineTo(left + size * 1.1f, middle - size);
        path.LineTo(left + size * 1.1f, middle + size);
        path.LineTo(left + size * 0.5f, middle + size * 0.4f);
        path.LineTo(left, middle + size * 0.4f);
        path.Close();
        canvas.DrawPath(path, paint);
        using var stroke = new SKPaint { Color = paint.Color, IsAntialias = true, IsStroke = true, StrokeWidth = Math.Max(1.5f, size / 6f) };
        float x = left + size * 1.4f;
        if (muted)
        {
            canvas.DrawLine(x, middle - size * 0.5f, x + size, middle + size * 0.5f, stroke);
            canvas.DrawLine(x, middle + size * 0.5f, x + size, middle - size * 0.5f, stroke);
        }
        else
        {
            canvas.DrawArc(new SKRect(x - size * 0.6f, middle - size * 0.6f, x + size * 0.6f, middle + size * 0.6f), -50, 100, false, stroke);
        }
    }
}
