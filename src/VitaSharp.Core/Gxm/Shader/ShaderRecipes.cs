using System.Buffers.Binary;
using System.IO.Hashing;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gxm.Shader;

/// <summary>
/// Everything needed to translate one shader again: the GXP program (by hash, its bytes live in the same store) and
/// the hints it was translated with. Independent of <see cref="ShaderGenerator.GeneratorVersion"/>: after a generator
/// bump the renderer retranslates every recipe in the background instead of during gameplay.
/// </summary>
public sealed record ShaderRecipe(ulong ProgramHash, ulong HintKey, bool Vertex, ShaderHints Hints)
{
    // tag 3 = tag 2 + the output register format (written only when it is set, so other records stay byte-identical)
    // tag 4 = tag 2 + the output register format (0 when unset) + the varying mask (vertex shaders with a mask)
    // tag 5 = tag 4 (both words 0 when unset) + the texture coordinate remap (vertex shaders of ForGles fragment programs)
    private const byte Tag = 2, TagOutputFormat = 3, TagVaryingMask = 4, TagTexcoordRemap = 5;

    public byte[] Encode()
    {
        ShaderHints shaderHints = Hints;
        bool remap = shaderHints.TexcoordRemap != 0;
        bool mask = shaderHints.VaryingMask != 0 || remap, outFmt = shaderHints.OutputRegisterFormat != 0 || mask;
        byte[] buf = new byte[1 + 1 + 16 + 1 + shaderHints.TextureFormats.Length * 4 + 2 + shaderHints.Attributes.Length * 9 + 4 + 1 + (outFmt ? 4 : 0) + (mask ? 4 : 0)
                              + (remap ? 8 : 0)];
        Span<byte> s = buf.AsSpan();
        s[0] = remap ? TagTexcoordRemap : mask ? TagVaryingMask : outFmt ? TagOutputFormat : Tag;
        s[1] = Vertex ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt64LittleEndian(s[2..], ProgramHash);
        BinaryPrimitives.WriteUInt64LittleEndian(s[10..], HintKey);
        int o = 18;
        s[o++] = checked((byte)shaderHints.TextureFormats.Length);
        foreach (uint t in shaderHints.TextureFormats)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], t);
            o += 4;
        }
        BinaryPrimitives.WriteUInt16LittleEndian(s[o..], checked((ushort)shaderHints.Attributes.Length));
        o += 2;
        foreach ((uint RegIndex, int ComponentCount, byte Format) a in shaderHints.Attributes)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], a.RegIndex);
            BinaryPrimitives.WriteInt32LittleEndian(s[(o + 4)..], a.ComponentCount);
            s[o + 8] = a.Format;
            o += 9;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(s[o..], shaderHints.ColorFormat);
        o += 4;
        // fetch flag byte: bit 0 FetchInputAttachment, bit 1 TileWord1, bit 2 FetchInputSingleSample, bit 3 ScaledPointSize,
        // bit 4 FloatBitsOutput, bit 5 FetchInterlock (records without the latter five are unchanged)
        s[o++] = (byte)((shaderHints.FetchInputAttachment ? 1 : 0) | (shaderHints.TileWord1 ? 2 : 0) | (shaderHints.FetchInputSingleSample ? 4 : 0) | (shaderHints.ScaledPointSize ? 8 : 0)
                        | (shaderHints.FloatBitsOutput ? 16 : 0) | (shaderHints.FetchInterlock ? 32 : 0));
        if (outFmt)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[o..], shaderHints.OutputRegisterFormat);
        }

        if (mask)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[(o + 4)..], shaderHints.VaryingMask);
        }

        if (remap)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(s[(o + 8)..], shaderHints.TexcoordRemap);
        }

        return buf;
    }

    /// <summary>Null when the record is malformed or its hints no longer produce the recorded key.</summary>
    public static ShaderRecipe? Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < 19 || s[0] is not (Tag or TagOutputFormat or TagVaryingMask or TagTexcoordRemap) || s[1] > 1)
        {
            return null;
        }

        int extra = s[0] switch
        {
            TagOutputFormat => 4,
            TagVaryingMask => 8,
            TagTexcoordRemap => 16,
            _ => 0
        };
        ulong program = BinaryPrimitives.ReadUInt64LittleEndian(s[2..]), hintKey = BinaryPrimitives.ReadUInt64LittleEndian(s[10..]);
        int o = 18;
        int nt = s[o++];
        if (s.Length < o + nt * 4 + 2)
        {
            return null;
        }

        uint[] tex = new uint[nt];
        for (int i = 0; i < nt; i++)
        {
            tex[i] = BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
            o += 4;
        }
        int na = BinaryPrimitives.ReadUInt16LittleEndian(s[o..]);
        o += 2;
        // exact size: attributes, colour format, fetch flag (, output register format)
        if (s.Length != o + na * 9 + 5 + extra)
        {
            return null;
        }

        var attrs = new (uint, int, byte)[na];
        for (int i = 0; i < na; i++)
        {
            attrs[i] = (BinaryPrimitives.ReadUInt32LittleEndian(s[o..]), BinaryPrimitives.ReadInt32LittleEndian(s[(o + 4)..]), s[o + 8]);
            o += 9;
        }
        uint color = BinaryPrimitives.ReadUInt32LittleEndian(s[o..]);
        o += 4;
        if (s[o] > 63)
        {
            return null;
        }

        uint outputFormat = extra != 0 ? BinaryPrimitives.ReadUInt32LittleEndian(s[(o + 1)..]) : 0;
        if (extra == 4 && outputFormat == 0)
        {
            return null;
        }

        uint varyingMask = extra >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian(s[(o + 5)..]) : 0;
        if (extra == 8 && varyingMask == 0)
        {
            return null;
        }

        ulong texcoordRemap = extra == 16 ? BinaryPrimitives.ReadUInt64LittleEndian(s[(o + 9)..]) : 0;
        if (extra == 16 && texcoordRemap == 0)
        {
            return null;
        }

        var hints = new ShaderHints(tex, attrs, color, (s[o] & 1) != 0, outputFormat, (s[o] & 2) != 0, (s[o] & 4) != 0, varyingMask, (s[o] & 8) != 0, (s[o] & 16) != 0,
            texcoordRemap, (s[o] & 32) != 0);
        // the key is the identity used by every cache: a record whose hints disagree with it is useless
        return hints.Key() == hintKey ? new ShaderRecipe(program, hintKey, s[1] != 0, hints) : null;
    }
}

/// <summary>
/// A pipeline the title used, described by version-independent inputs only: the shader identities (program hash +
/// hint key), the resolved fixed-function state and the guest vertex program's attributes/streams. The Vulkan vertex
/// input layout is derived from the latter and the (possibly retranslated) vertex shader's inputs, so the record
/// stays valid across <see cref="ShaderGenerator.GeneratorVersion"/> bumps. <see cref="FsUsesFragColor"/> and
/// <see cref="FsRawColorBits"/> are what the fixed-function state was resolved against: a retranslated fragment shader
/// that disagrees makes the record stale (it is skipped, the draw builds its pipeline normally).
/// <para><see cref="TileWord1"/> (0 none, 1 attached, 2 attached and written: the scene's tile-word attachment) and
/// <see cref="InputPass"/> (made for the render pass of a one-sample fetch pass) sit in spare bits of the flags byte,
/// zero for every other pipeline: older records read the same and keep their keys, and an older reader skips the new
/// records as unreadable instead of building them for the wrong render pass.</para>
/// </summary>
public sealed record PipelineRecipe(ulong VsHash, ulong VsHint, ulong FsHash, ulong FsHint, int AttachFormat, bool HasColor, bool Blend,
    byte ColorFunc, byte AlphaFunc, byte ColorSrc, byte ColorDst, byte AlphaSrc, byte AlphaDst, byte Mask,
    byte Topology, byte Polygon, byte Samples, bool FsUsesFragColor, byte FsRawColorBits,
    GxmVertexAttribute[] Attributes, GxmVertexStream[] Streams, byte TileWord1 = 0, bool InputPass = false)
{
    /// <summary>Flags byte (offset 48): bit 0 <see cref="FsUsesFragColor"/>, bits 1-2 <see cref="FsRawColorBits"/>,
    /// bit 3 <see cref="InputPass"/>, bits 4-5 <see cref="TileWord1"/>; bits 6-7 are zero.</summary>
    private const int InputPassBit = 1 << 3;
    private const int TileWord1Shift = 4;

    public const int HeadSize = 32 + 4 + 2 + 7 + 3 + 2 + 2 + 1;

    public byte[] Encode()
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(TileWord1, (byte)2);
        byte[] buf = new byte[HeadSize + Attributes.Length * 8 + Streams.Length * 4];
        Span<byte> s = buf.AsSpan();
        BinaryPrimitives.WriteUInt64LittleEndian(s, VsHash);
        BinaryPrimitives.WriteUInt64LittleEndian(s[8..], VsHint);
        BinaryPrimitives.WriteUInt64LittleEndian(s[16..], FsHash);
        BinaryPrimitives.WriteUInt64LittleEndian(s[24..], FsHint);
        BinaryPrimitives.WriteInt32LittleEndian(s[32..], AttachFormat);
        s[36] = HasColor ? (byte)1 : (byte)0;
        s[37] = Blend ? (byte)1 : (byte)0;
        s[38] = ColorFunc;
        s[39] = AlphaFunc;
        s[40] = ColorSrc;
        s[41] = ColorDst;
        s[42] = AlphaSrc;
        s[43] = AlphaDst;
        s[44] = Mask;
        s[45] = Topology;
        s[46] = Polygon;
        s[47] = Samples;
        s[48] = (byte)((FsUsesFragColor ? 1 : 0) | (FsRawColorBits switch
        {
            8 => 1,
            16 => 2,
            32 => 3,
            _ => 0
        }) << 1 | (InputPass ? InputPassBit : 0) | TileWord1 << TileWord1Shift);
        BinaryPrimitives.WriteUInt16LittleEndian(s[49..], checked((ushort)Attributes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(s[51..], checked((ushort)Streams.Length));
        int o = HeadSize;
        foreach (GxmVertexAttribute gxmVertexAttribute in Attributes)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], gxmVertexAttribute.StreamIndex);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2)..], gxmVertexAttribute.Offset);
            s[o + 4] = gxmVertexAttribute.Format;
            s[o + 5] = gxmVertexAttribute.ComponentCount;
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 6)..], gxmVertexAttribute.RegIndex);
            o += 8;
        }
        foreach (GxmVertexStream gxmVertexStream in Streams)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(s[o..], gxmVertexStream.Stride);
            BinaryPrimitives.WriteUInt16LittleEndian(s[(o + 2)..], gxmVertexStream.IndexSource);
            o += 4;
        }
        return buf;
    }

    public static PipelineRecipe? Decode(ReadOnlySpan<byte> s)
    {
        if (s.Length < HeadSize || s[36] > 1 || s[37] > 1 || s[48] >> 6 != 0)
        {
            return null;
        }

        byte tileWord1 = (byte)(s[48] >> TileWord1Shift & 3);
        if (tileWord1 > 2)
        {
            return null;
        }

        int na = BinaryPrimitives.ReadUInt16LittleEndian(s[49..]), ns = BinaryPrimitives.ReadUInt16LittleEndian(s[51..]);
        if (ns > 16 || s.Length != HeadSize + na * 8 + ns * 4)
        {
            return null;
        }

        var attrs = new GxmVertexAttribute[na];
        int o = HeadSize;
        for (int i = 0; i < na; i++, o += 8)
        {
            attrs[i] = new GxmVertexAttribute(BinaryPrimitives.ReadUInt16LittleEndian(s[o..]), BinaryPrimitives.ReadUInt16LittleEndian(s[(o + 2)..]),
                s[o + 4], s[o + 5], BinaryPrimitives.ReadUInt16LittleEndian(s[(o + 6)..]));
        }

        var streams = new GxmVertexStream[ns];
        for (int i = 0; i < ns; i++, o += 4)
        {
            streams[i] = new GxmVertexStream(BinaryPrimitives.ReadUInt16LittleEndian(s[o..]), BinaryPrimitives.ReadUInt16LittleEndian(s[(o + 2)..]));
        }

        return new PipelineRecipe(BinaryPrimitives.ReadUInt64LittleEndian(s), BinaryPrimitives.ReadUInt64LittleEndian(s[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(s[16..]), BinaryPrimitives.ReadUInt64LittleEndian(s[24..]), BinaryPrimitives.ReadInt32LittleEndian(s[32..]),
            s[36] != 0, s[37] != 0, s[38], s[39], s[40], s[41], s[42], s[43], s[44], s[45], s[46], s[47],
            (s[48] & 1) != 0, (byte)(((s[48] >> 1) & 3) switch
            {
                1 => 8,
                2 => 16,
                3 => 32,
                _ => 0
            }), attrs, streams, tileWord1, (s[48] & InputPassBit) != 0);
    }

    /// <summary>Record key: the same pipeline always maps to the same key, whatever the generator version.</summary>
    public static ulong KeyOf(ReadOnlySpan<byte> encoded) => XxHash64.HashToUInt64(encoded);
}

/// <summary>
/// programs.pack: the version-independent shader record of a title (see <see cref="ShaderRecipe"/>), a
/// <see cref="BlobPack"/> holding two kinds of blobs: GXP program bytes (tag 1, once per program, verified against
/// the program hash on read) and recipes (tag 2, one per (program, hint key), in first-use order).
/// </summary>
public sealed class ShaderRecipeStore : IDisposable
{
    /// <summary>Bump when the blob layout changes (the generator version is deliberately not part of it).</summary>
    public const uint FormatVersion = 1;
    private const uint FileVersion = 0x52430000 | FormatVersion; // "RC" + format
    private const byte ProgramTag = 1;

    private readonly BlobPack _pack;

    private ShaderRecipeStore(BlobPack pack)
    {
        _pack = pack;
    }

    public string Path => _pack.Path;
    public bool IsReadOnly => _pack.IsReadOnly;

    public static ShaderRecipeStore? Open(string path) => BlobPack.Open(path, FileVersion) is { } p ? new ShaderRecipeStore(p) : null;

    private static ulong ProgramKey(ulong programHash) => Mix(programHash, 0x50524F47); // "PROG"
    private static ulong RecipeKey(ulong programHash, ulong hintKey) => Mix(Mix(programHash, 0x52435045), hintKey); // "RCPE"

    private static ulong Mix(ulong a, ulong b)
    {
        Span<ulong> k = stackalloc ulong[2] { a, b };
        return XxHash64.HashToUInt64(System.Runtime.InteropServices.MemoryMarshal.AsBytes(k));
    }

    public bool Has(ulong programHash, ulong hintKey) => _pack.Contains(RecipeKey(programHash, hintKey));

    /// <summary>Records a shader (program bytes first, so a recipe never refers to a program that was not written).</summary>
    public void Add(GxpProgram program, ulong hintKey, ShaderHints hints)
    {
        ulong pk = ProgramKey(program.Hash);
        if (!_pack.Contains(pk))
        {
            byte[] b = new byte[1 + program.Data.Length];
            b[0] = ProgramTag;
            program.Data.CopyTo(b, 1);
            _pack.Add(pk, b);
        }
        _pack.Add(RecipeKey(program.Hash, hintKey), new ShaderRecipe(program.Hash, hintKey, program.IsVertex, hints).Encode());
    }

    /// <summary>Every readable recipe in first-use order (corrupted or malformed records are skipped).</summary>
    public List<ShaderRecipe> Recipes(out int corrupted)
    {
        var list = new List<ShaderRecipe>();
        corrupted = 0;
        foreach (ulong key in _pack.Keys())
        {
            byte[]? data = _pack.TryRead(key);
            if (data == null)
            {
                corrupted++;
                continue;
            }
            if (data.Length > 0 && data[0] == ProgramTag)
            {
                continue;
            }

            var r = ShaderRecipe.Decode(data);
            if (r == null || RecipeKey(r.ProgramHash, r.HintKey) != key)
            {
                corrupted++;
                continue;
            }
            list.Add(r);
        }
        return list;
    }

    /// <summary>The program's bytes, or null when missing or corrupted (verified against the hash).</summary>
    public byte[]? ProgramBytes(ulong programHash)
    {
        byte[]? data = _pack.TryRead(ProgramKey(programHash));
        if (data == null || data.Length < 2 || data[0] != ProgramTag)
        {
            return null;
        }

        Span<byte> bytes = data.AsSpan(1);
        return XxHash64.HashToUInt64(bytes) == programHash ? bytes.ToArray() : null;
    }

    public void Dispose() => _pack.Dispose();
}
