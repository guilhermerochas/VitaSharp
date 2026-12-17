using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_PREFETCH_SETTLED on the Vulkan renderer (software device): it says a shader is pending from the first request
/// until the shader workers are done, and the repeats of a draw stop only after one ran with nothing pending.
/// </summary>
[Collection("guest")]
public sealed class RendererPrefetchPendingTests(GuestMemoryFixture fx)
{
    /// <summary>The renderer, whose draws wait for the test.</summary>
    private sealed class HeldDrawBackend(VulkanRenderer renderer, ManualResetEventSlim held) : IGpuBackend
    {
        private readonly IGpuBackend _inner = renderer;

        public bool PrefetchPending => _inner.PrefetchPending;

        public void Execute(GpuCommand command)
        {
            if (command is DrawCommand)
            {
                held.Wait();
            }

            _inner.Execute(command);
        }

        public void Prefetch(GpuCommand command) => _inner.Prefetch(command);
        public void Idle() => _inner.Idle();
        public void Attach(GpuQueue queue) => _inner.Attach(queue);
        public bool DeferSignal(Action signal) => _inner.DeferSignal(signal);
        public void BeforeCallback(CallbackCommand command) => _inner.BeforeCallback(command);
        public bool DeferCallback(CallbackCommand command) => _inner.DeferCallback(command);
        public void Dispose() => _inner.Dispose();
    }

    [SoftwareVulkanFact]
    public void RepeatsStopOnlyOnceTheShaderWorkersAreDone()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string cache = Path.Combine(Path.GetTempPath(), "vitasharp-prefetchpending-" + Guid.NewGuid().ToString("N"));
        using var workersHeld = new ManualResetEventSlim(false);
        using var drawsHeld = new ManualResetEventSlim(false);
        try
        {
            using var h = new HleHarness(fx, "prefetchpending");
            var renderer = new VulkanRenderer(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = true,
                AsyncPipelines = true,
                CompileOnProgramLoad = false,
                ShaderWorkers = 1,
                ShaderCacheDir = cache,
            });
            typeof(VulkanRenderer).GetProperty("TestWorkerGate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renderer, workersHeld);
            try
            {
                h.Emu.Gpu.PrefetchOnWorker = true;
                h.Emu.Gpu.SkipSettledPrefetches = true;
                h.Emu.Gpu.Backend = new HeldDrawBackend(renderer, drawsHeld);
                renderer.BeginTitle("PCSA00083");
                var workload = new RendererTextureTests.Workload(h);
                uint texture = workload.Textures[0];
                workload.Textures.Clear();
                workload.Textures.Add(texture);
                long before = GpuQueue.SettledSkips;
                // the first draw asks for its shaders on this thread; nobody can compile them yet
                workload.Run(1, finish: false, present: false);
                Assert.True(renderer.PrefetchPending);
                workersHeld.Set();
                Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
                drawsHeld.Set();
                h.Emu.Gpu.WaitIdle();
                Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
                Assert.False(renderer.PrefetchPending);
                workload.Run(1); // the repeat that finds nothing pending
                h.Emu.Gpu.WaitIdle();
                Assert.Equal(before, GpuQueue.SettledSkips);
                workload.Run(1);
                workload.Run(1);
                h.Emu.Gpu.WaitIdle();
                Assert.Equal(2, GpuQueue.SettledSkips - before);
                workload.Terminate();
            }
            finally
            {
                workersHeld.Set();
                drawsHeld.Set();
                h.Emu.Gpu.WaitIdle();
                h.Emu.Gpu.Backend = null;
                renderer.Dispose();
            }
        }
        finally
        {
            try
            {
                Directory.Delete(cache, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
