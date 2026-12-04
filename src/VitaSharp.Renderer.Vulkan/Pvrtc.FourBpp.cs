using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>The 4 bpp formats: each block of 4x4 texels lies between the centres of four words, whose colours it
/// interpolates two texels at a time; the texels' own words say how much of colour A and of colour B they have.</summary>
public static partial class Pvrtc
{
    /// <summary>How much of colour B (in eighths) a modulation value stands for; the third of the punch-through words is
    /// also transparent.</summary>
    private static ReadOnlySpan<byte> Weights => [0, 3, 5, 8];

    private static ReadOnlySpan<byte> PunchThroughWeights => [0, 4, 4, 8];

    /// <summary>For the 4 bits of two neighbour texels, per word mode (16 entries each): colour B's weight in each channel.</summary>
    private static readonly Vector128<short>[] s_pairWeights = PairTable(static (weight, _, _) => weight);

    /// <summary>... and the channels that are kept (a transparent texel has no alpha).</summary>
    private static readonly Vector128<short>[] s_pairKept = PairTable(static (_, transparent, channel) => (short)(transparent && channel == 3 ? 0 : -1));

    /// <summary>PVRTC-II local palettes: for each texel of the block (by columns), the four colours it picks from: 0-3
    /// colour A of the words P, Q, R, S, 4-7 colour B of them, 8 and 9 the mixes of P's two.</summary>
    private static ReadOnlySpan<byte> Palettes =>
    [
        0, 8, 9, 4, 0, 4, 1, 5, 0, 4, 1, 5, 0, 4, 1, 5,
        0, 4, 2, 6, 0, 4, 1, 6, 0, 4, 1, 5, 3, 4, 1, 5,
        0, 4, 2, 6, 0, 4, 2, 6, 0, 7, 2, 5, 3, 7, 1, 5,
        0, 4, 2, 6, 0, 7, 2, 6, 3, 7, 2, 6, 3, 7, 2, 5,
    ];

    private static Vector128<short>[] PairTable(Func<short, bool, int, short> value)
    {
        var table = new Vector128<short>[32];
        for (int i = 0; i < table.Length; i++)
        {
            ReadOnlySpan<byte> weights = i < 16 ? Weights : PunchThroughWeights;
            for (int lane = 0; lane < 8; lane++)
            {
                int modulation = (i >> (lane / 4 * 2)) & 3;
                table[i] = table[i].WithElement(lane, value(weights[modulation], i >= 16 && modulation == 2, lane % 4));
            }
        }

        return table;
    }

    private static void DecodeFourBpp(ReadOnlySpan<uint> words, int nx, int ny, bool ii, byte[] full)
    {
        // the colours of two rows of words: A and B of each word, twice in a vector (two texels)
        Vector128<short>[] rented = System.Buffers.ArrayPool<Vector128<short>>.Shared.Rent(nx * 4);
        try
        {
            Span<Vector128<short>> above = rented.AsSpan(0, nx * 2), below = rented.AsSpan(nx * 2, nx * 2);
            RowColours(words.Slice((ny - 1) * nx * 2, nx * 2), ii, above);
            for (int wy = -1; wy < ny - 1; wy++)
            {
                int top = wy < 0 ? ny - 1 : wy, bottom = wy + 1;
                RowColours(words.Slice(bottom * nx * 2, nx * 2), ii, below);
                for (int wx = -1; wx < nx - 1; wx++)
                {
                    int left = wx < 0 ? nx - 1 : wx, right = wx + 1;
                    (uint Mod, uint Col) p = W(words, nx, left, top), q = W(words, nx, right, top), r = W(words, nx, left, bottom), s = W(words, nx, right, bottom);
                    var place = new BlockPlace(full, nx * 4, left, right, top, bottom);
                    // the hard-transition flag of P (the top-left word) governs the area where the four words meet
                    if (ii && (p.Col & 0x8000) != 0)
                    {
                        HardBlock(p, q, r, s, place);
                        continue;
                    }

                    SmoothBlock(p, q, r, s, new Corners(above[left * 2], above[right * 2], below[left * 2], below[right * 2]),
                        new Corners(above[left * 2 + 1], above[right * 2 + 1], below[left * 2 + 1], below[right * 2 + 1]), place);
                }

                Span<Vector128<short>> done = above;
                above = below;
                below = done;
            }
        }
        finally
        {
            System.Buffers.ArrayPool<Vector128<short>>.Shared.Return(rented);
        }
    }

    private static void RowColours(ReadOnlySpan<uint> row, bool ii, Span<Vector128<short>> colours)
    {
        for (int x = 0; x < row.Length / 2; x++)
        {
            colours[x * 2] = Twice(ColorA(row[x * 2 + 1], ii));
            colours[x * 2 + 1] = Twice(ColorB(row[x * 2 + 1], ii));
        }
    }

    private static Vector128<short> Twice(C c) =>
        Vector128.Create((short)c.R, (short)c.G, (short)c.B, (short)c.A, (short)c.R, (short)c.G, (short)c.B, (short)c.A);

    /// <summary>One colour of the four words around a block.</summary>
    private readonly struct Corners(Vector128<short> p, Vector128<short> q, Vector128<short> r, Vector128<short> s)
    {
        /// <summary>The colour at the block's first row, for the two columns <paramref name="columns"/>, and what each row adds.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public (Vector128<short> First, Vector128<short> Step) At(Vector128<short> columns)
        {
            Vector128<short> up = (p << 2) + (q - p) * columns, down = (r << 2) + (s - r) * columns;
            return (up << 2, down - up);
        }
    }

    /// <summary>Where a block's texels go: the two halves of each of its rows are in two words, which are at opposite
    /// sides of the texture for the blocks over its edges.</summary>
    private readonly struct BlockPlace(byte[] full, int width, int left, int right, int top, int bottom)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Row(int y, Vector128<byte> texels)
        {
            int row = (y < 2 ? top * 4 + 2 + y : bottom * 4 + y - 2) * width;
            Unsafe.WriteUnaligned(ref full[(row + left * 4 + 2) * 4], texels.AsUInt64().GetElement(0));
            Unsafe.WriteUnaligned(ref full[(row + right * 4) * 4], texels.AsUInt64().GetElement(1));
        }

        public void Texel(int x, int y, C c) =>
            Put(full, width, x < 2 ? left * 4 + 2 + x : right * 4 + x - 2, y < 2 ? top * 4 + 2 + y : bottom * 4 + y - 2, c);
    }

    private static void SmoothBlock((uint Mod, uint Col) p, (uint Mod, uint Col) q, (uint Mod, uint Col) r, (uint Mod, uint Col) s,
        in Corners a, in Corners b, in BlockPlace place)
    {
        Vector128<short> columns01 = Vector128.Create(0, 0, 0, 0, 1, 1, 1, 1), columns23 = Vector128.Create(2, 2, 2, 2, 3, 3, 3, 3);
        (Vector128<short> a01, Vector128<short> stepA01) = a.At(columns01);
        (Vector128<short> a23, Vector128<short> stepA23) = a.At(columns23);
        (Vector128<short> b01, Vector128<short> stepB01) = b.At(columns01);
        (Vector128<short> b23, Vector128<short> stepB23) = b.At(columns23);
        for (int y = 0; y < 4; y++)
        {
            // the texel rows 2 and 3 of the words above, then 0 and 1 of the words below
            (uint Mod, uint Col) left = y < 2 ? p : r, right = y < 2 ? q : s;
            int bits = ((y + 2) & 3) * 8;
            int pair01 = (int)((left.Mod >> (bits + 4)) & 15 | ((left.Col & 1) << 4)), pair23 = (int)((right.Mod >> bits) & 15 | ((right.Col & 1) << 4));
            place.Row(y, Vector128.Narrow(Blend(a01, b01, pair01).AsUInt16(), Blend(a23, b23, pair23).AsUInt16()));
            a01 += stepA01;
            a23 += stepA23;
            b01 += stepB01;
            b23 += stepB23;
        }
    }

    /// <summary>Two texels: the interpolated colours in 8 bits, mixed by the texels' modulation.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> Blend(Vector128<short> a, Vector128<short> b, int pair)
    {
        a = EightBits(a);
        b = EightBits(b);
        return (((a << 3) + (b - a) * s_pairWeights[pair]) >> 3) & s_pairKept[pair];
    }

    /// <summary>The colours are 5 bits (alpha 4) times 16.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<short> EightBits(Vector128<short> c)
    {
        var alpha = Vector128.Create(0, 0, 0, -1, 0, 0, 0, -1);
        return Vector128.ConditionalSelect(alpha, (c >> 4) + c, (c >> 6) + (c >> 1));
    }

    /// <summary>A block at a hard transition (PVRTC-II): the colours are not interpolated.</summary>
    private static void HardBlock((uint Mod, uint Col) p, (uint Mod, uint Col) q, (uint Mod, uint Col) r, (uint Mod, uint Col) s, in BlockPlace place)
    {
        Span<C> colours =
        [
            Expand(ColorA(p.Col, true), false), Expand(ColorA(q.Col, true), false), Expand(ColorA(r.Col, true), false), Expand(ColorA(s.Col, true), false),
            Expand(ColorB(p.Col, true), false), Expand(ColorB(q.Col, true), false), Expand(ColorB(r.Col, true), false), Expand(ColorB(s.Col, true), false),
            default, default,
        ];
        colours[8] = Mix(colours[0], colours[4], 3);
        colours[9] = Mix(colours[0], colours[4], 5);
        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int corner = (y < 2 ? 0 : 2) + (x < 2 ? 0 : 1);
                (uint Mod, uint Col) word = corner switch
                {
                    0 => p,
                    1 => q,
                    2 => r,
                    _ => s
                };
                int modulation = (int)(word.Mod >> ((((y + 2) & 3) * 4 + ((x + 2) & 3)) * 2)) & 3;
                place.Texel(x, y, (word.Col & 1) != 0
                    ? colours[Palettes[(x * 4 + y) * 4 + modulation]]
                    : Mix(colours[corner], colours[corner + 4], Weights[modulation]));
            }
        }
    }

    private static C Mix(C a, C b, int weight) => new((a.R * (8 - weight) + b.R * weight) / 8, (a.G * (8 - weight) + b.G * weight) / 8,
        (a.B * (8 - weight) + b.B * weight) / 8, (a.A * (8 - weight) + b.A * weight) / 8);
}
