using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// The keyboard a game opens on its own screen (SceIme): only the keys, in the place the game is told they are, because the
/// game shows the text itself. Each edit goes to the game, which closes the keyboard when it wants to.
/// </summary>
internal sealed class GameKeyboard(TextEntry text, bool circleConfirms, Action<string, int> changed, Action enter, Action close)
    : KeyboardBox(text, circleConfirms)
{
    /// <summary>The rectangle of the event that tells the game the keyboard is open.</summary>
    private static readonly Rectangle s_area = new(0, DialogCanvas.Height - Height, DialogCanvas.Width, Height);

    private const int Height = (int)Core.Hle.Modules.Ime.KeyboardHeight, Inner = 840;

    public override string Description => $"the game's keyboard, at most {Text.MaxLength} characters, type {Text.Type}";

    public override DialogLayer Layer => DialogLayer.Keyboard;

    public override Rectangle Area => s_area;

    public override bool StaysOpen => true;

    /// <summary>The game has another text or caret.</summary>
    public void Set(string text, int caret, Action<string, int> onTextChanged)
    {
        Text.Set(text, caret);
        changed = onTextChanged;
    }

    public override void Draw(DialogCanvas canvas)
    {
        DrawKeys(canvas, canvas.Start(s_area), (DialogCanvas.Width - Inner) / 2, s_area.Y + 6, Inner);
    }

    protected override Action Edited()
    {
        (string now, int caret, Action<string, int> tell) = (Text.Text, Text.Caret, changed);
        return () => tell(now, caret);
    }

    protected override Action Confirmed() => () => Tell("enter", enter);

    protected override Action Cancelled() => () => Tell("close", close);

    private static void Tell(string key, Action game)
    {
        Log.Info($"libretro: dialog: the game's keyboard: {key}");
        game();
    }
}
