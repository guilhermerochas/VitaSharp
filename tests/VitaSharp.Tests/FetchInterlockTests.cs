using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="ShaderHints.FetchInterlock"/>: on GPUs with pixel interlock and no rasterization-order attachment access a
/// programmable-blending program reads and writes the surface as an RGBA8 storage image inside a
/// <c>beginInvocationInterlockARB</c>/<c>endInvocationInterlockARB</c> critical section (pixel_interlock_ordered), so
/// overlapping primitives of one draw blend in primitive order as on the Vita (VulkanRenderer.Interlock.cs; Vita3K's
/// high-accuracy path). The renderer side runs in <see cref="RendererInterlockTests"/>.
/// </summary>
public sealed class FetchInterlockTests
{
    private const uint U8U8U8U8 = 0x00000000;

    // SPIR-V: OpCapability FragmentShaderPixelInterlockEXT, OpExecutionMode PixelInterlockOrderedEXT,
    // OpBeginInvocationInterlockEXT, OpEndInvocationInterlockEXT, OpImageRead / OpImageWrite
    private const uint CapabilityPixelInterlock = 5378, ModePixelInterlockOrdered = 5366;
    private const uint OpBeginInterlock = 5364, OpEndInterlock = 5365, OpImageRead = 98, OpImageWrite = 99;
    private const uint OpCapability = 17, OpExecutionMode = 16;

    // per-sample variant: OpCapability FragmentShaderSampleInterlockEXT / StorageImageMultisample, OpExecutionMode
    // SampleInterlockOrderedEXT
    private const uint CapabilitySampleInterlock = 5363, CapabilityStorageImageMultisample = 27, ModeSampleInterlockOrdered = 5368;

    private static GxpProgram FetchProgram() => new(RendererTextureTests.SamplingFragmentGxp(fragColor: true), 0x82000300);

    private static ShaderHints Hints(bool interlock) => new(PlainTextures(), [], U8U8U8U8, FetchInterlock: interlock);

    private static uint[] PlainTextures()
    {
        uint[] formats = new uint[16];
        Array.Fill(formats, 0x0C000000u);
        return formats;
    }

    [Fact]
    public void TheColourIsLoadedAndStoredInsideTheCriticalSection()
    {
        GeneratedShader gen = ShaderGenerator.Generate(FetchProgram(), Hints(interlock: true));
        string glsl = gen.Glsl;

        Assert.True(gen.InterlockColor);
        Assert.True(gen.UsesFragColor);
        Assert.Contains("#extension GL_ARB_fragment_shader_interlock : require", glsl);
        Assert.Contains("layout(pixel_interlock_ordered) in;", glsl);
        Assert.Contains($"layout(set = 3, binding = {ShaderGenerator.InterlockColorBinding}, rgba8) uniform coherent image2D last_frag_img;", glsl);
        // no colour attachment output: the storage image is the only write of the colour
        Assert.DoesNotContain("layout(location = 0) out", glsl);
        Assert.DoesNotContain("subpassLoad", glsl);
        int main = glsl.IndexOf("void main() {", StringComparison.Ordinal);
        int begin = glsl.IndexOf("beginInvocationInterlockARB();", StringComparison.Ordinal);
        int load = glsl.IndexOf("imageLoad(last_frag_img, ivec2(gl_FragCoord.xy))", StringComparison.Ordinal);
        int colour = glsl.LastIndexOf("out_color = ", StringComparison.Ordinal);
        int store = glsl.IndexOf("imageStore(last_frag_img, ivec2(gl_FragCoord.xy), out_color);", StringComparison.Ordinal);
        int end = glsl.IndexOf("endInvocationInterlockARB();", StringComparison.Ordinal);
        Assert.True(main > 0 && begin == glsl.IndexOf('\n', main) + 1, "the critical section starts the program");
        Assert.True(load > begin && colour > load && store > colour && end > store, glsl);
        Assert.Equal("}", glsl[(end + "endInvocationInterlockARB();".Length)..].Trim());
    }

    /// <summary>The colour store is a side effect: without early fragment tests Vulkan tests depth/stencil after the
    /// shader and a fragment that fails them has already stored its colour (Persona 4 Golden's Velvet Room clouds over
    /// the car's walls). A program that neither discards nor writes its depth gets <c>early_fragment_tests</c>, as the
    /// Vita tests every fragment before its program runs (RendererInterlockDepthTests: the pixels).</summary>
    [Fact]
    public void TheDepthAndStencilTestsRunBeforeTheColourStore()
    {
        GeneratedShader gen = ShaderGenerator.Generate(FetchProgram(), Hints(interlock: true));
        string glsl = gen.Glsl;

        Assert.True(gen.InterlockEarlyTests);
        int early = glsl.IndexOf("layout(early_fragment_tests) in;", StringComparison.Ordinal);
        Assert.True(early > 0 && early < glsl.IndexOf("void main() {", StringComparison.Ordinal), glsl);
    }

    /// <summary>A program that kills fragments keeps the late tests: an early depth write would land for the fragments
    /// it kills.</summary>
    [Fact]
    public void AProgramThatDiscardsKeepsTheLateTests()
    {
        const string KillPattern = "11111001--11000000000pp0000001101111----------------------------";
        GeneratedShader gen = ShaderGenerator.Generate(new GxpProgram(FetchGxpWithCode(UsseEncoding.Encode(KillPattern)), 0x82000400), Hints(interlock: true));

        Assert.True(gen.InterlockColor);
        Assert.Contains("discard;", gen.Glsl);
        Assert.False(gen.InterlockEarlyTests);
        Assert.DoesNotContain("early_fragment_tests", gen.Glsl);
    }

    /// <summary>A program that writes its depth (DEPTHF: gl_FragDepth) keeps the late tests: the test must see the
    /// depth the program computes.</summary>
    [Fact]
    public void AProgramThatWritesItsDepthKeepsTheLateTests()
    {
        const string DepthfPattern = "11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj";
        GeneratedShader gen = ShaderGenerator.Generate(new GxpProgram(FetchGxpWithCode(UsseEncoding.Encode(DepthfPattern)), 0x82000500), Hints(interlock: true));

        Assert.True(gen.InterlockColor);
        Assert.True(gen.WritesDepth);
        Assert.Contains("gl_FragDepth = ", gen.Glsl);
        Assert.False(gen.InterlockEarlyTests);
        Assert.DoesNotContain("early_fragment_tests", gen.Glsl);
    }

    /// <summary>The programmable-blending program with one instruction, <paramref name="instruction"/>, in its primary
    /// program.</summary>
    private static byte[] FetchGxpWithCode(ulong instruction)
    {
        byte[] plain = RendererTextureTests.SamplingFragmentGxp(fragColor: true);
        byte[] d = new byte[plain.Length + 8];
        plain.CopyTo(d, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), (uint)d.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x3C), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x40), (uint)(plain.Length - 0x40));
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(plain.Length), (uint)instruction);
        BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(plain.Length + 4), (uint)(instruction >> 32));
        return d;
    }

    [Fact]
    public void WithoutTheHintNothingChanges()
    {
        GeneratedShader plain = ShaderGenerator.Generate(FetchProgram(), Hints(interlock: false));
        GeneratedShader input = ShaderGenerator.Generate(FetchProgram(), new ShaderHints(PlainTextures(), [], U8U8U8U8, FetchInputAttachment: true, FetchInputSingleSample: true));

        foreach (GeneratedShader gen in new[] { plain, input })
        {
            Assert.False(gen.InterlockColor);
            Assert.DoesNotContain("Interlock", gen.Glsl);
            Assert.DoesNotContain("early_fragment_tests", gen.Glsl);
            Assert.Contains("layout(location = 0) out vec4 out_color;", gen.Glsl);
        }
    }

    [Fact]
    public void TheHintHasItsOwnKeyAndRecipeBit()
    {
        ShaderHints plain = Hints(interlock: false);
        ShaderHints interlock = Hints(interlock: true);

        Assert.NotEqual(plain.Key(), interlock.Key());
        Assert.NotEqual(plain.CanonicalKey(), interlock.CanonicalKey());
        // the key of every other variant is unchanged: the hint only mixes its own constant in
        Assert.Equal(ShaderHints.Fnv.Mix(plain.Key(), ShaderHints.FetchInterlockKey), interlock.Key());
        var back = ShaderRecipe.Decode(new ShaderRecipe(7, interlock.Key(), false, interlock).Encode());
        Assert.NotNull(back);
        Assert.True(back!.Hints.FetchInterlock);
        Assert.Equal(interlock.Key(), back.HintKey);
        Assert.Equal(32, new ShaderRecipe(7, interlock.Key(), false, interlock).Encode()[^1]);
    }

    /// <summary>Surface gamma: the storage image is the UNORM view, so the loaded colour is decoded to linear and the
    /// stored one encoded (what an sRGB attachment does); multisampled scenes: the multisampled image, per sample. Each
    /// has its own key and recipe bit; the plain interlock key is unchanged.</summary>
    [Fact]
    public void TheSrgbAndPerSampleVariantsConvertAndAddressTheirImage()
    {
        ShaderHints interlock = Hints(interlock: true);
        ShaderHints srgb = interlock with { InterlockSrgb = true };
        ShaderHints samples = interlock with { InterlockSamples = true };

        string srgbGlsl = ShaderGenerator.Generate(FetchProgram(), srgb).Glsl;
        Assert.Contains("interlockSrgbToLinear(imageLoad(last_frag_img, ivec2(gl_FragCoord.xy)))", srgbGlsl);
        Assert.Contains("imageStore(last_frag_img, ivec2(gl_FragCoord.xy), interlockLinearToSrgb(out_color));", srgbGlsl);
        Assert.Contains("layout(pixel_interlock_ordered) in;", srgbGlsl);
        string samplesGlsl = ShaderGenerator.Generate(FetchProgram(), samples).Glsl;
        Assert.Contains("layout(sample_interlock_ordered) in;", samplesGlsl);
        Assert.Contains("rgba8) uniform coherent image2DMS last_frag_img;", samplesGlsl);
        Assert.Contains("imageLoad(last_frag_img, ivec2(gl_FragCoord.xy), gl_SampleID)", samplesGlsl);
        Assert.Contains("imageStore(last_frag_img, ivec2(gl_FragCoord.xy), gl_SampleID, out_color);", samplesGlsl);
        Assert.DoesNotContain("interlockSrgbToLinear", ShaderGenerator.Generate(FetchProgram(), interlock).Glsl);

        Assert.Equal(ShaderHints.Fnv.Mix(interlock.Key(), ShaderHints.InterlockSrgbKey), srgb.Key());
        Assert.Equal(ShaderHints.Fnv.Mix(interlock.Key(), ShaderHints.InterlockSamplesKey), samples.Key());
        Assert.Equal(32 | 64, new ShaderRecipe(7, srgb.Key(), false, srgb).Encode()[^1]);
        Assert.Equal(32 | 128, new ShaderRecipe(7, samples.Key(), false, samples).Encode()[^1]);
        ShaderHints both = samples with { InterlockSrgb = true };
        ShaderRecipe? back = ShaderRecipe.Decode(new ShaderRecipe(7, both.Key(), false, both).Encode());
        Assert.True(back!.Hints.InterlockSrgb && back.Hints.InterlockSamples);
    }

    /// <summary>The storage format follows the surface: RGBA8, F16F16F16F16 as floats or as its 16-bit halves.</summary>
    [Theory]
    [InlineData(0x00000000u, false, "rgba8")]
    [InlineData(0x01000000u, false, "rgba16f")]
    [InlineData(0x01000000u, true, "rgba16ui")]
    public void TheStorageImageFormatFollowsTheSurface(uint colorFormat, bool rawHalves, string format)
    {
        Assert.Equal(format, ShaderGenerator.InterlockStorageFormat(colorFormat, rawHalves));
    }

    [ShadercFact]
    public void ThePerSampleVariantCompilesToSampleInterlockSpirv()
    {
        List<(uint Op, uint First)> ops = CompileOps(Hints(interlock: true) with { InterlockSamples = true });
        Assert.Contains((OpCapability, CapabilitySampleInterlock), ops);
        Assert.Contains((OpCapability, CapabilityStorageImageMultisample), ops);
        Assert.Contains((OpExecutionMode, ModeSampleInterlockOrdered), ops);
        Assert.DoesNotContain((OpExecutionMode, ModePixelInterlockOrdered), ops);
    }

    private static List<(uint Op, uint First)> CompileOps(ShaderHints hints)
    {
        using var compiler = new ShaderCompiler(null);
        byte[]? spirv = compiler.Compile(ShaderGenerator.Generate(FetchProgram(), hints).Glsl, false, out string? error);
        Assert.Null(error);
        Assert.NotNull(spirv);
        var ops = new List<(uint Op, uint First)>();
        for (int i = 20; i + 4 <= spirv!.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i));
            uint count = word >> 16;
            Assert.True(count > 0, "malformed SPIR-V");
            uint first = i + 8 <= spirv.Length ? BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i + 4)) : 0;
            uint second = i + 12 <= spirv.Length ? BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i + 8)) : 0;
            ops.Add((word & 0xFFFF, (word & 0xFFFF) == OpExecutionMode ? second : first));
            i += (int)count * 4;
        }

        return ops;
    }

    [ShadercFact]
    public void TheVariantCompilesToPixelInterlockSpirv()
    {
        using var compiler = new ShaderCompiler(null);
        byte[]? spirv = compiler.Compile(ShaderGenerator.Generate(FetchProgram(), Hints(interlock: true)).Glsl, false, out string? error);

        Assert.Null(error);
        Assert.NotNull(spirv);
        var ops = new List<(uint Op, uint First)>();
        for (int i = 20; i + 4 <= spirv!.Length;)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i));
            uint count = word >> 16;
            Assert.True(count > 0, "malformed SPIR-V");
            uint first = i + 8 <= spirv.Length ? BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i + 4)) : 0;
            uint second = i + 12 <= spirv.Length ? BinaryPrimitives.ReadUInt32LittleEndian(spirv.AsSpan(i + 8)) : 0;
            ops.Add((word & 0xFFFF, (word & 0xFFFF) == OpExecutionMode ? second : first));
            i += (int)count * 4;
        }

        Assert.Contains((OpCapability, CapabilityPixelInterlock), ops);
        Assert.Contains((OpExecutionMode, ModePixelInterlockOrdered), ops);
        Assert.Single(ops, o => o.Op == OpBeginInterlock);
        Assert.Single(ops, o => o.Op == OpEndInterlock);
        int begin = ops.FindIndex(o => o.Op == OpBeginInterlock);
        int end = ops.FindIndex(o => o.Op == OpEndInterlock);
        int read = ops.FindIndex(o => o.Op == OpImageRead);
        int write = ops.FindLastIndex(o => o.Op == OpImageWrite);
        Assert.True(begin < read && read < write && write < end, "image read and write inside the critical section");
    }
}
