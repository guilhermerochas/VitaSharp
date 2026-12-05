using VitaSharp.Core.Host;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceIme: the in-game keyboard (no modal dialog). The game draws its own text box; the system keyboard delivers
/// events (OPEN, UPDATE_TEXT, UPDATE_CARET, PRESS_ENTER, PRESS_CLOSE) to the game's handler from inside sceImeUpdate,
/// on the calling thread. If --ime-text is set (<see cref="CommonDialog.ImeDefaultText"/>, the same source as
/// sceImeDialog) the text is "typed" and Enter pressed right after OPEN; otherwise text comes from
/// <see cref="HostServices.TextInput"/> when the front-end provides a keyboard. Without either the IME stays open and
/// only OPEN is delivered.
/// The text and its caret are the game's side's, as in the firmware's libime: the keyboard says what was typed or deleted,
/// the game's filter sees only what was typed, and it goes in at the caret the game chose. The host keyboard keeps a text of
/// its own and is told when the two differ (<see cref="UpdateHostKeyboard"/>).
/// There is no pre-edit (kana/hangul composition): preeditLength is always 0.
/// </summary>
public sealed partial class Ime : HleModule
{
    internal const int ERR_ALREADY_OPENED = unchecked((int)0x80100700), ERR_NOT_OPENED = unchecked((int)0x80100701),
        ERR_INVALID_POINTER = unchecked((int)0x80100702), ERR_INVALID_PARAM = unchecked((int)0x80100703), ERR_INVALID_TEXT = unchecked((int)0x80100706),
        ERR_INVALID_SUPPORTED_LANGUAGES = unchecked((int)0x80100713), ERR_INVALID_TYPE = unchecked((int)0x80100714),
        ERR_INVALID_OPTION = unchecked((int)0x80100715), ERR_INVALID_WORK = unchecked((int)0x80100716),
        ERR_INVALID_HANDLER = unchecked((int)0x80100718),
        ERR_INVALID_MAX_TEXT_LENGTH = unchecked((int)0x80100719), ERR_INVALID_INPUT_TEXT_BUFFER = unchecked((int)0x8010071A),
        ERR_INVALID_RESERVED = unchecked((int)0x8010071B), ERR_INVALID_ENTER_LABEL = unchecked((int)0x8010071C);

    internal const uint EVENT_OPEN = 0, EVENT_UPDATE_TEXT = 1, EVENT_UPDATE_CARET = 2, EVENT_CHANGE_SIZE = 3,
        EVENT_PRESS_CLOSE = 4, EVENT_PRESS_ENTER = 5;
    const uint MaxTextLength = 2048, LanguageMask = 0xFFFFF;
    /// <summary>No automatic capitals, no predicted words. Several lines (1) are only for sceImeDialog.</summary>
    const uint OptionMask = 6;
    const uint EventSize = 0x2C;

    /// <summary>The longest text the keyboard types at once, and the longest the game's filter may answer.</summary>
    const int MaxTyped = 30, MaxFiltered = 90;

    /// <summary>Scratch layout: event at 0, filter outTextLength at 0x30, srcText at 0x100, outText at 0x200.</summary>
    const uint ScratchSize = 0x200 + 2 * (MaxFiltered + 1);

    /// <summary>Height of the keyboard's rectangle in the OPEN event (screen 960x544), without the row of predicted words.</summary>
    internal const uint KeyboardHeight = 247;

    /// <summary>An event waiting for the next sceImeUpdate.</summary>
    [GenerateSnapshot]
    sealed partial class Pending
    {
        public uint Id;
        public string? Text;
        public int Caret;

        /// <summary>The host keyboard's text and caret before this edit (null in the states of builds before it).</summary>
        [SnapshotMissing]
        public string? Before;
        [SnapshotMissing]
        public int CaretBefore;

        /// <summary>An event a save state loads into.</summary>
        public Pending()
        {
        }

        public Pending(uint id, string? text, int caret)
        {
            Id = id;
            Text = text;
            Caret = caret;
        }
    }

    /// <summary>The host keyboard's text since it was last told one: that, or its last edit of it. Each text it is told has its
    /// own, so an edit the player made while a new one was on its way is known by the text it was made in.</summary>
    sealed class HostText(string text, int caret)
    {
        public string Text = text;
        public int Caret = caret;
    }

    readonly object _lock = new();
    [SnapshotMissing] // states of builds before it were refused while an event was pending: they had none
    readonly Queue<Pending> _events = new();
    bool _open;
    int _session;
    uint _handler, _arg, _filter, _buffer, _maxLen;
    /// <summary>The keyboard type of the open session (SceImeParam.type), for the host keyboard a load reopens.</summary>
    [SnapshotMissing]
    uint _type;
    string _text = "";
    int _caret;
    uint _scratch;
    ITextInputBackend? _backend;
    HostText _hostText = new("", 0);

    /// <summary>Test hook: replaces the guest call made for the handler/filter (null = the calling guest thread).</summary>
    internal Func<uint, uint[], uint>? GuestCallOverride;

    internal bool IsOpen { get { lock (_lock) return _open; } }
    internal string Text { get { lock (_lock) return _text; } }
    internal int Caret { get { lock (_lock) return _caret; } }

    uint CallGuest(uint fn, params uint[] args) =>
        GuestCallOverride != null ? GuestCallOverride(fn, args) : GuestThread.Current?.CallGuest(fn, args) ?? 0;

    uint Scratch() => _scratch != 0 ? _scratch : _scratch = (Emu?.Memory ?? GuestMemory.Instance)!.Alloc(ScratchSize, "SceIme scratch", MemoryRegion.User, 16);

    /// <summary>SceImeParam (0x40): +0 sdkVersion, +4 inputMethod, +8 supportedLanguages (u64), +0x10 languagesForced,
    /// +0x14 type, +0x18 option, +0x1C work, +0x20 arg, +0x24 handler, +0x28 filter, +0x2C initialText,
    /// +0x30 maxTextLength, +0x34 inputTextBuffer, +0x38 enterLabel (u8), +0x39 reserved[7].</summary>
    [Hle]
    int sceImeOpen(uint param)
    {
        if (param == 0) return ERR_INVALID_PARAM;
        ulong languages = GuestMemory.Read<ulong>(param + 8);
        uint type = GuestMemory.R32(param + 0x14), option = GuestMemory.R32(param + 0x18), work = GuestMemory.R32(param + 0x1C);
        uint arg = GuestMemory.R32(param + 0x20), handler = GuestMemory.R32(param + 0x24), filter = GuestMemory.R32(param + 0x28);
        uint initialText = GuestMemory.R32(param + 0x2C), maxLen = GuestMemory.R32(param + 0x30), buffer = GuestMemory.R32(param + 0x34);
        byte enterLabel = GuestMemory.Read<byte>(param + 0x38);
        lock (_lock)
            if (_open) return ERR_ALREADY_OPENED;
        if (handler == 0) return ERR_INVALID_HANDLER;
        if (work == 0) return ERR_INVALID_WORK;
        if (buffer == 0) return ERR_INVALID_INPUT_TEXT_BUFFER;
        if (maxLen == 0 || maxLen > MaxTextLength) return ERR_INVALID_MAX_TEXT_LENGTH;
        if (type > 5) return ERR_INVALID_TYPE;
        if ((option & ~OptionMask) != 0) return ERR_INVALID_OPTION;
        if (enterLabel > 3) return ERR_INVALID_ENTER_LABEL;
        for (uint i = 0; i < 7; i++)
            if (GuestMemory.Read<byte>(param + 0x39 + i) != 0) return ERR_INVALID_RESERVED;
        if ((languages & ~(ulong)LanguageMask) != 0) return ERR_INVALID_SUPPORTED_LANGUAGES;
        string initial = CommonDialog.ReadUtf16(initialText, (int)maxLen);
        if (!IsKeyboardText(initial))
        {
            return ERR_INVALID_TEXT;
        }

        ITextInputBackend? backend;
        int session;
        lock (_lock)
        {
            _open = true;
            _session++;
            _handler = handler; _arg = arg; _filter = filter; _buffer = buffer; _maxLen = maxLen;
            _type = type;
            _text = initial;
            _caret = initial.Length;
            _events.Clear();
            _events.Enqueue(new Pending(EVENT_OPEN, null, 0));
            _hostText = new HostText(initial, initial.Length);
            CommonDialog.WriteUtf16(buffer, initial, (int)maxLen);
            backend = _backend = Emu?.Host.TextInput;
            session = _session;
        }
        if (CommonDialog.ImeDefaultText is { } scripted)
        {
            // automated runs: the user "types" --ime-text and presses Enter (same source as sceImeDialog), even when a
            // host keyboard exists
            lock (_lock) _backend = null;
            string t = scripted.Replace("\r\n", "\n");
            PostEdit(session, _hostText, t, t.Length);
            Post(session, new Pending(EVENT_PRESS_ENTER, null, 0));
        }
        else if (backend != null)
        {
            BeginHostKeyboard(backend, session, _hostText, maxLen, type);
        }
        else Log.WarnOnce("ime-nokeyboard", "sceIme: no host keyboard and no --ime-text: the IME stays open without input");
        return 0;
    }

    void BeginHostKeyboard(ITextInputBackend backend, int session, HostText host, uint maxLen, uint type)
    {
        backend.Begin(host.Text, (int)maxLen, (int)type, multiline: false,
            (t, c) => PostEdit(session, host, t, c),
            () => Post(session, new Pending(EVENT_PRESS_ENTER, null, 0)),
            () => Post(session, new Pending(EVENT_PRESS_CLOSE, null, 0)));
    }

    /// <summary>Queues an event from the host keyboard (any thread); dropped when it belongs to a closed session.</summary>
    void Post(int session, Pending e)
    {
        lock (_lock)
            if (_open && session == _session) _events.Enqueue(e);
    }

    /// <summary>The host keyboard's text or caret changed (any thread).</summary>
    void PostEdit(int session, HostText host, string text, int caret)
    {
        lock (_lock)
        {
            bool sameText = text == host.Text;
            if (!_open || session != _session || (sameText && caret == host.Caret))
            {
                return;
            }

            _events.Enqueue(new Pending(sameText ? EVENT_UPDATE_CARET : EVENT_UPDATE_TEXT, text, caret)
            {
                Before = host.Text,
                CaretBefore = host.Caret,
            });
            host.Text = text;
            host.Caret = caret;
        }
    }

    /// <summary>Front-end/test entry points equivalent to the host keyboard callbacks.</summary>
    internal void HostTextChanged(string text, int caret) { lock (_lock) PostEdit(_session, _hostText, text, caret); }
    internal void HostEnter() { lock (_lock) Post(_session, new Pending(EVENT_PRESS_ENTER, null, 0)); }
    internal void HostClose() { lock (_lock) Post(_session, new Pending(EVENT_PRESS_CLOSE, null, 0)); }

    /// <summary>Dispatches pending events to handler(arg, &amp;SceImeEventData) in order. The handler may close the IME.</summary>
    [Hle]
    int sceImeUpdate()
    {
        int count, session;
        lock (_lock)
        {
            if (!_open)
            {
                return ERR_NOT_OPENED;
            }

            count = _events.Count;
            session = _session;
        }

        for (; count > 0; count--)
        {
            Pending pending;
            lock (_lock)
            {
                if (!IsSession(session) || !_events.TryDequeue(out pending!))
                {
                    break;
                }
            }

            Deliver(pending, session);
        }

        UpdateHostKeyboard();
        return 0;
    }

    /// <summary>False once the handler closed (or reopened) the keyboard.</summary>
    bool IsSession(int session)
    {
        lock (_lock)
        {
            return _open && _session == session;
        }
    }

    void Deliver(Pending pending, int session)
    {
        switch (pending.Id)
        {
            case EVENT_OPEN:
                SendEvent(EVENT_OPEN, 0, 544 - KeyboardHeight, 960, KeyboardHeight);
                lock (_lock)
                {
                    if (!IsSession(session))
                    {
                        return;
                    }

                    _caret = _text.Length;
                }

                SendText(0, 0); // the game's first look at the text it opened the keyboard with
                break;
            case EVENT_UPDATE_TEXT:
                ApplyEdit(pending, session);
                break;
            case EVENT_UPDATE_CARET:
                int caret;
                lock (_lock)
                {
                    caret = Math.Clamp(pending.Before == null ? pending.Caret : _caret + pending.Caret - pending.CaretBefore, 0, _text.Length);
                    _caret = caret;
                }

                SendEvent(EVENT_UPDATE_CARET, (uint)caret, 0, 0, 0);
                break;
            default:
                SendEvent(pending.Id, 0, 0, 0, 0);
                break;
        }
    }

    /// <summary>Does the host keyboard's edit to the game's text. It is taken by its distance from the caret: the game may have
    /// moved it, changed the text or refused an earlier edit since.</summary>
    void ApplyEdit(Pending edit, int session)
    {
        string now = edit.Text ?? "";
        string typed;
        int at, deleted;
        lock (_lock)
        {
            string before = edit.Before ?? _text;
            int caretBefore = edit.Before == null ? _caret : edit.CaretBefore;
            (int start, deleted, typed) = FindEdit(before, now, Math.Clamp(edit.Caret, 0, now.Length));
            at = Math.Clamp(_caret + start - caretBefore, 0, _text.Length);
            deleted = Math.Clamp(_caret + start - caretBefore + deleted, at, _text.Length) - at;
            _text = _text.Remove(at, deleted);
            _caret = at;
        }

        if (deleted > 0)
        {
            SendText(at, -deleted);
        }

        typed = string.Concat(typed.Where(IsKeyboardCharacter));
        for (int i = 0; i < typed.Length && IsSession(session); i += MaxTyped)
        {
            Type(typed.Substring(i, Math.Min(MaxTyped, typed.Length - i)), session);
        }
    }

    /// <summary>Puts what the game's filter lets through, and what fits, at the caret. The game gets the event also when
    /// nothing is left.</summary>
    void Type(string typed, int session)
    {
        if (_filter != 0)
        {
            uint outLength = Scratch() + 0x30, source = _scratch + 0x100, output = _scratch + 0x200;
            CommonDialog.WriteUtf16(source, typed, MaxTyped);
            GuestMemory.W32(outLength, MaxFiltered);
            GuestMemory.Write<ushort>(output, 0);
            if (CallGuest(_filter, output, outLength, source, (uint)typed.Length) != 0) // 0: as it was typed
            {
                typed = CommonDialog.ReadUtf16(output, (int)Math.Min(GuestMemory.R32(outLength), MaxFiltered));
            }
        }

        int at, length;
        lock (_lock)
        {
            if (!IsSession(session))
            {
                return;
            }

            at = _caret;
            length = Math.Clamp((int)_maxLen - _text.Length, 0, typed.Length);
            _text = _text.Insert(at, typed[..length]);
            _caret += length;
        }

        SendText(at, length);
    }

    /// <summary>The place, the deleted length and the new characters that make <paramref name="before"/> the text
    /// <paramref name="now"/>, whose caret is after what was typed.</summary>
    static (int Start, int Deleted, string Typed) FindEdit(string before, string now, int caret)
    {
        int tail = 0;
        while (tail < now.Length - caret && tail < before.Length && before[^(tail + 1)] == now[^(tail + 1)])
        {
            tail++;
        }

        int start = 0;
        while (start < before.Length - tail && start < now.Length - tail && before[start] == now[start])
        {
            start++;
        }

        return (start, before.Length - tail - start, now[start..^tail]);
    }

    /// <summary>The Vita's keyboard has no line breaks and nothing outside the BMP, and the game may not give it any.</summary>
    static bool IsKeyboardCharacter(char c) => c is not ('\n' or '\r') && !char.IsSurrogate(c);

    static bool IsKeyboardText(string text) => text.All(IsKeyboardCharacter);

    /// <summary>Stores the text in inputTextBuffer and tells the game (SceImeEditText).</summary>
    void SendText(int editIndex, int lengthChange)
    {
        int caret;
        lock (_lock)
        {
            CommonDialog.WriteUtf16(_buffer, _text, (int)_maxLen);
            caret = _caret;
        }

        // preeditIndex, preeditLength, caretIndex, str, editIndex, editLengthChange
        SendEvent(EVENT_UPDATE_TEXT, 0, 0, (uint)caret, _buffer, (uint)editIndex, (uint)lengthChange);
    }

    void SendEvent(uint id, uint first, uint second, uint third, uint fourth, uint fifth = 0, uint sixth = 0)
    {
        uint data = Scratch();
        GuestMemory.Fill(data, 0, EventSize);
        GuestMemory.W32(data, id);
        GuestMemory.W32(data + 4, first);
        GuestMemory.W32(data + 8, second);
        GuestMemory.W32(data + 12, third);
        GuestMemory.W32(data + 16, fourth);
        GuestMemory.W32(data + 20, fifth);
        GuestMemory.W32(data + 24, sixth);
        CallGuest(_handler, _arg, data);
    }

    /// <summary>Gives the host keyboard the game's text and caret when they are not its own: the game changed them, or did not
    /// take an edit as it was typed. With edits still waiting, it is left for the sceImeUpdate that delivers them.</summary>
    void UpdateHostKeyboard()
    {
        ITextInputBackend? backend;
        HostText host;
        string text;
        int caret, session;
        lock (_lock)
        {
            if (_backend == null || (_text == _hostText.Text && _caret == _hostText.Caret) || _events.Any(e => e.Before != null))
            {
                return;
            }

            backend = _backend;
            text = _text;
            caret = _caret;
            session = _session;
            host = _hostText = new HostText(text, caret);
        }

        backend.SetText(text, caret, (t, c) => PostEdit(session, host, t, c));
    }

    /// <summary>The game replaces the text: buffer and state are updated, the caret goes to the end. No UPDATE_TEXT is
    /// echoed back (the change came from the game itself).</summary>
    [Hle]
    int sceImeSetText(uint text, uint length)
    {
        if (text == 0)
        {
            return ERR_INVALID_POINTER;
        }

        lock (_lock)
        {
            if (!_open)
            {
                return ERR_NOT_OPENED;
            }

            string replacement = CommonDialog.ReadUtf16(text, (int)Math.Min(length, MaxTextLength));
            if (!IsKeyboardText(replacement))
            {
                return ERR_INVALID_TEXT;
            }

            _text = replacement.Length > _maxLen ? replacement[..(int)_maxLen] : replacement;
            _caret = _text.Length;
            CommonDialog.WriteUtf16(_buffer, _text, (int)_maxLen);
        }

        UpdateHostKeyboard();
        return 0;
    }

    /// <summary>SceImeCaret (0x10): x, y, height, index. Moves the caret, where the next character goes; the game is not told
    /// of its own move.</summary>
    [Hle]
    int sceImeSetCaret(uint caret)
    {
        lock (_lock)
        {
            if (!_open)
            {
                return ERR_NOT_OPENED;
            }

            uint index = caret == 0 ? uint.MaxValue : GuestMemory.R32(caret + 12);
            if (index > _text.Length)
            {
                return ERR_INVALID_PARAM;
            }

            _caret = (int)index;
        }

        UpdateHostKeyboard();
        return 0;
    }

    /// <summary>SceImePreeditGeometry (0xC): where the game draws pre-edit text. No pre-edit in HLE: accepted and ignored.</summary>
    [Hle]
    int sceImeSetPreeditGeometry(uint preedit)
    {
        lock (_lock)
        {
            if (!_open) return ERR_NOT_OPENED;
            return preedit == 0 ? ERR_INVALID_PARAM : 0;
        }
    }

    /// <summary>Hides the keyboard; pending events are discarded. Safe from inside the handler.</summary>
    [Hle]
    int sceImeClose()
    {
        ITextInputBackend? backend;
        lock (_lock)
        {
            if (!_open) return ERR_NOT_OPENED;
            _open = false;
            _session++;
            _events.Clear();
            backend = _backend;
            _backend = null;
        }
        backend?.End();
        return 0;
    }
}
