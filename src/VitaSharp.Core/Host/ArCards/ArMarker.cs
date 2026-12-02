namespace VitaSharp.Core.Host.ArCards;

/// <summary>
/// The generic markers 01-06 of the "Ambiente AR virtual" (the approved prototype's design): a white card with a thick
/// black square frame, a small black square in the inner top-left corner (shows which way is up), the number in the
/// middle and its six bits as a row of cells at the bottom. They are made up for tests and demos: games recognise only
/// their own cards, whose pictures the user supplies (<see cref="ArScene.LoadUserCards"/>).
/// </summary>
public static class ArMarker
{
    /// <summary>Side of the generated face in pixels.</summary>
    public const int Size = 256;

    // layout as fractions of the card (prototype markerCanvas): white margin, black frame, inner white area
    public const float Margin = 0.06f;
    public const float Frame = 0.13f;
    public const float Inner = Margin + Frame;
    public const float Span = 1f - 2 * Inner;
    /// <summary>The orientation square: from Inner + 0.06 span, 0.16 span wide, in the top-left corner.</summary>
    public const float CornerStart = Inner + 0.06f * Span;
    public const float CornerSize = 0.16f * Span;

    /// <summary>3x5 digits, one row per byte (bit 2 = left column).</summary>
    private static readonly byte[][] s_digits =
    [
        [7, 5, 5, 5, 7], [2, 6, 2, 2, 7], [7, 1, 7, 4, 7], [7, 1, 7, 1, 7], [5, 5, 7, 1, 1],
        [7, 4, 7, 1, 7], [7, 4, 7, 5, 7], [7, 1, 1, 1, 1], [7, 5, 7, 5, 7], [7, 5, 7, 1, 7],
    ];

    /// <summary>The face of generic marker <paramref name="number"/> (1-63).</summary>
    public static ArCardFace Face(int number)
    {
        const int S = Size;
        byte[] rgb = new byte[S * S * 3];
        Array.Fill(rgb, (byte)255);
        int margin = (int)(Margin * S);
        int inner = (int)(Inner * S);
        Fill(rgb, margin, margin, S - margin, S - margin, 0);
        Fill(rgb, inner, inner, S - inner, S - inner, 255);
        float span = S - 2 * inner;
        int corner = (int)(inner + 0.06f * span);
        int cornerSize = (int)(0.16f * span);
        Fill(rgb, corner, corner, corner + cornerSize, corner + cornerSize, 0);

        // the number: two digits centred at 47% of the inner area
        int cell = (int)(span * 0.068f);
        int glyphWidth = 3 * cell;
        int glyphHeight = 5 * cell;
        int gap = cell;
        int left = S / 2 - glyphWidth - gap / 2;
        int top = (int)(inner + span * 0.47f) - glyphHeight / 2;
        Glyph(rgb, left, top, cell, number / 10 % 10);
        Glyph(rgb, left + glyphWidth + gap, top, cell, number % 10);

        // six bits, most significant first: black = 1, white with a black outline = 0
        int bit = (int)(span * 0.115f);
        int x0 = S / 2 - 3 * bit;
        int y0 = (int)(inner + span * 0.78f);
        for (int i = 0; i < 6; i++)
        {
            int x = x0 + i * bit;
            Fill(rgb, x, y0, x + bit, y0 + bit, 0);
            if (((number >> (5 - i)) & 1) == 0)
            {
                Fill(rgb, x + 2, y0 + 2, x + bit - 2, y0 + bit - 2, 255);
            }
        }

        return new ArCardFace(rgb, S, S, $"generic marker {number:00}");
    }

    private static void Glyph(byte[] rgb, int left, int top, int cell, int digit)
    {
        byte[] rows = s_digits[digit];
        for (int row = 0; row < 5; row++)
        {
            for (int column = 0; column < 3; column++)
            {
                if ((rows[row] & (4 >> column)) != 0)
                {
                    Fill(rgb, left + column * cell, top + row * cell, left + (column + 1) * cell, top + (row + 1) * cell, 0);
                }
            }
        }
    }

    private static void Fill(byte[] rgb, int x0, int y0, int x1, int y1, byte value)
    {
        for (int y = y0; y < y1; y++)
        {
            rgb.AsSpan((y * Size + x0) * 3, (x1 - x0) * 3).Fill(value);
        }
    }
}
