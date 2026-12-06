using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;

namespace VitaSharp.Tests;

/// <summary>
/// Shift + keypad on Windows with NumLock on: Windows turns Num8 into Up by releasing Shift for the application around
/// the key (WM_KEYUP VK_SHIFT before the key's WM_KEYDOWN, WM_KEYDOWN VK_SHIFT after its WM_KEYUP) while the player
/// holds Shift; GLFW names the key by its scancode (0x48 = Keypad8) but passes the fake Shift on. The filter keeps the
/// physical Shift: Shift + Num8 walks forward in the cards mode, a Shift bound to a Vita control stays pressed. The
/// neighbours do not change: keypad without Shift (NumLock on or off), the real arrows, Shift + T/G/F/H, a real Shift
/// release, other platforms.
/// </summary>
public sealed class ShiftKeypadFilterTests
{
    // GLFW's Windows scancodes (PS/2 set 1, 0x100 = extended)
    private const int LeftShiftCode = 0x2A, RightShiftCode = 0x36, Keypad8Code = 0x48, Keypad4Code = 0x4B, UpArrowCode = 0x148, TCode = 0x14;

    /// <summary>The keys the application holds after the delivered events (what HostInput.KeyChanged builds), and the
    /// delivered events in order.</summary>
    private sealed class Sink
    {
        public readonly HashSet<string> Keys = [];
        public readonly List<string> Events = [];
        public readonly List<string> Notes = [];

        public void Deliver(string key, int scancode, bool down)
        {
            Events.Add((down ? "+" : "-") + key);
            if (down)
            {
                Keys.Add(key);
            }
            else
            {
                Keys.Remove(key);
            }
        }
    }

    private static (ShiftKeypadFilter Filter, Sink Sink) Make(bool windows = true)
    {
        var sink = new Sink();
        return (new ShiftKeypadFilter(windows, sink.Deliver, sink.Notes.Add), sink);
    }

    private static ArHeldControls Held(Sink sink) =>
        ArCardsInput.Held(new CompiledProfile(DefaultMappings.Keyboard()), sink.Keys);

    /// <summary>The user's case, the events as Windows hands them to GLFW: Shift down; Num8 pressed (fake Shift up, then
    /// Keypad8 with its keypad scancode, the same poll); Num8 released (Keypad8 up, then the fake Shift down); Shift
    /// released. While Num8 is held the cards mode reads Shift + forward: it walks forward.</summary>
    [Fact]
    public void HoldingLeftShiftWithNumLockOnNumpad8WalksForward()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.EndOfEvents();
        // Num8 pressed: Windows' fake Shift release, then the key (VK_UP with the keypad's non-extended scancode)
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();

        ArHeldControls held = Held(sink);
        Assert.True(held.Shift, "Shift was let go by the fake release: keys " + string.Join(",", sink.Keys));
        Assert.True(held.TiltForward > 0, "Keypad8 not held");
        Assert.True(filter.KeepingShift);

        // key repeat while held: more Keypad8 downs, no Shift message
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        Assert.True(Held(sink).Shift);

        // Num8 released: the key, then Windows' fake Shift press
        filter.Key("Keypad8", Keypad8Code, false);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.EndOfEvents();
        Assert.Equal([ShiftKeypadFilter.LeftShift], sink.Keys);
        Assert.False(filter.KeepingShift);

        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.EndOfEvents();
        Assert.Empty(sink.Keys);
        // Shift went down once and up once: the fake release and press never reached the application
        Assert.Equal(["+ShiftLeft", "+Keypad8", "+Keypad8", "-Keypad8", "-ShiftLeft"], sink.Events);
    }

    /// <summary>Every keypad key Windows translates (digits and the decimal point) keeps Shift the same way.</summary>
    [Theory]
    [InlineData("Keypad0", 0x52)]
    [InlineData("Keypad2", 0x50)]
    [InlineData("Keypad4", 0x4B)]
    [InlineData("Keypad5", 0x4C)]
    [InlineData("Keypad6", 0x4D)]
    [InlineData("Keypad7", 0x47)]
    [InlineData("Keypad9", 0x49)]
    [InlineData("KeypadDecimal", 0x53)]
    public void EveryTranslatedKeypadKeyKeepsShift(string key, int scancode)
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key(key, scancode, true);
        filter.EndOfEvents();
        Assert.Equal(2, sink.Keys.Count);
        Assert.Contains(ShiftKeypadFilter.LeftShift, sink.Keys);
        Assert.Contains(key, sink.Keys);
    }

    /// <summary>The Vita mapping too: the default profile binds the right Shift to Select; Shift + keypad keeps it
    /// pressed (GLFW releases both Shift keys on the fake VK_SHIFT up; only the held one comes).</summary>
    [Fact]
    public void RightShiftBoundToAVitaControlStaysPressedOverTheKeypadKey()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        var keyboard = new CompiledProfile(DefaultMappings.Keyboard());
        filter.Key(ShiftKeypadFilter.RightShift, RightShiftCode, true);
        filter.EndOfEvents();
        float before = InputMapper.Value(keyboard, VitaControl.Select, null, sink.Keys);
        filter.Key(ShiftKeypadFilter.RightShift, RightShiftCode, false);
        filter.Key("Keypad4", Keypad4Code, true);
        filter.EndOfEvents();
        Assert.Equal(before, InputMapper.Value(keyboard, VitaControl.Select, null, sink.Keys));
        Assert.Contains("Keypad4", sink.Keys);
    }

    /// <summary>Num8 then Num4 (diagonal) with Shift: Shift stays held whichever key's release brings the fake press.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoKeypadKeysKeepShiftUntilTheFakePress(bool pressAfterFirstRelease)
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        filter.Key("Keypad4", Keypad4Code, true);
        filter.EndOfEvents();
        filter.Key("Keypad8", Keypad8Code, false);
        if (pressAfterFirstRelease)
        {
            filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        }

        filter.EndOfEvents();
        Assert.Contains(ShiftKeypadFilter.LeftShift, sink.Keys);
        filter.Key("Keypad4", Keypad4Code, false);
        if (!pressAfterFirstRelease)
        {
            filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        }

        filter.EndOfEvents();
        Assert.Equal([ShiftKeypadFilter.LeftShift], sink.Keys);
        Assert.Single(sink.Events, e => e == "+ShiftLeft");
    }

    /// <summary>The player lets Shift go while Num8 is held: the real release reaches the application at the end of
    /// that poll, and Num8 then tilts (no Shift stuck).</summary>
    [Fact]
    public void RealShiftReleaseWhileTheKeypadKeyIsHeldLetsShiftGo()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.EndOfEvents();
        Assert.Equal(["Keypad8"], sink.Keys);
        Assert.False(Held(sink).Shift);
        filter.Key("Keypad8", Keypad8Code, false);
        filter.EndOfEvents();
        Assert.Empty(sink.Keys);
    }

    /// <summary>No Shift release came while Num8 was held and no fake press after its release (Shift was let go with
    /// no message): Shift is released at the end of that poll, not left stuck.</summary>
    [Fact]
    public void NoFakePressAfterTheKeypadKeyReleasesShift()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        filter.Key("Keypad8", Keypad8Code, false);
        filter.EndOfEvents();
        Assert.Empty(sink.Keys);
        Assert.False(filter.KeepingShift);
    }

    /// <summary>A real Shift release and a keypad press in a later poll: Shift is released (only a release in the same
    /// poll right before the keypad key is the fake one).</summary>
    [Fact]
    public void ShiftReleasedBeforeTheKeypadKeyInAnEarlierPollIsReleased()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.EndOfEvents();
        Assert.Empty(sink.Keys);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        Assert.Equal(["Keypad8"], sink.Keys);
        Assert.Equal(["+ShiftLeft", "-ShiftLeft", "+Keypad8"], sink.Events);
    }

    /// <summary>A Shift release followed by another key in the same poll goes out first, in order.</summary>
    [Fact]
    public void AShiftReleaseBeforeAnotherKeyKeepsTheOrder()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("T", TCode, true);
        filter.EndOfEvents();
        Assert.Equal(["+ShiftLeft", "-ShiftLeft", "+T"], sink.Events);
    }

    /// <summary>Unchanged neighbours: the keypad without Shift (NumLock on or off: GLFW names it by scancode either
    /// way), the real arrows with Shift (Windows sends no fake Shift for them), Shift + T walking; each event passes as
    /// it came.</summary>
    [Theory]
    [InlineData("keypad")]
    [InlineData("arrow")]
    [InlineData("shiftT")]
    public void OtherSequencesPassUnchanged(string sequence)
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        (string Key, int Code, bool Down)[] events = sequence switch
        {
            "keypad" => [("Keypad8", Keypad8Code, true), ("Keypad8", Keypad8Code, false)],
            "arrow" => [(ShiftKeypadFilter.LeftShift, LeftShiftCode, true), ("Up", UpArrowCode, true), ("Up", UpArrowCode, false), (ShiftKeypadFilter.LeftShift, LeftShiftCode, false)],
            _ => [(ShiftKeypadFilter.LeftShift, LeftShiftCode, true), ("T", TCode, true), ("T", TCode, false), (ShiftKeypadFilter.LeftShift, LeftShiftCode, false)],
        };
        var expected = new List<string>();
        foreach ((string key, int code, bool down) in events)
        {
            filter.Key(key, code, down);
            filter.EndOfEvents();
            expected.Add((down ? "+" : "-") + key);
        }

        Assert.Equal(expected, sink.Events);
        Assert.Empty(sink.Keys);
    }

    /// <summary>Shift + T walks forward in the cards mode (the profile's TiltForward keys), as before.</summary>
    [Fact]
    public void ShiftAndTStillWalkForward()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key("T", TCode, true);
        filter.EndOfEvents();
        ArHeldControls held = Held(sink);
        Assert.True(held.Shift);
        Assert.True(held.TiltForward > 0);
    }

    /// <summary>Off Windows (no such translation) every event passes at once, a Shift release included.</summary>
    [Fact]
    public void DisabledPassesEveryEventAtOnce()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make(windows: false);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        Assert.Equal(["+ShiftLeft", "-ShiftLeft"], sink.Events);
        filter.Key("Keypad8", Keypad8Code, true);
        Assert.Equal(["Keypad8"], sink.Keys);
    }

    /// <summary>F8: one line per host key event as GLFW delivered it (key, scancode, modifiers held), with what the
    /// filter did.</summary>
    [Fact]
    public void TheCaptureNotesEveryHostKeyWithScancodeModifiersAndTheFiltersAction()
    {
        (ShiftKeypadFilter filter, Sink sink) = Make();
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, true);
        filter.Key(ShiftKeypadFilter.LeftShift, LeftShiftCode, false);
        filter.Key("Keypad8", Keypad8Code, true);
        filter.EndOfEvents();
        Assert.Equal(3, sink.Notes.Count);
        Assert.Equal("ShiftLeft sc=0x02A down mods=ShiftLeft", sink.Notes[0]);
        Assert.StartsWith("ShiftLeft sc=0x02A up mods=- : held back", sink.Notes[1]);
        Assert.StartsWith("Keypad8 sc=0x048 down mods=- : Shift kept held", sink.Notes[2]);
        Assert.Equal("A sc=0x01E up mods=ControlLeft+ShiftLeft",
            ShiftKeypadFilter.Describe("A", 0x1E, false, ["ShiftLeft", "ControlLeft"], null));
    }
}
