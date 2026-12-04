using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The system's dialogs (messages and their buttons, progress, text entry) over the game's picture, answered with the pad,
/// the pointer or the keyboard. The game runs on behind them, as on the console, so no call of the frontend waits for an
/// answer; it gets no buttons and no touches meanwhile. The guest's threads open and close them, the frontend's thread draws
/// them and takes the input. The log has the kind of each dialog and its answer, never a typed text.
/// </summary>
internal sealed class SystemDialogs(string fsRoot) : IMessageDialogBackend, IImeDialogBackend, IDisposable
{
    private const VitaButtons Everything = (VitaButtons)uint.MaxValue;
    private const VitaButtons Directions = VitaButtons.Left | VitaButtons.Right | VitaButtons.Up | VitaButtons.Down;

    /// <summary>A direction held this many frames moves again, and then every few.</summary>
    private const int RepeatAfter = 24, RepeatEvery = 5;

    private readonly Lock _lock = new();
    private readonly DialogFont _font = new(fsRoot);
    private DialogCanvas? _canvas;
    private Picture? _picture;
    private DialogBox? _box;
    private bool _changed;

    /// <summary>Held since before the dialog opened or closed: they count when they are pressed again.</summary>
    private VitaButtons _ignored;
    private bool _ignoresFinger;
    private int _heldFrames;

    public void Open(MessageDialogRequest request, Action<int> done)
    {
        Show(new MessageBox(request, done));
    }

    public void Open(ImeDialogRequest request, Action<string?> done)
    {
        Show(new TextBox(request, done));
    }

    public void SetProgress(int percent, string? message)
    {
        lock (_lock)
        {
            if (_box is MessageBox box)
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

    /// <summary>The program that opened it is gone.</summary>
    public void CloseAny()
    {
        Close<DialogBox>();
    }

    /// <summary>The pad as the game gets it.</summary>
    /// <param name="typing">A key is held: the frontend's keyboard is also its pad, and the key has done its part.</param>
    public ControllerState Filter(ControllerState pad, bool typing)
    {
        Action? answer;
        lock (_lock)
        {
            VitaButtons held = pad.Buttons;
            if (_box is not { } box)
            {
                _ignored &= held;
                pad.Buttons &= ~_ignored;
                return pad;
            }

            held |= Direction(pad.Lx, VitaButtons.Left, VitaButtons.Right) | Direction(pad.Ly, VitaButtons.Up, VitaButtons.Down);
            VitaButtons pressed = typing ? VitaButtons.None : held & ~_ignored;
            _heldFrames = (held & Directions) != 0 && held == _ignored ? _heldFrames + 1 : 0;
            if (!typing && _heldFrames >= RepeatAfter && (_heldFrames - RepeatAfter) % RepeatEvery == 0)
            {
                pressed |= held & Directions;
            }

            _ignored = held;
            answer = pressed == VitaButtons.None ? null : Took(box.Press(pressed));
        }

        answer?.Invoke();
        return ControllerState.Neutral;
    }

    /// <summary>The fingers on the screen; true when they are not the game's.</summary>
    public bool TakesTouch(ReadOnlySpan<TouchPoint> fingers)
    {
        Action? answer = null;
        lock (_lock)
        {
            bool touches = fingers.Length > 0, isNew = touches && !_ignoresFinger;
            _ignoresFinger &= touches;
            if (_box is not { } box)
            {
                return _ignoresFinger;
            }

            _ignoresFinger = touches;
            if (isNew)
            {
                answer = Took(box.Touch((int)(fingers[0].X * DialogCanvas.Width), (int)(fingers[0].Y * DialogCanvas.Height)));
            }
        }

        answer?.Invoke();
        return true;
    }

    /// <summary>A key went down; true when it is not the game's.</summary>
    public bool TakesKey(uint key, uint character, bool shift)
    {
        Action? answer;
        lock (_lock)
        {
            if (_box is not { } box)
            {
                return false;
            }

            answer = Took(box.Key(key, character, shift));
        }

        answer?.Invoke();
        return true;
    }

    /// <summary>The picture the frontend shows: the game's one, with the dialog over it when there is one.</summary>
    public unsafe Picture Over(Picture game)
    {
        lock (_lock)
        {
            if (_box is not { } box)
            {
                return game;
            }

            try
            {
                _canvas ??= new DialogCanvas(_font);
                if (_changed)
                {
                    _changed = false;
                    box.Draw(_canvas);
                }

                _picture ??= new Picture();
                _canvas.Compose(new ReadOnlySpan<uint>(game.Pixels, game.Width * game.Height), game.Width, game.Height,
                    _picture.Resize(DialogCanvas.Width, DialogCanvas.Height));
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
            _box = null;
            _font.Dispose();
        }
    }

    private static VitaButtons Direction(byte axis, VitaButtons low, VitaButtons high)
    {
        return axis < 48 ? low : axis > 208 ? high : VitaButtons.None;
    }

    private void Show(DialogBox box)
    {
        lock (_lock)
        {
            _box = box;
            _changed = true;
            IgnoreWhatIsHeld();
        }

        Log.Info($"libretro: dialog: {box.Description}");
    }

    private void Close<T>()
        where T : DialogBox
    {
        lock (_lock)
        {
            if (_box is not T)
            {
                return;
            }

            _box = null;
            IgnoreWhatIsHeld();
        }

        Log.Info("libretro: dialog: closed by the game");
    }

    /// <summary>The dialog took an input; an answer closes it.</summary>
    private Action? Took(Action? answer)
    {
        _changed = true;
        if (answer != null)
        {
            _box = null;
            IgnoreWhatIsHeld();
        }

        return answer;
    }

    private void IgnoreWhatIsHeld()
    {
        _ignored = Everything;
        _ignoresFinger = true;
        _heldFrames = 0;
    }
}
