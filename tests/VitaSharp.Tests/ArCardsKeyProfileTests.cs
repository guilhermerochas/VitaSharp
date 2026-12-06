using VitaSharp.Core.Host.ArCards;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The default keys of the virtual motion and of the cards mode in a keyboard profile saved before them: every free key
/// joins its control, also a control that already has other keys (a profile with only the keypad on "Inclinar para a
/// esquerda" gets F too); a key the player uses for another control stays there and is reported (log, F8, the panel);
/// a profile saved at the current version is never changed.
/// </summary>
[Collection("launcher")] // the log sink and ArCardsInput.KeyNotice are global
public sealed class ArCardsKeyProfileTests
{
    private static bool Has(ControllerProfile profile, VitaControl control, string key) =>
        profile.Get(control).Any(b => b.ToString() == InputBinding.OfKey(key).ToString());

    /// <summary>The user's profile: the tilt controls with only their keypad keys, T on the front touch, saved at
    /// version 3 (before the cards-mode keys).</summary>
    private static InputProfileStore SavedBefore(int version)
    {
        ControllerProfile old = DefaultMappings.Keyboard();
        foreach ((VitaControl control, string[] keys) in DefaultMappings.MotionKeys)
        {
            old.Set(control, keys.Length > 1 ? InputBinding.OfKey(keys[0]) : null);
        }

        old.Set(VitaControl.TouchFront, InputBinding.OfKey("T"));
        var store = new InputProfileStore();
        store.Put(old);
        store.Config.Version = version;
        return store;
    }

    [Fact]
    public void AFreeDefaultKeyJoinsAControlThatAlreadyHasKeysAndATakenOneStays()
    {
        ControllerProfile loaded = SavedBefore(3).KeyboardProfile();

        Assert.True(Has(loaded, VitaControl.TiltLeft, "F"), "F (free) did not join TiltLeft");
        Assert.True(Has(loaded, VitaControl.TiltLeft, "Keypad4"));
        Assert.True(Has(loaded, VitaControl.TiltBack, "G"));
        Assert.True(Has(loaded, VitaControl.TiltRight, "H"));
        Assert.True(Has(loaded, VitaControl.ArZoomIn, "PageUp"), "the cards-mode keys came after version 3");
        Assert.True(Has(loaded, VitaControl.ArGrabCard, "M"));
        Assert.True(Has(loaded, VitaControl.ArPanel, "Tab"));
        // T is the player's front touch: it stays there and the tilt does not get it
        Assert.True(Has(loaded, VitaControl.TouchFront, "T"));
        Assert.False(Has(loaded, VitaControl.TiltForward, "T"));
        Assert.True(Has(loaded, VitaControl.TiltForward, "Keypad8"));
        Assert.Equal([new MotionKeyConflict(VitaControl.TiltForward, "T", "TouchFront")], DefaultMappings.MotionKeyConflicts(loaded));
    }

    [Fact]
    public void AProfileSavedAtTheCurrentVersionKeepsThePlayersChoices()
    {
        InputProfileStore store = SavedBefore(InputConfig.CurrentVersion);
        ControllerProfile loaded = store.KeyboardProfile();
        Assert.False(Has(loaded, VitaControl.TiltLeft, "F"), "a key the player took away came back");
        Assert.Empty(loaded.Get(VitaControl.ArZoomIn));
    }

    [Fact]
    public void TheDefaultProfileHasNoConflictAndTheTakenKeysAreReported()
    {
        Assert.Empty(DefaultMappings.MotionKeyConflicts(DefaultMappings.Keyboard()));
        ArCardsInput.ReportKeyConflicts(DefaultMappings.Keyboard());
        Assert.Null(ArCardsInput.KeyNotice);

        ControllerProfile loaded = SavedBefore(3).KeyboardProfile();
        ILogSink? saved = Log.Sink;
        var sink = new CollectingSink(saved);
        Log.Sink = sink;
        try
        {
            ArCardsInput.ReportKeyConflicts(loaded);
        }
        finally
        {
            Log.Sink = saved;
            ArCardsInput.ReportKeyConflicts(DefaultMappings.Keyboard());
        }

        Assert.True(sink.Contains("Input: default key T (TiltForward) is bound to TouchFront in the keyboard profile: kept"), "no log line for T");
        Assert.True(Has(loaded, VitaControl.TouchFront, "T"), "reporting changed the profile");
    }

    /// <summary>The "left Shift works only sometimes" report: Shift + a tilt key walks, but with the profile saved
    /// before the cards keys F was on no control, so Shift + F did nothing while Shift + G / H walked. Now F walks;
    /// T stays the player's front touch (reported), so Shift + T is not a walk and the keypad 8 is.</summary>
    [Fact]
    public void WithTheProfileSavedBeforeTheCardsKeysLeftShiftAndFWalksLeft()
    {
        var keyboard = new CompiledProfile(SavedBefore(3).KeyboardProfile());

        ArHeldControls left = ArCardsInput.Held(keyboard, new HashSet<string> { ArCardsInput.LeftShift, "F" });
        Assert.True(left.Shift);
        Assert.Equal(1f, left.TiltLeft);
        ArHeldControls back = ArCardsInput.Held(keyboard, new HashSet<string> { ArCardsInput.LeftShift, "G" });
        Assert.True(back.Shift);
        Assert.Equal(1f, back.TiltBack);
        ArHeldControls touch = ArCardsInput.Held(keyboard, new HashSet<string> { ArCardsInput.LeftShift, "T" });
        Assert.Equal(0f, touch.TiltForward);
        ArHeldControls keypad = ArCardsInput.Held(keyboard, new HashSet<string> { ArCardsInput.LeftShift, "Keypad8" });
        Assert.Equal(1f, keypad.TiltForward);
    }

    [Fact]
    public void ThePanelSaysWhichKeysAreTaken()
    {
        try
        {
            ArCardsInput.ReportKeyConflicts(SavedBefore(3).KeyboardProfile());
            Assert.Equal("T", ArCardsInput.KeyNotice);
        }
        finally
        {
            ArCardsInput.ReportKeyConflicts(DefaultMappings.Keyboard());
        }
    }

    private sealed class CollectingSink(ILogSink? next) : ILogSink
    {
        private readonly List<string> _messages = [];

        public void Write(LogLevel level, string thread, string message)
        {
            lock (_messages)
            {
                _messages.Add(message);
            }

            next?.Write(level, thread, message);
        }

        public bool Contains(string text)
        {
            lock (_messages)
            {
                return _messages.Exists(m => m.Contains(text, StringComparison.Ordinal));
            }
        }
    }
}
