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
    private static ShaderHints Hints(uint userClipPlanes) =>
        new(new uint[16], [], 0, FragmentClip: ShaderGenerator.FragmentClipPlanes(userClipPlanes));

    private static GxpProgram Vertex(uint planes) => new(RendererRasterStateTests.ClipPlaneVertexGxp(planes), 0x81000000);

    private static GeneratedShader Generate(GxpProgram program, ShaderHints hints, ShaderGenerator.FarPlaneClip mode = ShaderGenerator.FarPlaneClip.Hardware) =>
        ShaderGenerator.Generate(program, hints, ShaderGenerator.CaptureDeviceOptions() with { FarPlane = mode }, spirvDirect: true);

    private static SpirvReader Module(GxpProgram program, ShaderHints hints, ShaderGenerator.FarPlaneClip mode = ShaderGenerator.FarPlaneClip.Hardware) =>
        SpirvModules.Read(Generate(program, hints, mode));

    /// <summary>Where either stage has clip distance <paramref name="index"/>: four to a location, 15 then 0.</summary>
    private static string Varying(string direction, int index) => $"{direction}{(index < 4 ? 15 : 0)}.{"xyzw"[index % 4]}";

    /// <summary>The condition of the fragment shader that cuts by <paramref name="count"/> planes.</summary>
    private static string Outside(int count) =>
        Enumerable.Range(0, count).Select(i => $"FOrdLessThan({Varying("in", i)}, 0)").Aggregate((first, second) => $"LogicalOr({first}, {second})");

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
            SpirvReader vertex = Module(Vertex(planes), Hints(planes)), fragment = Module(sampling, Hints(planes));
            Dictionary<string, string> outputs = vertex.Variables(), inputs = fragment.Variables();
            int count = System.Numerics.BitOperations.PopCount(planes);
            Assert.DoesNotContain("ClipDistance", outputs.Keys);
            for (int i = 0; i < 8; i++)
            {
                // a whole varying is written: no component of a declared one is left undefined
                string[] written = vertex.ValuesOf(Varying("out", i));
                Assert.Equal(i / 4 * 4 < count ? 1 : 0, written.Length);
                // a plane's distance is an output register of the program; a component without a plane cuts nothing
                Assert.All(written, value => Assert.True(i < count ? value.StartsWith("o[", StringComparison.Ordinal) : value == "0", $"planes {planes:X2}, distance {i}: {value}"));
            }

            // the fragment shader tests the distances the vertex shader passes, each once
            Assert.Equal(Outside(count), fragment.ConditionOf(Assert.Single(fragment.Discards())));
            string[] passed = [.. new[] { "15", "0" }.Where(location => outputs.ContainsKey("out" + location))];
            Assert.Equal((count + 3) / 4, passed.Length);
            Assert.All(passed, location => Assert.Equal(("float4", "float4"), (outputs["out" + location], inputs.GetValueOrDefault("in" + location))));
            Assert.Equal(passed, new[] { "15", "0" }.Where(location => inputs.ContainsKey("in" + location)));
            int[] locations = vertex.OutputLocations();
            Assert.Equal(locations.Length, locations.Distinct().Count());
            Assert.True(locations.Max() < 16, $"planes {planes:X2}: location {locations.Max()}");
            // written by component: the distances. 1 to 14 belong to the varyings of programs that have more than this one
            Assert.All(locations.Where(location => vertex.ValuesOf($"out{location}").Length == 4), location => Assert.True(location is 0 or 15, $"planes {planes:X2}: location {location}"));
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
        SpirvReader distances = Module(Vertex(planes), new ShaderHints(new uint[16], [], 0), ShaderGenerator.FarPlaneClip.ClipDistance);
        SpirvReader varyings = Module(Vertex(planes), Hints(planes));
        string[] expected = [.. Enumerable.Range(1, 7).SelectMany(index => distances.ValuesOf($"ClipDistance[{index}]")).Where(value => value != "1")];
        string[] passed = [.. Enumerable.Range(0, 8).SelectMany(index => varyings.ValuesOf(Varying("out", index))).Where(value => value != "0")];
        Assert.Equal(System.Numerics.BitOperations.PopCount(planes), expected.Length);
        Assert.Equal(expected, passed);
    }

    /// <summary>Programs without planes and devices with clip distances: the module and the key are the ones without the hint,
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
        SpirvReader fragment = Module(sampling, Hints(0), mode);
        Assert.Empty(fragment.Find(SpirvOp.Kill));
        Assert.DoesNotContain(fragment.Variables().Keys, name => name is "in0" or "in15");
        Assert.DoesNotContain(Module(Vertex(0), Hints(0), mode).Variables().Keys, name => name is "out0" or "out15");
        // the paired variant differs from it by the varying and the discard only
        List<string> left = fragment.Lines().ToList();
        string[] added = [.. Module(sampling, Hints(0x01), mode).Lines().Where(line => !left.Remove(line))];
        Assert.Equal(["Input float4 in15", $"if {Outside(1)}", "Kill"], added);
        Assert.Empty(left);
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
        SpirvReader plain = Module(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x82000000), Hints(0x0F));
        SpirvInstruction discard = Assert.Single(plain.Discards());
        SpirvInstruction[] reads = [.. plain.Instructions.Where(instruction => instruction.Op is >= SpirvOp.ImageSampleImplicitLod and <= SpirvOp.ImageGather)];
        Assert.NotEmpty(reads);
        Assert.All(reads, read => Assert.True(plain.RunsBefore(read, discard)));
        SpirvInstruction[] colours = [.. plain.StoresTo("out0")];
        Assert.NotEmpty(colours);
        Assert.All(colours, colour => Assert.True(plain.RunsBefore(discard, colour)));

        GeneratedShader interlock = Generate(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(fragColor: true), 0x82000100), Hints(0x0F) with { FetchInterlock = true });
        Assert.True(interlock.InterlockColor);
        Assert.False(interlock.InterlockEarlyTests);
        SpirvReader module = SpirvModules.Read(interlock);
        Assert.False(module.HasMode(SpirvModules.EarlyFragmentTests));
        Assert.True(module.RunsBefore(Assert.Single(module.Discards()), Assert.Single(module.Find(SpirvOp.ImageWrite))));
    }

    /// <summary>On the Vita a fragment outside the planes never runs: its program stores nothing to memory.</summary>
    [Fact]
    public void AClippedFragmentStoresNothing()
    {
        var storing = new GxpProgram(RendererMemoryStoreTests.StoringGxp(), 0x82000200);
        GeneratedShader plain = Generate(storing, Hints(0)), clipping = Generate(storing, Hints(0x01));
        Assert.True(plain.WritesMemory && clipping.WritesMemory);
        SpirvReader always = SpirvModules.Read(plain), inside = SpirvModules.Read(clipping);
        Assert.DoesNotContain("in15", always.Variables().Keys);
        // one store of each size: a 32-bit word, and two atomics for each of the 16- and 8-bit ones
        SpirvOp[] writes = [SpirvOp.Store, SpirvOp.AtomicAnd, SpirvOp.AtomicOr, SpirvOp.AtomicAnd, SpirvOp.AtomicOr];
        Assert.Equal(writes, always.MemoryWrites("set0.b3").Select(write => write.Op));
        SpirvInstruction[] kept = inside.MemoryWrites("set0.b3");
        Assert.Equal(writes, kept.Select(write => write.Op));
        SpirvInstruction[] checks = [.. inside.Find(SpirvOp.BranchConditional).Where(branch => inside.ConditionOf(branch) == $"LogicalNot({Outside(1)})")];
        Assert.Equal(3, checks.Length);
        Assert.All(kept, write => Assert.Single(checks, check => inside.RunsBefore(inside.Definition(check.Operands[1]), write)));
        Assert.False(clipping.TestsEarly);
        Assert.False(inside.HasMode(SpirvModules.EarlyFragmentTests));
        Assert.Equal(plain.TestsEarly, always.HasMode(SpirvModules.EarlyFragmentTests));
    }
}
