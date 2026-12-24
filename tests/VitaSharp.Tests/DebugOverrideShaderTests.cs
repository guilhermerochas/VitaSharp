using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The debug pictures of the generated shaders (VITASHARP_DEBUG_TEX0 and VITASHARP_DEBUG_NAN=draws): the translator writes
/// the changed module itself. They are read once per process, so each runs <c>shadertest</c> as a child process.
/// </summary>
[Collection("guest")]
public sealed class DebugOverrideShaderTests(GuestMemoryFixture fx)
{
    private static readonly ShaderHints s_neutral = new(Enumerable.Repeat(0x0C000000u, 16).ToArray(), [], 0);

    [Theory]
    [InlineData("VITASHARP_DEBUG_TEX0", "1")]
    [InlineData("VITASHARP_DEBUG_TEX0", "uv")]
    [InlineData("VITASHARP_DEBUG_TEX0", "alpha")]
    [InlineData("VITASHARP_DEBUG_TEX0", "lod")]
    [InlineData("VITASHARP_DEBUG_TEX0", "hash")]
    [InlineData("VITASHARP_DEBUG_TEX0", "id")]
    [InlineData("VITASHARP_DEBUG_NAN", "draws")]
    public void TheTranslatorWritesTheDebugModule(string name, string value)
    {
        // the first texture is unit 0 (the GLSL's ftex0): the read of texture coordinate 0 through it
        (byte[] plain, byte[] changed) = DebugModule(RendererTextureTests.SamplingFragmentGxp(unit: 0), name, value);
        Assert.False(plain.AsSpan().SequenceEqual(changed), $"{name}={value} changed nothing");
    }

    /// <summary>VITASHARP_DEBUG_TEX0 shows texture unit 0: a program that reads only unit 3 keeps its own colour, as the GLSL path
    /// did (it replaced the colour only where the text read ftex0 at v_TexCoord0).</summary>
    [Theory]
    [InlineData("1")]
    [InlineData("uv")]
    [InlineData("alpha")]
    [InlineData("lod")]
    public void TheFirstTexturePictureLeavesAProgramWithoutUnitZero(string value)
    {
        (byte[] plain, byte[] changed) = DebugModule(RendererTextureTests.SamplingFragmentGxp(unit: 3), "VITASHARP_DEBUG_TEX0", value);
        Assert.True(plain.AsSpan().SequenceEqual(changed), $"VITASHARP_DEBUG_TEX0={value} changed a program that reads unit 3 only");
    }

    /// <summary>The module of <paramref name="gxp"/> without debug switches and the one <c>shadertest</c> writes with
    /// <paramref name="name"/>=<paramref name="value"/>.</summary>
    private (byte[] Plain, byte[] Changed) DebugModule(byte[] gxp, string name, string value)
    {
        using var h = new HleHarness(fx, "debugshader");
        string programs = Path.Combine(h.Root, "programs");
        Directory.CreateDirectory(programs);
        var program = new GxpProgram(gxp, 0x81000000);
        File.WriteAllBytes(Path.Combine(programs, "a.gxp"), program.Data);
        byte[] plain = ShaderGenerator.Generate(program, s_neutral, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true).Spirv!;

        DesktopProcess.Result run = DesktopProcess.Run(h.Root, ["shadertest", programs, "--dump"], env: new Dictionary<string, string> { [name] = value });

        Assert.True(run.ExitCode == 0, run.Output);
        Assert.Contains("GXP programs: 1, compiled 1, failed 0", run.Output, StringComparison.Ordinal);
        Assert.Contains("modules: 1 by the translator, 0 not translated", run.Output, StringComparison.Ordinal);
        byte[] changed = File.ReadAllBytes(Path.Combine(h.Root, "shadertest", $"{program.Hash:x16}.frag.spv"));
        _ = SpirvReader.Read(changed); // a whole module, not a cut one
        return (plain, changed);
    }

    /// <summary>A switch of the GLSL path is accepted and the log says it does nothing; values that asked for nothing say nothing.</summary>
    [Fact]
    public void ARetiredSwitchIsAcceptedWithANote()
    {
        Assert.Empty(RetiredShaderSwitches.Notes(_ => null));
        var defaults = new Dictionary<string, string> { [EnvVars.ShaderSpirvDirect] = "1", [EnvVars.ShadercWarm] = "1", [EnvVars.ShaderUniformLoop] = "0", [EnvVars.ShadercOpt] = "zero" };
        Assert.Empty(RetiredShaderSwitches.Notes(defaults.GetValueOrDefault));
        var set = new Dictionary<string, string>
        {
            [EnvVars.DebugFs] = "01:vec4(1.0)",
            [EnvVars.ShaderUniformLoop] = "1",
            [EnvVars.ShaderSpirvDirect] = "0",
            [EnvVars.ShaderFp16] = "half",
            [EnvVars.ShadercWarm] = "off",
            [EnvVars.ShadercOpt] = "perf",
        };
        IReadOnlyList<string> notes = RetiredShaderSwitches.Notes(set.GetValueOrDefault);
        Assert.Equal(set.Keys, notes.Select(note => note[..note.IndexOf('=', StringComparison.Ordinal)]));
        Assert.All(notes, note => Assert.Contains("has no effect", note, StringComparison.Ordinal));
    }
}
