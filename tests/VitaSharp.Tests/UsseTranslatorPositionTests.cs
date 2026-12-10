using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Where a vertex program's output position comes from (<see cref="ShaderGenerator.PositionSources"/>), which lets the
/// renderer know the rectangle a self-sampling draw writes without running the program. Table Top Tanks' bloom quads
/// place themselves with a uniform matrix (position = float4(pos, 1) * wvp: VMADs of the attribute by uniform rows);
/// only plain copies were followed, so those draws counted as writing their whole viewport and read the scene-start
/// copy of their surface (the bloom one frame late).
/// </summary>
public sealed class UsseTranslatorPositionTests
{
    private const string VnmadPattern = "0000Xpppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj";

    // VMOV.F32 o0-o1 = fi1.xy and o2-o3 = fi1.zw (Call of Duty Declassified's bloom quad, RendererChainedPassesTests)
    private const ulong MoveInternalToOutputLow = 0x38800D2103000F40;
    private const ulong MoveInternalToOutputHigh = 0x38800D5903040F40;

    /// <summary>
    /// V32NMAD into fi1 (all four components) of <paramref name="source"/> (pa0.xyz1, or fi1.xyzw) and the F32 constant
    /// register <paramref name="constant"/> read with swizzle <paramref name="constantSwizzle"/> (XXXX: bank 0, YYYY:
    /// bank 1); <paramref name="add"/> selects VADD instead of VMUL.
    /// </summary>
    private static ulong Vnmad(bool add, bool fromInternal, uint constant, uint constantSwizzle, bool negateSource = false)
    {
        // pa0.xyz1: X, Y, Z, One (3 bits each); fi1.xyzw: X, Y, Z, W
        uint swizzle = fromInternal ? 0b011_010_001_000u : 0b101_010_001_000u;
        return UsseEncoding.Encode(VnmadPattern,
            ('X', 1), ('s', 1), ('a', 1), ('e', 15), ('w', constantSwizzle), ('n', 1), ('t', 0),
            ('m', negateSource ? 1u : 0u), ('f', 61), ('l', 1), ('j', constant), ('g', add ? 1u : 0u),
            ('k', fromInternal ? 0u : 2u), ('h', fromInternal ? 61u : 0u),
            ('z', swizzle & 0x7F), ('i', (swizzle >> 7) & 3), ('c', (swizzle >> 9) & 1), ('r', swizzle >> 10));
    }

    /// <summary>vita2d's texture_v (the TestGame's precompiled program, the shader compiler's output for
    /// <c>mul(float4(aPosition, 1), wvp)</c>, as Table Top Tanks' bloom programs): every position component is known as
    /// the attribute times uniform words plus a uniform word, and evaluates to the matrix product.</summary>
    [Fact]
    public void ThePositionIsKnownWhenTheProgramTransformsAnAttributeByAUniformMatrix()
    {
        byte[] gxp = File.ReadAllBytes(Path.Combine(TestRepoRoot.Get(), "tests", "VitaSharp.TestGame", "third_party", "vita2d-shaders", "texture_v.gxp"));
        var program = new GxpProgram(gxp, 0x81000000);
        ValueSource?[]? sources = ShaderGenerator.PositionSources(program, out IReadOnlyDictionary<int, int> uniformOffsets);
        Assert.NotNull(sources);
        Assert.Equal(4, sources.Length);
        Assert.All(sources, source => Assert.NotNull(source));

        // wvp (row-major float4x4, the only uniform) and one vertex; position = (x, y, z, 1) * wvp
        float[] wvp = [2f, 0.25f, 0f, 0.5f, 0f, -0.6667f, 3f, 0f, 0.125f, 0f, -1f, 0f, -1f, 0.3333f, 0.75f, 1f];
        float[] vertex = [0.75f, 0.5f, 0.25f];
        for (int column = 0; column < 4; column++)
        {
            float expected = vertex[0] * wvp[column] + vertex[1] * wvp[4 + column] + vertex[2] * wvp[8 + column] + wvp[12 + column];
            Assert.Equal(expected, Evaluate(sources[column]!.Value, uniformOffsets, wvp, vertex), 5);
        }
    }

    /// <summary>A known value for one vertex: attribute words from <paramref name="attributes"/> (pa0.xyz, w = 1),
    /// uniform words from <paramref name="uniforms"/> at their offsets in the draw's data.</summary>
    private static float Evaluate(ValueSource source, IReadOnlyDictionary<int, int> uniformOffsets, float[] uniforms, float[] attributes)
    {
        float sum = 0f;
        foreach (ValueTerm term in source.Terms)
        {
            float value = term.Factor;
            if (term.AttrWord >= 0)
            {
                value *= term.AttrWord < attributes.Length ? attributes[term.AttrWord] : 1f;
            }

            if (term.SaWord >= 0)
            {
                Assert.True(uniformOffsets.TryGetValue(term.SaWord, out int offset), $"sa{term.SaWord} has no offset in the draw's uniform data (source {source}; offsets for sa {string.Join(", ", uniformOffsets.Keys)})");
                value *= uniforms[offset / 4];
            }

            sum += value;
        }

        return sum;
    }

    [Fact]
    public void ThePositionIsKnownWhenTheProgramScalesAndOffsetsAnAttributeByConstants()
    {
        // fi1 = pa0.xyz1 * 2.0 (bank 0 register 4); fi1 = fi1 + 1.0 (bank 1 register 1); o0-o3 = fi1
        ValueSource?[]? sources = ShaderGenerator.PositionSources(VertexProgram(
            [Vnmad(false, false, 4, 0), Vnmad(true, true, 1, 1), MoveInternalToOutputLow, MoveInternalToOutputHigh]));
        ValueSource?[] expected = [Scaled(0, 2f, 1f), Scaled(1, 2f, 1f), Scaled(2, 2f, 1f), ValueSource.Const(3f)];
        Assert.Equal(expected, sources);
    }

    /// <summary>Neighbours that must not change: a multiply by 1.0 is still a plain copy (Call of Duty's bloom quad), and
    /// what is not an attribute times or plus a constant stays unknown (two attributes, a negated operand).</summary>
    [Fact]
    public void OnlyAnAttributeTimesOrPlusAConstantIsFollowed()
    {
        // the encoder rebuilds Call of Duty Declassified's V32NMAD fi1 = pa0.xyz1 * 1.0
        Assert.Equal(0x08C51F849F440001ul, Vnmad(false, false, 1, 1));
        ValueSource?[]? copied = ShaderGenerator.PositionSources(VertexProgram(
            [Vnmad(false, false, 1, 1), MoveInternalToOutputLow, MoveInternalToOutputHigh]));
        Assert.Equal(new ValueSource?[] { ValueSource.Attr(0), ValueSource.Attr(1), ValueSource.Attr(2), ValueSource.Const(1f) }, copied);

        // fi1 = pa0.xyz1 * 1.0; fi1 = fi1 * fi1 (an attribute times an attribute): x, y, z unknown, w = 1 * 1
        ulong square = UsseEncoding.Encode(VnmadPattern,
            ('X', 1), ('s', 1), ('c', (0b011_010_001_000u >> 9) & 1), ('a', 0), ('e', 15), ('w', 4), ('n', 1), ('f', 61), ('l', 0), ('j', 61),
            ('k', 0), ('h', 61), ('z', 0b011_010_001_000u & 0x7F), ('i', (0b011_010_001_000u >> 7) & 3), ('r', 0b011_010_001_000u >> 10));
        ValueSource?[]? squared = ShaderGenerator.PositionSources(VertexProgram(
            [Vnmad(false, false, 1, 1), square, MoveInternalToOutputLow, MoveInternalToOutputHigh]));
        Assert.NotNull(squared);
        Assert.Null(squared[0]);
        Assert.Null(squared[1]);
        Assert.Null(squared[2]);

        ValueSource?[]? negated = ShaderGenerator.PositionSources(VertexProgram(
            [Vnmad(false, false, 4, 0, negateSource: true), MoveInternalToOutputLow, MoveInternalToOutputHigh]));
        Assert.NotNull(negated);
        Assert.Null(negated[0]);
        Assert.Null(negated[1]);
        Assert.Null(negated[2]);
    }

    /// <summary>The arithmetic of known values: products keep at most one attribute and one uniform word per term, sums
    /// merge like terms, and a copy stays what it was (Attr / Const, the old forms).</summary>
    [Fact]
    public void KnownValuesMultiplyAndAddAsLinearForms()
    {
        ValueSource row = ValueSource.Add(ValueSource.Multiply(ValueSource.Attr(0), ValueSource.Uniform(4))!.Value, ValueSource.Uniform(12))!.Value;
        Assert.Equal([new ValueTerm(-1, 12, 1f), new ValueTerm(0, 4, 1f)], row.Terms.ToArray());
        Assert.Equal(Scaled(0, 4f, 6f), ValueSource.Add(ValueSource.Multiply(Scaled(0, 2f, 1f), ValueSource.Const(2f))!.Value, ValueSource.Const(4f)));
        Assert.Equal(ValueSource.Attr(0), ValueSource.Multiply(ValueSource.Attr(0), ValueSource.Const(1f)));
        Assert.Equal(ValueSource.Attr(0), ValueSource.Add(ValueSource.Attr(0), ValueSource.Const(0f)));
        Assert.Equal(ValueSource.Const(0f), ValueSource.Multiply(ValueSource.Attr(0), ValueSource.Const(0f)));
        Assert.True(ValueSource.Const(3f).IsConstant);
        Assert.Equal(3f, ValueSource.Const(3f).Constant);
        Assert.Equal(2, ValueSource.Attr(2).AttrWord);
        Assert.Equal(-1, Scaled(2, 2f, 0f).AttrWord);
        // an attribute times an attribute, a uniform times a uniform: not a linear form
        Assert.Null(ValueSource.Multiply(ValueSource.Attr(0), ValueSource.Attr(1)));
        Assert.Null(ValueSource.Multiply(ValueSource.Uniform(0), ValueSource.Uniform(1)));
    }

    /// <summary>attribute word <paramref name="attrWord"/> times <paramref name="scale"/> plus <paramref name="offset"/>.</summary>
    private static ValueSource Scaled(int attrWord, float scale, float offset) =>
        ValueSource.Add(ValueSource.Multiply(ValueSource.Attr(attrWord), ValueSource.Const(scale))!.Value, ValueSource.Const(offset))!.Value;

    private static GxpProgram VertexProgram(ulong[] code)
    {
        byte[] data = new byte[0x100 + code.Length * 8];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x3C), (uint)code.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x40), 0x100 - 0x40); // primary program
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x100 + i * 8), code[i]);
        }

        var program = new GxpProgram(data, 0x81000000);
        Assert.True(program.IsVertex);
        return program;
    }
}
