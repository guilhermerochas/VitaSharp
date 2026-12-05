using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The system's dialogs (messages and their buttons, progress, text entry), the keyboard a game opens on its own screen
/// (SceIme) and the panel of the AR cards, over the game's picture, answered with the pad, the pointer or the keyboard. The
/// game runs on behind them, as on the console, so no call of the frontend waits for an answer; it gets no buttons meanwhile,
/// and no touches of theirs. The guest's threads open and close them, the frontend's thread draws them and takes the input.
/// The log has the kind of each dialog and its answer, never a typed text.
/// </summary>
/// <param name="fsRoot">The folder with the Vita's partitions (its fonts).</param>
/// <param name="circleConfirms">The Vita's enter button is Circle, for the keyboard, whose requests do not say.</param>
internal sealed class SystemDialogs(string fsRoot, Func<bool> circleConfirms) : IMessageDialogBackend, IImeDialogBackend, ITextInputBackend, IDisposable
{
    private const VitaButtons Everything = (VitaButtons)uint.MaxValue;
    private const VitaButtons Directions = VitaButtons.Left | VitaButtons.Right | VitaButtons.Up | VitaButtons.Down;

    /// <summary>A direction held this many frames moves again, and then every few.</summary>
    private const int RepeatAfter = 24, RepeatEvery = 5;

    private readonly Lock _lock = new();
    private readonly DialogFont _font = new(fsRoot);
    private DialogCanvas? _canvas;
    private Picture? _picture;
    private readonly DialogBox?[] _boxes = new DialogBox?[Enum.GetValues<DialogLayer>().Length];
    private bool _changed;

    /// <summary>Held since before the dialog opened or closed: they count when they are pressed again.</summary>
    private VitaButtons _ignored;
    private bool _ignoresFinger;
    private bool _touched;
    private int _heldFrames;

    public void Open(MessageDialogRequest request, Action<int> done)
    {
        Show(new MessageBox(request, done));
    }

    public void Open(ImeDialogRequest request, Action<string?> done)
    {
        Show(new TextBox(request, done));
    }

    public void Begin(string initial, int maxLength, int type, bool multiline, Action<string, int> onTextChanged, Action onEnter, Action onClose)
    {
        var text = new TextEntry("", initial, maxLength, type, multiline, false);
        Show(new GameKeyboard(text, circleConfirms(), onTextChanged, onEnter, onClose));
    }

    public void SetText(string text, int caret, Action<string, int> onTextChanged)
    {
        lock (_lock)
        {
            (_boxes[(int)DialogLayer.Keyboard] as GameKeyboard)?.Set(text, caret, onTextChanged);
        }
    }

    public void End()
    {
        Close<GameKeyboard>();
    }

    public void SetProgress(int percent, string? message)
    {
        lock (_lock)
        {
            if (_boxes[(int)DialogLayer.Dialog] is MessageBox box)
            {
                box.SetProgress(percent, message);
                _changed = true;
            }
        }
    }

    void IMessageDialogBackend.Close()
    {
        Close<MessageBox>();
    }

    void IImeDialogBackend.Close()
    {
        Close<TextBox>();
    }

    /// <summary>Opens the panel of the AR cards, or closes it.</summary>
    public void ToggleArPanel(ArEnvironment environment)
    {
        if (!Close<ArBox>("the AR cards' panel: closed"))
        {
            Show(new ArBox(environment, circleConfirms()));
        }
    }

    public void CloseArPanel()
    {
        Close<ArBox>("the AR cards' panel: closed with the option");
    }

    /// <summary>The program that opened them is gone.</summary>
    public void CloseAny()
    {
        Close<DialogBox>();
    }

    /// <summary>A dialog is open: the player's pads are its.</summary>
    public bool HasPad
    {
        get
        {
            lock (_lock)
            {
                return Top != null;
            }
        }
    }

    /// <summary>The pad as the game gets it.</summary>
    /// <param name="typing">A key is held: the frontend's keyboard is also its pad, and the key has done its part.</param>
    public ControllerState Filter(ControllerState pad, bool typing)
    {
        Action? answer;
        lock (_lock)
        {
            VitaButtons held = pad.Buttons;
            if (Top is not { } box)
            {
                _ignored &= held;
                pad.Buttons &= ~_ignored;
                return pad;
            }

            held |= Direction(pad.Lx, VitaButtons.Left, VitaButtons.Right) | Direction(pad.Ly, VitaButtons.Up, VitaButtons.Down);
            typing &= box.TakesKeys;
            VitaButtons pressed = typing ? VitaButtons.None : held & ~_ignored;
            _heldFrames = (held & Directions) != 0 && held == _ignored ? _heldFrames + 1 : 0;
            if (!typing && _heldFrames >= RepeatAfter && (_heldFrames - RepeatAfter) % RepeatEvery == 0)
            {
                pressed |= held & Directions;
            }

            _ignored = held;
            answer = pressed == VitaButtons.None ? null : Took(box, box.Press(pressed));
        }

        answer?.Invoke();
        return ControllerState.Neutral;
    }

    /// <summary>The fingers on the screen; true when they are not the game's.</summary>
    public bool TakesTouch(ReadOnlySpan<TouchPoint> fingers)
    {
        Action? answer = null;
        bool areDialogs;
        lock (_lock)
        {
            bool touches = fingers.Length > 0, isNew = touches && !_touched;
            _touched = touches;
            _ignoresFinger &= touches;
            if (Top is not { } box)
            {
                return _ignoresFinger;
            }

            areDialogs = box.Area == DialogCanvas.Screen;
            if (isNew)
            {
                (int x, int y) = ((int)(fingers[0].X * DialogCanvas.Width), (int)(fingers[0].Y * DialogCanvas.Height));
                _ignoresFinger = areDialogs || box.Area.Contains(x, y);
                answer = _ignoresFinger ? Took(box, box.Touch(x, y)) : null;
            }
            else if (touches && _ignoresFinger)
            {
                box.Drag((int)(fingers[0].X * DialogCanvas.Width), (int)(fingers[0].Y * DialogCanvas.Height));
            }

            areDialogs |= _ignoresFinger;
        }

        answer?.Invoke();
        return areDialogs;
    }

    /// <summary>The point of the picture belongs to an open dialog.</summary>
    public bool IsOver(TouchPoint point)
    {
        lock (_lock)
        {
            return Top?.Area.Contains((int)(point.X * DialogCanvas.Width), (int)(point.Y * DialogCanvas.Height)) ?? false;
        }
    }

    /// <summary>A key went down; true when it is not the game's.</summary>
    public bool TakesKey(uint key, uint character, bool shift)
    {
        Action? answer;
        lock (_lock)
        {
            if (Top is not { TakesKeys: true } box)
            {
                return false;
            }

            answer = Took(box, box.Key(key, character, shift));
        }

        answer?.Invoke();
        return true;
    }

    /// <summary>The picture the frontend shows: the game's one, with the dialog over it when there is one.</summary>
    public unsafe Picture Over(Picture game)
    {
        lock (_lock)
        {
            if (Top is not { } box)
            {
                return game;
            }

            try
            {
                _canvas ??= new DialogCanvas(_font);
                if (_changed || box.HasChanged)
                {
                    _changed = false;
                    box.Draw(_canvas);
                }

                _picture ??= new Picture();
                // a picture larger than the screen (internal resolution) stays as sharp as it is
                bool isLarger = game.Width > DialogCanvas.Width || game.Height > DialogCanvas.Height;
                (int width, int height) = isLarger ? (game.Width, game.Height) : (DialogCanvas.Width, DialogCanvas.Height);
                _canvas.Compose(new ReadOnlySpan<uint>(game.Pixels, game.Width * game.Height), game.Width, game.Height,
                    _picture.Resize((uint)width, (uint)height, Picture.MaxScale), width, height);
                return _picture;
            }
            catch (Exception failure) // a font that cannot be read must not end the frontend; the buttons still answer
            {
                Log.WarnOnce("libretro-dialog", $"libretro: the dialog could not be drawn: {failure.Message}");
                return game;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Array.Clear(_boxes);
            _font.Dispose();
        }
    }

    /// <summary>The one the player answers.</summary>
    private DialogBox? Top => Array.FindLast(_boxes, box => box != null);

    private static VitaButtons Direction(byte axis, VitaButtons low, VitaButtons high)
    {
        return axis < 48 ? low : axis > 208 ? high : VitaButtons.None;
    }

    private void Show(DialogBox box)
    {
        lock (_lock)
        {
            _boxes[(int)box.Layer] = box;
            _changed = true;
            IgnoreWhatIsHeld();
        }

        Log.Info($"libretro: dialog: {box.Description}");
    }

    private bool Close<T>(string how = "closed by the game")
        where T : DialogBox
    {
        lock (_lock)
        {
            int closed = 0;
            foreach (ref DialogBox? box in _boxes.AsSpan())
            {
                if (box is T)
                {
                    box = null;
                    closed++;
                }
            }

            if (closed == 0)
            {
                return false;
            }

            _changed = true;
            IgnoreWhatIsHeld();
        }

        Log.Info($"libretro: dialog: {how}");
        return true;
    }

    /// <summary>The dialog took an input; an answer closes it, unless the game does.</summary>
    private Action? Took(DialogBox box, Action? answer)
    {
        _changed = true;
        if (answer != null && !box.StaysOpen)
        {
            _boxes[(int)box.Layer] = null;
            IgnoreWhatIsHeld();
        }

        return answer;
    }

    private void IgnoreWhatIsHeld()
    {
        _ignored = Everything;
        _ignoresFinger = _touched = true;
        _heldFrames = 0;
    }
}
