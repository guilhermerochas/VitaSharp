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

    [Fact]
    public void WithoutTheHintNothingChanges()
    {
        GeneratedShader plain = ShaderGenerator.Generate(FetchProgram(), Hints(interlock: false));
        GeneratedShader input = ShaderGenerator.Generate(FetchProgram(), new ShaderHints(PlainTextures(), [], U8U8U8U8, FetchInputAttachment: true, FetchInputSingleSample: true));

        foreach (GeneratedShader gen in new[] { plain, input })
        {
            Assert.False(gen.InterlockColor);
            Assert.DoesNotContain("Interlock", gen.Glsl);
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
        ShaderRecipe? back = ShaderRecipe.Decode(new ShaderRecipe(7, interlock.Key(), false, interlock).Encode());
        Assert.NotNull(back);
        Assert.True(back!.Hints.FetchInterlock);
        Assert.Equal(interlock.Key(), back.HintKey);
        Assert.Equal(32, new ShaderRecipe(7, interlock.Key(), false, interlock).Encode()[^1]);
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
