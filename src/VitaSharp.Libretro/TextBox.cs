using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The system's text entry (sceImeDialog), with the text above its keyboard.</summary>
internal sealed class TextBox(ImeDialogRequest request, Action<string?> done)
    : KeyboardBox(new TextEntry(request.Title, request.InitialText, request.MaxLength, request.Type, request.Multiline, request.Password), request.CircleConfirms)
{
    private const int PanelWidth = 720, TextSize = 22, LineHeight = 30;

    public override string Description => $"text, at most {Text.MaxLength} characters, type {Text.Type}";

    public override void Draw(DialogCanvas canvas)
    {
        const int Inner = PanelWidth - 2 * Margin;
        int lines = Text.Multiline ? 3 : 1, fieldHeight = lines * LineHeight + 12;
        Rectangle panel = canvas.Start(PanelWidth, Margin + 30 + fieldHeight + Margin / 2 + KeysHeight + 30);
        string title = canvas.Fit(Text.Title.Length > 0 ? Text.Title.Replace('\n', ' ') : Loc.Get("ImeTitle"), 18, Inner - 90);
        canvas.Text(title, panel.X + Margin, panel.Y + Margin + 12, 18, DialogCanvas.White, panel);
        string count = $"{Text.Text.Length}/{Text.MaxLength}";
        canvas.Text(count, panel.Right - Margin - canvas.Measure(count, 14), panel.Y + Margin + 12, 14, DialogCanvas.Muted, panel);

        var field = new Rectangle(panel.X + Margin, panel.Y + Margin + 30, Inner, fieldHeight);
        canvas.Fill(field, DialogCanvas.Field);
        DrawText(canvas, Rectangle.Inflate(field, -10, -6), lines);
        DrawKeys(canvas, panel, field.X, field.Bottom + Margin / 2, Inner);
    }

    protected override Action Confirmed()
    {
        string text = Text.Text;
        return () => Answer($"{text.Length} characters", text);
    }

    protected override Action Cancelled() => () => Answer("cancelled", null);

    private void Answer(string description, string? text)
    {
        Log.Info($"libretro: dialog: {description}");
        done(text);
    }

    /// <summary>The text with its caret in sight.</summary>
    private void DrawText(DialogCanvas canvas, Rectangle area, int visible)
    {
        string text = Text.Password ? new string('•', Text.Text.Length) : Text.Text;
        string[] lines = text.Split('\n');
        int caretLine = text.AsSpan(0, Text.Caret).Count('\n');
        int caretColumn = Text.Caret - (text.AsSpan(0, Text.Caret).LastIndexOf('\n') + 1);
        int first = Math.Max(0, caretLine - visible + 1);
        for (int i = first; i < Math.Min(lines.Length, first + visible); i++)
        {
            int baseline = area.Y + (i - first) * LineHeight + TextSize;
            float caret = i == caretLine ? canvas.Measure(lines[i][..caretColumn], TextSize) : 0;
            float left = area.X - Math.Max(0, caret - area.Width + 4);
            canvas.Text(lines[i], left, baseline, TextSize, DialogCanvas.White, area);
            if (i == caretLine)
            {
                canvas.Fill(new Rectangle((int)(left + caret), baseline - TextSize + 2, 2, TextSize + 4), DialogCanvas.Accent);
            }
        }
    }
}
