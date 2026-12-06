using System.Numerics;

namespace VitaSharp.Core.Host.ArCards;

/// <summary>A rectangle of the panel in layout units (origin top-left).</summary>
public readonly record struct ArPanelRect(float X, float Y, float Width, float Height)
{
    public bool Contains(float x, float y) => x >= X && x < X + Width && y >= Y && y < Y + Height;
}

/// <summary>What a spot of the panel does.</summary>
public enum ArPanelItem
{
    None, Enable, TopView, CardCheck, CardChip, AllCards, NoCards, OnlySelected, Rotate, LookAtSelected, Closer, Farther,
    BackgroundDark, BackgroundRoom, BackgroundWebcam, TouchOnly,
}

/// <summary>
/// The "Ambiente AR virtual" panel drawn by the host over the game (desktop: an overlay on the right of the game window,
/// opened with Tab; Android: the same panel on the screen): the table seen from above with the Vita, the cards 01-06 with
/// their "on the table" boxes, All / None / Only the selected, turn 15 degrees, look at the selected card, distance and
/// background (approved prototype v3). The layout is in units of a <see cref="Width"/> x <see cref="Height"/> panel; the
/// host scales it. <see cref="PointerDown"/> / <see cref="PointerMove"/> / <see cref="PointerUp"/> turn the pointer into
/// the environment's operations, so every host gets the same behaviour. Not thread-safe (the host's input thread).
/// </summary>
public sealed class ArPanel
{
    public const float Width = 360f;
    public const float Height = 540f;
    /// <summary>Everything below the switch row ("Ativar cartas VR neste jogo") starts this far down.</summary>
    public const float Top = 40f;

    /// <summary>"Ativar cartas VR neste jogo": the switch that turns the option on and off while the game runs.</summary>
    public static readonly ArPanelRect EnableRow = new(Margin, 36f, Width - 2 * Margin, 34f);
    public const float Margin = 12f;

    /// <summary>"Cliques e toques so para o jogo": the switch that gives every click and touch to the game (the mouse
    /// then moves neither the Vita nor the cards); acts with the option on or off.</summary>
    public static readonly ArPanelRect TouchOnlyRow = new(Margin, 74f, Width - 2 * Margin, 34f);

    /// <summary>The table seen from above (below the two switch rows; it ends where the card chips start).</summary>
    public static readonly ArPanelRect TopView = new(Margin, Top + 76f, Width - 2 * Margin, 174f);

    /// <summary>Distance step of "-" / "+" (metres).</summary>
    public const float DistanceStep = 0.02f;

    private readonly ArEnvironment _environment;
    private readonly ArCardsSwitch? _switch;
    private int _dragging;
    private Vector2 _dragOffset;

    /// <param name="cardsSwitch">The in-game switch of the option (null: the option is on for good, no switch row
    /// acts).</param>
    public ArPanel(ArEnvironment environment, ArCardsSwitch? cardsSwitch = null)
    {
        _environment = environment;
        _switch = cardsSwitch;
    }

    /// <summary>Whether the table's controls act: the option is on (or there is no switch).</summary>
    public bool Active => _switch?.Enabled ?? true;

    public ArEnvironment Environment => _environment;

    /// <summary>The card chip of card <paramref name="number"/> (1-6); its first 22 units are the check box.</summary>
    public static ArPanelRect Chip(int number) => new(Margin + (number - 1) * 56f, Top + 262f, 52f, 30f);

    public static ArPanelRect CheckBox(int number)
    {
        ArPanelRect chip = Chip(number);
        return chip with { Width = 22f };
    }

    public static readonly ArPanelRect AllButton = new(Margin, Top + 302f, 100f, 30f);
    public static readonly ArPanelRect NoneButton = new(118f, Top + 302f, 100f, 30f);
    public static readonly ArPanelRect OnlySelectedButton = new(224f, Top + 302f, Width - Margin - 224f, 30f);
    public static readonly ArPanelRect RotateButton = new(Margin, Top + 342f, 158f, 30f);
    public static readonly ArPanelRect LookButton = new(176f, Top + 342f, Width - Margin - 176f, 30f);
    public static readonly ArPanelRect CloserButton = new(200f, Top + 382f, 40f, 30f);
    public static readonly ArPanelRect FartherButton = new(Width - Margin - 40f, Top + 382f, 40f, 30f);
    public static readonly ArPanelRect DarkButton = new(96f, Top + 422f, 80f, 30f);
    public static readonly ArPanelRect RoomButton = new(182f, Top + 422f, 80f, 30f);
    public static readonly ArPanelRect WebcamButton = new(268f, Top + 422f, Width - Margin - 268f, 30f);

    /// <summary>What is at panel point (x, y) and, for a card item, which card.</summary>
    public static (ArPanelItem Item, int Card) HitTest(float x, float y)
    {
        if (EnableRow.Contains(x, y))
        {
            return (ArPanelItem.Enable, 0);
        }

        if (TouchOnlyRow.Contains(x, y))
        {
            return (ArPanelItem.TouchOnly, 0);
        }

        if (TopView.Contains(x, y))
        {
            return (ArPanelItem.TopView, 0);
        }

        for (int number = 1; number <= ArScene.CardCount; number++)
        {
            if (CheckBox(number).Contains(x, y))
            {
                return (ArPanelItem.CardCheck, number);
            }

            if (Chip(number).Contains(x, y))
            {
                return (ArPanelItem.CardChip, number);
            }
        }

        (ArPanelRect Rect, ArPanelItem Item)[] buttons =
        [
            (AllButton, ArPanelItem.AllCards), (NoneButton, ArPanelItem.NoCards), (OnlySelectedButton, ArPanelItem.OnlySelected),
            (RotateButton, ArPanelItem.Rotate), (LookButton, ArPanelItem.LookAtSelected), (CloserButton, ArPanelItem.Closer),
            (FartherButton, ArPanelItem.Farther), (DarkButton, ArPanelItem.BackgroundDark), (RoomButton, ArPanelItem.BackgroundRoom),
            (WebcamButton, ArPanelItem.BackgroundWebcam),
        ];
        foreach ((ArPanelRect rect, ArPanelItem item) in buttons)
        {
            if (rect.Contains(x, y))
            {
                return (item, 0);
            }
        }

        return (ArPanelItem.None, 0);
    }

    /// <summary>Table point of a panel point inside the view from above.</summary>
    public static Vector2 TablePoint(float x, float y) =>
        ArEnvironment.TopViewPoint(x - TopView.X, y - TopView.Y, (int)TopView.Width, (int)TopView.Height);

    /// <summary>Panel point of a table point (for drawing the Vita and the selection).</summary>
    public static Vector2 PanelPoint(float tableX, float tableY)
    {
        Vector2 pixel = ArEnvironment.TopViewPixel(tableX, tableY, (int)TopView.Width, (int)TopView.Height);
        return new Vector2(TopView.X + pixel.X, TopView.Y + pixel.Y);
    }

    /// <summary>A press at panel point (x, y): buttons act at once; a card in the view from above is selected and starts
    /// a drag. Returns false outside every item.</summary>
    public bool PointerDown(float x, float y)
    {
        (ArPanelItem item, int card) = HitTest(x, y);
        if (item == ArPanelItem.Enable)
        {
            _switch?.SetEnabled(!_switch.Enabled);
            return true;
        }

        if (item == ArPanelItem.TouchOnly)
        {
            // only a host with the in-game switch routes the mouse by it (no switch: nothing is drawn there)
            if (_switch == null)
            {
                return false;
            }

            _switch.SetTouchOnly(!_switch.TouchOnly);
            return true;
        }

        if (!Active)
        {
            // off: the table's controls are shown greyed and do nothing
            return item != ArPanelItem.None;
        }

        switch (item)
        {
            case ArPanelItem.TopView:
                Vector2 point = TablePoint(x, y);
                int number = _environment.CardAt(point.X, point.Y);
                if (number != 0)
                {
                    _environment.Select(number);
                    ArCardView view = _environment.Snapshot().Cards.First(c => c.Number == number);
                    _dragging = number;
                    _dragOffset = new Vector2(view.X, view.Y) - point;
                }

                return true;
            case ArPanelItem.CardCheck:
                bool onTable = _environment.Snapshot().Cards.First(c => c.Number == card).OnTable;
                _environment.SetOnTable(card, !onTable);
                return true;
            case ArPanelItem.CardChip:
                _environment.Select(card);
                return true;
            case ArPanelItem.AllCards:
                _environment.ShowCards(ArCardSet.All);
                return true;
            case ArPanelItem.NoCards:
                _environment.ShowCards(ArCardSet.None);
                return true;
            case ArPanelItem.OnlySelected:
                _environment.ShowCards(ArCardSet.OnlySelected);
                return true;
            case ArPanelItem.Rotate:
                _environment.RotateSelected();
                return true;
            case ArPanelItem.LookAtSelected:
                _environment.LookAtSelected();
                return true;
            case ArPanelItem.Closer:
                _environment.SetDistance(_environment.Goal.Distance - DistanceStep);
                return true;
            case ArPanelItem.Farther:
                _environment.SetDistance(_environment.Goal.Distance + DistanceStep);
                return true;
            case ArPanelItem.BackgroundDark:
                _environment.SetBackground(ArBackground.Dark);
                return true;
            case ArPanelItem.BackgroundRoom:
                _environment.SetBackground(ArBackground.Room);
                return true;
            case ArPanelItem.BackgroundWebcam:
                _environment.SetBackground(ArBackground.Webcam);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The pointer moved (button held): a card being dragged follows it on the table.</summary>
    public void PointerMove(float x, float y)
    {
        if (_dragging == 0)
        {
            return;
        }

        Vector2 point = TablePoint(x, y) + _dragOffset;
        _environment.MoveCard(_dragging, point.X, point.Y);
    }

    public void PointerUp()
    {
        _dragging = 0;
    }

    /// <summary>The card being dragged, 0 = none.</summary>
    public int Dragging => _dragging;
}
