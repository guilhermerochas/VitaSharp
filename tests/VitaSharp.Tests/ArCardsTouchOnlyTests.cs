using VitaSharp.Core.Capture;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Host;
using VitaSharp.Desktop.Input;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// "Cliques e toques so para o jogo" of the VR cards' panel (<see cref="ArCardsSwitch.TouchOnly"/>): on, no mouse
/// gesture moves the virtual Vita or a card (middle button drag, wheel, M + pointer) and a click on an empty spot of the
/// open panel goes on to the game (the window's left button is then a front touch, as with the cards off); the keys
/// still move the Vita. Off, the mouse drives the environment exactly as before. The choice is saved per game. A
/// scratch data folder (never the user's).
/// </summary>
[Collection("launcher")]
public sealed class ArCardsTouchOnlyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-artouch-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);

    public ArCardsTouchOnlyTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        CaptureContext.RearCameraInfo = null;
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private static ArCardsSwitch CardsOn(bool touchOnly) => new(null, null, () => new ArEnvironment(), enabled: true, touchOnly: touchOnly);

    /// <summary>A point of the game's screen over a card at the environment's start pose (0..1).</summary>
    private static (float X, float Y) PointOverACard(ArEnvironment environment)
    {
        for (float y = 0.05f; y < 1f; y += 0.05f)
        {
            for (float x = 0.05f; x < 1f; x += 0.05f)
            {
                environment.PointerMoved(x, y);
                environment.SetHeld(new ArHeldControls { Grab = true });
                int held = environment.GrabbedCard;
                environment.SetHeld(new ArHeldControls());
                if (held != 0)
                {
                    return (x, y);
                }
            }
        }

        throw new InvalidOperationException("no card on the screen at the start pose");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithTouchOnlyNoMouseGestureMovesTheVitaOrACard(bool touchOnly)
    {
        ArCardsSwitch cards = CardsOn(touchOnly);
        ArEnvironment environment = cards.Environment;
        (float cardX, float cardY) = PointOverACard(environment);
        ArTableSnapshot tableBefore = environment.Snapshot();
        ArPose goalBefore = environment.Goal;
        using var input = new HostInput(_root, controllers: false) { ArSwitch = cards };

        input.MouseLook(40, 25); // middle button drag
        input.Wheel(2);
        input.PointerMoved(cardX, cardY); // M + pointer: hold the card under it and drag it away
        input.KeyChanged("M", true);
        int grabbed = environment.GrabbedCard;
        input.PointerMoved(0.9f, 0.9f);
        input.KeyChanged("M", false);

        if (touchOnly)
        {
            Assert.Same(environment, input.ArCards); // the cards stay on: camera and sensors still follow the table
            Assert.Null(input.ArMouse);
            Assert.Equal(goalBefore, environment.Goal);
            Assert.Equal(0, grabbed);
            Assert.Equal(tableBefore.Cards.Select(c => (c.Number, c.X, c.Y)), environment.Snapshot().Cards.Select(c => (c.Number, c.X, c.Y)));
        }
        else
        {
            // the neighbour that must not change: the mouse drives the environment as before
            Assert.Same(environment, input.ArMouse);
            Assert.NotEqual(goalBefore.Yaw, environment.Goal.Yaw);
            Assert.True(environment.Goal.Distance < goalBefore.Distance);
            Assert.NotEqual(0, grabbed);
            Assert.NotEqual(tableBefore.Cards.Select(c => (c.Number, c.X, c.Y)), environment.Snapshot().Cards.Select(c => (c.Number, c.X, c.Y)));
        }
    }

    [Fact]
    public void WithTouchOnlyTheKeysStillMoveTheVita()
    {
        ArCardsSwitch cards = CardsOn(touchOnly: true);
        ArEnvironment environment = cards.Environment;
        using var input = new HostInput(_root, controllers: false) { ArSwitch = cards };
        ArPose before = environment.Goal;

        input.KeyChanged("PageUp", true); // zoom key held
        environment.Tick(1_000_000);
        environment.Tick(1_100_000);
        input.KeyChanged("PageUp", false);

        Assert.True(environment.Goal.Distance < before.Distance);
    }

    [Fact]
    public void ThePanelRowSwitchesTouchOnlyAndShowsIt()
    {
        ArCardsSwitch cards = CardsOn(touchOnly: false);
        var panel = new ArPanel(cards.Environment, cards);
        var changes = new List<bool>();
        cards.TouchOnlyChanged += changes.Add;
        ArPanelRect row = ArPanel.TouchOnlyRow;

        Assert.Equal(ArPanelItem.TouchOnly, ArPanel.HitTest(row.X + row.Width / 2, row.Y + row.Height / 2).Item);
        Assert.True(panel.PointerDown(row.X + row.Width / 2, row.Y + row.Height / 2));
        Assert.True(cards.TouchOnly);
        Assert.Null(cards.MouseTarget);
        Assert.NotNull(cards.Active);
        Assert.Contains("clicks and touches only for the game: on", CaptureContext.RearCameraInfo!());
        Assert.True(panel.PointerDown(row.X + row.Width / 2, row.Y + row.Height / 2));
        Assert.False(cards.TouchOnly);
        Assert.Same(cards.Active, cards.MouseTarget);
        Assert.Equal([true, false], changes);

        // the rows do not overlap and the view from above still ends where the card chips start
        Assert.True(ArPanel.EnableRow.Y + ArPanel.EnableRow.Height <= row.Y);
        Assert.True(row.Y + row.Height <= ArPanel.TopView.Y);
        Assert.True(ArPanel.TopView.Y + ArPanel.TopView.Height <= ArPanel.Chip(1).Y);

        // without the in-game switch (the libretro core's panel) the row is not there: nothing happens
        var bare = new ArPanel(new ArEnvironment());
        Assert.False(bare.PointerDown(row.X + row.Width / 2, row.Y + row.Height / 2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AClickOnAnEmptySpotOfTheOpenPanelGoesToTheGameOnlyWithTouchOnly(bool touchOnly)
    {
        ArCardsSwitch cards = CardsOn(touchOnly);
        const int Width = 1280;
        const int Height = 544;
        using var host = new ArPanelHost(cards, (_, _, _) => { }, () => (Width, Height), () => "Tab");
        host.Toggle();
        float scale = ArPanelOverlay.Scale(Height);
        int panelWidth = (int)Math.Ceiling(ArPanel.Width * scale);
        int panelHeight = (int)Math.Ceiling(ArPanel.Height * scale);
        (int ox, int oy) = VitaSharp.Renderer.Vulkan.VulkanRenderer.SideOverlayOrigin(panelWidth, panelHeight, Width, Height);

        // the empty corner at the bottom right of the panel (no switch, button or card there)
        Assert.Equal(ArPanelItem.None, ArPanel.HitTest(ArPanel.Width - 2, ArPanel.Height - 2).Item);
        bool panelTook = host.MouseDown(ox + (int)((ArPanel.Width - 2) * scale), oy + (int)((ArPanel.Height - 2) * scale), true);
        Assert.Equal(!touchOnly, panelTook);

        // the panel's own switch rows keep their clicks in both cases
        ArPanelRect row = ArPanel.TouchOnlyRow;
        Assert.True(host.MouseDown(ox + (int)((row.X + 20) * scale), oy + (int)((row.Y + row.Height / 2) * scale), true));
        host.MouseUp();
        Assert.Equal(!touchOnly, cards.TouchOnly);

        // outside the panel: always the game's
        Assert.False(host.MouseDown(10, 10, true));
    }

    [Fact]
    public void TheChoiceIsSavedPerGameAndRunsWithTheGame()
    {
        string data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        Environment.SetEnvironmentVariable(EnvVars.Data, data);
        var launcher = new LauncherSettings { CameraBack = "none" };
        launcher.Save();

        LauncherSettings.SaveGameArCardsTouchOnly("PCSB00001", true); // the game process
        LauncherSettings saved = LauncherSettings.Load();
        Assert.True(saved.Games["PCSB00001"].ArCardsTouchOnly);
        Assert.Contains(ArCardsOption.TouchOnlyOption + "=on", saved.RunOptions("PCSB00001"));
        Assert.DoesNotContain(ArCardsOption.TouchOnlyOption + "=on", saved.RunOptions("PCSB00002"));

        launcher.ReloadGameArCards("PCSB00001"); // the launcher, when the game ends
        Assert.True(launcher.Games["PCSB00001"].ArCardsTouchOnly);
        launcher.Save();
        Assert.True(LauncherSettings.Load().Games["PCSB00001"].ArCardsTouchOnly);

        LauncherSettings.SaveGameArCardsTouchOnly("PCSB00001", false); // off is the default: no choice stored
        Assert.Null(LauncherSettings.Load().Games["PCSB00001"].ArCardsTouchOnly);
        Assert.DoesNotContain(ArCardsOption.TouchOnlyOption + "=on", LauncherSettings.Load().RunOptions("PCSB00001"));
        launcher.ReloadGameArCards("PCSB00001");
        Assert.Null(launcher.Games["PCSB00001"].ArCardsTouchOnly);
    }
}
