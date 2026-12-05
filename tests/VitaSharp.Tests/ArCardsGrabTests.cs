using System.Numerics;
using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// Holding a card with M (<see cref="ArEnvironment.GrabbedCard"/>) from the scene of the user's second F8 capture: the
/// Vita 106 cm away, 42 degrees up, the far card 03 small near the top-left of the picture; and M bound to the PS button
/// too in the player's profile (<see cref="ArCardsInput.GameKeys"/>).
/// </summary>
public sealed class ArCardsGrabTests(ITestOutputHelper output)
{
    /// <summary>The capture's "rear camera:" line: cards 01-06 where it had them, Vita looking at (-0.216, 0.107) m, yaw
    /// 4, elevation 42, 106 cm, roll 0.</summary>
    private static ArEnvironment CaptureScene()
    {
        var scene = new ArScene();
        (int Number, float X, float Y, float Degrees)[] cards =
        [
            (1, -0.211f, 0.133f, 6f), (2, -0.027f, 0.002f, -9f), (3, -0.371f, 0.314f, 17f),
            (4, 0.224f, 0.163f, -3f), (5, 0.304f, 0.094f, 11f), (6, 0.335f, 0.055f, -14f),
        ];
        foreach ((int number, float x, float y, float degrees) in cards)
        {
            ArCard card = scene.Card(number);
            card.X = x;
            card.Y = y;
            card.Rotation = degrees * MathF.PI / 180f;
        }

        return new ArEnvironment(scene) { Pose = new ArPose(-0.216f, 0.107f, 4f * MathF.PI / 180f, 42f * MathF.PI / 180f, 1.06f, 0f) };
    }

    /// <summary>Where table point (x, y) is in the 4:3 camera picture (0..1, top-left origin), as the renderer draws it.</summary>
    private static Vector2 InPicture(ArPose pose, float x, float y)
    {
        Vector3 relative = new Vector3(x, y, 0f) - pose.Position;
        Vector3 device = Vector3.Transform(relative, Quaternion.Inverse(pose.Orientation));
        float tan = MathF.Tan(ArRenderer.VerticalFovDegrees * MathF.PI / 360f);
        return new Vector2(0.5f + device.X / -device.Z / (2 * tan * 4f / 3f), 0.5f - device.Y / -device.Z / (2 * tan));
    }

    /// <summary>Where table point (x, y) is on the Vita's 960 x 544 screen: the game shows the 4:3 picture over the
    /// whole width, its top and bottom cut.</summary>
    private static Vector2 OnScreen(ArPose pose, float x, float y)
    {
        Vector2 picture = InPicture(pose, x, y);
        return new Vector2(picture.X, 0.5f + (picture.Y - 0.5f) * (960f / 544f) / (4f / 3f));
    }

    [Fact]
    public void TheFarCardIsWhereTheGameShowedItOnTheScreen()
    {
        using ArEnvironment environment = CaptureScene();
        ArCardView card = environment.Snapshot().Cards.First(c => c.Number == 3);
        Vector2 picture = InPicture(environment.Pose, card.X, card.Y);
        Vector2 screen = OnScreen(environment.Pose, card.X, card.Y);
        output.WriteLine($"card 03 centre: picture ({picture.X:0.000}, {picture.Y:0.000}), screen ({screen.X:0.000}, {screen.Y:0.000})");

        // the capture's frames.png: the card's centre near (90, 38) of a 240 x 136 thumbnail of the screen
        Assert.InRange(screen.X, 0.35f, 0.40f);
        Assert.InRange(screen.Y, 0.25f, 0.31f);
        // the pointer there is that picture point, not the picture point with the screen's numbers
        (float pictureX, float pictureY) = ArEnvironment.ScreenToPicture(screen.X, screen.Y, 4f / 3f);
        Assert.Equal(picture.X, pictureX, 0.0005f);
        Assert.Equal(picture.Y, pictureY, 0.0005f);
        // a picture as wide as the screen is the screen; a wider one fills the height, its sides cut
        Assert.Equal((0.25f, 0.75f), ArEnvironment.ScreenToPicture(0.25f, 0.75f, 960f / 544f));
        (float wideX, float wideY) = ArEnvironment.ScreenToPicture(0f, 0.25f, 2 * 960f / 544f);
        Assert.Equal(0.25f, wideX, 0.0005f);
        Assert.Equal(0.25f, wideY, 0.0005f);
    }

    [Theory]
    [InlineData(0f, 0f)]
    [InlineData(0.35f, 0.35f)]
    [InlineData(-0.35f, 0.35f)]
    [InlineData(0.35f, -0.35f)]
    [InlineData(-0.35f, -0.35f)]
    public void TheFarCardNearTheTopLeftIsHeldWhereverThePointerIsOnIt(float u, float v)
    {
        using ArEnvironment environment = CaptureScene();
        ArPose pose = environment.Pose;
        ArCardView card = environment.Snapshot().Cards.First(c => c.Number == 3);
        float cos = MathF.Cos(card.Rotation);
        float sin = MathF.Sin(card.Rotation);
        float x = card.X + (u * cos - v * sin) * 2 * card.HalfWidth;
        float y = card.Y + (u * sin + v * cos) * 2 * card.HalfHeight;
        Vector2 screen = OnScreen(pose, x, y);
        output.WriteLine($"card 03 point ({u}, {v}) on the screen at ({screen.X:0.000}, {screen.Y:0.000})");
        Assert.InRange(screen.X, 0f, 1f);
        Assert.InRange(screen.Y, 0f, 1f);

        environment.PointerMoved(screen.X, screen.Y);
        environment.SetHeld(new ArHeldControls { Grab = true });
        Assert.Equal(3, environment.GrabbedCard);
        environment.SetHeld(new ArHeldControls());
        Assert.Equal(0, environment.GrabbedCard);
    }

    [Fact]
    public void WithTheCardsOnAKeyOfHoldTheCardDoesNotPressTheVitaButtonItIsAlsoBoundTo()
    {
        ControllerProfile profile = DefaultMappings.Keyboard();
        profile.Add(VitaControl.PS, InputBinding.OfKey("M"));
        var keyboard = new CompiledProfile(profile);
        HashSet<string> held = ["M", "W"];
        var scratch = new HashSet<string>();

        // the option off: the game reads every key, M presses PS as the player mapped it
        Assert.Same(held, ArCardsInput.GameKeys(keyboard, held, null, scratch));
        Assert.True(InputMapper.Map(keyboard, null, held).State.Buttons.HasFlag(VitaButtons.PsButton));

        using var environment = new ArEnvironment();
        HashSet<string> game = ArCardsInput.GameKeys(keyboard, held, environment, scratch);
        Assert.Equal(["W"], game);
        MappedInput mapped = InputMapper.Map(keyboard, null, game);
        Assert.False(mapped.State.Buttons.HasFlag(VitaButtons.PsButton), "holding M to drag a card pressed PS");
        Assert.True(mapped.State.Ly < 128, "the other keys still reach the game");
        // no cards key held: the same set, nothing copied
        HashSet<string> plain = ["W"];
        Assert.Same(plain, ArCardsInput.GameKeys(keyboard, plain, environment, scratch));

        List<(string Key, VitaControl CardControl, string Other)> shared = ArCardsInput.SharedCardKeys(profile);
        Assert.Equal([("M", VitaControl.ArGrabCard, "PS")], shared);
    }
}
