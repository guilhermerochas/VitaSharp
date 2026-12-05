using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// PVRTC (I and II, 2 and 4 bpp) decompression to RGBA8. PVRTC-I follows Imagination's reference decoder
/// (PowerVR SDK, MIT); PVRTC-II adds its colour layout (shared opacity flag in bit 31, hard-transition flag in
/// bit 15), non-interpolated colours around hard transitions and the 4bpp local-palette mode.
/// Each 64-bit word: low 32 bits modulation, high 32 bits colours; words are stored in Morton (twiddled) order.
/// The GPU thread decodes every upload of such a texture: the 4 bpp formats have their own path (Pvrtc.FourBpp.cs).
/// </summary>
public static partial class Pvrtc
{
    private struct C
    {
        public int R, G, B, A; public C(int r, int g, int b, int a)
        {
            R = r;
            G = g;
            B = b;
            A = a;
        }
    }

    /// <summary>Per-thread block scratch (texture decoding runs on the GPU worker; no garbage per texture).</summary>
    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static Scratch? t_scratch;

    private sealed class Scratch
    {
        public readonly C[] Block = new C[32];
        public readonly int[,] ModVals = new int[16, 8];
        public readonly int[,] ModModes = new int[16, 8];
        public readonly C[] UpA = new C[32];
        public readonly C[] UpB = new C[32];
    }

    /// <summary>
    /// The fewest words a level has in each direction. PVRTC-I levels are at least 2x2 words (8x8 texels at 4 bpp,
    /// 16x8 at 2 bpp); PVRTC-II levels are one word (4x4 or 8x4 texels) and below: the IMG_texture_compression_pvrtc2
    /// image sizes (ceil(w/4) * ceil(h/4) * 8 bytes at 4 bpp) and the PowerVR SDK's minimum dimensions. Table Top
    /// Tanks packs a 64x64 PVRTC-II chain in 0xAC0 bytes (8x8 one 2x2-word level, then 4x4, 2x2 and 1x1 one word
    /// each): with the PVRTC-I minimum, its 2x2 and 1x1 levels were read from the next texture and the minified
    /// effect turned blue.
    /// </summary>
    public static uint MinWords(bool ii) => ii ? 1u : 2u;

    /// <summary>Bytes of one level: words of 8 bytes, at least <see cref="MinWords"/> in each direction, in a power-of-two grid.</summary>
    public static int LevelBytes(uint width, uint height, bool twoBpp, bool ii)
    {
        uint wordWidth = twoBpp ? 8u : 4u;
        uint nx = BitOperations.RoundUpToPowerOf2(Math.Max((width + wordWidth - 1) / wordWidth, MinWords(ii)));
        uint ny = BitOperations.RoundUpToPowerOf2(Math.Max((height + 3) / 4, MinWords(ii)));
        return (int)(nx * ny * 8);
    }

    /// <summary>Decodes to RGBA8; the result is pooled (dispose it once copied).</summary>
    public static Texels Decode(ReadOnlySpan<byte> src, uint width, uint height, bool twoBpp, bool ii)
    {
        int ww = twoBpp ? 8 : 4, wh = 4;
        int minWords = (int)MinWords(ii);
        int tw = Math.Max((int)width, ww * minWords), th = Math.Max((int)height, wh * minWords);
        int nx = (tw + ww - 1) / ww, ny = (th + wh - 1) / wh;
        tw = nx * ww;
        th = ny * wh;
        var fullT = Texels.Rent((long)tw * th * 4);
        byte[] full = fullT.Array;
        uint[] wordsArr = System.Buffers.ArrayPool<uint>.Shared.Rent(nx * ny * 2);
        Span<uint> words = wordsArr.AsSpan(0, nx * ny * 2);
        uint[] columns = System.Buffers.ArrayPool<uint>.Shared.Rent(nx); // a word's place: its row's bits and its column's
        words.Clear();
        try
        {
            int px2 = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)nx), py2 = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)ny);
            for (int y = 0; y < ny; y++)
            {
                uint row = Twiddle((uint)px2, (uint)py2, 0, (uint)y);
                for (int x = 0; x < nx; x++)
                {
                    if (y == 0)
                    {
                        columns[x] = Twiddle((uint)px2, (uint)py2, (uint)x, 0);
                    }

                    int o = (int)(row | columns[x]) * 8;
                    if (o + 8 > src.Length)
                    {
                        continue;
                    }

                    words[(y * nx + x) * 2] = BitConverter.ToUInt32(src.Slice(o, 4));
                    words[(y * nx + x) * 2 + 1] = BitConverter.ToUInt32(src.Slice(o + 4, 4));
                }
            }

            if (twoBpp)
            {
                DecodeTwoBpp(words, nx, ny, tw, ii, full);
            }
            else
            {
                DecodeFourBpp(words, nx, ny, ii, full);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<uint>.Shared.Return(columns);
            System.Buffers.ArrayPool<uint>.Shared.Return(wordsArr);
        }

        if (tw == width && th == height)
        {
            return fullT;
        }

        using (fullT)
        {
            var outBuf = Texels.Rent((long)width * height * 4);
            for (int y = 0; y < height; y++)
            {
                Buffer.BlockCopy(full, y * tw * 4, outBuf.Array, (int)(y * width * 4), (int)width * 4);
            }

            return outBuf;
        }
    }

    private static void DecodeTwoBpp(ReadOnlySpan<uint> words, int nx, int ny, int tw, bool ii, byte[] full)
    {
        int ww = 8, wh = 4;
        Scratch sc = t_scratch ??= new Scratch();
        C[] block = sc.Block;
        System.Array.Clear(block);
        System.Array.Clear(sc.UpA);
        System.Array.Clear(sc.UpB); // fresh state per texture, as before
        for (int wy = -1; wy < ny - 1; wy++)
        {
            for (int wx = -1; wx < nx - 1; wx++)
            {
                int p0 = Wrap(nx, wx), p1 = Wrap(ny, wy), q0 = Wrap(nx, wx + 1), r1 = Wrap(ny, wy + 1);
                (uint Mod, uint Col) P = W(words, nx, p0, p1), Q = W(words, nx, q0, p1), R = W(words, nx, p0, r1), S = W(words, nx, q0, r1);
                DecodeBlock(P, Q, R, S, sc, ii);
                // map the 4 quadrants (the block spans the centres of P, Q, R, S)
                for (int y = 0; y < wh / 2; y++)
                {
                    for (int x = 0; x < ww / 2; x++)
                    {
                        Put(full, tw, p0 * ww + x + ww / 2, p1 * wh + y + wh / 2, block[y * ww + x]);
                        Put(full, tw, q0 * ww + x, p1 * wh + y + wh / 2, block[y * ww + x + ww / 2]);
                        Put(full, tw, p0 * ww + x + ww / 2, r1 * wh + y, block[(y + wh / 2) * ww + x]);
                        Put(full, tw, q0 * ww + x, r1 * wh + y, block[(y + wh / 2) * ww + x + ww / 2]);
                    }
                }
            }
        }
    }

    private static (uint, uint) W(ReadOnlySpan<uint> words, int nx, int x, int y) => (words[(y * nx + x) * 2], words[(y * nx + x) * 2 + 1]);

    private static void Put(byte[] full, int tw, int x, int y, C c)
    {
        int o = (y * tw + x) * 4;
        full[o] = (byte)c.R;
        full[o + 1] = (byte)c.G;
        full[o + 2] = (byte)c.B;
        full[o + 3] = (byte)c.A;
    }

    private static int Wrap(int n, int i) => (i + n) % n;

    private static uint Twiddle(uint xSize, uint ySize, uint x, uint y)
    {
        uint minDim = xSize, maxVal = y, result = 0, src = 1, dst = 1;
        int shift = 0;
        if (ySize < xSize)
        {
            minDim = ySize;
            maxVal = x;
        }
        while (src < minDim)
        {
            if ((y & src) != 0)
            {
                result |= dst;
            }

            if ((x & src) != 0)
            {
                result |= dst << 1;
            }

            src <<= 1;
            dst <<= 2;
            shift++;
        }
        return result | ((maxVal >> shift) << (2 * shift));
    }

    // 5-bit colour, 4-bit alpha (as in the reference decoder)
    private static C ColorA(uint c, bool ii)
    {
        if ((c & (ii ? 0x80000000u : 0x8000u)) != 0)
        {
            return new((int)((c & 0x7c00) >> 10), (int)((c & 0x3e0) >> 5), (int)((c & 0x1e) | ((c & 0x1e) >> 4)), 0xf);
        }

        return new((int)(((c & 0xf00) >> 7) | ((c & 0xf00) >> 11)), (int)(((c & 0xf0) >> 3) | ((c & 0xf0) >> 7)),
                   (int)(((c & 0xe) << 1) | ((c & 0xe) >> 2)), (int)((c & 0x7000) >> 11));
    }

    private static C ColorB(uint c, bool ii)
    {
        if ((c & 0x80000000u) != 0)
        {
            return new((int)((c & 0x7c000000) >> 26), (int)((c & 0x3e00000) >> 21), (int)((c & 0x1f0000) >> 16), 0xf);
        }

        return new((int)(((c & 0xf000000) >> 23) | ((c & 0xf000000) >> 27)), (int)(((c & 0xf00000) >> 19) | ((c & 0xf00000) >> 23)),
                   (int)(((c & 0xf0000) >> 15) | ((c & 0xf0000) >> 19)), (int)((c & 0x70000000) >> 27) | (ii ? 1 : 0));
    }

    /// <summary>A word's colour expanded to 8 bits the same way the bilinear path does (for non-interpolated texels).</summary>
    private static C Expand(C c, bool twoBpp)
    {
        int ww = twoBpp ? 8 : 4;
        int r = c.R * ww * 4, g = c.G * ww * 4, b = c.B * ww * 4, a = c.A * ww * 4;
        return twoBpp
            ? new((r >> 7) + (r >> 2), (g >> 7) + (g >> 2), (b >> 7) + (b >> 2), (a >> 5) + (a >> 1))
            : new((r >> 6) + (r >> 1), (g >> 6) + (g >> 1), (b >> 6) + (b >> 1), (a >> 4) + a);
    }

    private static void Interpolate(C p, C q, C r, C s, C[] o)
    {
        int ww = 8, wh = 4;
        C qp = new(q.R - p.R, q.G - p.G, q.B - p.B, q.A - p.A), sr = new(s.R - r.R, s.G - r.G, s.B - r.B, s.A - r.A);
        C hp = new(p.R * ww, p.G * ww, p.B * ww, p.A * ww), hr = new(r.R * ww, r.G * ww, r.B * ww, r.A * ww);
        for (int x = 0; x < ww; x++)
        {
            C res = new(4 * hp.R, 4 * hp.G, 4 * hp.B, 4 * hp.A), dy = new(hr.R - hp.R, hr.G - hp.G, hr.B - hp.B, hr.A - hp.A);
            for (int y = 0; y < wh; y++)
            {
                o[y * ww + x] = new((res.R >> 7) + (res.R >> 2), (res.G >> 7) + (res.G >> 2), (res.B >> 7) + (res.B >> 2), (res.A >> 5) + (res.A >> 1));
                res.R += dy.R;
                res.G += dy.G;
                res.B += dy.B;
                res.A += dy.A;
            }
            hp.R += qp.R;
            hp.G += qp.G;
            hp.B += qp.B;
            hp.A += qp.A;
            hr.R += sr.R;
            hr.G += sr.G;
            hr.B += sr.B;
            hr.A += sr.A;
        }
    }

    // modulation modes: +20 hard (non-interpolated colours)
    private static void UnpackModulations((uint Mod, uint Col) w, bool hard, int ox, int oy, int[,] vals, int[,] modes, bool ii)
    {
        uint mode = w.Col & 1, bits = w.Mod;
        if (mode != 0)
        {
            if ((bits & 1) != 0)
            {
                mode = (bits & (1u << 20)) != 0 ? 3u : 2u;
                if ((bits & (1u << 21)) != 0)
                {
                    bits |= 1u << 20;
                }
                else
                {
                    bits &= ~(1u << 20);
                }
            }
            if ((bits & 2) != 0)
            {
                bits |= 1;
            }
            else
            {
                bits &= ~1u;
            }

            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    modes[x + ox, y + oy] = (int)mode;
                    if (((x ^ y) & 1) == 0)
                    {
                        vals[x + ox, y + oy] = (int)(bits & 3);
                        bits >>= 2;
                    }
                    else
                    {
                        vals[x + ox, y + oy] = 0;
                    }

                    if (ii && hard && InHardRegion(x + ox, y + oy))
                    {
                        modes[x + ox, y + oy] += 20;
                    }
                }
            }
        }
        else
        {
            for (int y = 0; y < 4; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    modes[x + ox, y + oy] = 0;
                    vals[x + ox, y + oy] = (bits & 1) != 0 ? 3 : 0;
                    if (ii && hard && InHardRegion(x + ox, y + oy))
                    {
                        modes[x + ox, y + oy] += 20;
                    }

                    bits >>= 1;
                }
            }
        }
    }

    // the texels of the decoded block nearest the boundary between the four words
    private static bool InHardRegion(int x, int y) => y >= 2 && y <= 5 && x >= 6 && x <= 9;

    private static readonly int[] s_repVals = [0, 3, 5, 8];

    private static int ModulationAt(int[,] vals, int[,] modes, int x, int y)
    {
        int mode = modes[x, y], extra = 0;
        if (mode >= 20)
        {
            mode -= 20;
            extra = 20;
        }
        int v;
        if (mode == 0 || ((x ^ y) & 1) == 0)
        {
            v = s_repVals[vals[x, y]];
        }
        else if (mode == 1)
        {
            v = (s_repVals[vals[x, y - 1]] + s_repVals[vals[x, y + 1]] + s_repVals[vals[x - 1, y]] + s_repVals[vals[x + 1, y]] + 2) / 4;
        }
        else if (mode == 2)
        {
            v = (s_repVals[vals[x - 1, y]] + s_repVals[vals[x + 1, y]] + 1) / 2;
        }
        else
        {
            v = (s_repVals[vals[x, y - 1]] + s_repVals[vals[x, y + 1]] + 1) / 2;
        }

        return v + extra;
    }

    private static void DecodeBlock((uint Mod, uint Col) p, (uint Mod, uint Col) q, (uint Mod, uint Col) r, (uint Mod, uint Col) s, Scratch scratch, bool ii)
    {
        int ww = 8, wh = 4;
        int[,] vals = scratch.ModVals, modes = scratch.ModModes;
        Array.Clear(vals);
        Array.Clear(modes);
        // the hard-transition flag of P (the top-left word) governs the area where the four words meet
        bool hard = ii && (p.Col & 0x8000) != 0;
        UnpackModulations(p, hard, 0, 0, vals, modes, ii);
        UnpackModulations(q, hard, ww, 0, vals, modes, ii);
        UnpackModulations(r, hard, 0, wh, vals, modes, ii);
        UnpackModulations(s, hard, ww, wh, vals, modes, ii);
        Interpolate(ColorA(p.Col, ii), ColorA(q.Col, ii), ColorA(r.Col, ii), ColorA(s.Col, ii), scratch.UpA);
        Interpolate(ColorB(p.Col, ii), ColorB(q.Col, ii), ColorB(r.Col, ii), ColorB(s.Col, ii), scratch.UpB);

        for (int y = 0; y < wh; y++)
        {
            for (int x = 0; x < ww; x++)
            {
                int mod = ModulationAt(vals, modes, x + ww / 2, y + wh / 2);
                C a = scratch.UpA[y * ww + x], b = scratch.UpB[y * ww + x];
                if (mod >= 20)
                {
                    // non-interpolated: each quadrant keeps the colours of its own word
                    (uint Mod, uint Col) w = y < wh / 2 ? (x < ww / 2 ? p : q) : (x < ww / 2 ? r : s);
                    a = Expand(ColorA(w.Col, ii), true);
                    b = Expand(ColorB(w.Col, ii), true);
                    mod -= 20;
                }

                scratch.Block[y * ww + x] = Mix(a, b, mod);
            }
        }
    }
}
