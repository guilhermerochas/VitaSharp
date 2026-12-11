using Microsoft.Win32;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The renderer workloads of <see cref="RendererTextureTests"/> and <see cref="RendererPathsTests"/> under the Khronos
/// validation layer with synchronization validation (VITASHARP_VK_VALIDATION=sync), on the software device through the
/// system loader: a validation error fails the test with the messages. Opt-in (Category Slow: the layer makes the
/// software device several times slower); skipped without the layer (the LunarG Vulkan SDK) or the loader.
/// </summary>
[Collection("guest")]
public sealed class RendererValidationTests(GuestMemoryFixture fx)
{
    private sealed class Collect : ILogSink
    {
        public readonly List<string> Lines = [];
        public void Write(LogLevel level, string thread, string message)
        {
            if (message.StartsWith("[Vulkan]") || message.Contains("WITHOUT validation"))
            {
                lock (Lines)
                {
                    Lines.Add(message);
                }
            }
        }
    }

    private static bool LayerInstalled()
    {
        const string Json = "VkLayer_khronos_validation.json";
        foreach (string v in new[] { "VK_LAYER_PATH", "VK_ADD_LAYER_PATH" })
        {
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } dirs && dirs.Split(Path.PathSeparator).Any(d => File.Exists(Path.Combine(d, Json))))
            {
                return true;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            using RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Khronos\Vulkan\ExplicitLayers");
            return key?.GetValueNames().Any(n => n.EndsWith(Json, StringComparison.OrdinalIgnoreCase) && File.Exists(n)) == true;
        }
        return new[] { "/usr/share/vulkan/explicit_layer.d", "/etc/vulkan/explicit_layer.d", "/usr/local/share/vulkan/explicit_layer.d" }
            .Any(d => File.Exists(Path.Combine(d, Json)));
    }

    public sealed class ValidationFactAttribute : FactAttribute
    {
        public ValidationFactAttribute()
        {
            if (SoftwareVulkan.IcdManifest == null)
            {
                Skip = "no software Vulkan driver behind a system Vulkan loader";
            }
            else if (!LayerInstalled())
            {
                Skip = "the Khronos validation layer is not installed (LunarG Vulkan SDK)";
            }
        }
    }

    [ValidationFact]
    [Trait("Category", "Slow")]
    public void TextureFormatsMsaaAndDebugModeRunWithoutValidationErrors()
    {
        using IDisposable driver = SoftwareVulkan.UseThroughLoader();
        string? savedMode = Environment.GetEnvironmentVariable(EnvVars.VkValidation);
        Environment.SetEnvironmentVariable(EnvVars.VkValidation, "sync");
        var sink = new Collect();
        ILogSink? savedSink = Log.Sink;
        Log.Sink = sink;
        bool wasDebug = DebugMode.Enabled;
        try
        {
            foreach ((string msaa, ushort samples, bool debug) in new[] { ("native", (ushort)0, false), ("native", (ushort)2, true), ("ss", (ushort)2, false) })
            {
                if (debug)
                {
                    DebugMode.Enable();
                }
                else
                {
                    DebugMode.Disable();
                }

                var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, Validation = true, Msaa = msaa });
                using var h = new HleHarness(fx, "vkvalid");
                try
                {
                    h.Emu.Gpu.Backend = renderer;
                    var w = new RendererTextureTests.Workload(h, samples, scaleMode: samples != 0 ? 1u : 0u);
                    w.Run(16);
                    w.Terminate();
                }
                finally
                {
                    h.Emu.Gpu.WaitIdle();
                    h.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }
        }
        finally
        {
            Log.Sink = savedSink;
            Environment.SetEnvironmentVariable(EnvVars.VkValidation, savedMode);
            if (wasDebug)
            {
                DebugMode.Enable();
            }
            else
            {
                DebugMode.Disable();
            }
        }
        // the layer was loaded (the renderer warns when validation was asked for and the layer is missing), on the
        // software driver through the loader
        lock (sink.Lines)
        {
            Assert.DoesNotContain(sink.Lines, l => l.Contains("WITHOUT validation"));
        }

        Assert.False(VulkanLoader.CustomDriverLoaded);
        string[] errors;
        lock (sink.Lines)
        {
            errors = sink.Lines.Where(l => l.Contains("Validation Error", StringComparison.OrdinalIgnoreCase) || l.Contains("SYNC-HAZARD")).ToArray();
        }

        Assert.True(errors.Length == 0, $"{errors.Length} validation errors:\n" + string.Join("\n", errors.Take(30)));
    }

    /// <summary>
    /// A disposed renderer leaves nothing on the device: the layer reports every object still alive at vkDestroyDevice
    /// (VUID-vkDestroyDevice-device-05137, "leaked objects"). A downscaled MSAA scene keeps a scene-start copy of its
    /// surface (VulkanRenderer.SceneStart.cs) that only the surface's own destruction released: the copies of surfaces
    /// alive at the end were left on the device (an image and a view each).
    /// </summary>
    [ValidationFact]
    [Trait("Category", "Slow")]
    public void ADisposedRendererLeavesNoObjectOnTheDevice()
    {
        using IDisposable driver = SoftwareVulkan.UseThroughLoader();
        string? savedMode = Environment.GetEnvironmentVariable(EnvVars.VkValidation);
        Environment.SetEnvironmentVariable(EnvVars.VkValidation, "1");
        var sink = new Collect();
        ILogSink? savedSink = Log.Sink;
        Log.Sink = sink;
        try
        {
            var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, Validation = true, Msaa = "native" });
            using var harness = new HleHarness(fx, "vkleak");
            try
            {
                harness.Emu.Gpu.Backend = renderer;
                var workload = new RendererTextureTests.Workload(harness, 2, scaleMode: 1u);
                workload.Run(4);
                workload.Terminate();
            }
            finally
            {
                harness.Emu.Gpu.WaitIdle();
                harness.Emu.Gpu.Backend = null;
                renderer.Dispose();
            }
        }
        finally
        {
            Log.Sink = savedSink;
            Environment.SetEnvironmentVariable(EnvVars.VkValidation, savedMode);
        }

        string[] leaks;
        lock (sink.Lines)
        {
            Assert.DoesNotContain(sink.Lines, l => l.Contains("WITHOUT validation"));
            leaks = sink.Lines.Where(l => l.Contains("leaked objects", StringComparison.Ordinal) || l.Contains("VUID-vkDestroyDevice", StringComparison.Ordinal)).ToArray();
        }

        Assert.True(leaks.Length == 0, $"{leaks.Length} reports of objects left at vkDestroyDevice:\n" + string.Join("\n", leaks.Take(10)));
    }

    /// <summary>
    /// Frames read back without a swapchain (a frame sink, frame dumps, replay-gpu): the copy of the presented surface
    /// into the readback buffer is ordered after the frame's draws and before the next frame's draws into the same
    /// surface. Without the barrier after the copy (only scaled targets had it) the synchronization layer reported
    /// WRITE_AFTER_READ between vkCmdCopyImageToBuffer and the next frame's first rendering.
    /// </summary>
    [ValidationFact]
    [Trait("Category", "Slow")]
    public void FramesReadBackWithoutASwapchainRunWithoutValidationErrors()
    {
        using IDisposable driver = SoftwareVulkan.UseThroughLoader();
        string? savedMode = Environment.GetEnvironmentVariable(EnvVars.VkValidation);
        Environment.SetEnvironmentVariable(EnvVars.VkValidation, "sync");
        var sink = new Collect();
        ILogSink? savedSink = Log.Sink;
        Log.Sink = sink;
        long barriers;
        try
        {
            barriers = PresentFramesReadBack(validation: true, frames: 3);
        }
        finally
        {
            Log.Sink = savedSink;
            Environment.SetEnvironmentVariable(EnvVars.VkValidation, savedMode);
        }

        lock (sink.Lines)
        {
            Assert.DoesNotContain(sink.Lines, l => l.Contains("WITHOUT validation"));
        }

        Assert.False(VulkanLoader.CustomDriverLoaded);
        string[] errors;
        lock (sink.Lines)
        {
            errors = sink.Lines.Where(l => l.Contains("Validation Error", StringComparison.OrdinalIgnoreCase) || l.Contains("SYNC-HAZARD")).ToArray();
        }

        Assert.True(errors.Length == 0, $"{errors.Length} validation errors:\n" + string.Join("\n", errors.Take(30)));
        Assert.Equal(6L, barriers);
    }

    /// <summary>
    /// The window's image recorded upright (today's blit) and turned by the renderer (VulkanRenderer.PresentRotation.cs),
    /// without overlays, with them, with others in their place and without them again: no validation error and no
    /// synchronization hazard, in the pass, in the copies over it and at the change from one to the other.
    /// </summary>
    [ValidationFact]
    [Trait("Category", "Slow")]
    public void TheTurnedPresentRunsWithoutValidationErrors()
    {
        string[] errors = ErrorsUnderTheLayer(() =>
        {
            using var harness = new HleHarness(fx, "vkvalidpresentrotation");
            using var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, Validation = true });
            byte[] game = new byte[64 * 32 * 4];
            new Random(1).NextBytes(game);
            var window = new Silk.NET.Vulkan.Extent2D(128, 48);
            foreach (PresentRotation rotation in Enum.GetValues<PresentRotation>())
            {
                foreach (int seed in new[] { 0, 2, 3, 0 })
                {
                    byte[]? panel = null;
                    if (seed != 0)
                    {
                        panel = new byte[300 * 17 * 4];
                        new Random(seed).NextBytes(panel);
                    }

                    renderer.SetStatusOverlay(panel, 13, 5);
                    renderer.SetCenterOverlay(panel, 300, 7);
                    renderer.SetSideOverlay(panel, 11, 17);
                    renderer.SetOverlay(panel, 9, 6);
                    Assert.Equal(128 * 48 * 4, renderer.PresentForTest(game, 64, 32, window, rotation).Length);
                }
            }
        });

        Assert.True(errors.Length == 0, $"{errors.Length} validation errors:\n" + string.Join("\n", errors.Take(30)));
    }

    /// <summary>The lines of the layer's errors while <paramref name="work"/> runs on the software device with
    /// synchronization validation, through the loader. The renderer logs each kind of message once per process
    /// (VkCore.DebugCallback): one that an earlier test of the run already had is not here again. The layer's wording
    /// changes with the SDK: a hazard or the identifier of a broken rule counts too, without the "Validation Error".</summary>
    internal static string[] ErrorsUnderTheLayer(Action work)
    {
        using IDisposable driver = SoftwareVulkan.UseThroughLoader();
        string? savedMode = Environment.GetEnvironmentVariable(EnvVars.VkValidation);
        Environment.SetEnvironmentVariable(EnvVars.VkValidation, "sync");
        var sink = new Collect();
        ILogSink? savedSink = Log.Sink;
        Log.Sink = sink;
        try
        {
            work();
        }
        finally
        {
            Log.Sink = savedSink;
            Environment.SetEnvironmentVariable(EnvVars.VkValidation, savedMode);
        }

        Assert.False(VulkanLoader.CustomDriverLoaded);
        lock (sink.Lines)
        {
            Assert.DoesNotContain(sink.Lines, l => l.Contains("WITHOUT validation"));
            return sink.Lines.Where(l => l.Contains("Validation Error", StringComparison.OrdinalIgnoreCase)
                || l.Contains("hazard", StringComparison.OrdinalIgnoreCase) || l.Contains("VUID-")).ToArray();
        }
    }

    /// <summary>
    /// The same contract without the layer: each frame read back records one barrier before its copy and one after it,
    /// at the guest size as well as scaled.
    /// </summary>
    [SoftwareVulkanFact]
    public void EachFrameReadBackIsFencedBeforeAndAfterItsCopy()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Assert.Equal(4L, PresentFramesReadBack(validation: false, frames: 2));
    }

    /// <summary>Presents <paramref name="frames"/> frames of the texture workload to a frame sink (every frame read back,
    /// no swapchain) and returns the renderer's readback barriers.</summary>
    private long PresentFramesReadBack(bool validation, int frames)
    {
        int sunk = 0;
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            Validation = validation,
            FrameSink = (_, _, _, _) => Interlocked.Increment(ref sunk),
        });
        using var harness = new HleHarness(fx, "vkreadback");
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(harness);
            uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
            for (int i = 0; i < frames; i++)
            {
                workload.RunWith(workload.Fp, texture);
            }

            workload.Terminate();
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }

        Assert.True(sunk > 0, "no frame reached the frame sink: nothing was read back");
        return renderer.ReadbackBarriers;
    }
}
