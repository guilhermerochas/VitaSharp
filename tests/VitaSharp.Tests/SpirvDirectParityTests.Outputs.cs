using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>The colour outputs other than a plain float colour and the facing register, written as SPIR-V.</summary>
public sealed partial class SpirvDirectParityTests
{
    // colour formats (base | swizzle): U8U8U8U8, F16F16F16F16, F16F16, F32F32, F32, U2F10F10F10, U8_A and F16_G keeping
    // their one component, a swizzled U8U8U8U8
    private static readonly uint[] s_colourFormats = [0x00000000, 0x01000000, 0x00800000, 0x11000000, 0x10800000, 0x41000000, 0x80900000, 0xF0100000, 0x00100000];

    /// <summary>The flow program whose output is <paramref name="components"/> registers of <paramref name="type"/>.</summary>
    private static byte[] OutputGxp(ParamType type, byte components)
    {
        byte[] gxp = FlowGxp([s_colourIsCoordinate, s_output]);
        gxp[0x100 + 10] = (byte)type;
        gxp[0x100 + 11] = components;
        return gxp;
    }

    [Fact]
    public void EveryColourOutputIsWrittenAsValidSpirv()
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach ((ParamType type, byte components) in new[] { (ParamType.U32, (byte)1), (ParamType.U32, (byte)2), (ParamType.F32, (byte)4), (ParamType.F16, (byte)4) })
        {
            foreach (uint format in s_colourFormats)
            {
                foreach (bool floatBits in new[] { false, true })
                {
                    GeneratedShader shader = Direct(OutputGxp(type, components), new ShaderHints([], [], format, FloatBitsOutput: floatBits), s_options);
                    AssertValid(shader, $"{type} x{components} format {format:X8} float bits {floatBits}");
                    texts.UnionWith(shader.Glsl.Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("out_", StringComparison.Ordinal)));
                }
            }
        }

        foreach (string line in new[] { "out_raw = raw_words;", "out_raw = uvec4(raw_words.x & 0xFFFFu, raw_words.x >> 16, raw_words.y & 0xFFFFu, raw_words.y >> 16);",
            "out_raw = uvec4(raw_words.x & 0xFFu, (raw_words.x >> 8) & 0xFFu, (raw_words.x >> 16) & 0xFFu, raw_words.x >> 24);", "out_raw = floatBitsToUint(out_color);",
            "out_color = vec4(out_color.aaa, out_color.a);", "out_color = vec4(out_color.ggg, out_color.a);", "out_color = vec4(max(out_color.rgb, vec3(0.0)), out_color.a);" })
        {
            Assert.Contains(line, texts);
        }
    }

    [Fact]
    public void TheFacingRegisterIsWrittenAsValidSpirv()
    {
        // MAD with the special register G16 (the facing) as a source (GlobalRegisterPixelTests)
        GeneratedShader shader = Direct(RendererMemoryStoreTests.BufferProgramGxp([(0xD08380049F834857 & ~0x7Ful) | 0x40 | 16], nativeColour: false), new ShaderHints([], [], 0, false, 0), s_options);
        Assert.True(shader.Glsl.Contains("((gl_FrontFacing && rinfo.face_cull > 0.5) ? 1u : 0u)", StringComparison.Ordinal), shader.Glsl[shader.Glsl.IndexOf("void main", StringComparison.Ordinal)..]);
        AssertValid(shader);
    }
}
