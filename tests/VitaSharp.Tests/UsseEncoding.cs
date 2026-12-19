using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Builds USSE instruction words from the decoder's bit patterns (UsseDecoder: one letter per field, MSB first), so
/// tests can write small shader programs. Only what the tests use.
/// </summary>
public static class UsseEncoding
{
    private const string VmovPattern = "00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv";

    /// <summary>Sets the fields of <paramref name="pattern"/> to <paramref name="fields"/> (the fixed bits as given).</summary>
    public static ulong Encode(string pattern, params (char Field, uint Value)[] fields)
    {
        ulong word = 0;
        for (int i = 0; i < 64; i++)
        {
            if (pattern[i] == '1')
            {
                word |= 1ul << (63 - i);
            }
        }

        foreach ((char field, uint value) in fields)
        {
            int[] bits = Enumerable.Range(0, 64).Where(i => pattern[i] == field).ToArray(); // MSB first
            if (bits.Length == 0)
            {
                throw new ArgumentException($"no field '{field}'");
            }

            if (value >> bits.Length != 0)
            {
                throw new ArgumentException($"{value} does not fit field '{field}'");
            }

            for (int k = 0; k < bits.Length; k++)
            {
                if ((value >> (bits.Length - 1 - k) & 1) != 0)
                {
                    word |= 1ul << (63 - bits[k]);
                }
            }
        }
        return word;
    }

    /// <summary>VMOV.F32 o[dest..dest+3] = pa[src..src+3] (two repeats of two 32-bit words, swizzle XYZW).</summary>
    public static ulong MovF32OutputFromPa(uint destWord, uint srcWord) => Encode(VmovPattern,
        ('s', 1), ('o', 5 /* F32 */), ('a', 1 /* 2 repeats */), ('w', 4 /* XYZW */), ('h', 3),
        ('l', 1 /* output bank */), ('j', destWord / 2), ('f', 2 /* primary attributes */), ('u', srcWord / 2));
}

/// <summary>The renderer tests' shader programs (<see cref="RendererTextureTests"/>) translate to what they are meant
/// to do: the encoder rebuilds a game's VMOV word, the vertex program passes the vertex through as position and texture
/// coordinate, and the fragment program outputs the sampled texture.</summary>
[Collection("guest")]
public sealed class TestShaderProgramTests
{
    /// <summary>The second output register, the program's texture coordinate 0.</summary>
    private const string SecondOutput = "float4(o[1].x, o[1].y, o[1].z, o[1].w)";

    private static string ValueOf(SpirvReader module, string place) => module.Describe(Assert.Single(module.StoresTo(place)).Operands[1]);

    private static string[] Outputs(SpirvReader module) => [.. RegisterModules.VariableNames(module).Where(name => name.StartsWith("out", StringComparison.Ordinal))];

    /// <summary>The program's only texture read, and the shape of its image (SPIR-V's Dim).</summary>
    private static (string Read, uint Shape) TextureRead(SpirvReader module) =>
        (module.Describe(Assert.Single(module.Find(SpirvOp.ImageSampleImplicitLod)).Result), Assert.Single(module.Find(SpirvOp.TypeImage)).Operands[1]);

    [Fact]
    public void EncoderRebuildsAGameInstruction()
    {
        // o0..o1 = VMOV.F16 pa0..pa1 (Tearaway fs A726102642A48D16, NativeColorOutputTests)
        Assert.Equal(0x3880042185000000ul, UsseEncoding.Encode("00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv",
            ('s', 1), ('o', 4), ('w', 4), ('h', 5), ('l', 1), ('f', 2)));
        Assert.Throws<ArgumentException>(() => UsseEncoding.Encode("00111pppstrydecbmmaanoooiwwwwkllffgghhhhjjjjjjqqqqqquuuuuuvvvvvv", ('o', 8)));
    }

    [Fact]
    public void VertexProgramPassesTheVertexThrough()
    {
        var p = new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000);
        Assert.True(p.IsVertex);
        SpirvReader module = RegisterModules.Read(p, new ShaderHints([], [(0, 4, 9)], 0, false, 0));
        Assert.Contains("float4(o[0].x, o[0].y, o[0].z, o[0].w)", RegisterModules.StoredValues(module)); // the position
        Assert.Equal(SecondOutput, ValueOf(module, "out4"));
        // both outputs are written from the primary attributes, which the attribute feeds
        Assert.Contains("in0", RegisterModules.VariableNames(module));
        Assert.Contains("in0.", module.SourceOf("out4"), StringComparison.Ordinal);
    }

    /// <summary>sceGxmShaderPatcherCreateFragmentProgramForGles: fragment TEXCOORDi reads the vertex program's
    /// TEXCOORD[remap[i]]. The draw's vertex shader writes each location 4 + i from the coordinate its entry names (one
    /// output feeding several locations, a location whose coordinate the program does not write getting zero), and
    /// with a varying mask only the locations the fragment program reads.</summary>
    [Fact]
    public void TexcoordRemapRoutesTheVertexCoordinatesToTheFragmentLocations()
    {
        var p = new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000);
        var plain = new ShaderHints([], [(0, 4, 9)], 0, false, 0);
        // fragment TEXCOORD1 and TEXCOORD2 read the program's TEXCOORD0, fragment TEXCOORD0 its TEXCOORD3 (not written)
        ulong remap = VitaSharp.Core.Gxm.GxmTexcoordRemap.Pack([3, 0, 0, 3, 4, 5, 6, 7, 8, 9]);
        SpirvReader module = RegisterModules.Read(p, plain with { TexcoordRemap = remap });
        Assert.Equal(SecondOutput, ValueOf(module, "out5"));
        Assert.Equal(SecondOutput, ValueOf(module, "out6"));
        Assert.Equal("float4(0)", ValueOf(module, "out4"));
        // the fragment program reads TEXCOORD1 only (location 5): TEXCOORD2 is neither declared nor written
        SpirvReader masked = RegisterModules.Read(p, plain with { TexcoordRemap = remap, VaryingMask = 1u | (1u << 5) });
        Assert.Equal(SecondOutput, ValueOf(masked, "out5"));
        Assert.Equal(["out5"], Outputs(masked));
        // the identity (packed 0) is the plain translation, byte for byte
        GeneratedShader identity = RegisterModules.Translate(p, plain with { TexcoordRemap = VitaSharp.Core.Gxm.GxmTexcoordRemap.Pack([0, 1, 2, 3, 4, 5, 6, 7, 8, 9]) });
        GeneratedShader unmapped = RegisterModules.Translate(p, plain);
        Assert.NotNull(unmapped.Spirv);
        Assert.Equal(unmapped.Spirv, identity.Spirv);
    }

    [Fact]
    public void FragmentProgramOutputsTheTexture()
    {
        var p = new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000);
        Assert.True(p.IsFragment);
        SpirvReader module = RegisterModules.Read(p, new ShaderHints([0, 0, 0, 0x0C000000], [], 0, false, 0));
        Assert.Equal(("ImageSampleImplicitLod(set2.b3, float2(in4.x, in4.y))", 1u), TextureRead(module)); // 1: 2D
        Assert.Equal("float4(pa[0].x, pa[0].y, pa[0].z, pa[0].w)", ValueOf(module, "out0"));
    }

    [Fact]
    public void CubeFragmentProgramSamplesThroughACubeSampler()
    {
        var p = new GxpProgram(RendererTextureTests.SamplingFragmentGxp(cube: true), 0x81000000);
        Assert.Equal(1u << 3, p.CubeSamplers());
        SpirvReader module = RegisterModules.Read(p, new ShaderHints([0, 0, 0, 0x0C000000], [], 0, false, 0));
        Assert.Equal(("ImageSampleImplicitLod(set2.b3, float3(in4.x, in4.y, in4.z))", 3u), TextureRead(module)); // 3: cube
    }
}
