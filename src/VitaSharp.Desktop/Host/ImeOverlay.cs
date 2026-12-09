using Silk.NET.Input;
using SkiaSharp;
using System.Collections.Concurrent;
using System.Text;
using VitaSharp.Core.Host;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Host;

/// <summary>
/// Desktop text entry over the game for the system IME dialog (<see cref="IImeDialogBackend"/>) and the in-game
/// keyboard SceIme (<see cref="ITextInputBackend"/>): a panel with the dialog's title and the text being typed, drawn
/// with SkiaSharp into the renderer's centre overlay, fed by the physical keyboard (characters, Backspace/Delete,
/// arrows, Home/End, Ctrl+V; Shift+Enter is a line break in multiline dialogs). Enter confirms and Esc cancels; on a
/// gamepad Cross (or Start) confirms and Circle cancels. While it is open the game sees a neutral controller and the
/// keyboard does not drive the Vita buttons.
/// </summary>
public sealed class ImeOverlay : IImeDialogBackend, ITextInputBackend, ITextCapture
{
    readonly WindowHost _window;
    readonly Action<byte[]?, int, int> _show;
    readonly Func<ControllerState> _pad;
    readonly object _lock = new();
    TextEntry? _entry;
    // dialog session: the answer callback; SceIme session: the event callbacks
    Action<string?>? _done;
    Action<string, int>? _changed;
    Action? _enter, _close;
    VitaButtons _prevPad;
    bool _padArmed;
    // the first half of a surrogate pair, waiting for the second (window thread)
    char _pendingHighSurrogate;
    // what this entry received, for the log and the F8 capture: the code points (never for a password), how many
    // characters came, how many were dropped as Ctrl shortcuts and how many the panel has no glyph for
    readonly List<int> _receivedCodes = new();
    int _receivedCount, _droppedShortcuts, _noGlyph;
    bool _receivedPassword;
    const int MaxLoggedCodes = 64;

    /// <param name="pad">The controller the entry reads (the mapped host controller, or the --input script).</param>
    public ImeOverlay(WindowHost window, Action<byte[]?, int, int> show, Func<ControllerState>? pad = null)
    {
        _window = window;
        _show = show;
        _pad = pad ?? window.RawController;
        _window.Tick += PollGamepad;
    }

    // ---------------------------------------------------------------- IImeDialogBackend

    public void Open(ImeDialogRequest request, Action<string?> done)
    {
        lock (_lock)
        {
            _entry = new TextEntry(request.Title, request.InitialText, request.MaxLength, request.Type, request.Multiline, request.Password);
            ResetReceived(request.Password);
            _done = done;
            _changed = null;
            _enter = _close = null;
            _padArmed = false;
        }
        Log.Info($"IME overlay: \"{request.Title}\" (max {request.MaxLength}, type {request.Type}{(request.Multiline ? ", multiline" : "")}{(request.Password ? ", password" : "")})");
        _window.TextCapture = this;
        Redraw();
    }

    public void Close() => Hide();

    // ---------------------------------------------------------------- ITextInputBackend (SceIme)

    public void Begin(string initial, int maxLength, int type, bool multiline, Action<string, int> onTextChanged, Action onEnter, Action onClose)
    {
        lock (_lock)
        {
            _entry = new TextEntry("", initial, maxLength, type, multiline, false);
            ResetReceived(false);
            _done = null;
            _changed = onTextChanged;
            _enter = onEnter;
            _close = onClose;
            _padArmed = false;
        }
        _window.TextCapture = this;
        Redraw();
    }

    public void SetText(string text, int caret, Action<string, int> onTextChanged)
    {
        lock (_lock)
        {
            if (_entry == null || _changed == null)
            {
                return;
            }

            _entry.Set(text, caret);
            _changed = onTextChanged;
        }

        Redraw();
    }

    public void End() => Hide();

    // ---------------------------------------------------------------- input (window thread)

    /// <summary>A typed character (UTF-16 unit). A character outside the BMP comes as its two surrogate halves, which are
    /// joined before they go in; a lone half is no character and is dropped.</summary>
    public void OnChar(char c)
    {
        if (!TakesCharacter(_window.IsControlDown, _window.IsAltDown))
        {
            lock (_lock)
            {
                _droppedShortcuts++;
            }

            return; // Ctrl+letter shortcuts are keys, not text
        }

        string text;
        if (char.IsHighSurrogate(c))
        {
            _pendingHighSurrogate = c;
            return;
        }

        if (char.IsLowSurrogate(c))
        {
            if (_pendingHighSurrogate == '\0')
            {
                return;
            }

            text = new string([_pendingHighSurrogate, c]);
        }
        else
        {
            text = c.ToString();
        }

        _pendingHighSurrogate = '\0';
        NoteReceived(text);
        Edit(e => e.Insert(text));
    }

    /// <summary>Whether a character that arrives with these modifiers held is text. Ctrl alone makes a shortcut (Ctrl+V),
    /// but Windows reports AltGr as Ctrl+Alt held (and takes Ctrl+Alt as AltGr), so a character with both is text: the euro sign,
    /// the ordinal indicators, /, ? on ABNT2, @ and the euro sign on Spanish and German layouts. Alt alone is macOS Option or Linux AltGr.</summary>
    internal static bool TakesCharacter(bool controlDown, bool altDown)
    {
        return !controlDown || altDown;
    }

    void ResetReceived(bool password)
    {
        _pendingHighSurrogate = '\0';
        _receivedCodes.Clear();
        _receivedCount = 0;
        _droppedShortcuts = 0;
        _noGlyph = 0;
        _receivedPassword = password;
    }

    void NoteReceived(string text)
    {
        int noGlyph = MissingGlyphs(text);
        lock (_lock)
        {
            _receivedCount++;
            _noGlyph += noGlyph;
            if (!_receivedPassword && _receivedCodes.Count < MaxLoggedCodes)
            {
                _receivedCodes.Add(char.ConvertToUtf32(text, 0));
            }
        }
    }

    /// <summary>What the entry received since it opened, for the log and the F8 capture: how many characters and their
    /// code points (never the text itself; a password entry gives only the count), the Ctrl shortcuts dropped and the
    /// characters drawn without a glyph.</summary>
    internal string ReceivedSummary
    {
        get
        {
            lock (_lock)
            {
                var summary = new StringBuilder();
                summary.Append(_receivedCount).Append(" characters");
                if (_receivedCodes.Count > 0)
                {
                    summary.Append(':');
                    foreach (int code in _receivedCodes)
                    {
                        summary.Append(" U+").Append(code.ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                    }

                    if (_receivedCount > _receivedCodes.Count)
                    {
                        summary.Append(" ...");
                    }
                }

                summary.Append(", ").Append(_droppedShortcuts).Append(" dropped as Ctrl shortcuts, ");
                summary.Append(_noGlyph).Append(" without a glyph");
                return summary.ToString();
            }
        }
    }

    public void OnKey(Key key)
    {
        switch (key)
        {
            case Key.Enter or Key.KeypadEnter:
                bool newline;
                lock (_lock)
                {
                    newline = _entry?.Multiline == true && _window.IsShiftDown;
                }

                if (newline)
                {
                    Edit(e => e.Insert("\n"));
                }
                else
                {
                    Confirm();
                }

                break;
            case Key.Escape:
                Cancel();
                break;
            case Key.Backspace:
                Edit(e => e.Backspace());
                break;
            case Key.Delete:
                Edit(e => e.Delete());
                break;
            case Key.Left:
                Edit(e => e.Move(-1));
                break;
            case Key.Right:
                Edit(e => e.Move(1));
                break;
            case Key.Home:
                Edit(e => e.MoveTo(0));
                break;
            case Key.End:
                Edit(e => e.MoveTo(e.Text.Length));
                break;
            case Key.V when _window.IsControlDown:
                string clip = _window.ClipboardText;
                if (clip.Length > 0)
                {
                    Edit(e => e.Insert(clip));
                }

                break;
        }
    }

    /// <summary>Gamepad: Cross / Start confirm, Circle cancels (edges only, after every button was released once, so the
    /// press that opened the dialog does not answer it).</summary>
    void PollGamepad()
    {
        if (_window.TextCapture != this)
        {
            return;
        }

        var b = _pad().Buttons & (VitaButtons.Cross | VitaButtons.Circle | VitaButtons.Start);
        VitaButtons pressed;
        lock (_lock)
        {
            if (!_padArmed)
            {
                _padArmed = b == VitaButtons.None;
                _prevPad = b;
                return;
            }
            pressed = b & ~_prevPad;
            _prevPad = b;
        }
        if ((pressed & (VitaButtons.Cross | VitaButtons.Start)) != 0)
        {
            Confirm();
        }
        else if ((pressed & VitaButtons.Circle) != 0)
        {
            Cancel();
        }
    }

    void Edit(Func<TextEntry, bool> edit)
    {
        Action<string, int>? changed;
        string text;
        int caret;
        lock (_lock)
        {
            if (_entry is not { } e || !edit(e))
            {
                return;
            }

            changed = _changed;
            text = e.Text;
            caret = e.Caret;
        }

        changed?.Invoke(text, caret);
        Redraw();
    }

    void Confirm()
    {
        Action<string?>? done;
        Action? enter;
        string text;
        lock (_lock)
        {
            if (_entry == null)
            {
                return;
            }

            done = _done;
            enter = _enter;
            text = _entry.Text;
        }
        if (done != null)
        {
            Hide();
            done(text);
        }
        else
        {
            enter?.Invoke(); // SceIme: the game decides when to close (sceImeClose)
        }
    }

    void Cancel()
    {
        Action<string?>? done;
        Action? close;
        lock (_lock)
        {
            if (_entry == null)
            {
                return;
            }

            done = _done;
            close = _close;
        }
        if (done != null)
        {
            Hide();
            done(null);
        }
        else
        {
            close?.Invoke();
        }
    }

    void Hide()
    {
        bool wasOpen;
        lock (_lock)
        {
            wasOpen = _entry != null;
        }

        if (wasOpen)
        {
            Log.Info($"IME overlay: closed, received {ReceivedSummary}"); // code points, never the text
        }

        lock (_lock)
        {
            _entry = null;
            _done = null;
            _changed = null;
            _enter = _close = null;
        }
        if (_window.TextCapture == this)
        {
            _window.TextCapture = null;
        }

        _show(null, 0, 0);
    }

    void Redraw()
    {
        TextEntry? e;
        lock (_lock)
        {
            e = _entry;
        }

        if (e == null)
        {
            return;
        }

        try
        {
            float scale = Math.Clamp(_window.FramebufferSize.Height / 544f, 1f, 3f);
            var (bgra, w, h) = Render(e, scale);
            _show(bgra, w, h);
        }
        catch (Exception ex) // a missing native Skia must never take the game down
        {
            Log.WarnOnce("ime-overlay", $"IME overlay could not be drawn: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- drawing

    /// <summary>The panel as opaque BGRA bytes.</summary>
    public static (byte[] Bgra, int Width, int Height) Render(TextEntry e, float scale)
    {
        string shown = e.Password ? new string('\u2022', e.Text.Length) : e.Text;
        string[] lines = shown.Split('\n');
        // the caret's line and column
        int caretLine = 0, caretCol = e.Caret;
        for (int i = 0, start = 0; i < lines.Length; start += lines[i].Length + 1, i++)
        {
            if (e.Caret <= start + lines[i].Length)
            {
                caretLine = i;
                caretCol = e.Caret - start;
                break;
            }
        }

        const int MaxLines = 5;
        int first = Math.Clamp(caretLine - MaxLines + 1, 0, Math.Max(0, lines.Length - 1));
        int visible = Math.Min(MaxLines, lines.Length - first);

        int w = (int)(600 * scale), pad = (int)(14 * scale), lineH = (int)(24 * scale);
        int titleH = (int)(26 * scale), footH = (int)(22 * scale);
        int boxH = visible * lineH + (int)(12 * scale);
        int h = pad + titleH + boxH + (int)(8 * scale) + footH + pad;
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using (var c = new SKCanvas(bmp))
        {
            c.Clear(new SKColor(0x1B, 0x1F, 0x27));
            using (var accent = new SKPaint { Color = new SKColor(0x3D, 0x8B, 0xFD) })
            {
                c.DrawRect(0, 0, w, 4 * scale, accent);
            }

            using var titleFont = new SKFont(SKTypeface.FromFamilyName(null, SKFontStyle.Bold), 16 * scale);
            using var textFont = new SKFont(SKTypeface.Default, 17 * scale);
            using var small = new SKFont(SKTypeface.Default, 12 * scale);
            using var white = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var muted = new SKPaint { Color = new SKColor(0x9A, 0xA3, 0xB2), IsAntialias = true };
            using var boxPaint = new SKPaint { Color = new SKColor(0x2A, 0x30, 0x3B), IsAntialias = true };
            using var caretPaint = new SKPaint { Color = new SKColor(0x3D, 0x8B, 0xFD), IsAntialias = true };

            DrawText(c, e.Title.Length > 0 ? Fit(e.Title.Replace('\n', ' '), titleFont, w - 2 * pad) : Loc.Get("ImeTitle"), pad, pad + 17 * scale, titleFont, white);
            float boxTop = pad + titleH, boxLeft = pad, boxRight = w - pad;
            c.DrawRoundRect(new SKRect(boxLeft, boxTop, boxRight, boxTop + boxH), 6 * scale, 6 * scale, boxPaint);
            float textLeft = boxLeft + 10 * scale, textWidth = boxRight - 10 * scale - textLeft;
            for (int i = 0; i < visible; i++)
            {
                string line = lines[first + i];
                float baseline = boxTop + 6 * scale + (i + 1) * lineH - 6 * scale;
                // keep the caret in view: the line is scrolled so the caret column stays inside the box
                int col = first + i == caretLine ? caretCol : 0;
                float caretX = Measure(textFont, line[..Math.Min(col, line.Length)]);
                float shift = Math.Max(0, caretX - textWidth + 4 * scale);
                c.Save();
                c.ClipRect(new SKRect(textLeft, boxTop, textLeft + textWidth, boxTop + boxH));
                DrawText(c, line, textLeft - shift, baseline, textFont, white);
                if (first + i == caretLine)
                {
                    c.DrawRect(textLeft - shift + caretX, baseline - 16 * scale, 2 * scale, 20 * scale, caretPaint);
                }

                c.Restore();
            }
            float footY = boxTop + boxH + 8 * scale + 14 * scale;
            DrawText(c, Loc.Get(e.Multiline ? "ImeHelpMultiline" : "ImeHelp"), pad, footY, small, muted);
            string count = $"{e.Text.Length}/{e.MaxLength}";
            c.DrawText(count, w - pad - Measure(small, count), footY, small, muted);
        }
        return (bmp.Bytes, w, h);
    }

    static string Fit(string s, SKFont font, float width)
    {
        if (Measure(font, s) <= width)
        {
            return s;
        }

        while (s.Length > 1 && Measure(font, s + "\u2026") > width)
        {
            s = s[..^(s.Length > 2 && char.IsLowSurrogate(s[^1]) ? 2 : 1)]; // never half a pair
        }

        return s + "\u2026";
    }

    /// <summary>How many characters of <paramref name="text"/> the panel draws without a glyph (an empty box).</summary>
    internal static int MissingGlyphs(string text)
    {
        SKTypeface primary = SKTypeface.Default;
        int missing = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!TypefaceFor(primary, rune.Value).ContainsGlyph(rune.Value))
            {
                missing++;
            }
        }

        return missing;
    }

    // the fallback typeface of each (family, weight, code point) the primary typeface has no glyph for; null when no
    // installed font has it
    static readonly ConcurrentDictionary<(string Family, int Weight, int Codepoint), SKTypeface?> s_fallbacks = new();

    /// <summary>The typeface that draws <paramref name="codepoint"/>: <paramref name="primary"/> when it has the glyph,
    /// otherwise the one the system's font manager matches for the character (Windows DirectWrite, Linux fontconfig,
    /// macOS CoreText), as text views do. Skia draws a string with one typeface only, so without this the default
    /// typeface (Segoe UI on Windows) draws Japanese, Chinese and Korean as empty boxes. When no installed font has
    /// the character (Linux without a CJK font: fonts-noto-cjk), the primary typeface draws its empty box.</summary>
    internal static SKTypeface TypefaceFor(SKTypeface primary, int codepoint)
    {
        if (primary.ContainsGlyph(codepoint))
        {
            return primary;
        }

        SKFontStyle style = primary.FontStyle;
        SKTypeface? fallback = s_fallbacks.GetOrAdd((primary.FamilyName, primary.FontWeight, codepoint),
            key => SKFontManager.Default.MatchCharacter(key.Family, style, null, key.Codepoint));
        return fallback ?? primary;
    }

    /// <summary>The runs of <paramref name="s"/> that one typeface draws each (the primary one, or a fallback).</summary>
    static List<(string Text, SKTypeface Typeface)> Runs(SKTypeface primary, string s)
    {
        var runs = new List<(string Text, SKTypeface Typeface)>();
        SKTypeface? current = null;
        int start = 0;
        int index = 0;
        while (index < s.Length)
        {
            Rune.DecodeFromUtf16(s.AsSpan(index), out Rune rune, out int used);
            SKTypeface typeface = TypefaceFor(primary, rune.Value);
            if (current != null && !ReferenceEquals(typeface, current))
            {
                runs.Add((s[start..index], current));
                start = index;
            }

            current = typeface;
            index += Math.Max(1, used);
        }

        if (current != null)
        {
            runs.Add((s[start..], current));
        }

        return runs;
    }

    static float MeasureRun(SKTypeface typeface, float size, string s)
    {
        using var p = new SKPaint { Typeface = typeface, TextSize = size };
        return p.MeasureText(s);
    }

    static float Measure(SKFont font, string s)
    {
        float width = 0;
        foreach ((string text, SKTypeface typeface) in Runs(font.Typeface, s))
        {
            width += MeasureRun(typeface, font.Size, text);
        }

        return width;
    }

    /// <summary>Draws <paramref name="s"/> run by run, each with the typeface that has its glyphs.</summary>
    static void DrawText(SKCanvas canvas, string s, float x, float y, SKFont font, SKPaint paint)
    {
        foreach ((string text, SKTypeface typeface) in Runs(font.Typeface, s))
        {
            if (ReferenceEquals(typeface, font.Typeface))
            {
                canvas.DrawText(text, x, y, font, paint);
            }
            else
            {
                using var runFont = new SKFont(typeface, font.Size);
                canvas.DrawText(text, x, y, runFont, paint);
            }

            x += MeasureRun(typeface, font.Size, text);
        }
    }
}
