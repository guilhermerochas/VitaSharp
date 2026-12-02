using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;

namespace VitaSharp.Tests;

/// <summary>
/// The controls of the virtual Vita of "Ativar cartas VR" (<see cref="ArEnvironment"/>, approved prototype v3): each
/// control gives the expected goal pose, the pose follows it, and with the option off the mapped input is untouched.
/// Time is controlled (<see cref="ArEnvironment.Tick"/> with explicit microseconds), never the host clock.
/// </summary>
public sealed class ArCardsControlsTests
{
    private const float Tolerance = 1e-4f;
    private const long Start = 1_000_000;
    private const long TenthUs = 100_000;

    private static ArEnvironment At(ArPose pose)
    {
        var environment = new ArEnvironment { Pose = pose };
        environment.Tick(Start);
        return environment;
    }

    private static ArPose Flat => new(0f, 0f, 0f, 1.2f, 0.4f, 0f);

    // ------------------------------------------------------------------ mouse

    [Fact]
    public void MiddleDragTurnsAndTiltsAndWithShiftWalks()
    {
        ArEnvironment environment = At(Flat);
        environment.MouseDrag(100, 0, walk: false);
        Assert.Equal(-0.5f, environment.Goal.Yaw, Tolerance);
        environment.MouseDrag(0, 40, walk: false);
        Assert.Equal(1.4f, environment.Goal.Elevation, Tolerance);

        ArEnvironment walker = At(Flat);
        walker.MouseDrag(0, -100, walk: true); // dragging up walks forward: yaw 0 looks north (+y)
        Assert.Equal(0.12f, walker.Goal.TargetY, Tolerance);
        Assert.Equal(0f, walker.Goal.TargetX, Tolerance);
        walker.SetHeld(new ArHeldControls(Shift: true)); // Shift held makes a plain middle drag walk too
        walker.MouseDrag(50, 0, walk: false);
        Assert.Equal(0.06f, walker.Goal.TargetX, Tolerance);
        Assert.Equal(0f, walker.Goal.Yaw, Tolerance);
    }

    [Fact]
    public void TheWheelBringsTheVitaCloserAndFarther()
    {
        ArEnvironment environment = At(Flat);
        environment.Wheel(1);
        Assert.Equal(0.4f * MathF.Exp(-0.12f), environment.Goal.Distance, Tolerance);
        environment.Wheel(-2);
        Assert.Equal(0.4f * MathF.Exp(0.12f), environment.Goal.Distance, Tolerance);
    }

    // ------------------------------------------------------------------ keys

    [Theory]
    [InlineData("tiltForward", 0f, 0f, 0f, 1.3f, 0.4f, 0f)]
    [InlineData("tiltBack", 0f, 0f, 0f, 1.1f, 0.4f, 0f)]
    [InlineData("tiltLeft", 0f, 0f, 0f, 1.2f, 0.4f, 0.1f)]
    [InlineData("tiltRight", 0f, 0f, 0f, 1.2f, 0.4f, -0.1f)]
    [InlineData("twistLeft", 0f, 0f, 0.12f, 1.2f, 0.4f, 0f)]
    [InlineData("twistRight", 0f, 0f, -0.12f, 1.2f, 0.4f, 0f)]
    [InlineData("shiftForward", 0f, 0.025f, 0f, 1.2f, 0.4f, 0f)]
    [InlineData("shiftRight", 0.025f, 0f, 0f, 1.2f, 0.4f, 0f)]
    public void HeldKeysMoveTheGoalAtThePrototypesRates(string control, float x, float y, float yaw, float elevation, float distance, float roll)
    {
        ArEnvironment environment = At(Flat);
        environment.SetHeld(control switch
        {
            "tiltForward" => new ArHeldControls(TiltForward: 1),
            "tiltBack" => new ArHeldControls(TiltBack: 1),
            "tiltLeft" => new ArHeldControls(TiltLeft: 1),
            "tiltRight" => new ArHeldControls(TiltRight: 1),
            "twistLeft" => new ArHeldControls(TwistLeft: 1),
            "twistRight" => new ArHeldControls(TwistRight: 1),
            "shiftForward" => new ArHeldControls(TiltForward: 1, Shift: true),
            _ => new ArHeldControls(TiltRight: 1, Shift: true),
        });
        environment.Tick(Start + TenthUs);
        AssertPose(new ArPose(x, y, yaw, elevation, distance, roll), environment.Goal);
    }

    [Fact]
    public void PageUpAndPageDownZoom()
    {
        ArEnvironment environment = At(Flat);
        environment.SetHeld(new ArHeldControls(ZoomIn: true));
        environment.Tick(Start + TenthUs);
        Assert.Equal(0.4f * MathF.Exp(-0.12f), environment.Goal.Distance, Tolerance);
        environment.SetHeld(new ArHeldControls(ZoomOut: true));
        environment.Tick(Start + 2 * TenthUs);
        Assert.Equal(0.4f, environment.Goal.Distance, Tolerance);
    }

    [Fact]
    public void TheDefaultKeysAreTheOnesOfThePrototype()
    {
        var keyboard = new CompiledProfile(DefaultMappings.Keyboard());
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("T")).TiltForward);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("G")).TiltBack);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("F")).TiltLeft);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("H")).TiltRight);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("R")).TwistLeft);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("Y")).TwistRight);
        Assert.True(ArCardsInput.Held(keyboard, Keys("PageUp")).ZoomIn);
        Assert.True(ArCardsInput.Held(keyboard, Keys("PageDown")).ZoomOut);
        Assert.True(ArCardsInput.Held(keyboard, Keys("M")).Grab);
        Assert.True(ArCardsInput.Held(keyboard, Keys("B")).Recenter);
        Assert.True(ArCardsInput.Held(keyboard, Keys("Keypad2")).Recenter);
        ArHeldControls walk = ArCardsInput.Held(keyboard, Keys("ShiftLeft", "T"));
        Assert.True(walk.Shift);
        Assert.Equal(1f, walk.TiltForward);
        // the new keys press no Vita button and nothing else of the default keyboard
        foreach (string key in (string[])["PageUp", "PageDown", "M"])
        {
            string binding = InputBinding.OfKey(key).ToString();
            var users = VitaControls.All.Where(c => keyboard.Profile.Get(c).Any(b => b.ToString() == binding)).ToList();
            Assert.Single(users);
            Assert.True(VitaControls.IsArCards(users[0]));
        }

        Assert.Contains(DefaultMappings.Gamepad("id", "pad", ControllerKind.Generic).Get(VitaControl.ArPadMove), b => b.ToString() == InputBinding.Of(PadButton.RightStick).ToString());
    }

    [Fact]
    public void Keypad2RecentresAndKeypad5TiltsBackByDefault()
    {
        var keyboard = new CompiledProfile(DefaultMappings.Keyboard());
        Assert.True(ArCardsInput.Held(keyboard, Keys("Keypad2")).Recenter);
        Assert.Equal(0f, ArCardsInput.Held(keyboard, Keys("Keypad2")).TiltBack);
        Assert.Equal(1f, ArCardsInput.Held(keyboard, Keys("Keypad5")).TiltBack);
        Assert.False(ArCardsInput.Held(keyboard, Keys("Keypad5")).Recenter);
    }

    [Fact]
    public void TheNumberRowKeysDoTheSameInThisMode()
    {
        ArEnvironment environment = At(new ArPose(0.3f, -0.2f, 0.5f, 0.6f, 0.8f, 0.3f));
        environment.SetKeys(Keys("Number5"), new ArHeldControls());
        Assert.NotEqual(ArPose.OverTable, environment.Goal); // 5 no longer re-centres
        float elevation = environment.Goal.Elevation;
        environment.Tick(Start + TenthUs);
        Assert.NotEqual(elevation, environment.Goal.Elevation); // it tilts back
        environment.SetKeys(Keys(), new ArHeldControls());
        environment.SetKeys(Keys("Number2"), new ArHeldControls());
        Assert.Equal(ArPose.OverTable, environment.Goal);
    }

    [Fact]
    public void ASavedKeyboardProfileKeepsTheKeysTheUserLeft()
    {
        string path = Path.Combine(Path.GetTempPath(), "vs-key52-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            ControllerProfile old = DefaultMappings.Keyboard();
            old.Set(VitaControl.MotionRecenter, InputBinding.OfKey("Keypad5"));
            old.Add(VitaControl.MotionRecenter, InputBinding.OfKey("B"));
            old.Set(VitaControl.TiltBack, InputBinding.OfKey("Keypad2"));
            old.Add(VitaControl.TiltBack, InputBinding.OfKey("G"));
            var store = new InputProfileStore(path);
            store.Put(old);
            ControllerProfile loaded = store.KeyboardProfile();
            Assert.Contains(loaded.Get(VitaControl.MotionRecenter), b => b.ToString() == InputBinding.OfKey("Keypad5").ToString());
            Assert.DoesNotContain(loaded.Get(VitaControl.MotionRecenter), b => b.ToString() == InputBinding.OfKey("Keypad2").ToString());
            Assert.Contains(loaded.Get(VitaControl.TiltBack), b => b.ToString() == InputBinding.OfKey("Keypad2").ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReCentreEasesThePoseBackOverTheTable()
    {
        ArEnvironment environment = At(new ArPose(0.3f, -0.2f, 0.5f, 0.6f, 0.8f, 0.3f));
        environment.SetKeys(Keys("Number2"), new ArHeldControls());
        Assert.Equal(ArPose.OverTable, environment.Goal);
        environment.Tick(Start + TenthUs);
        float k = 1f - MathF.Exp(-0.1f * ArEnvironment.FollowRate);
        // the pose closes the same share of every gap per tick
        Assert.Equal(0.3f + (0f - 0.3f) * k, environment.Pose.TargetX, Tolerance);
        Assert.Equal(0.8f + (0.34f - 0.8f) * k, environment.Pose.Distance, Tolerance);
        for (int i = 2; i < 40; i++)
        {
            environment.Tick(Start + i * TenthUs);
        }

        AssertPose(ArPose.OverTable, environment.Pose);
    }

    // ------------------------------------------------------------------ controller

    [Fact]
    public void R3GivesTheRightStickToTheVitaAndL2WalksR2Zooms()
    {
        ArEnvironment environment = At(Flat);
        Assert.False(environment.SetPad(1f, 0f, 0f, 0f, toggle: false));
        environment.Tick(Start + TenthUs);
        AssertPose(Flat, environment.Goal); // the stick goes to the game

        Assert.True(environment.SetPad(1f, 0f, 0f, 0f, toggle: true));
        environment.Tick(Start + 2 * TenthUs);
        Assert.Equal(-0.16f, environment.Goal.Yaw, Tolerance);
        Assert.True(environment.SetPad(0f, 1f, 0f, 0f, toggle: true)); // still held: no second toggle
        environment.Tick(Start + 3 * TenthUs);
        Assert.Equal(1.2f + 0.13f, environment.Goal.Elevation, Tolerance);

        ArEnvironment walker = At(Flat);
        walker.SetPad(0f, 0f, 0f, 0f, toggle: true);
        walker.SetPad(0f, -1f, 1f, 0f, toggle: false); // L2 + stick up walks forward
        walker.Tick(Start + TenthUs);
        Assert.Equal(0.03f, walker.Goal.TargetY, Tolerance);
        walker.SetPad(0f, 1f, 0f, 1f, toggle: false); // R2 + stick down moves away
        walker.Tick(Start + 2 * TenthUs);
        Assert.Equal(0.4f * MathF.Exp(0.12f), walker.Goal.Distance, Tolerance);
        Assert.False(walker.SetPad(0f, 0f, 0f, 0f, toggle: true)); // R3 again: back to the game
    }

    [Fact]
    public void TheStickDeadZoneKeepsASmallDriftStill()
    {
        ArEnvironment environment = At(Flat);
        environment.SetPad(0.14f, -0.1f, 0f, 0f, toggle: true);
        environment.Tick(Start + TenthUs);
        AssertPose(Flat, environment.Goal);
    }

    [Fact]
    public void FeedPadReadsR3TheStickAndTheTriggersOfTheController()
    {
        var pad = new PadSnapshot { IsGamepad = true };
        pad.Buttons[(int)PadButton.RightStick] = true;
        pad.Axes[(int)PadAxis.RightX] = 1f;
        var profile = new CompiledProfile(DefaultMappings.Gamepad("id", "pad", ControllerKind.Generic));
        ArEnvironment environment = At(Flat);
        Assert.True(ArCardsInput.FeedPad(environment, profile, pad));
        environment.Tick(Start + TenthUs);
        Assert.Equal(-0.16f, environment.Goal.Yaw, Tolerance);

        // a saved profile from before the option (no binding for it) still toggles with R3
        ControllerProfile old = DefaultMappings.Gamepad("id", "pad", ControllerKind.Generic);
        old.Set(VitaControl.ArPadMove, null);
        pad.Buttons[(int)PadButton.RightStick] = false;
        ArEnvironment other = At(Flat);
        ArCardsInput.FeedPad(other, new CompiledProfile(old), pad);
        pad.Buttons[(int)PadButton.RightStick] = true;
        Assert.True(ArCardsInput.FeedPad(other, new CompiledProfile(old), pad));
    }

    [Fact]
    public void OffTheMappedInputIsUntouchedAndOnTheGameLosesOnlyTheRightStickWhileItMovesTheVita()
    {
        var mapped = new MappedInput { State = new ControllerState { Buttons = VitaButtons.Cross, Lx = 10, Ly = 20, Rx = 250, Ry = 5 }, Lx = -1, Ly = -0.5f, Rx = 1, Ry = -1 };
        MappedInput before = mapped;

        ArCardsInput.KeepRightStickFromGame(ref mapped, null); // option off
        AssertSameInput(before, mapped);

        ArEnvironment environment = At(Flat);
        ArCardsInput.KeepRightStickFromGame(ref mapped, environment); // on, stick on the game
        AssertSameInput(before, mapped);

        environment.SetPad(0f, 0f, 0f, 0f, toggle: true);
        ArCardsInput.KeepRightStickFromGame(ref mapped, environment);
        Assert.Equal((byte)128, mapped.State.Rx);
        Assert.Equal((byte)128, mapped.State.Ry);
        Assert.Equal(0f, mapped.Rx);
        Assert.Equal(before.State.Buttons, mapped.State.Buttons);
        Assert.Equal(before.State.Lx, mapped.State.Lx);
        Assert.Equal(before.Lx, mapped.Lx);
    }

    // ------------------------------------------------------------------ gyroscope

    [Fact]
    public void TheControllersGyroscopeTurnsTheVitaAboutItsOwnAxes()
    {
        const float Deg = MathF.PI / 180;
        var tilted = new ArPose(0.1f, 0.05f, 30 * Deg, 60 * Deg, 0.3f, 0f);
        ArEnvironment environment = At(tilted);
        environment.AddGyro(new Vector3(0.5f, 0f, 0f), 0.2f); // raising the top edge 0.1 rad looks less down
        AssertPose(tilted with { Elevation = 60 * Deg - 0.1f }, environment.Goal);

        ArEnvironment roller = At(tilted);
        roller.AddGyro(new Vector3(0f, 0f, 1f), 0.1f); // about the screen normal = the view axis
        AssertPose(tilted with { Roll = 0.1f }, roller.Goal);
    }

    [Theory]
    [InlineData(0f, 1.2f, 0f)]
    [InlineData(2.5f, 0.3f, 0.7f)]
    [InlineData(-1f, 1.5f, -0.4f)]
    public void AnOrbitPoseSurvivesTheRoundTripThroughItsOrientation(float yaw, float elevation, float roll)
    {
        var pose = new ArPose(0.1f, -0.1f, yaw, elevation, 0.5f, roll);
        AssertPose(pose, ArEnvironment.FromOrientation(pose with { Yaw = yaw + 0.01f }, pose.Orientation));
    }

    // ------------------------------------------------------------------ holding a card (M)

    [Fact]
    public void MHeldOverACardDragsItOnTheTableAndNothingElse()
    {
        ArCard card = new ArScene().Card(1);
        ArEnvironment environment = At(new ArPose(card.X, card.Y, 0f, MathF.PI / 2, 0.2f, 0f));
        environment.PointerMoved(0.5f, 0.5f); // the middle of the picture is the card's centre
        environment.SetHeld(new ArHeldControls(Grab: true));
        Assert.Equal(1, environment.GrabbedCard);

        environment.PointerMoved(0.6f, 0.5f);
        float tan = MathF.Tan(ArRenderer.VerticalFovDegrees * MathF.PI / 360f);
        float moved = 0.1f * 2 * tan * (4f / 3f) * 0.2f; // picture x -> table metres at 20 cm straight down
        float x = 0;
        environment.EditScene(scene => x = scene.Card(1).X);
        Assert.Equal(card.X + moved, x, Tolerance);

        environment.SetHeld(new ArHeldControls());
        Assert.Equal(0, environment.GrabbedCard);
        environment.PointerMoved(0.9f, 0.9f); // released: the card stays
        environment.EditScene(scene => x = scene.Card(1).X);
        Assert.Equal(card.X + moved, x, Tolerance);

        // over the bare table: nothing is held
        environment.PointerMoved(0.95f, 0.05f);
        environment.SetHeld(new ArHeldControls(Grab: true));
        Assert.Equal(0, environment.GrabbedCard);
    }

    // ------------------------------------------------------------------ helpers

    private static void AssertSameInput(MappedInput expected, MappedInput actual)
    {
        Assert.Equal(expected.State.Buttons, actual.State.Buttons);
        Assert.Equal((expected.State.Lx, expected.State.Ly, expected.State.Rx, expected.State.Ry), (actual.State.Lx, actual.State.Ly, actual.State.Rx, actual.State.Ry));
        Assert.Equal((expected.Lx, expected.Ly, expected.Rx, expected.Ry), (actual.Lx, actual.Ly, actual.Rx, actual.Ry));
        Assert.Equal((expected.FrontCount, expected.BackCount), (actual.FrontCount, actual.BackCount));
    }

    private static HashSet<string> Keys(params string[] keys) => new(keys);

    private static void AssertPose(ArPose expected, ArPose actual)
    {
        Assert.True(
            MathF.Abs(expected.TargetX - actual.TargetX) < Tolerance && MathF.Abs(expected.TargetY - actual.TargetY) < Tolerance
            && MathF.Abs(MathF.IEEERemainder(expected.Yaw - actual.Yaw, 2 * MathF.PI)) < Tolerance
            && MathF.Abs(expected.Elevation - actual.Elevation) < Tolerance && MathF.Abs(expected.Distance - actual.Distance) < Tolerance
            && MathF.Abs(expected.Roll - actual.Roll) < Tolerance,
            $"expected {expected}, got {actual}");
    }
}
