using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>A message with its buttons, or without any until the game closes it, and the progress bar.</summary>
internal sealed class MessageBox : DialogBox
{
    private const int PanelWidth = 640, ButtonHeight = 42, Gap = 12, BarHeight = 12, HelpHeight = 26;

    /// <summary>The text's sizes: the largest one it fits the screen with.</summary>
    private static readonly float[] s_sizes = [22, 18, 14];

    private readonly MessageDialogRequest _request;
    private readonly Action<int> _done;
    private readonly Rectangle[] _buttons;
    private string _message;
    private int? _progress;
    private int _selected;

    public MessageBox(MessageDialogRequest request, Action<int> done)
        : base(request.CircleConfirms)
    {
        _request = request;
        _done = done;
        _buttons = new Rectangle[request.Buttons.Count];
        _message = request.Message;
        _progress = request.Progress;
        _selected = Math.Clamp(request.DefaultButton, 0, Math.Max(0, _buttons.Length - 1));
    }

    public override string Description => $"message, {_buttons.Length} buttons{(_progress != null ? ", progress" : "")}";

    public void SetProgress(int percent, string? message)
    {
        if (_progress != null)
        {
            _progress = Math.Clamp(percent, 0, 100);
        }

        _message = message ?? _message;
    }

    public override Action? Press(VitaButtons pressed)
    {
        if ((pressed & (VitaButtons.Left | VitaButtons.Up)) != 0)
        {
            Move(-1);
        }
        else if ((pressed & (VitaButtons.Right | VitaButtons.Down)) != 0)
        {
            Move(1);
        }

        if ((pressed & Enter) != 0)
        {
            return Choose(_selected);
        }

        return (pressed & Cancel) != 0 ? Choose(CancelButton()) : null;
    }

    public override Action? Touch(int x, int y) => Choose(Array.FindIndex(_buttons, button => button.Contains(x, y)));

    public override Action? Key(uint key, uint character, bool shift)
    {
        switch (key)
        {
            case RetroKeyboard.KeyLeft or RetroKeyboard.KeyUp:
                Move(-1);
                return null;
            case RetroKeyboard.KeyRight or RetroKeyboard.KeyDown or RetroKeyboard.KeyTab:
                Move(shift ? -1 : 1);
                return null;
            case RetroKeyboard.KeyReturn or RetroKeyboard.KeyKeypadEnter or ' ':
                return Choose(_selected);
            case RetroKeyboard.KeyEscape:
                return Choose(CancelButton());
            default:
                return null;
        }
    }

    public override void Draw(DialogCanvas canvas)
    {
        const int TextWidth = PanelWidth - 2 * Margin;
        // two short buttons side by side; a list of choices one below the other, as on the console
        bool stacked = _buttons.Length > 2 || _request.Buttons.Any(button => canvas.Measure(button.Label, 20) > 180);
        int rows = stacked ? _buttons.Length : Math.Min(1, _buttons.Length);
        int below = (_progress != null ? BarHeight + Gap : 0) + rows * (ButtonHeight + Gap) + HelpHeight;
        int room = DialogCanvas.Height - 4 * Margin - below;
        List<string> lines = [];
        float size = 0;
        int lineHeight = 0;
        foreach (float candidate in s_sizes)
        {
            size = candidate;
            lineHeight = (int)(size * 1.35f);
            lines = canvas.Wrap(_message, size, TextWidth);
            if (lines.Count * lineHeight <= room)
            {
                break;
            }
        }

        int most = room / lineHeight;
        if (lines.Count > most)
        {
            lines.RemoveRange(most, lines.Count - most);
            lines[^1] += "…";
        }

        Rectangle panel = canvas.Start(PanelWidth, Margin + lines.Count * lineHeight + Gap + below + Margin / 2);
        int y = panel.Y + Margin;
        foreach (string line in lines)
        {
            canvas.Text(line, panel.X + (panel.Width - canvas.Measure(line, size)) / 2, y + size, size, DialogCanvas.White, panel);
            y += lineHeight;
        }

        y += Gap;
        if (_progress is { } percent)
        {
            var bar = new Rectangle(panel.X + Margin, y, TextWidth, BarHeight);
            canvas.Fill(bar, DialogCanvas.Field);
            canvas.Fill(bar with { Width = bar.Width * percent / 100 }, DialogCanvas.Accent);
            y += BarHeight + Gap;
        }

        int width = stacked ? TextWidth : 200;
        int across = stacked ? 0 : width + Gap, down = stacked ? ButtonHeight + Gap : 0;
        int left = panel.X + (panel.Width - width - across * (_buttons.Length - 1)) / 2;
        for (int i = 0; i < _buttons.Length; i++)
        {
            _buttons[i] = new Rectangle(left + i * across, y + i * down, width, ButtonHeight);
            DrawButton(canvas, _buttons[i], _request.Buttons[i].Label, i == _selected);
        }

        string help = _buttons.Length == 0 ? Loc.Get("DlgHelpNoButtons")
            : _buttons.Length > 1 && CancelButton() >= 0 ? $"{EnterHelp}     {CancelHelp}" : EnterHelp;
        canvas.Text(help, panel.X + (panel.Width - canvas.Measure(help, 14)) / 2, panel.Bottom - Margin / 2, 14, DialogCanvas.Muted, panel);
    }

    private void Move(int by)
    {
        if (_buttons.Length > 0)
        {
            _selected = (_selected + by + _buttons.Length) % _buttons.Length;
        }
    }

    /// <summary>NO or Cancel; a lone button is also the one that closes; -1: no button cancels.</summary>
    private int CancelButton()
    {
        for (int i = 0; i < _buttons.Length; i++)
        {
            if (_request.Buttons[i].IsCancel || _buttons.Length == 1)
            {
                return i;
            }
        }

        return -1;
    }

    private Action? Choose(int index)
    {
        if (index < 0 || index >= _buttons.Length)
        {
            return null;
        }

        return () =>
        {
            Log.Info($"libretro: dialog: button {index + 1} of {_buttons.Length}");
            _done(index);
        };
    }
}
