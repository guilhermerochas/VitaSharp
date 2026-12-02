using System.Numerics;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;
using VitaSharp.Desktop.Host;

namespace VitaSharp.Tests;

/// <summary>
/// The "Ambiente AR virtual" panel of "Ativar cartas VR" (<see cref="ArPanel"/> in the Core, drawn on the desktop by
/// <see cref="ArPanelOverlay"/>): marking which cards stay on the table, All / None / Only the selected, dragging a card
/// in the view from above, turning it 15 degrees, looking at it, the distance and the background, the panel key; and the
/// controller's L2/R2 and the right Shift while the cards mode is on.
/// </summary>
public sealed class ArCardsPanelTests
{
    private const float Tolerance = 1e-4f;

    private static (float X, float Y) Centre(ArPanelRect rect) => (rect.X + rect.Width / 2, rect.Y + rect.Height / 2);

    private static void Click(ArPanel panel, ArPanelRect rect)
    {
        (float x, float y) = Centre(rect);
        Assert.True(panel.PointerDown(x, y));
        panel.PointerUp();
    }

    private static bool OnTable(ArEnvironment environment, int number) => environment.Snapshot().Cards.First(c => c.Number == number).OnTable;

    // ------------------------------------------------------------------ the cards on the table

    [Fact]
    public void TheBoxesMarkWhichCardsStayOnTheTableAndTheChipsSelect()
    {
        var environment = new ArEnvironment();
        var panel = new ArPanel(environment);
        Click(panel, ArPanel.CheckBox(3));
        Assert.False(OnTable(environment, 3));
        Assert.True(OnTable(environment, 2));
        Click(panel, ArPanel.CheckBox(3));
        Assert.True(OnTable(environment, 3));

        Click(panel, ArPanel.Chip(4) with { X = ArPanel.Chip(4).X + 30, Width = 20 });
        Assert.Equal(4, environment.Selected);
        Assert.True(OnTable(environment, 4)); // selecting does not take it off

        Click(panel, ArPanel.NoneButton);
        Assert.All(environment.Snapshot().Cards, c => Assert.False(c.OnTable));
        Click(panel, ArPanel.OnlySelectedButton);
        Assert.All(environment.Snapshot().Cards, c => Assert.Equal(c.Number == 4, c.OnTable));
        Click(panel, ArPanel.AllButton);
        Assert.All(environment.Snapshot().Cards, c => Assert.True(c.OnTable));
    }

    [Fact]
    public void ACardOffTheTableIsNotDrawnNorPickedNorLookedAt()
    {
        var environment = new ArEnvironment();
        ArCardView card = environment.Snapshot().Cards.First(c => c.Number == 1);
        Assert.Equal(1, environment.CardAt(card.X, card.Y));
        environment.SetOnTable(1, false);
        Assert.Equal(0, environment.CardAt(card.X, card.Y));
        ArPose before = environment.Goal;
        environment.Select(1);
        environment.LookAtSelected();
        Assert.Equal(before, environment.Goal);
        Assert.DoesNotContain("01 at", environment.Describe());
    }

    // ------------------------------------------------------------------ the view from above

    [Fact]
    public void DraggingACardInTheViewFromAboveMovesItOnTheTable()
    {
        var environment = new ArEnvironment();
        var panel = new ArPanel(environment);
        ArCardView card = environment.Snapshot().Cards.First(c => c.Number == 5);
        Vector2 start = ArPanel.PanelPoint(card.X, card.Y);
        Assert.True(panel.PointerDown(start.X, start.Y));
        Assert.Equal(5, environment.Selected);
        Assert.Equal(5, panel.Dragging);

        Vector2 end = ArPanel.PanelPoint(card.X + 0.1f, card.Y - 0.05f);
        panel.PointerMove(end.X, end.Y);
        panel.PointerUp();
        ArCardView moved = environment.Snapshot().Cards.First(c => c.Number == 5);
        Assert.Equal(card.X + 0.1f, moved.X, 1e-3f);
        Assert.Equal(card.Y - 0.05f, moved.Y, 1e-3f);

        // dragged off the table: it stops at the edge
        environment.MoveCard(5, 5f, -5f);
        moved = environment.Snapshot().Cards.First(c => c.Number == 5);
        Assert.Equal(ArEnvironment.CardLimitX, moved.X, Tolerance);
        Assert.Equal(-ArEnvironment.CardLimitY, moved.Y, Tolerance);
    }

    [Fact]
    public void TheViewFromAboveMapsTablePointsBothWays()
    {
        Vector2 pixel = ArEnvironment.TopViewPixel(0.3f, -0.2f, 336, 210);
        Vector2 back = ArEnvironment.TopViewPoint(pixel.X, pixel.Y, 336, 210);
        Assert.Equal(0.3f, back.X, Tolerance);
        Assert.Equal(-0.2f, back.Y, Tolerance);
        // the whole table fits
        Vector2 corner = ArEnvironment.TopViewPixel(0.7f, 0.45f, 336, 210);
        Assert.InRange(corner.X, 0, 336);
        Assert.InRange(corner.Y, 0, 210);
        // north is up
        Assert.True(ArEnvironment.TopViewPixel(0f, 0.2f, 336, 210).Y < 105);
    }

    // ------------------------------------------------------------------ buttons

    [Fact]
    public void TurnLookDistanceAndBackground()
    {
        var environment = new ArEnvironment();
        var panel = new ArPanel(environment);
        environment.Select(2);
        float rotation = environment.Snapshot().Cards.First(c => c.Number == 2).Rotation;
        Click(panel, ArPanel.RotateButton);
        Assert.Equal(rotation + 15f * MathF.PI / 180f, environment.Snapshot().Cards.First(c => c.Number == 2).Rotation, Tolerance);

        Click(panel, ArPanel.LookButton);
        ArCardView card = environment.Snapshot().Cards.First(c => c.Number == 2);
        Assert.Equal(card.X, environment.Goal.TargetX, Tolerance);
        Assert.Equal(card.Y, environment.Goal.TargetY, Tolerance);
        Assert.Equal(ArEnvironment.LookDistance, environment.Goal.Distance, Tolerance);
        Assert.Equal(ArEnvironment.LookElevation, environment.Goal.Elevation, Tolerance);

        Click(panel, ArPanel.FartherButton);
        Assert.Equal(ArEnvironment.LookDistance + ArPanel.DistanceStep, environment.Goal.Distance, Tolerance);
        Click(panel, ArPanel.CloserButton);
        Click(panel, ArPanel.CloserButton);
        Assert.Equal(ArEnvironment.LookDistance - ArPanel.DistanceStep, environment.Goal.Distance, Tolerance);
        environment.SetDistance(0.01f);
        Assert.Equal(ArPose.MinDistance, environment.Goal.Distance, Tolerance);

        Click(panel, ArPanel.RoomButton);
        Assert.Equal(ArBackground.Room, environment.Snapshot().Background);
        Click(panel, ArPanel.DarkButton);
        Assert.Equal(ArBackground.Dark, environment.Snapshot().Background);
        Assert.False(panel.PointerDown(ArPanel.Width - 2, ArPanel.Height - 2)); // empty corner: nothing
    }

    [Fact]
    public void ThePanelKeyTogglesOnItsPressAndIsF9ByDefault()
    {
        var environment = new ArEnvironment();
        int toggles = 0;
        environment.PanelToggled += () => toggles++;
        environment.SetHeld(new ArHeldControls(Panel: true));
        environment.SetHeld(new ArHeldControls(Panel: true));
        environment.SetHeld(new ArHeldControls());
        environment.SetHeld(new ArHeldControls(Panel: true));
        Assert.Equal(2, toggles);

        var keyboard = new CompiledProfile(DefaultMappings.Keyboard());
        Assert.True(ArCardsInput.Held(keyboard, new HashSet<string> { "Tab" }).Panel);
        string panelKey = InputBinding.OfKey("Tab").ToString();
        Assert.Equal(new[] { VitaControl.ArPanel }, VitaControls.All.Where(c => keyboard.Profile.Get(c).Any(b => b.ToString() == panelKey)).ToArray());
    }

    // ------------------------------------------------------------------ the controller and Shift in the cards mode

    [Fact]
    public void WhileTheRightStickMovesTheVitaTheGameGetsNeitherItNorL2R2()
    {
        var pad = new PadSnapshot { IsGamepad = true };
        pad.Axes[(int)PadAxis.LeftX] = 0.5f;
        pad.Axes[(int)PadAxis.RightX] = 1f;
        pad.Axes[(int)PadAxis.RightY] = -1f;
        pad.Axes[(int)PadAxis.LeftTrigger] = 1f;
        pad.Axes[(int)PadAxis.RightTrigger] = 0.8f;
        float[] before = (float[])pad.Axes.Clone();

        ArCardsInput.HideVitaControlsFromGame(pad, null); // option off
        Assert.Equal(before, pad.Axes);
        var environment = new ArEnvironment();
        ArCardsInput.HideVitaControlsFromGame(pad, environment); // on, the stick on the game
        Assert.Equal(before, pad.Axes);

        environment.SetPad(0f, 0f, 0f, 0f, toggle: true);
        ArCardsInput.HideVitaControlsFromGame(pad, environment);
        Assert.Equal(new[] { 0.5f, 0f, 0f, 0f, 0f, 0f }, pad.Axes);

        // so the default mapping (triggers act as L/R) presses neither L nor R
        var profile = new CompiledProfile(DefaultMappings.Gamepad("id", "pad", ControllerKind.Generic));
        MappedInput mapped = InputMapper.Map(profile, pad, null);
        Assert.Equal(VitaSharp.Core.Host.VitaButtons.None, mapped.State.Buttons & (VitaSharp.Core.Host.VitaButtons.LTrigger | VitaSharp.Core.Host.VitaButtons.RTrigger));
    }

    [Fact]
    public void OnlyTheLeftShiftWalksWhileTheRightOneIsBoundAndBothWhenItIsFree()
    {
        var keyboard = new CompiledProfile(DefaultMappings.Keyboard());
        Assert.True(ArCardsInput.IsBound(keyboard, ArCardsInput.RightShift)); // Select in the default profile
        Assert.True(ArCardsInput.Held(keyboard, new HashSet<string> { "ShiftLeft" }).Shift);
        Assert.False(ArCardsInput.Held(keyboard, new HashSet<string> { "ShiftRight" }).Shift);

        ControllerProfile free = DefaultMappings.Keyboard();
        free.Set(VitaControl.Select, InputBinding.OfKey("Backspace"));
        var freeKeyboard = new CompiledProfile(free);
        Assert.False(ArCardsInput.IsBound(freeKeyboard, ArCardsInput.RightShift));
        Assert.True(ArCardsInput.Held(freeKeyboard, new HashSet<string> { "ShiftRight" }).Shift);
    }

    // ------------------------------------------------------------------ the drawing

    [Fact]
    public void ThePanelDrawsTheBoxesAsTheyAreMarked()
    {
        var environment = new ArEnvironment();
        (byte[] Bgra, int Width, int Height)? on = ArPanelOverlay.Render(environment, 1f, "Tab");
        Assert.NotNull(on);
        Assert.Equal(((int)ArPanel.Width, (int)ArPanel.Height), (on.Value.Width, on.Value.Height));
        environment.SetOnTable(3, false);
        (byte[] Bgra, int Width, int Height)? off = ArPanelOverlay.Render(environment, 1f, "Tab");

        ArPanelRect box = ArPanel.CheckBox(3);
        int o = ((int)(box.Y + 15) * on.Value.Width + (int)(box.X + 12)) * 4;
        // checked: the accent fill (B 0xFF, G 0x9B, R 0x6E); unchecked: only an outline, the chip's dark surface inside
        Assert.True(on.Value.Bgra[o] > 0xE0 && on.Value.Bgra[o + 2] < 0x90, "checked box is filled");
        Assert.True(off!.Value.Bgra[o] < 0x60, "unchecked box is hollow");
        // the view from above shows the table (wood: red over blue)
        Vector2 wood = ArPanel.PanelPoint(0.5f, -0.3f);
        int w = ((int)wood.Y * on.Value.Width + (int)wood.X) * 4;
        Assert.True(on.Value.Bgra[w + 2] > on.Value.Bgra[w], "wood in the view from above");
        // 2x scale for a tall window
        Assert.Equal((int)(ArPanel.Width * 2), ArPanelOverlay.Render(environment, 2f, "Tab")!.Value.Width);
    }
}
