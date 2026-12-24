using SkiaSharp;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Localization;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The system's power menu over the game (Kernel/SystemPowerMenu.cs: POWER held 2 s with a game booted without the
/// firmware's shell, where the system opens the menu the shell opens): "Standby" and "Power Off" one above the other,
/// the highlighted one marked. Drawn on the CPU (SkiaSharp) and shown through the renderer's center overlay while the
/// menu is open; the controller drives it (the system reads the buttons, not the window).
/// </summary>
public static class PowerMenuOverlay
{
    private static readonly PowerMenuItem[] s_items = [PowerMenuItem.Standby, PowerMenuItem.PowerOff];

    /// <summary>The menu (its highlighted choice, in the system language) as opaque BGRA bytes, scaled to a window
    /// <paramref name="windowHeight"/> pixels high.</summary>
    public static (byte[] Bgra, int Width, int Height) Render(SystemPowerMenu menu, int windowHeight)
    {
        float scale = Math.Clamp(windowHeight / 544f, 1f, 3f);
        int width = (int)(320 * scale);
        int pad = (int)(14 * scale);
        int rowHeight = (int)(48 * scale);
        int height = pad * 2 + rowHeight * s_items.Length;
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(0x1B, 0x1F, 0x27));
            using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var row = new SKPaint { Color = new SKColor(0x2A, 0x30, 0x3B), IsAntialias = true };
            using var accent = new SKPaint { Color = new SKColor(0x3D, 0x8B, 0xFD), IsAntialias = true };
            using var font = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Normal), 18 * scale);
            for (int index = 0; index < s_items.Length; index++)
            {
                PowerMenuItem item = s_items[index];
                var rect = new SKRect(pad, pad + index * rowHeight + 3 * scale, width - pad, pad + (index + 1) * rowHeight - 3 * scale);
                canvas.DrawRoundRect(rect, 6 * scale, 6 * scale, item == menu.Selected ? accent : row);
                string text = menu.Text(item);
                canvas.DrawText(text, rect.Left + 16 * scale, rect.MidY + 6 * scale, font, white);
            }
        }

        return (bitmap.Bytes, width, height);
    }
}
