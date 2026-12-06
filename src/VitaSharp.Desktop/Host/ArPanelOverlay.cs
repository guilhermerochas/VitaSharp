using SkiaSharp;
using System.Numerics;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// The "Ambiente AR virtual" panel of "Ativar cartas VR" (<see cref="ArPanel"/>) drawn on the CPU like the trophy card
/// (<see cref="TrophyToast"/>) and shown on the right of the game window through
/// <see cref="VitaSharp.Renderer.Vulkan.VulkanRenderer.SetSideOverlay"/> while it is open (Tab by default). The game keeps
/// running behind it and shows through: the renderer blends the panel at
/// <see cref="VitaSharp.Renderer.Vulkan.VulkanRenderer.SideOverlayOpacity"/> (the bytes here are opaque).
/// </summary>
public static class ArPanelOverlay
{
    private static readonly SKColor s_background = new(0x17, 0x1B, 0x22);
    private static readonly SKColor s_surface = new(0x23, 0x2A, 0x35);
    private static readonly SKColor s_accent = new(0x6E, 0x9B, 0xFF);
    private static readonly SKColor s_text = new(0xE8, 0xEC, 0xF2);
    private static readonly SKColor s_muted = new(0x9A, 0xA4, 0xB2);
    private static readonly SKColor s_warn = new(0xF2, 0xB4, 0x5A);

    /// <summary>The panel's scale for a window <paramref name="windowHeight"/> pixels tall (1x at 544 lines).</summary>
    public static float Scale(int windowHeight) => Math.Clamp(windowHeight / 544f, 1f, 3f);

    /// <summary>The panel as BGRA bytes (opaque) at <paramref name="scale"/>; null when Skia is missing. With
    /// <paramref name="cardsSwitch"/> the first row is the in-game switch "Ativar cartas VR neste jogo", and while it is
    /// off the table's controls are greyed.</summary>
    public static (byte[] Bgra, int Width, int Height)? Render(ArEnvironment environment, float scale, string toggleKey, ArCardsSwitch? cardsSwitch = null)
    {
        try
        {
            ArTableSnapshot snapshot = environment.Snapshot();
            int width = (int)Math.Ceiling(ArPanel.Width * scale);
            int height = (int)Math.Ceiling(ArPanel.Height * scale);
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var bitmap = new SKBitmap(info);
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(s_background);
                canvas.Scale(scale);
                using var title = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), 15);
                using var font = new SKFont(SKTypeface.Default, 12.5f);
                using var textPaint = new SKPaint { Color = s_text, IsAntialias = true };
                using var mutedPaint = new SKPaint { Color = s_muted, IsAntialias = true };
                canvas.DrawText(Loc.Get("ArPanelTitle"), ArPanel.Margin, 26, title, textPaint);

                DrawTopView(canvas, environment, snapshot, scale);
                for (int number = 1; number <= ArScene.CardCount; number++)
                {
                    ArCardView card = snapshot.Cards.First(c => c.Number == number);
                    DrawChip(canvas, font, number, card.OnTable, snapshot.Selected == number);
                }

                Button(canvas, font, ArPanel.AllButton, Loc.Get("ArPanelAll"), false);
                Button(canvas, font, ArPanel.NoneButton, Loc.Get("ArPanelNone"), false);
                Button(canvas, font, ArPanel.OnlySelectedButton, Loc.Get("ArPanelOnlySelected"), false);
                Button(canvas, font, ArPanel.RotateButton, Loc.Get("ArPanelRotate"), false);
                Button(canvas, font, ArPanel.LookButton, Loc.Get("ArPanelLook"), false);
                canvas.DrawText(Loc.Get("ArPanelDistance"), ArPanel.Margin, ArPanel.CloserButton.Y + 20, font, textPaint);
                Button(canvas, font, ArPanel.CloserButton, "-", false);
                Button(canvas, font, ArPanel.FartherButton, "+", false);
                string distance = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{snapshot.Goal.Distance * 100:0} cm");
                canvas.DrawText(distance, ArPanel.CloserButton.X + ArPanel.CloserButton.Width + 10, ArPanel.CloserButton.Y + 20, font, textPaint);
                canvas.DrawText(Loc.Get("ArPanelBackground"), ArPanel.Margin, ArPanel.DarkButton.Y + 20, font, textPaint);
                Button(canvas, font, ArPanel.DarkButton, Loc.Get("ArPanelDark"), snapshot.Background == ArBackground.Dark);
                Button(canvas, font, ArPanel.RoomButton, Loc.Get("ArPanelRoom"), snapshot.Background == ArBackground.Room);
                Button(canvas, font, ArPanel.WebcamButton, Loc.Get("ArPanelWebcam"), snapshot.Background == ArBackground.Webcam);
                if (environment.CardNotice != null)
                {
                    // the card PDF gave no card: say why (the player saves the cards as images)
                    using var warn = new SKPaint { Color = s_warn, IsAntialias = true };
                    canvas.DrawText(Loc.Get("ArPanelPdfNoCards"), ArPanel.Margin, ArPanel.Height - 18, font, warn);
                }
                else if (environment.WebcamMissing)
                {
                    // "Minha webcam atras" without a webcam picture: grey, and why
                    using var warn = new SKPaint { Color = s_warn, IsAntialias = true };
                    canvas.DrawText(Loc.Get("ArPanelNoWebcam"), ArPanel.Margin, ArPanel.Height - 18, font, warn);
                }
                else if (ArCardsInput.KeyNotice is { } takenKeys)
                {
                    // default keys of the cards mode bound to other controls in the player's profile: kept, said here
                    using var warn = new SKPaint { Color = s_warn, IsAntialias = true };
                    canvas.DrawText(Loc.Format("ArPanelKeysTaken", takenKeys), ArPanel.Margin, ArPanel.Height - 18, font, warn);
                }
                else
                {
                    canvas.DrawText(Loc.Format("ArPanelHint", toggleKey), ArPanel.Margin, ArPanel.Height - 18, font, mutedPaint);
                }
                bool enabled = cardsSwitch?.Enabled ?? true;
                if (!enabled)
                {
                    // off: the table's part is greyed (its controls do nothing until the switch is on)
                    using var veil = new SKPaint { Color = s_background.WithAlpha(190) };
                    canvas.DrawRect(new SKRect(0, ArPanel.TopView.Y - 4, ArPanel.Width, ArPanel.Height - 34), veil);
                }

                DrawSwitchRow(canvas, font, ArPanel.EnableRow, Loc.Get("ArPanelEnable"), enabled, cardsSwitch != null);
                if (cardsSwitch != null)
                {
                    // "Cliques e toques so para o jogo": every click is a front touch, the mouse moves nothing of the table
                    DrawSwitchRow(canvas, font, ArPanel.TouchOnlyRow, Loc.Get("ArPanelTouchOnly"), cardsSwitch.TouchOnly, true);
                }
            }

            return (bitmap.Bytes, width, height);
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException or InvalidOperationException)
        {
            Log.Warn($"AR cards: the panel could not be drawn: {e.Message}");
            return null;
        }
    }

    private static void DrawTopView(SKCanvas canvas, ArEnvironment environment, ArTableSnapshot snapshot, float scale)
    {
        ArPanelRect view = ArPanel.TopView;
        // rendered at the panel's pixel size, then drawn into the view's rectangle
        int width = Math.Max(1, (int)(view.Width * scale));
        int height = Math.Max(1, (int)(view.Height * scale));
        byte[] rgba = new byte[width * height * 4];
        environment.RenderTopView(rgba, width, height);
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using (var image = SKImage.FromPixelCopy(info, rgba))
        {
            canvas.DrawImage(image, new SKRect(view.X, view.Y, view.X + view.Width, view.Y + view.Height));
        }

        // the selected card's outline
        ArCardView selected = snapshot.Cards.First(c => c.Number == snapshot.Selected);
        if (selected.OnTable)
        {
            using var outline = new SKPaint { Color = s_accent, IsAntialias = true, IsStroke = true, StrokeWidth = 2 };
            using var path = new SKPath();
            float margin = ArScene.CardSize / 2 * 0.15f;
            float halfWidth = selected.HalfWidth + margin;
            float halfHeight = selected.HalfHeight + margin;
            float cos = MathF.Cos(selected.Rotation);
            float sin = MathF.Sin(selected.Rotation);
            (float U, float V)[] corners = [(-halfWidth, -halfHeight), (halfWidth, -halfHeight), (halfWidth, halfHeight), (-halfWidth, halfHeight)];
            for (int i = 0; i < corners.Length; i++)
            {
                Vector2 point = ArPanel.PanelPoint(selected.X + corners[i].U * cos - corners[i].V * sin, selected.Y + corners[i].U * sin + corners[i].V * cos);
                if (i == 0)
                {
                    path.MoveTo(point.X, point.Y);
                }
                else
                {
                    path.LineTo(point.X, point.Y);
                }
            }

            path.Close();
            canvas.DrawPath(path, outline);
        }

        // the Vita: where its lens is, and a line to where it looks
        Vector3 lens = snapshot.Pose.Position;
        Vector2 at = ArPanel.PanelPoint(lens.X, lens.Y);
        Vector2 target = ArPanel.PanelPoint(snapshot.Pose.TargetX, snapshot.Pose.TargetY);
        using var vita = new SKPaint { Color = s_accent, IsAntialias = true, StrokeWidth = 2 };
        canvas.Save();
        canvas.ClipRect(new SKRect(view.X, view.Y, view.X + view.Width, view.Y + view.Height));
        canvas.DrawLine(at.X, at.Y, target.X, target.Y, vita);
        canvas.DrawCircle(at.X, at.Y, 5, vita);
        canvas.DrawCircle(target.X, target.Y, 2.5f, vita);
        canvas.Restore();
    }

    private static void DrawSwitchRow(SKCanvas canvas, SKFont font, ArPanelRect row, string label, bool enabled, bool interactive)
    {
        using var fill = new SKPaint { Color = s_surface, IsAntialias = true };
        canvas.DrawRoundRect(new SKRoundRect(new SKRect(row.X, row.Y, row.X + row.Width, row.Y + row.Height), 10), fill);
        using var textPaint = new SKPaint { Color = interactive ? s_text : s_muted, IsAntialias = true };
        canvas.DrawText(label, row.X + 10, row.Y + 22, font, textPaint);
        // the switch: a pill, the knob on the right when on
        float right = row.X + row.Width - 10;
        var track = new SKRect(right - 40, row.Y + 7, right, row.Y + row.Height - 7);
        using var trackPaint = new SKPaint { Color = enabled ? s_accent : s_muted.WithAlpha(120), IsAntialias = true };
        canvas.DrawRoundRect(new SKRoundRect(track, track.Height / 2), trackPaint);
        using var knob = new SKPaint { Color = SKColors.White, IsAntialias = true };
        float knobX = enabled ? track.Right - track.Height / 2 : track.Left + track.Height / 2;
        canvas.DrawCircle(knobX, track.MidY, track.Height / 2 - 3, knob);
    }

    private static void DrawChip(SKCanvas canvas, SKFont font, int number, bool onTable, bool selected)
    {
        ArPanelRect chip = ArPanel.Chip(number);
        using var fill = new SKPaint { Color = s_surface, IsAntialias = true };
        canvas.DrawRoundRect(new SKRoundRect(new SKRect(chip.X, chip.Y, chip.X + chip.Width, chip.Y + chip.Height), 15), fill);
        if (selected)
        {
            using var ring = new SKPaint { Color = s_accent, IsAntialias = true, IsStroke = true, StrokeWidth = 2 };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(chip.X + 1, chip.Y + 1, chip.X + chip.Width - 1, chip.Y + chip.Height - 1), 14), ring);
        }

        ArPanelRect box = ArPanel.CheckBox(number);
        var square = new SKRect(box.X + 5, box.Y + 8, box.X + 19, box.Y + 22);
        using var boxPaint = new SKPaint { Color = onTable ? s_accent : s_muted, IsAntialias = true, IsStroke = !onTable, StrokeWidth = 1.5f };
        canvas.DrawRoundRect(new SKRoundRect(square, 3), boxPaint);
        using var textPaint = new SKPaint { Color = onTable ? s_text : s_muted, IsAntialias = true };
        canvas.DrawText(number.ToString("00", System.Globalization.CultureInfo.InvariantCulture), box.X + box.Width + 2, chip.Y + 20, font, textPaint);
    }

    private static void Button(SKCanvas canvas, SKFont font, ArPanelRect rect, string text, bool pressed)
    {
        using var fill = new SKPaint { Color = pressed ? s_accent.WithAlpha(70) : s_surface, IsAntialias = true };
        canvas.DrawRoundRect(new SKRoundRect(new SKRect(rect.X, rect.Y, rect.X + rect.Width, rect.Y + rect.Height), 9), fill);
        using var textPaint = new SKPaint { Color = s_text, IsAntialias = true };
        float textWidth;
        using (var measure = new SKPaint { Typeface = font.Typeface, TextSize = font.Size })
        {
            textWidth = measure.MeasureText(text);
        }

        canvas.DrawText(text, rect.X + (rect.Width - textWidth) / 2, rect.Y + 20, font, textPaint);
    }
}
