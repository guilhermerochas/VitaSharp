using VitaSharp.Core.Gxm.Shader;
using Xunit;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Persona 4 Golden"): in the Velvet Room the car's walls
/// are drawn with depth write, then the clouds outside the windows with depth LESS through a fragment program that
/// reads the surface colour. On the Vita the hidden-surface removal tests every fragment before its program runs, so
/// the clouds show only through the windows; on the pixel-interlock path the depth test ran after the shader's colour
/// store and the clouds covered the walls (f12e7d571: the tests run early). The scene is the renderer's own
/// (<see cref="RendererInterlockDepthTests"/>), run here so the scenario stage keeps it; its neighbours in
/// <see cref="FetchInterlockTests"/> (a program that discards or writes its depth keeps the late tests) run with the
/// suite.
/// </summary>
[Collection("guest")]
public sealed class InterlockEarlyDepthTestsTests(GuestMemoryFixture fixture)
{
    /// <summary>The clouds' program on the interlock path (no discard, no depth write) declares
    /// <c>early_fragment_tests</c> before <c>main</c>: the depth test runs before the colour store. Checked on the GLSL,
    /// so it runs on every machine, also where the device has no pixel interlock. The same scene in pixels on the
    /// interlock path is <see cref="RendererInterlockDepthTests.BlendedCloudsBehindBothWallsShowOnlyThroughTheWindow"/>,
    /// which runs where the device has it.</summary>
    [Fact]
    public void PersonaFourGoldensCloudProgramTestsDepthBeforeItStoresTheColour()
    {
        uint[] textureFormats = new uint[16];
        Array.Fill(textureFormats, 0x0C000000u);
        var program = new GxpProgram(RendererTextureTests.SamplingFragmentGxp(fragColor: true), 0x82000300);
        var hints = new ShaderHints(textureFormats, [], 0x00000000, FetchInterlock: true);

        string glsl = ShaderGenerator.Generate(program, hints).Glsl;

        Assert.Contains("layout(pixel_interlock_ordered) in;", glsl);
        int early = glsl.IndexOf("layout(early_fragment_tests) in;", StringComparison.Ordinal);
        int main = glsl.IndexOf("void main() {", StringComparison.Ordinal);
        Assert.True(early > 0 && early < main, "the interlock program stores its colour before the depth test (no early_fragment_tests)");
    }

    /// <summary>The other programmable-blending paths give the same picture as the plain draw.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-TileBased")]
    [InlineData("+TileBased")]
    [InlineData("-RasterizationOrderColor")]
    public void PersonaFourGoldensCloudsMatchThePlainDrawOnEveryPath(string? gpuQuirks)
    {
        new RendererInterlockDepthTests(fixture).BlendedCloudsBehindTheWallsMatchThePlainDrawOnEveryPath(gpuQuirks);
    }
}
