using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// The user clip planes on a device without shaderClipDistance (<see cref="ShaderHints.FragmentClip"/>): the vertex
/// shader passes the distances of the planes the program writes as varyings and the paired fragment shader discards
/// where one is negative. Ninja Gaiden Sigma 2 Plus cuts its health bar with them: on a Mali the bar's red part stayed
/// outside its frame. The pixels are in <see cref="RendererRasterStateTests"/>; here the shaders and their keys.
/// </summary>
[Collection("guest")]
public sealed class FragmentClipTests
{
    private const string Discard = "if (clippedFragment()) discard;";

    private static ShaderHints Hints(uint userClipPlanes) =>
        new(new uint[16], [], 0, FragmentClip: ShaderGenerator.FragmentClipPlanes(userClipPlanes));

    private static GxpProgram Vertex(uint planes) => new(RendererRasterStateTests.ClipPlaneVertexGxp(planes), 0x81000000);

    private static GeneratedShader Generate(GxpProgram program, ShaderHints hints, ShaderGenerator.FarPlaneClip mode = ShaderGenerator.FarPlaneClip.Hardware) =>
        ShaderGenerator.Generate(program, hints, ShaderGenerator.CaptureDeviceOptions() with { FarPlane = mode });

    [Theory]
    [InlineData(0x00u, 0x00u)]
    [InlineData(0x01u, 0x01u)]
    [InlineData(0x08u, 0x01u)] // a gap passes nothing: one plane, one distance
    [InlineData(0x05u, 0x03u)]
    [InlineData(0x06u, 0x03u)]
    [InlineData(0x0Fu, 0x0Fu)]
    [InlineData(0xFFu, 0xFFu)]
    [InlineData(0x1FF00u, 0x00u)] // the bits above the planes (point size, colours, fog) are not planes
    public void TheHintHasOneBitPerPlaneWithoutGaps(uint vertexOutputs1, uint expected)
    {
        Assert.Equal(expected, ShaderGenerator.FragmentClipPlanes(vertexOutputs1));
    }

    /// <summary>Every plane set: the vertex shader writes one component per plane it outputs, the fragment shader tests the
    /// same ones, the two declare the same varyings, every location is used once and below 16 (the vec4 every device has).</summary>
    [Fact]
    public void BothStagesAgreeOnTheVaryingsOfEveryPlaneSet()
    {
        var sampling = new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x82000000);
        for (uint planes = 1; planes <= 0xFF; planes++)
        {
            string vertex = Generate(Vertex(planes), Hints(planes)).Glsl, fragment = Generate(sampling, Hints(planes)).Glsl;
            int count = System.Numerics.BitOperations.PopCount(planes);
            Assert.DoesNotContain("gl_ClipDistance", vertex);
            for (int i = 0; i < 8; i++)
            {
                string component = $"v_ClipPlanes{i / 4}.{"xyzw"[i % 4]}";
                // a whole varying is written: no component of a declared one is left undefined
                Assert.Equal(i / 4 * 4 < count ? 1 : 0, Regex.Count(vertex, Regex.Escape(component) + " = "));
                Assert.Equal(i < count ? 1 : 0, Regex.Count(fragment, Regex.Escape(component) + " < 0.0"));
            }

            string[] passed = [.. Regex.Matches(vertex, @"layout\(location = \d+\) out (vec4 v_ClipPlanes\d);").Select(m => m.Value.Replace(" out ", " in "))];
            Assert.Equal((count + 3) / 4, passed.Length);
            Assert.All(passed, declaration => Assert.Contains(declaration, fragment));
            int[] locations = [.. Regex.Matches(vertex, @"layout\(location = (\d+)\) out").Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))];
            Assert.Equal(locations.Length, locations.Distinct().Count());
            Assert.True(locations.Max() < 16, $"planes {planes:X2}: location {locations.Max()}");
        }
    }

    /// <summary>The distances come from the registers the planes read on a device with clip distances, in the same order.</summary>
    [Theory]
    [InlineData(0x01u)]
    [InlineData(0x05u)]
    [InlineData(0x08u)]
    [InlineData(0x7Fu)]
    public void TheVaryingsCarryTheClipDistances(uint planes)
    {
        string distances = Generate(Vertex(planes), new ShaderHints(new uint[16], [], 0), ShaderGenerator.FarPlaneClip.ClipDistance).Glsl;
        string varyings = Generate(Vertex(planes), Hints(planes)).Glsl;
        string[] expected = [.. Regex.Matches(distances, @"gl_ClipDistance\[[1-7]\] = (.*);").Select(m => m.Groups[1].Value).Where(v => v != "1.0")];
        string[] passed = [.. Regex.Matches(varyings, @"v_ClipPlanes\d\.\w = (.*);").Select(m => m.Groups[1].Value).Where(v => v != "0.0")];
        Assert.NotEmpty(expected);
        Assert.Equal(expected, passed);
    }

    /// <summary>Programs without planes and devices with clip distances: the GLSL and the key are the ones without the hint,
    /// and no fragment shader discards (on a tile-based GPU a discard turns off the early depth/stencil tests).</summary>
    [Theory]
    [InlineData(ShaderGenerator.FarPlaneClip.ClipDistance)]
    [InlineData(ShaderGenerator.FarPlaneClip.Hardware)]
    public void WithoutPlanesNothingChanges(ShaderGenerator.FarPlaneClip mode)
    {
        var plain = new ShaderHints(new uint[16], [], 0);
        Assert.Equal(plain.Key(), Hints(0).Key());
        Assert.Equal(plain.CanonicalKey(), Hints(0).CanonicalKey());
        var sampling = new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x82000000);
        string fragment = Generate(sampling, Hints(0), mode).Glsl;
        Assert.DoesNotContain("discard", fragment);
        Assert.DoesNotContain("v_ClipPlanes", fragment);
        Assert.DoesNotContain("v_ClipPlanes", Generate(Vertex(0), Hints(0), mode).Glsl);
        // the paired variant differs from it by the varying and the discard only
        string clipping = Generate(sampling, Hints(0x01), mode).Glsl;
        string[] added = [.. clipping.Split('\n').Except(fragment.Split('\n')).Select(line => line.Trim())];
        Assert.Equal(["layout(location = 15) in vec4 v_ClipPlanes0;", "bool clippedFragment() { return v_ClipPlanes0.x < 0.0; }", Discard], added);
    }

    /// <summary>The variants have their own keys: a cache written before the planes cut without clip distances serves every
    /// other shader, and only the shaders of these draws are translated again.</summary>
    [Fact]
    public void EachNumberOfPlanesHasItsOwnKey()
    {
        ShaderHints[] hints = [.. new uint[] { 0x00, 0x01, 0x03, 0x07, 0xFF }.Select(Hints)];
        Assert.Equal(hints.Length, hints.Select(h => h.Key()).Distinct().Count());
        Assert.Equal(hints.Length, hints.Select(h => h.CanonicalKey()).Distinct().Count());
        Assert.Equal(Hints(0x05).Key(), Hints(0x06).Key());
    }

    /// <summary>The texture is read before the discard (its derivatives need the whole quad) and the colour leaves after it.</summary>
    [Fact]
    public void TheFragmentIsDroppedAfterTheProgramAndBeforeItsColour()
    {
        string plain = Generate(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x82000000), Hints(0x0F)).Glsl;
        int discard = plain.IndexOf(Discard, StringComparison.Ordinal);
        Assert.True(discard > plain.LastIndexOf("texture(", StringComparison.Ordinal) && discard < plain.IndexOf("out_color = ", StringComparison.Ordinal), plain);

        GeneratedShader interlock = Generate(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(fragColor: true), 0x82000100), Hints(0x0F) with { FetchInterlock = true });
        Assert.True(interlock.InterlockColor);
        Assert.False(interlock.InterlockEarlyTests);
        Assert.DoesNotContain("early_fragment_tests", interlock.Glsl);
        Assert.True(interlock.Glsl.IndexOf(Discard, StringComparison.Ordinal) < interlock.Glsl.IndexOf("imageStore(", StringComparison.Ordinal), interlock.Glsl);
    }

    /// <summary>On the Vita a fragment outside the planes never runs: its program stores nothing to memory.</summary>
    [Fact]
    public void AClippedFragmentStoresNothing()
    {
        var storing = new GxpProgram(RendererMemoryStoreTests.StoringGxp(), 0x82000200);
        GeneratedShader plain = Generate(storing, Hints(0)), clipping = Generate(storing, Hints(0x01));
        Assert.True(plain.WritesMemory && clipping.WritesMemory);
        Assert.DoesNotContain("clippedFragment", plain.Glsl);
        string[] stores = [.. clipping.Glsl.Split('\n').Where(line => line.StartsWith("void storeMemory", StringComparison.Ordinal))];
        Assert.Equal(3, stores.Length);
        Assert.All(stores, line => Assert.Contains("{ if (clippedFragment()) return; ", line));
        Assert.False(clipping.TestsEarly);
        Assert.DoesNotContain("early_fragment_tests", clipping.Glsl);
    }
}
