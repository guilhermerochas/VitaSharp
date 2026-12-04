using System.Drawing;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;

namespace VitaSharp.Libretro;

/// <summary>What is over what on the screen; the player's devices are the upper one's.</summary>
internal enum DialogLayer
{
    /// <summary>The panel of the AR cards.</summary>
    Panel,

    /// <summary>The keyboard a game opened on its own screen.</summary>
    Keyboard,

    /// <summary>A dialog of the system.</summary>
    Dialog,
}

/// <summary>One open dialog. An input that answers it returns the call that tells the game, and the dialog is over.</summary>
internal abstract class DialogBox(bool circleConfirms)
{
    protected const int Margin = 24;

    /// <summary>For the log: what the dialog is, without its text.</summary>
    public abstract string Description { get; }

    public virtual DialogLayer Layer => DialogLayer.Dialog;

    /// <summary>Its part of the screen. The touches of the rest are the game's, unless it is the whole screen.</summary>
    public virtual Rectangle Area => DialogCanvas.Screen;

    /// <summary>An answer does not close it: the game does.</summary>
    public virtual bool StaysOpen => false;

    /// <summary>The keyboard's keys are its, and not the game's.</summary>
    public virtual bool TakesKeys => true;

    /// <summary>It is to be drawn again without an input.</summary>
    public virtual bool HasChanged => false;

    /// <summary>The console's enter button.</summary>
    protected VitaButtons Enter { get; } = circleConfirms ? VitaButtons.Circle : VitaButtons.Cross;

    /// <summary>The other one of the two.</summary>
    protected VitaButtons Cancel { get; } = circleConfirms ? VitaButtons.Cross : VitaButtons.Circle;

    protected string EnterHelp => $"{Symbol(Enter)} {Loc.Get("DlgOk")}";

    protected string CancelHelp => $"{Symbol(Cancel)} {Loc.Get("DlgCancel")}";

    public abstract Action? Press(VitaButtons pressed);

    /// <param name="x">Where on the screen, in the dialogs' pixels (<see cref="DialogCanvas"/>).</param>
    /// <param name="y">As <paramref name="x"/>.</param>
    public abstract Action? Touch(int x, int y);

    /// <summary>The finger that touched it moved.</summary>
    public virtual void Drag(int x, int y)
    {
    }

    /// <param name="key">The key, of enum retro_key.</param>
    /// <param name="character">What it types, or 0.</param>
    /// <param name="shift">Shift is held.</param>
    public abstract Action? Key(uint key, uint character, bool shift);

    public abstract void Draw(DialogCanvas canvas);

    /// <summary>A button or key of the dialog.</summary>
    protected static void DrawButton(DialogCanvas canvas, Rectangle area, string label, bool selected, bool enabled = true)
    {
        canvas.Fill(area, selected ? DialogCanvas.Accent : DialogCanvas.Field);
        float width = area.Width - 8, size = canvas.Measure(label, 20) <= width ? 20 : canvas.Measure(label, 15) <= width ? 15 : 12;
        string shown = canvas.Fit(label, size, area.Width - 8);
        canvas.Text(shown, area.X + (area.Width - canvas.Measure(shown, size)) / 2, area.Y + area.Height / 2 + 7, size,
            enabled ? DialogCanvas.White : DialogCanvas.Muted, area);
    }

    private static string Symbol(VitaButtons button) => button == VitaButtons.Cross ? "×" : "○";
}
