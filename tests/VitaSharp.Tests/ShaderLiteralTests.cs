using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>Float literals of the USSE translator, as its module has them.</summary>
public class ShaderLiteralTests
{
    /// <summary>What a module stores in o0.x when the translator gives it the literal <paramref name="value"/>.</summary>
    private static string Written(float value)
    {
        var emitter = new SpirvEmitter();
        var translator = new UsseTranslator(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000), emitter);
        emitter.Assign(emitter.Word(Bank.Output, 0), translator.Literal(value));
        var sizes = new Dictionary<Bank, int> { [Bank.PrimAttr] = 1, [Bank.SecAttr] = 1, [Bank.Temp] = 1, [Bank.Output] = 1, [Bank.FpInternal] = 1 };
        byte[]? module = emitter.Build(vertex: false, sizes);
        Assert.True(module != null, emitter.Unsupported);
        return Assert.Single(SpirvReader.Read(module).ValuesOf("o[0].x"));
    }

    [Theory]
    // a U16x2 / U8x4 constant of all ones (LittleBigPlanet clears its U16 shadow map with 0xFFFFFFFF): a NaN as a float
    [InlineData(0xFFFFFFFFu)]
    [InlineData(0x7FC00000u)]
    [InlineData(0x7F800001u)]
    [InlineData(0xFFC0FFFFu)]
    public void NaNLiteralsKeepTheirBits(uint bits)
    {
        Assert.Equal($"Bitcast<float>({bits}u)", Written(BitConverter.UInt32BitsToSingle(bits)));
    }

    [Fact]
    public void OrdinaryLiterals()
    {
        Assert.Equal("1", Written(1f));
        Assert.Equal("-0.5", Written(-0.5f));
        Assert.Equal($"Bitcast<float>({0x7F800000u}u)", Written(float.PositiveInfinity));
        Assert.Equal($"Bitcast<float>({0x80000000u}u)", Written(-0f));
    }
}
