using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;

namespace VitaSharp.Libretro;

/// <summary>A text entry with a keyboard on the screen: the pad chooses the keys, a finger or the mouse presses them, and a
/// real keyboard types directly. With the pad, Square deletes, Triangle is the space, L and R move the caret, Select changes
/// the keys and Start confirms.</summary>
internal abstract class KeyboardBox : DialogBox
{
    protected const int KeysHeight = (Rows + 1) * (KeyHeight + Gap);

    private const int KeyHeight = 42, Gap = 6, Columns = 10, Rows = 4;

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

    private readonly Command[] _commands;
    private readonly Rectangle[] _keys = new Rectangle[Columns * Rows];
    private readonly Rectangle[] _commandKeys;
    private int _page;
    private int _row = 1;
    private int _column;

    protected KeyboardBox(TextEntry text, bool circleConfirms)
        : base(circleConfirms)
    {
        Text = text;
        _commands = text.Multiline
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

    /// <summary>The text being typed.</summary>
    protected TextEntry Text { get; }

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
            return Run(shift && Text.Multiline ? Command.NewLine : Command.Confirm);
        }

        if (key == RetroKeyboard.KeyEscape)
        {
            return Run(Command.Cancel);
        }

        return RetroKeyboard.Edit(Text, key, character) ? Edited() : null;
    }

    /// <summary>The text or its caret changed.</summary>
    protected virtual Action? Edited() => null;

    /// <summary>The player is done.</summary>
    protected abstract Action Confirmed();

    /// <summary>The player wants no text.</summary>
    protected abstract Action Cancelled();

    /// <summary>Draws the keys (<see cref="KeysHeight"/> high) and the pad's part in them below.</summary>
    protected void DrawKeys(DialogCanvas canvas, Rectangle panel, int x, int y, int width)
    {
        int keyWidth = (width + Gap) / Columns - Gap;
        for (int i = 0; i < _keys.Length; i++)
        {
            char letter = s_pages[_page][i];
            _keys[i] = new Rectangle(x + i % Columns * (keyWidth + Gap), y + i / Columns * (KeyHeight + Gap), keyWidth, KeyHeight);
            DrawButton(canvas, _keys[i], letter.ToString(), i == _row * Columns + _column, Text.Accepts(letter));
        }

        y += Rows * (KeyHeight + Gap);
        keyWidth = (width + Gap) / _commands.Length - Gap;
        for (int i = 0; i < _commands.Length; i++)
        {
            _commandKeys[i] = new Rectangle(x + i * (keyWidth + Gap), y, keyWidth, KeyHeight);
            DrawButton(canvas, _commandKeys[i], Label(_commands[i]), _row == Rows && _column == i);
        }

        canvas.Text($"{CancelHelp}     □ ⌫     △ ␣     L ←     R →     SELECT {Label(Command.Page)}     START {Label(Command.Confirm)}",
            x, y + KeyHeight + 18, 14, DialogCanvas.Muted, panel);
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

    private Action? Type(int key) => Text.Insert(s_pages[_page][key].ToString()) ? Edited() : null;

    private Action? Run(Command command)
    {
        switch (command)
        {
            case Command.Page:
                _page = (_page + 1) % s_pages.Length;
                return null;
            case Command.Space:
                return Text.Insert(" ") ? Edited() : null;
            case Command.Left:
                return Text.Move(-1) ? Edited() : null;
            case Command.Right:
                return Text.Move(1) ? Edited() : null;
            case Command.Delete:
                return Text.Backspace() ? Edited() : null;
            case Command.NewLine:
                return Text.Insert("\n") ? Edited() : null;
            case Command.Confirm:
                return Confirmed();
            default:
                return Cancelled();
        }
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
