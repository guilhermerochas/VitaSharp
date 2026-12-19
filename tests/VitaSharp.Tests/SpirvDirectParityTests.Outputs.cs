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
        var colours = new HashSet<string>(StringComparer.Ordinal);
        foreach ((ParamType type, byte components) in new[] { (ParamType.U32, (byte)1), (ParamType.U32, (byte)2), (ParamType.F32, (byte)4), (ParamType.F16, (byte)4) })
        {
            foreach (uint format in s_colourFormats)
            {
                foreach (bool floatBits in new[] { false, true })
                {
                    GeneratedShader shader = Direct(OutputGxp(type, components), new ShaderHints([], [], format, FloatBitsOutput: floatBits), s_options);
                    AssertValid(shader, $"{type} x{components} format {format:X8} float bits {floatBits}");
                    var module = PixelModule.Of(shader);
                    colours.UnionWith(shader.RawColorBits != 0 ? [module.Colour] : module.Reader.ValuesOf("out0"));
                }
            }
        }

        // the raw words of one or two registers (this program's output is pa0) in fields of 32, 16 and 8 bits
        foreach (int bits in new[] { 32, 16 })
        {
            string[] raw = [.. new[] { 1, 2 }.Select(words => PixelModule.RawWords(words, bits).Replace("o[0]", "pa[0]", StringComparison.Ordinal))];
            Assert.True(raw.Any(colours.Contains), $"no raw words of {bits} bits in\n{string.Join('\n', colours)}");
        }

        const string Word = "Bitcast<uint>(pa[0].x)";
        string[] expected =
        [
            $"uint4(BitwiseAnd({Word}, 255u), BitwiseAnd(ShiftRightLogical({Word}, 8), 255u), BitwiseAnd(ShiftRightLogical({Word}, 16), 255u), ShiftRightLogical({Word}, 24))",
            "float4(pa[0].y, pa[0].y, pa[0].y, pa[0].w)", // the green of a one-component surface
            "float4(FMax(pa[0].x, 0), FMax(pa[0].y, 0), FMax(pa[0].z, 0), pa[0].w)", // no negative colour
        ];
        Assert.All(expected, value => Assert.Contains(value, colours));
        Assert.Contains(colours, value => value.StartsWith("Bitcast<uint4>(", StringComparison.Ordinal));
        Assert.Contains(colours, value => value is "float4(pa[0].w, pa[0].w, pa[0].w, pa[0].w)" or "float4(pa[0].w)"); // the alpha of a one-component surface
    }

    [Fact]
    public void TheFacingRegisterIsWrittenAsValidSpirv()
    {
        // MAD with the special register G16 (the facing) as a source (GlobalRegisterPixelTests)
        GeneratedShader shader = Direct(RendererMemoryStoreTests.BufferProgramGxp([(0xD08380049F834857 & ~0x7Ful) | 0x40 | 16], nativeColour: false), new ShaderHints([], [], 0, false, 0), s_options);
        AssertValid(shader);
        string[] lines = Reader(shader).Lines();
        string facing = $"Select(LogicalAnd(FrontFacing, FOrdGreaterThan(rinfo[{(int)RenderInfoField.FaceCull}], 0.5)), 1u, 0u)";
        Assert.True(lines.Any(line => line.Contains(facing, StringComparison.Ordinal)), string.Join('\n', lines));
    }
}
