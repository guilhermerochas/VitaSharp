using System.Drawing;
using System.Text;
using VitaSharp.Core.Hle.Font;

namespace VitaSharp.Libretro;

/// <summary>A dialog's panel in XRGB8888, over the Vita's screen. It is drawn again only when the dialog
/// changes, and copied over every picture meanwhile.</summary>
internal sealed class DialogCanvas(DialogFont font)
{
    public const int Width = Picture.MaxWidth, Height = Picture.MaxHeight;

    public static readonly Rectangle Screen = new(0, 0, Width, Height);

    /// <summary>The colours of the desktop's dialogs.</summary>
    public const uint Background = 0x1B1F27, Accent = 0x3D8BFD, Field = 0x2A303B, White = 0xFFFFFF, Muted = 0x9AA3B2;

    private readonly uint[] _pixels = new uint[Width * Height];
    private Rectangle _panel;

    /// <summary>A new panel of this size in the middle, empty; returns its place on the screen.</summary>
    public Rectangle Start(int width, int height)
    {
        height = Math.Min(height, Height);
        return Start(new Rectangle((Width - width) / 2, (Height - height) / 2, width, height));
    }

    /// <summary>A new panel there, empty; returns its place.</summary>
    public Rectangle Start(Rectangle panel)
    {
        _panel = panel;
        Fill(_panel, Background);
        Fill(_panel with { Height = 4 }, Accent);
        return _panel;
    }

    public void Fill(Rectangle area, uint colour)
    {
        area.Intersect(_panel);
        for (int y = area.Top; y < area.Bottom; y++)
        {
            _pixels.AsSpan(y * Width + area.X, area.Width).Fill(colour);
        }
    }

    /// <summary>Copies a picture of the area's size (RGBA) there.</summary>
    public void Image(ReadOnlySpan<byte> rgba, Rectangle area)
    {
        for (int i = 0; i < area.Width * area.Height; i++)
        {
            _pixels[(area.Y + i / area.Width) * Width + area.X + i % area.Width] = (uint)(rgba[i * 4] << 16 | rgba[i * 4 + 1] << 8 | rgba[i * 4 + 2]);
        }
    }

    /// <summary>Writes <paramref name="text"/> from <paramref name="x"/> on, the part inside <paramref name="clip"/>.</summary>
    public void Text(string text, float x, float baseline, float size, uint colour, Rectangle clip)
    {
        clip.Intersect(_panel);
        foreach (Rune letter in text.EnumerateRunes())
        {
            if (font.Glyph(letter, size) is { } glyph)
            {
                Draw(glyph, (int)MathF.Round(x) + glyph.Left, (int)baseline - glyph.Top, colour, clip);
                x += glyph.HoriAdvance / 64f;
            }
        }
    }

    public float Measure(string text, float size)
    {
        float width = 0;
        foreach (Rune letter in text.EnumerateRunes())
        {
            width += (font.Glyph(letter, size)?.HoriAdvance ?? 0) / 64f;
        }

        return width;
    }

    /// <summary>The text, cut to <paramref name="width"/>.</summary>
    public string Fit(string text, float size, float width)
    {
        if (Measure(text, size) <= width)
        {
            return text;
        }

        while (text.Length > 1 && Measure(text + "…", size) > width)
        {
            text = text[..^1];
        }

        return text + "…";
    }

    /// <summary>The text in lines of <paramref name="width"/>, its own line breaks kept; a word wider than a line (Japanese
    /// and Chinese have no spaces) breaks between its characters.</summary>
    public List<string> Wrap(string text, float size, float width)
    {
        var lines = new List<string>();
        foreach (string paragraph in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            string line = "";
            foreach (string word in paragraph.Split(' '))
            {
                string longer = line.Length == 0 ? word : $"{line} {word}";
                if (Measure(longer, size) <= width)
                {
                    line = longer;
                    continue;
                }

                if (line.Length > 0)
                {
                    lines.Add(line);
                }

                line = "";
                foreach (Rune letter in word.EnumerateRunes())
                {
                    if (line.Length > 0 && Measure(line + letter, size) > width)
                    {
                        lines.Add(line);
                        line = "";
                    }

                    line += letter;
                }
            }

            lines.Add(line);
        }

        return lines;
    }

    /// <summary>The game's picture at the size it is shown, with the panel over it, which is as large on the screen at any size.</summary>
    public void Compose(ReadOnlySpan<uint> game, int width, int height, Span<uint> shown, int shownWidth, int shownHeight)
    {
        int left = _panel.Left * shownWidth / Width, right = _panel.Right * shownWidth / Width, panelRow = -1;
        for (int y = 0; y < shownHeight; y++)
        {
            ReadOnlySpan<uint> from = game.Slice(y * height / shownHeight * width, width);
            Span<uint> row = shown.Slice(y * shownWidth, shownWidth);
            if (width == shownWidth)
            {
                from.CopyTo(row);
            }
            else
            {
                for (int x = 0; x < row.Length; x++)
                {
                    row[x] = from[x * width / shownWidth];
                }
            }

            int canvasRow = y * Height / shownHeight;
            if (canvasRow < _panel.Top || canvasRow >= _panel.Bottom)
            {
                continue;
            }

            if (canvasRow == panelRow)
            {
                shown.Slice((y - 1) * shownWidth + left, right - left).CopyTo(row[left..]);
            }
            else if (shownWidth == Width)
            {
                _pixels.AsSpan(canvasRow * Width + left, right - left).CopyTo(row[left..]);
            }
            else
            {
                ReadOnlySpan<uint> panel = _pixels.AsSpan(canvasRow * Width, Width);
                for (int x = left; x < right; x++)
                {
                    row[x] = panel[x * Width / shownWidth];
                }
            }

            panelRow = canvasRow;
        }
    }

    private void Draw(PvfGlyph glyph, int left, int top, uint colour, Rectangle clip)
    {
        for (int y = Math.Max(top, clip.Top); y < Math.Min(top + glyph.BitmapHeight, clip.Bottom); y++)
        {
            for (int x = Math.Max(left, clip.Left); x < Math.Min(left + glyph.BitmapWidth, clip.Right); x++)
            {
                uint coverage = glyph.Bitmap[(y - top) * glyph.BitmapWidth + x - left];
                ref uint pixel = ref _pixels[y * Width + x];
                pixel = Blend(pixel, colour, coverage, 16) | Blend(pixel, colour, coverage, 8) | Blend(pixel, colour, coverage, 0);
            }
        }
    }

    private static uint Blend(uint under, uint over, uint coverage, int shift)
    {
        uint from = (under >> shift) & 0xFF, to = (over >> shift) & 0xFF;
        return (from * (255 - coverage) + to * coverage) / 255 << shift;
    }
}
