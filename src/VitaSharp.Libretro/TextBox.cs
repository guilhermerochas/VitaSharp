using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The system's text entry with a keyboard on the screen: the pad chooses the keys, a finger or the mouse presses
/// them, and a real keyboard types directly. With the pad, Square deletes, Triangle is the space, L and R move the caret,
/// Select changes the keys and Start confirms.</summary>
internal sealed class TextBox : DialogBox
{
    private const int PanelWidth = 720, KeyHeight = 42, Gap = 6, Columns = 10, Rows = 4, TextSize = 22, LineHeight = 30;

    /// <summary>The sets of keys, four rows of ten.</summary>
    private static readonly string[] s_pages =
    [
        "1234567890qwertyuiopasdfghjkl-zxcvbnm,._",
        "1234567890QWERTYUIOPASDFGHJKL-ZXCVBNM,._",
        "!?\"'#$%&()*+/=<>[]{}:;@\\|^~`´°€£¥ªº¿¡§«»",
        "áàâãäåæçñßéèêëíìîïýÿóòôõöøœúùûüšžčćđłńśź",
        "ÁÀÂÃÄÅÆÇÑßÉÈÊËÍÌÎÏÝŸÓÒÔÕÖØŒÚÙÛÜŠŽČĆĐŁŃŚŹ",
    ];

    private static readonly (VitaButtons Button, Command Command)[] s_shortcuts =
    [
        (VitaButtons.Start, Command.Confirm), (VitaButtons.Square, Command.Delete), (VitaButtons.Triangle, Command.Space),
        (VitaButtons.LTrigger, Command.Left), (VitaButtons.RTrigger, Command.Right), (VitaButtons.Select, Command.Page),
    ];

    private readonly TextEntry _text;
    private readonly Action<string?> _done;
    private readonly Command[] _commands;
    private readonly Rectangle[] _keys = new Rectangle[Columns * Rows];
    private readonly Rectangle[] _commandKeys;
    private int _page;
    private int _row = 1;
    private int _column;

    public TextBox(ImeDialogRequest request, Action<string?> done)
        : base(request.CircleConfirms)
    {
        _text = new TextEntry(request.Title, request.InitialText, request.MaxLength, request.Type, request.Multiline, request.Password);
        _done = done;
        _commands = request.Multiline
            ? [Command.Page, Command.Space, Command.Left, Command.Right, Command.Delete, Command.NewLine, Command.Cancel, Command.Confirm]
            : [Command.Page, Command.Space, Command.Left, Command.Right, Command.Delete, Command.Cancel, Command.Confirm];
        _commandKeys = new Rectangle[_commands.Length];
    }

    /// <summary>The keys of the last row.</summary>
    private enum Command
    {
        Page,
        Space,
        Left,
        Right,
        Delete,
        NewLine,
        Cancel,
        Confirm,
    }

    public override string Description => $"text, at most {_text.MaxLength} characters, type {_text.Type}";

    public override Action? Press(VitaButtons pressed)
    {
        MoveSelection(pressed);
        if ((pressed & Enter) != 0)
        {
            return _row == Rows ? Run(_commands[_column]) : Type(_row * Columns + _column);
        }

        if ((pressed & Cancel) != 0)
        {
            return Run(Command.Cancel);
        }

        foreach ((VitaButtons button, Command command) in s_shortcuts)
        {
            if ((pressed & button) != 0)
            {
                return Run(command);
            }
        }

        return null;
    }

    public override Action? Touch(int x, int y)
    {
        int key = Array.FindIndex(_keys, area => area.Contains(x, y));
        if (key >= 0)
        {
            (_row, _column) = (key / Columns, key % Columns);
            return Type(key);
        }

        int command = Array.FindIndex(_commandKeys, area => area.Contains(x, y));
        return command >= 0 ? Run(_commands[command]) : null;
    }

    public override Action? Key(uint key, uint character, bool shift)
    {
        if (key is RetroKeyboard.KeyReturn or RetroKeyboard.KeyKeypadEnter)
        {
            return Run(shift && _text.Multiline ? Command.NewLine : Command.Confirm);
        }

        if (key == RetroKeyboard.KeyEscape)
        {
            return Run(Command.Cancel);
        }

        RetroKeyboard.Edit(_text, key, character);
        return null;
    }

    public override void Draw(DialogCanvas canvas)
    {
        const int Inner = PanelWidth - 2 * Margin;
        int lines = _text.Multiline ? 3 : 1, fieldHeight = lines * LineHeight + 12;
        Rectangle panel = canvas.Start(PanelWidth, Margin + 30 + fieldHeight + Margin / 2 + (Rows + 1) * (KeyHeight + Gap) + 30);
        string title = canvas.Fit(_text.Title.Length > 0 ? _text.Title.Replace('\n', ' ') : Loc.Get("ImeTitle"), 18, Inner - 90);
        canvas.Text(title, panel.X + Margin, panel.Y + Margin + 12, 18, DialogCanvas.White, panel);
        string count = $"{_text.Text.Length}/{_text.MaxLength}";
        canvas.Text(count, panel.Right - Margin - canvas.Measure(count, 14), panel.Y + Margin + 12, 14, DialogCanvas.Muted, panel);

        var field = new Rectangle(panel.X + Margin, panel.Y + Margin + 30, Inner, fieldHeight);
        canvas.Fill(field, DialogCanvas.Field);
        DrawText(canvas, Rectangle.Inflate(field, -10, -6), lines);

        int y = field.Bottom + Margin / 2, width = (Inner + Gap) / Columns - Gap;
        for (int i = 0; i < _keys.Length; i++)
        {
            char letter = s_pages[_page][i];
            _keys[i] = new Rectangle(field.X + i % Columns * (width + Gap), y + i / Columns * (KeyHeight + Gap), width, KeyHeight);
            DrawButton(canvas, _keys[i], letter.ToString(), i == _row * Columns + _column, _text.Accepts(letter));
        }

        y += Rows * (KeyHeight + Gap);
        width = (Inner + Gap) / _commands.Length - Gap;
        for (int i = 0; i < _commands.Length; i++)
        {
            _commandKeys[i] = new Rectangle(field.X + i * (width + Gap), y, width, KeyHeight);
            DrawButton(canvas, _commandKeys[i], Label(_commands[i]), _row == Rows && _column == i);
        }

        canvas.Text($"{CancelHelp}     □ ⌫     △ ␣     L ←     R →     SELECT {Label(Command.Page)}     START {Label(Command.Confirm)}",
            panel.X + Margin, panel.Bottom - 12, 14, DialogCanvas.Muted, panel);
    }

    /// <summary>The text with its caret in sight.</summary>
    private void DrawText(DialogCanvas canvas, Rectangle area, int visible)
    {
        string text = _text.Password ? new string('•', _text.Text.Length) : _text.Text;
        string[] lines = text.Split('\n');
        int caretLine = text.AsSpan(0, _text.Caret).Count('\n');
        int caretColumn = _text.Caret - (text.AsSpan(0, _text.Caret).LastIndexOf('\n') + 1);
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

    private void MoveSelection(VitaButtons pressed)
    {
        int across = (pressed & VitaButtons.Left) != 0 ? -1 : (pressed & VitaButtons.Right) != 0 ? 1 : 0;
        int down = (pressed & VitaButtons.Up) != 0 ? -1 : (pressed & VitaButtons.Down) != 0 ? 1 : 0;
        int keys = KeysIn(_row);
        _column = (_column + across + keys) % keys;
        _row = (_row + down + Rows + 1) % (Rows + 1);
        _column = _column * KeysIn(_row) / keys;
    }

    private int KeysIn(int row) => row == Rows ? _commands.Length : Columns;

    private Action? Type(int key)
    {
        _text.Insert(s_pages[_page][key].ToString());
        return null;
    }

    private Action? Run(Command command)
    {
        switch (command)
        {
            case Command.Page:
                _page = (_page + 1) % s_pages.Length;
                return null;
            case Command.Space:
                _text.Insert(" ");
                return null;
            case Command.Left:
                _text.Move(-1);
                return null;
            case Command.Right:
                _text.Move(1);
                return null;
            case Command.Delete:
                _text.Backspace();
                return null;
            case Command.NewLine:
                _text.Insert("\n");
                return null;
            case Command.Confirm:
                string text = _text.Text;
                return () => Answer($"{text.Length} characters", text);
            default:
                return () => Answer("cancelled", null);
        }
    }

    private void Answer(string description, string? text)
    {
        Log.Info($"libretro: dialog: {description}");
        _done(text);
    }

    private string Label(Command command) => command switch
    {
        Command.Page => s_pages[(_page + 1) % s_pages.Length].Substring(Columns, 3), // the set it changes to
        Command.Space => "␣",
        Command.Left => "←",
        Command.Right => "→",
        Command.Delete => "⌫",
        Command.NewLine => "↵",
        Command.Confirm => Loc.Get("DlgOk"),
        _ => Loc.Get("DlgCancel"),
    };
}
