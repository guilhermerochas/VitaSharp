using SkiaSharp;
using VitaSharp.Desktop.Host;

namespace VitaSharp.Tests;

/// <summary>
/// The desktop keyboard's text for the IME overlay ("Type the text"), without a window: which characters count as text
/// with Ctrl/Alt held (AltGr arrives on Windows as Ctrl+Alt), how a code point from the window's character callback
/// becomes UTF-16 (outside the BMP, a surrogate pair), and that the panel has a glyph for CJK text (a fallback font
/// instead of empty boxes). The overlay itself is driven in <see cref="GameOverlayTests"/>.
/// </summary>
public sealed class ImeTextInputTests
{
    [Fact]
    public void AltGrCharactersAreTextButCtrlShortcutsAreNot()
    {
        Assert.True(ImeOverlay.TakesCharacter(controlDown: false, altDown: false));
        // Windows reports AltGr (and Ctrl+Alt) as Ctrl and Alt held: €, ª, º, ¹, / and ? on ABNT2, @ and € on ES/DE
        Assert.True(ImeOverlay.TakesCharacter(controlDown: true, altDown: true), "AltGr (Ctrl+Alt) types text");
        // macOS Option and Linux AltGr (ISO_Level3_Shift) characters come with Alt alone
        Assert.True(ImeOverlay.TakesCharacter(controlDown: false, altDown: true));
        // Ctrl+V and the other Ctrl shortcuts are keys
        Assert.False(ImeOverlay.TakesCharacter(controlDown: true, altDown: false));
    }

    [Theory]
    [InlineData(0x41u, "A")]
    [InlineData(0xE9u, "\u00E9")]
    [InlineData(0x20ACu, "\u20AC")]
    [InlineData(0x97F3u, "\u97F3")]
    [InlineData(0x30B2u, "\u30B2")]
    [InlineData(0xD55Cu, "\uD55C")]
    [InlineData(0x1F3B5u, "\U0001F3B5")]
    [InlineData(0x20B9Fu, "\U00020B9F")]
    public void CodepointsBecomeWholeUtf16Text(uint codepoint, string expected)
    {
        Assert.Equal(expected, WindowHost.TextOfCodepoint(codepoint));
    }

    [Theory]
    [InlineData(0xD800u)]
    [InlineData(0xDFFFu)]
    [InlineData(0x110000u)]
    public void CodepointsThatAreNotCharactersGiveNoText(uint codepoint)
    {
        Assert.Equal("", WindowHost.TextOfCodepoint(codepoint));
    }

    [CjkFontFact]
    public void CjkTextIsDrawnWithAFallbackFontNotEmptyBoxes()
    {
        Assert.Equal(0, ImeOverlay.MissingGlyphs("\u97F3\u697D\u30B2\u30FC\u30E0"));  // Chinese / Japanese
        Assert.Equal(0, ImeOverlay.MissingGlyphs("\uD55C\uAE00"));                     // Korean
        // the neighbours drawn as before: Latin with accents and symbols
        Assert.Equal(0, ImeOverlay.MissingGlyphs("Player \u00E9\u00E7\u00E3 \u20AC\u00AA\u00BA"));
    }

    [CjkFontFact]
    public void CjkPanelDiffersFromEmptyBoxes()
    {
        // without a glyph both strings draw the same two empty boxes; with the fallback font the ideographs are drawn
        // (U+0378 and U+0379 are unassigned: no font has them)
        (byte[] cjk, _, _) = ImeOverlay.Render(new VitaSharp.Core.Host.TextEntry("Name", "\u97F3\u697D", 16, 0, false, false), 1f);
        (byte[] boxes, _, _) = ImeOverlay.Render(new VitaSharp.Core.Host.TextEntry("Name", "\u0378\u0379", 16, 0, false, false), 1f);
        Assert.False(cjk.AsSpan().SequenceEqual(boxes), "the CJK text is drawn as empty boxes");
    }
}

/// <summary>A test that needs a font with CJK glyphs on the machine: Windows and macOS have them; Linux needs one
/// installed (Debian/Ubuntu: <c>sudo apt install fonts-noto-cjk</c>).</summary>
public sealed class CjkFontFactAttribute : FactAttribute
{
    public CjkFontFactAttribute()
    {
        try
        {
            using SKTypeface? han = SKFontManager.Default.MatchCharacter(0x97F3);
            using SKTypeface? hangul = SKFontManager.Default.MatchCharacter(0xD55C);
            if (han == null || hangul == null)
            {
                Skip = "no font with CJK glyphs is installed (Debian/Ubuntu: sudo apt install fonts-noto-cjk)";
            }
        }
        catch (Exception e) when (e is DllNotFoundException or TypeInitializationException)
        {
            Skip = $"the native Skia library is missing ({e.Message})";
        }
    }
}
