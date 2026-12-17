using System.Diagnostics;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>What the log and the F8 report say about the shaderc library (<see cref="ShadercUse"/>), and when a renderer
/// start warms it up.</summary>
public sealed class ShadercUseTests
{
    private const string Time = @"\d\d:\d\d:\d\d\.\d{3}";

    [Fact]
    public void ItSaysThatNothingLoadedIt()
    {
        Assert.Equal("shaderc library: not loaded", new ShadercUse().Describe());
    }

    [ShadercFact]
    public void ItSaysWhoLoadedItAndTheFirstShader()
    {
        ShadercUse use = new();
        use.Load("the warm-up", ShadercLoader.Load);
        Assert.Matches($"^shaderc library: loaded at {Time} by the warm-up; first shader that needed it: none$", use.Describe());
        use.CountShader("shader 00000000000000AB (texture read)", Stopwatch.Frequency / 10);
        use.Load("another", ShadercLoader.Load);
        use.CountShader("shader 00000000000000CD (loop)", 1);
        Assert.Matches($"^shaderc library: loaded at {Time} by the warm-up; first shader that needed it: shader 00000000000000AB \\(texture read\\) at {Time} on thread \".*\", 100\\.0 ms$", use.Describe());
    }

    [Fact]
    public void ItSaysWhyItCouldNotBeLoaded()
    {
        ShadercUse use = new();
        Assert.Throws<FileNotFoundException>(() => use.Load("shader 01 (loop)", () => throw new FileNotFoundException("missing")));
        Assert.Matches($"^shaderc library: could not be loaded: missing \\(needed at {Time} by shader 01 \\(loop\\)\\)$", use.Describe());
    }

    /// <summary>The default path keeps its warm-up; with the shaders written as SPIR-V nothing is loaded ahead.</summary>
    [Fact]
    public void OnlyTheGlslPathWarmsUpAtStart()
    {
        Assert.True(ShaderCompiler.WarmsAtStart(spirvDirect: false));
        Assert.False(ShaderCompiler.WarmsAtStart(spirvDirect: true));
    }
}
