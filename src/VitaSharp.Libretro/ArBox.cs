using System.Drawing;
using System.Globalization;
using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The desktop's panel of the AR cards (<see cref="ArPanel"/>) on the right of the screen: the table seen from above,
/// where a finger or the mouse drags the cards, and the buttons, which the pad presses too.</summary>
internal sealed class ArBox(ArEnvironment environment, bool circleConfirms) : DialogBox(circleConfirms)
{
    private const int Left = DialogCanvas.Width - (int)ArPanel.Width, Top = (DialogCanvas.Height - (int)ArPanel.Height) / 2;

    private static readonly Rectangle s_area = new(Left, Top, (int)ArPanel.Width, (int)ArPanel.Height);

    /// <summary>What the pad goes over: the cards (on the table or not, and the selected one), and the buttons.</summary>
    private static readonly ArPanelRect[][] s_rows =
    [
        [.. Enumerable.Range(1, ArScene.CardCount).SelectMany(Card)],
        [ArPanel.AllButton, ArPanel.NoneButton, ArPanel.OnlySelectedButton],
        [ArPanel.RotateButton, ArPanel.LookButton],
        [ArPanel.CloserButton, ArPanel.FartherButton],
        [ArPanel.DarkButton, ArPanel.RoomButton, ArPanel.WebcamButton],
    ];

    private readonly ArPanel _panel = new(environment);
    private readonly byte[] _table = new byte[(int)ArPanel.TopView.Width * (int)ArPanel.TopView.Height * 4];
    private long _drawn = -1;
    private int _row;
    private int _column;

    public override string Description => "the AR cards' panel";

    public override DialogLayer Layer => DialogLayer.Panel;

    public override Rectangle Area => s_area;

    public override bool TakesKeys => false;

    public override bool HasChanged => environment.Version != _drawn;

    public override Action? Press(VitaButtons pressed)
    {
        int across = (pressed & VitaButtons.Left) != 0 ? -1 : (pressed & VitaButtons.Right) != 0 ? 1 : 0;
        int down = (pressed & VitaButtons.Up) != 0 ? -1 : (pressed & VitaButtons.Down) != 0 ? 1 : 0;
        int columns = s_rows[_row].Length;
        _column = (_column + across + columns) % columns;
        _row = (_row + down + s_rows.Length) % s_rows.Length;
        _column = _column * s_rows[_row].Length / columns;
        if ((pressed & Enter) != 0)
        {
            ArPanelRect button = s_rows[_row][_column];
            _panel.PointerDown(button.X + button.Width / 2, button.Y + button.Height / 2);
        }

        return (pressed & Cancel) != 0 ? static () => Log.Info("libretro: dialog: the AR cards' panel: closed") : null;
    }

    public override Action? Touch(int x, int y)
    {
        _panel.PointerUp();
        _panel.PointerDown(x - Left, y - Top);
        return null;
    }

    public override void Drag(int x, int y)
    {
        _panel.PointerMove(x - Left, y - Top);
    }

    public override Action? Key(uint key, uint character, bool shift) => null;

    public override void Draw(DialogCanvas canvas)
    {
        _drawn = environment.Version;
        ArTableSnapshot table = environment.Snapshot();
        canvas.Start(s_area);
        Text(canvas, Loc.Get("ArPanelTitle"), 26, 16, DialogCanvas.White);
        int baseline = 48;
        foreach (string line in canvas.Wrap(Loc.Format("ArPanelHint", "L3 / Tab"), 13, ArPanel.Width - 2 * ArPanel.Margin).Take(2))
        {
            Text(canvas, line, baseline, 13, DialogCanvas.Muted);
            baseline += 17;
        }

        DrawTable(canvas, table);
        foreach (ArCardView card in table.Cards)
        {
            Rectangle place = Place(ArPanel.CheckBox(card.Number)), chip = Place(ArPanel.Chip(card.Number));
            Button(canvas, Card(card.Number)[0], "");
            canvas.Fill(Rectangle.Inflate(place, -5, -9), card.OnTable ? DialogCanvas.White : DialogCanvas.Background);
            Button(canvas, Card(card.Number)[1], card.Number.ToString(CultureInfo.InvariantCulture), card.Number == table.Selected);
        }

        Button(canvas, ArPanel.AllButton, Loc.Get("ArPanelAll"));
        Button(canvas, ArPanel.NoneButton, Loc.Get("ArPanelNone"));
        Button(canvas, ArPanel.OnlySelectedButton, Loc.Get("ArPanelOnlySelected"));
        Button(canvas, ArPanel.RotateButton, Loc.Get("ArPanelRotate"));
        Button(canvas, ArPanel.LookButton, Loc.Get("ArPanelLook"));
        Button(canvas, ArPanel.CloserButton, "-");
        Button(canvas, ArPanel.FartherButton, "+");
        Button(canvas, ArPanel.DarkButton, Loc.Get("ArPanelDark"), table.Background == ArBackground.Dark);
        Button(canvas, ArPanel.RoomButton, Loc.Get("ArPanelRoom"), table.Background == ArBackground.Room);
        Button(canvas, ArPanel.WebcamButton, Loc.Get("ArPanelWebcam"), table.Background == ArBackground.Webcam);
        string distance = string.Create(CultureInfo.InvariantCulture, $"{Loc.Get("ArPanelDistance")}: {table.Goal.Distance * 100:0} cm");
        Text(canvas, distance, ArPanel.CloserButton.Y + 20, 15, DialogCanvas.White);
        Text(canvas, Loc.Get("ArPanelBackground"), ArPanel.DarkButton.Y + 20, 15, DialogCanvas.White);
        string note = environment.CardNotice != null ? "ArPanelPdfNoCards" : environment.WebcamMissing ? "ArPanelNoWebcam" : "ArPanelPad";
        Text(canvas, canvas.Fit(Loc.Get(note), 13, ArPanel.Width - 2 * ArPanel.Margin), ArPanel.Height - 18, 13, DialogCanvas.Muted);
    }

    /// <summary>A card's box (it is on the table) and its number (it is the selected one).</summary>
    private static ArPanelRect[] Card(int number)
    {
        ArPanelRect box = ArPanel.CheckBox(number), chip = ArPanel.Chip(number);
        return [box, chip with { X = box.X + box.Width, Width = chip.Width - box.Width }];
    }

    private static Rectangle Place(ArPanelRect area) => new(Left + (int)area.X, Top + (int)area.Y, (int)area.Width, (int)area.Height);

    private static void Text(DialogCanvas canvas, string text, float baseline, float size, uint colour)
    {
        canvas.Text(text, Left + ArPanel.Margin, Top + baseline, size, colour, s_area);
    }

    private void Button(DialogCanvas canvas, ArPanelRect area, string label, bool isOn = false)
    {
        Rectangle place = Place(area);
        DrawButton(canvas, place, label, s_rows[_row][_column] == area);
        if (isOn)
        {
            canvas.Fill(place with { Y = place.Bottom - 3, Height = 3 }, DialogCanvas.White);
        }
    }

    /// <summary>The table from above, with the Vita and the line to where it looks.</summary>
    private void DrawTable(DialogCanvas canvas, ArTableSnapshot table)
    {
        Rectangle view = Place(ArPanel.TopView);
        environment.RenderTopView(_table, view.Width, view.Height);
        canvas.Image(_table, view);
        Vector2 vita = ArPanel.PanelPoint(table.Pose.Position.X, table.Pose.Position.Y);
        Vector2 target = ArPanel.PanelPoint(table.Pose.TargetX, table.Pose.TargetY);
        const int Dots = 12;
        for (int i = 0; i <= Dots; i++)
        {
            Vector2 at = Vector2.Lerp(vita, target, i / (float)Dots);
            int size = i == 0 ? 10 : 3;
            var dot = new Rectangle(Left + (int)at.X - size / 2, Top + (int)at.Y - size / 2, size, size);
            canvas.Fill(Rectangle.Intersect(dot, view), DialogCanvas.Accent);
        }
    }
}
