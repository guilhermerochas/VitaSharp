using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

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

    private static GxpProgram FetchProgram() => new(RendererTextureTests.SamplingFragmentGxp(fragColor: true), 0x82000300);

    private static ShaderHints Hints(bool interlock) => new(PlainTextures(), [], U8U8U8U8, FetchInterlock: interlock);

    private static PixelModule Module(ShaderHints hints) => PixelModule.Of(FetchProgram(), hints);

    private static uint[] PlainTextures()
    {
        uint[] formats = new uint[16];
        Array.Fill(formats, 0x0C000000u);
        return formats;
    }

    [Fact]
    public void TheColourIsLoadedAndStoredInsideTheCriticalSection()
    {
        PixelModule module = Module(Hints(interlock: true));

        Assert.True(module.Shader.InterlockColor);
        Assert.True(module.Shader.UsesFragColor);
        Assert.Contains(PixelModule.InterlockExtension, module.Extensions);
        Assert.True(module.HasMode(PixelModule.PixelInterlockOrdered));
        // no copy and no input attachment: the storage image is the only read of the colour
        Assert.Equal([$"set3.b{ShaderGenerator.InterlockColorBinding}: coherent float 2D, rgba8"], module.Images);
        // no colour attachment output: the storage image is the only write of the colour
        Assert.Empty(module.Outputs);
        AssertCriticalSection(module);
    }

    /// <summary>The critical section is the whole program: nothing is loaded before it, the pixel is read, the colour
    /// is computed and stored to the image, in this order, and the program ends with it.</summary>
    private static void AssertCriticalSection(PixelModule module)
    {
        SpirvReader reader = module.Reader;
        SpirvInstruction begin = Assert.Single(reader.Find(SpirvOp.BeginInvocationInterlock)), end = Assert.Single(reader.Find(SpirvOp.EndInvocationInterlock));
        SpirvInstruction read = Assert.Single(reader.Find(SpirvOp.ImageRead)), write = Assert.Single(reader.Find(SpirvOp.ImageWrite));
        SpirvInstruction colour = reader.StoresTo("private0").Last();
        Assert.All(reader.Find(SpirvOp.Load), load => Assert.True(reader.RunsBefore(begin, load), "the critical section starts the program"));
        Assert.True(reader.InsideInterlock(read) && reader.InsideInterlock(colour) && reader.InsideInterlock(write), "outside the critical section");
        Assert.True(reader.RunsBefore(read, colour) && reader.RunsBefore(colour, write) && reader.RunsBefore(write, end), "read, colour, store, end");
        Assert.Equal($"ImageRead(set3.b6, {PixelModule.Here}{(module.HasMode(PixelModule.SampleInterlockOrdered) ? ", 64, SampleId" : "")})", reader.Describe(read.Result));
        Assert.Equal(SpirvOp.Return, reader.Instructions[end.Position + 1].Op);
    }

    /// <summary>The colour store is a side effect: without early fragment tests Vulkan tests depth/stencil after the
    /// shader and a fragment that fails them has already stored its colour (Persona 4 Golden's Velvet Room clouds over
    /// the car's walls). A program that neither discards nor writes its depth gets <c>early_fragment_tests</c>, as the
    /// Vita tests every fragment before its program runs (RendererInterlockDepthTests: the pixels).</summary>
    [Fact]
    public void TheDepthAndStencilTestsRunBeforeTheColourStore()
    {
        PixelModule module = Module(Hints(interlock: true));

        Assert.True(module.Shader.InterlockEarlyTests);
        Assert.True(module.HasMode(PixelModule.EarlyFragmentTests));
    }

    /// <summary>A program that kills fragments keeps the late tests: an early depth write would land for the fragments
    /// it kills.</summary>
    [Fact]
    public void AProgramThatDiscardsKeepsTheLateTests()
    {
        const string KillPattern = "11111001--11000000000pp0000001101111----------------------------";
        var module = PixelModule.Of(new GxpProgram(FetchGxpWithCode(UsseEncoding.Encode(KillPattern)), 0x82000400), Hints(interlock: true));

        Assert.True(module.Shader.InterlockColor);
        Assert.NotEmpty(module.Reader.Find(SpirvOp.Kill));
        Assert.False(module.Shader.InterlockEarlyTests);
        Assert.False(module.HasMode(PixelModule.EarlyFragmentTests));
    }

    /// <summary>A program that writes its depth (DEPTHF: gl_FragDepth) keeps the late tests: the test must see the
    /// depth the program computes.</summary>
    [Fact]
    public void AProgramThatWritesItsDepthKeepsTheLateTests()
    {
        const string DepthfPattern = "11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj";
        var module = PixelModule.Of(new GxpProgram(FetchGxpWithCode(UsseEncoding.Encode(DepthfPattern)), 0x82000500), Hints(interlock: true));

        Assert.True(module.Shader.InterlockColor);
        Assert.True(module.Shader.WritesDepth);
        Assert.NotEmpty(module.Reader.StoresTo("FragDepth"));
        Assert.False(module.Shader.InterlockEarlyTests);
        Assert.False(module.HasMode(PixelModule.EarlyFragmentTests));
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
        PixelModule plain = Module(Hints(interlock: false));
        PixelModule input = Module(new ShaderHints(PlainTextures(), [], U8U8U8U8, FetchInputAttachment: true, FetchInputSingleSample: true));

        foreach (PixelModule module in new[] { plain, input })
        {
            Assert.False(module.Shader.InterlockColor);
            Assert.Empty(module.Extensions);
            Assert.False(module.HasMode(PixelModule.PixelInterlockOrdered) || module.HasMode(PixelModule.SampleInterlockOrdered));
            Assert.False(module.HasCapability(PixelModule.FragmentShaderPixelInterlock) || module.HasCapability(PixelModule.FragmentShaderSampleInterlock));
            Assert.Empty(module.Reader.Find(SpirvOp.BeginInvocationInterlock));
            Assert.Empty(module.Reader.Find(SpirvOp.EndInvocationInterlock));
            Assert.Empty(module.Reader.Find(SpirvOp.ImageWrite));
            Assert.False(module.HasMode(PixelModule.EarlyFragmentTests));
            Assert.Equal(["float4 out0"], module.Outputs);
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

        // the curves: decoded when read, encoded when stored, the alpha as it is
        PixelModule srgbModule = Module(srgb);
        string decoded = srgbModule.Fetched("o[0].x"), encoded = srgbModule.PixelWrite;
        string red = $"ImageRead(set3.b6, {PixelModule.Here}).x";
        Assert.Contains($"Pow(FDiv(FAdd({red}, 0.055), 1.055), 2.4)", decoded, StringComparison.Ordinal);
        Assert.Contains($"FDiv({red}, 12.92)", decoded, StringComparison.Ordinal);
        Assert.StartsWith($"set3.b6, {PixelModule.Here}, float4(", encoded, StringComparison.Ordinal);
        Assert.Contains("Pow(FClamp(private0.x, 0, 1), 0.41666666)", encoded, StringComparison.Ordinal);
        Assert.EndsWith(", private0.w)", encoded, StringComparison.Ordinal);
        Assert.True(srgbModule.HasMode(PixelModule.PixelInterlockOrdered));
        AssertCriticalSection(srgbModule);
        PixelModule samplesModule = Module(samples);
        Assert.True(samplesModule.HasMode(PixelModule.SampleInterlockOrdered));
        Assert.Equal(["set3.b6: coherent float 2D of samples, rgba8"], samplesModule.Images);
        AssertCriticalSection(samplesModule);
        Assert.Equal($"set3.b6, {PixelModule.Here}, private0, 64, SampleId", samplesModule.PixelWrite);
        // the neighbour: without gamma the pixel is read and stored without the curves
        PixelModule plainModule = Module(interlock);
        Assert.False(plainModule.Uses(GlslStd450.Pow));
        Assert.Equal($"set3.b6, {PixelModule.Here}, private0", plainModule.PixelWrite);

        Assert.Equal(ShaderHints.Fnv.Mix(interlock.Key(), ShaderHints.InterlockSrgbKey), srgb.Key());
        Assert.Equal(ShaderHints.Fnv.Mix(interlock.Key(), ShaderHints.InterlockSamplesKey), samples.Key());
        Assert.Equal(32 | 64, new ShaderRecipe(7, srgb.Key(), false, srgb).Encode()[^1]);
        Assert.Equal(32 | 128, new ShaderRecipe(7, samples.Key(), false, samples).Encode()[^1]);
        ShaderHints both = samples with { InterlockSrgb = true };
        var back = ShaderRecipe.Decode(new ShaderRecipe(7, both.Key(), false, both).Encode());
        Assert.True(back!.Hints.InterlockSrgb && back.Hints.InterlockSamples);
    }

    /// <summary>The storage format follows the surface: RGBA8, F16F16F16F16 as floats or as its 16-bit halves.</summary>
    [Theory]
    [InlineData(0x00000000u, false, PixelImageFormat.Rgba8)]
    [InlineData(0x01000000u, false, PixelImageFormat.Rgba16Float)]
    [InlineData(0x01000000u, true, PixelImageFormat.Rgba16Uint)]
    public void TheStorageImageFormatFollowsTheSurface(uint colorFormat, bool rawHalves, PixelImageFormat format)
    {
        Assert.Equal(format, ShaderGenerator.InterlockImageFormat(colorFormat, rawHalves));
    }

    [Fact]
    public void ThePerSampleVariantCompilesToSampleInterlockSpirv()
    {
        PixelModule module = Module(Hints(interlock: true) with { InterlockSamples = true });

        Assert.True(module.HasCapability(PixelModule.FragmentShaderSampleInterlock));
        Assert.True(module.HasCapability(PixelModule.StorageImageMultisample));
        Assert.True(module.HasMode(PixelModule.SampleInterlockOrdered));
        Assert.False(module.HasMode(PixelModule.PixelInterlockOrdered));
        SpirvDirectParityTests.AssertValidModule(module.Shader);
    }

    [Fact]
    public void TheVariantCompilesToPixelInterlockSpirv()
    {
        PixelModule module = Module(Hints(interlock: true));

        Assert.True(module.HasCapability(PixelModule.FragmentShaderPixelInterlock));
        Assert.True(module.HasMode(PixelModule.PixelInterlockOrdered));
        AssertCriticalSection(module);
        SpirvDirectParityTests.AssertValidModule(module.Shader);
    }
}
