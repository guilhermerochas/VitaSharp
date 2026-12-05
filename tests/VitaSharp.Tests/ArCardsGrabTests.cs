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
