using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The shader generator options are per renderer: a renderer picks them for its device (far plane, per-sample fetch,
/// memory stores...) and translates its shaders with them, leaving the process defaults alone, so a renderer made
/// with another device profile changes nothing for the shader tests that run beside it or after it (they used to see
/// the phone's far plane and fail now and then: ShaderGeneratorVersionTests, MaliDeviceTests, IndexRegisterTests). The
/// one value a renderer publishes is the uniform layout the GXM HLE packs (split slots), put back when it is disposed.
/// </summary>
[Collection("guest")]
public sealed class ShaderGeneratorDeviceOptionsTests
{
    private static readonly ShaderHints s_hints = new([], [], 0x00000000, false, 0);

    [SoftwareVulkanTheory]
    [InlineData("mali")]
    [InlineData("adreno")]
    [InlineData(null)]
    public void ADisposedRendererPutsTheGeneratorOptionsBack(string? gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ShaderGenerator.DeviceOptions before = ShaderGenerator.CaptureDeviceOptions();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuProfile = gpuProfile });
        renderer.Dispose();
        Assert.Equal(before, ShaderGenerator.CaptureDeviceOptions());
    }

    /// <summary>While a phone-profile renderer lives, the process defaults keep every translation option (only the
    /// uniform layout may follow the renderer): the generations of other code see the desktop options.</summary>
    [SoftwareVulkanTheory]
    [InlineData("mali")]
    [InlineData("adreno")]
    public void ALivingRendererLeavesTheProcessOptionsAlone(string gpuProfile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        ShaderGenerator.DeviceOptions before = ShaderGenerator.CaptureDeviceOptions();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuProfile = gpuProfile });
        try
        {
            Assert.Equal(before.LowerDynamicIndexing, ShaderGenerator.LowerDynamicIndexing);
            Assert.Equal(before.FarPlane, ShaderGenerator.FarPlane);
            Assert.Equal(before.PerSampleFramebufferFetch, ShaderGenerator.PerSampleFramebufferFetch);
            Assert.Equal(before.VertexStores, ShaderGenerator.VertexStores);
            Assert.Equal(before.FragmentStores, ShaderGenerator.FragmentStores);
            Assert.Equal(before.RelaxHalfPrecision, ShaderGenerator.RelaxHalfPrecision);
            Assert.Equal(before.UncheckedUniformLoads, ShaderGenerator.UncheckedUniformLoads);
            Assert.Equal(before.VectorLoads, ShaderGenerator.VectorLoads);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>The renderer keeps the options of its profile for its own shaders.</summary>
    [SoftwareVulkanFact]
    public void TheRendererTranslatesWithTheOptionsOfItsProfile()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuProfile = "adreno" });
        try
        {
            Assert.True(renderer.GeneratorOptions.LowerDynamicIndexing);
            Assert.False(ShaderGenerator.LowerDynamicIndexing);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>A generation with options reads them for the whole translation (the module and the option word it is cached
    /// by), and the process defaults read the same before and after.</summary>
    [Fact]
    public void AGenerationWithOptionsReadsThemAndChangesNothingProcessWide()
    {
        ShaderGenerator.DeviceOptions defaults = ShaderGenerator.CaptureDeviceOptions();
        ShaderGenerator.DeviceOptions discard = defaults with { FarPlane = ShaderGenerator.FarPlaneClip.Discard };
        GeneratedShader scoped = ShaderGenerator.Generate(MaliDeviceTests.Program(false), s_hints, discard, spirvDirect: true);
        Assert.Equal(["0", SpirvModules.FarDistance], SpirvModules.Read(scoped).ValuesOf("out14"));
        Assert.Equal((ulong)ShaderGenerator.FarPlaneClip.Discard << 2, scoped.OptionValues & ShaderOptions.FarPlane);
        Assert.Equal(defaults, ShaderGenerator.CaptureDeviceOptions());
        GeneratedShader plain = ShaderGenerator.Generate(MaliDeviceTests.Program(false), s_hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);
        Assert.DoesNotContain("out14", SpirvModules.Read(plain).Variables().Keys);
        Assert.Equal((ulong)defaults.FarPlane << 2, plain.OptionValues & ShaderOptions.FarPlane);
    }

    /// <summary>Two renderers' worth of generations on two threads at once, each with its own far plane: every shader
    /// gets the options of its own call (the options live per thread for the call, not per process).</summary>
    [Fact]
    public void ConcurrentGenerationsWithDifferentOptionsDoNotMix()
    {
        ShaderGenerator.DeviceOptions defaults = ShaderGenerator.CaptureDeviceOptions();
        ShaderGenerator.DeviceOptions discard = defaults with { FarPlane = ShaderGenerator.FarPlaneClip.Discard };
        ShaderGenerator.DeviceOptions clip = defaults with { FarPlane = ShaderGenerator.FarPlaneClip.ClipDistance };
        GxpProgram program = MaliDeviceTests.Program(false);
        using var start = new Barrier(2);
        int mixed = 0;

        void Run(ShaderGenerator.DeviceOptions options, bool expectDiscard)
        {
            start.SignalAndWait();
            for (int i = 0; i < 200; i++)
            {
                bool hasDiscard = SpirvModules.Read(program, s_hints, options).Variables().ContainsKey("out14");
                if (hasDiscard != expectDiscard)
                {
                    Interlocked.Increment(ref mixed);
                }
            }
        }

        var other = new Thread(() => Run(discard, true));
        other.Start();
        Run(clip, false);
        other.Join();
        Assert.Equal(0, mixed);
        Assert.Equal(defaults, ShaderGenerator.CaptureDeviceOptions());
    }
}
