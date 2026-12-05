using System.Reflection;
using System.Text;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>The keyboard a game opens itself (SceIme) with a host keyboard that keeps a text of its own, as the desktop's, the
/// libretro core's and the Android app's do: whatever the game does with the typed text, the two texts and carets are the same
/// after its sceImeUpdate, and the next character goes where the game shows its caret.</summary>
[Collection("guest")]
public sealed class ImeKeyboardTests : IDisposable
{
    private const uint Handler = 0x1234_5679, Filter = 0x2222_0001;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-ime-" + Guid.NewGuid().ToString("N"));
    private readonly string? _scripted = CommonDialog.ImeDefaultText;
    private readonly Keyboard _keyboard = new();
    private readonly Ime _ime;
    private readonly uint _param;
    private readonly List<(uint Id, uint Caret, int Index, int Change)> _events = [];
    private readonly List<string> _filtered = [];

    /// <summary>What the game does in its handler.</summary>
    private Action<uint>? _onEvent;

    public ImeKeyboardTests(GuestMemoryFixture fixture)
    {
        Directory.CreateDirectory(_root);
        CommonDialog.ImeDefaultText = null;
        var emulator = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        emulator.Host.TextInput = _keyboard;
        _ime = new Ime { Emu = emulator, GuestCallOverride = CallGame };
        _param = fixture.Memory.Alloc(0x2000, "ime param");
        GuestMemory.Fill(_param, 0, 0x2000);
        GuestMemory.W32(_param + 0x1C, fixture.Memory.Alloc(20 * 1024, "ime work"));
        GuestMemory.W32(_param + 0x24, Handler);
        GuestMemory.W32(_param + 0x28, Filter);
        GuestMemory.W32(_param + 0x2C, _param + 0x100);
        GuestMemory.W32(_param + 0x30, 8);
        GuestMemory.W32(_param + 0x34, _param + 0x400);
    }

    public void Dispose()
    {
        CommonDialog.ImeDefaultText = _scripted;
        Directory.Delete(_root, true);
    }

    [Fact]
    public void WhatIsTypedGoesWhereTheGamePutTheCaret()
    {
        Open("abc");
        SetCaret(1);
        _keyboard.Edit(e => e.Insert("X"));
        Update("aXbc", 2);
        SetCaret(4);
        _keyboard.Edit(e => e.Backspace());
        Update("aXb", 3);
    }

    /// <summary>The game moves the caret while a letter typed before waits for it: the console puts the letter there too.</summary>
    [Fact]
    public void ALetterThatWaitedGoesWhereTheGamePutTheCaret()
    {
        Open("abc");
        _keyboard.Edit(e => e.Insert("X"));
        SetCaret(0);
        _keyboard.Edit(e => e.Insert("Y"));
        Update("XYabc", 2);
    }

    [Fact]
    public void TextTheFilterRefusesLeavesTheKeyboardToo()
    {
        Open("ab");
        _keyboard.Edit(e => e.Insert("!"));
        Update("ab", 2);
        _keyboard.Edit(e => e.Insert("c"));
        Update("abc", 3);
        _keyboard.Edit(e => e.Insert("!"));
        _keyboard.Edit(e => e.Insert("d")); // before the game saw the one it refuses
        Update("abcd", 4);
        Assert.Equal(["!", "c", "!", "d"], _filtered); // only what was typed
    }

    [Fact]
    public void TextTheFilterChangesIsTheKeyboardsToo()
    {
        Open("ab");
        _keyboard.Edit(e => e.MoveTo(1));
        _keyboard.Edit(e => e.Insert("\u00DF")); // the game writes ss
        Update("assb", 3);
        Assert.Equal((Ime.EVENT_UPDATE_TEXT, 3u, 1, 2), _events[^1]);
    }

    [Fact]
    public void AccentsAndTheLongestText()
    {
        Open("");
        _keyboard.Edit(e => e.Insert("\u00E1\u00E7\u00E3o"));
        _keyboard.Edit(e => e.MoveTo(2));
        _keyboard.Edit(e => e.Delete());
        Update("\u00E1\u00E7o", 2);
        _keyboard.Edit(e => e.Insert("1234\u00DF")); // the filter's text is one letter too long
        Update("\u00E1\u00E71234so", 7);
    }

    /// <summary>The Vita's keyboard types nothing outside the BMP: a host's does not give the game half a character.</summary>
    [Fact]
    public void NothingOutsideTheBmpIsTyped()
    {
        Open("ab");
        _keyboard.Edit(e => e.MoveTo(1));
        _keyboard.Edit(e => e.Insert("\U0001F600"));
        Update("ab", 1);
        _keyboard.Edit(e => e.Insert("c\U0001F600d"));
        Update("acdb", 3);
    }

    /// <summary>The player's arrows move the game's caret.</summary>
    [Fact]
    public void TheGameIsToldOfTheKeyboardsCaret()
    {
        Open("abc");
        _keyboard.Edit(e => e.Move(-1));
        Update("abc", 2);
        Assert.Equal((Ime.EVENT_UPDATE_CARET, 2), (_events[^1].Id, _ime.Caret));
        _keyboard.Edit(e => e.Backspace());
        Update("ac", 1);
        Assert.Equal((Ime.EVENT_UPDATE_TEXT, 1u, 1, -1), _events[^1]);
    }

    /// <summary>A chat line: the game empties the text as it takes it, with another letter waiting.</summary>
    [Fact]
    public void TheGameEmptiesTheTextInItsHandler()
    {
        Open("");
        _keyboard.Edit(e => e.Insert("a"));
        _keyboard.Edit(e => e.Insert("b"));
        _onEvent = id =>
        {
            if (id == Ime.EVENT_UPDATE_TEXT && _ime.Text == "a")
            {
                Assert.Equal(0, Call("sceImeSetText", _param + 0x80, 0u));
            }
        };
        Update("b", 1);
    }

    /// <summary>The player types while the game moves the caret: the keyboard gets the game's text after it took the letter.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the letter is in the keyboard, and the game's side hears of it after its own text went there
    public void ALetterTypedAsTheGameMovesTheCaretGoesToTheCaret(bool isReportedLate)
    {
        Open("abc");
        _keyboard.Cross(e => e.Insert("X"), isReportedLate);
        SetCaret(0);
        Update("Xabc", 1);
        _keyboard.Edit(e => e.Insert("Y"));
        Update("XYabc", 2);
    }

    /// <summary>The player types while the keyboard is told of a letter the game refused, and again before the game's next frame.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALetterTypedAsTheGameRefusesAnotherStays(bool isReportedLate)
    {
        Open("ab");
        _keyboard.Edit(e => e.Insert("!"));
        _keyboard.Cross(e => e.Insert("c"), isReportedLate);
        Update();
        _keyboard.Edit(e => e.Insert("d"));
        Update("abcd", 4);
        Assert.Equal(["!", "c", "d"], _filtered);
    }

    private uint CallGame(uint function, uint[] a)
    {
        if (function == Handler)
        {
            uint id = GuestMemory.R32(a[1]);
            _events.Add((id, GuestMemory.R32(a[1] + 12), (int)GuestMemory.R32(a[1] + 20), (int)GuestMemory.R32(a[1] + 24)));
            _onEvent?.Invoke(id);
            return 0;
        }

        Assert.Equal(Filter, function);
        string typed = Encoding.Unicode.GetString(GuestMemory.Span(a[2], (int)a[3] * 2));
        _filtered.Add(typed);
        string kept = typed.Replace("!", "", StringComparison.Ordinal).Replace("\u00DF", "ss", StringComparison.Ordinal);
        if (kept == typed)
        {
            return 0;
        }

        Write(a[0], kept);
        GuestMemory.W32(a[1], (uint)kept.Length);
        return 1;
    }

    private void Open(string text)
    {
        Write(_param + 0x100, text);
        Assert.Equal(0, Call("sceImeOpen", _param));
        Update(text, text.Length);
    }

    /// <summary>The game's next frame: its text, its caret and the keyboard's are these.</summary>
    private void Update(string text, int caret)
    {
        Update();
        Assert.Equal((text, caret), (_ime.Text, _ime.Caret));
        Assert.Equal((text, caret), (_keyboard.Entry!.Text, _keyboard.Entry.Caret));
    }

    private void Update()
    {
        Assert.Equal(0, Call("sceImeUpdate"));
    }

    private void SetCaret(uint index)
    {
        GuestMemory.W32(_param + 0x80 + 12, index);
        Assert.Equal(0, Call("sceImeSetCaret", _param + 0x80));
    }

    private int Call(string name, params object[] args) =>
        (int)typeof(Ime).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(_ime, args)!;

    private static void Write(uint address, string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
        bytes.CopyTo(GuestMemory.Span(address, bytes.Length));
    }

    /// <summary>The model the front ends type in, reporting each change as they do.</summary>
    private sealed class Keyboard : ITextInputBackend
    {
        private Action<string, int>? _changed;
        private Func<TextEntry, bool>? _crossing;
        private bool _isReportedLate;

        public TextEntry? Entry { get; private set; }

        public void Begin(string initial, int maxLength, int type, bool multiline, Action<string, int> onTextChanged, Action onEnter, Action onClose)
        {
            Entry = new TextEntry("", initial, maxLength, type, multiline, false);
            _changed = onTextChanged;
        }

        public void SetText(string text, int caret, Action<string, int> onTextChanged)
        {
            Func<TextEntry, bool>? crossing = _crossing;
            _crossing = null;
            Action? report = crossing == null ? null : Take(crossing);
            if (!_isReportedLate)
            {
                report?.Invoke();
            }

            Entry!.Set(text, caret);
            _changed = onTextChanged;
            if (_isReportedLate)
            {
                report?.Invoke();
            }
        }

        public void End()
        {
            Entry = null;
        }

        public void Edit(Func<TextEntry, bool> edit)
        {
            Take(edit)?.Invoke();
        }

        /// <summary>The next text of the game arrives just after this edit.</summary>
        public void Cross(Func<TextEntry, bool> edit, bool isReportedLate)
        {
            (_crossing, _isReportedLate) = (edit, isReportedLate);
        }

        private Action? Take(Func<TextEntry, bool> edit)
        {
            if (!edit(Entry!))
            {
                return null;
            }

            (string text, int caret, Action<string, int> changed) = (Entry!.Text, Entry.Caret, _changed!);
            return () => changed(text, caret);
        }
    }
}
