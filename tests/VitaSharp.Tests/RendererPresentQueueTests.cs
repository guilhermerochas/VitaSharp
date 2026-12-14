using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_PRESENT_THREAD=queue (VulkanRenderer.PresentThread.cs): a vkQueuePresentKHR that blocks keeps no work of
/// the next frame waiting. Android blocks in it until the GPU finished the image queued before (12-15 ms per flip in
/// FIFA 13 on a phone); on the Vita a flip only changes what the display reads, and the GPU goes on.
/// </summary>
[Collection("guest")]
public sealed class RendererPresentQueueTests(GuestMemoryFixture fixture)
{
    private sealed unsafe class HeadlessSurface : IPresentationSurface
    {
        public string[] RequiredInstanceExtensions => [ExtHeadlessSurface.ExtensionName, "VK_KHR_surface"];

        public (int Width, int Height) FramebufferSize => (960, 544);

        public SurfaceKHR CreateSurface(Instance instance) => throw new NotSupportedException("needs the renderer's entry points");

        public SurfaceKHR CreateSurface(Vk vk, Instance instance)
        {
            if (!vk.TryGetInstanceExtension(instance, out ExtHeadlessSurface headless))
            {
                throw new NotSupportedException("VK_EXT_headless_surface is not available");
            }

            var info = new HeadlessSurfaceCreateInfoEXT { SType = StructureType.HeadlessSurfaceCreateInfoExt };
            SurfaceKHR surface;
            headless.CreateHeadlessSurface(instance, &info, null, &surface).Ok("vkCreateHeadlessSurfaceEXT");
            return surface;
        }
    }

    private static VulkanRenderer Create(string? mode, VulkanRendererOptions options)
    {
        string? saved = Environment.GetEnvironmentVariable(EnvVars.PresentThread);
        Environment.SetEnvironmentVariable(EnvVars.PresentThread, mode);
        try
        {
            return new VulkanRenderer(options);
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvVars.PresentThread, saved);
        }
    }

    [SoftwareVulkanHeadlessFact]
    public void ABlockedPresentOnItsOwnQueueKeepsNoSceneWaiting() => BlockedPresent("queue", drawsMeanwhile: true);

    /// <summary>From the worker (the default) the scene waits for the present: the case sees the wait.</summary>
    [SoftwareVulkanHeadlessFact]
    public void ABlockedPresentFromTheWorkerKeepsTheSceneWaiting() => BlockedPresent(null, drawsMeanwhile: false);

    /// <summary>And from the present thread on the renderer's queue, whose lock the present holds.</summary>
    [SoftwareVulkanHeadlessFact]
    public void ABlockedPresentOnTheRenderersQueueKeepsTheSceneWaiting() => BlockedPresent("1", drawsMeanwhile: false);

    /// <summary>The present of a frame blocks while the next frame's scene is drawn up to sceGxmFinish.</summary>
    private void BlockedPresent(string? mode, bool drawsMeanwhile)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "vkpresentqueue");
        var options = new VulkanRendererOptions { Surface = new HeadlessSurface(), VSync = false };
        GpuQueue gpu = harness.Emu.Gpu;
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            var workload = new RendererTextureTests.Workload(harness, multisample: 0);
            VulkanRenderer renderer = Create(mode, options);
            renderer.CoreForTests.SetPresentQueueForTests(renderer.CoreForTests.Queue);
            gpu.Backend = renderer;
            int all = workload.Textures.Count;
            workload.Run(all); // pipelines and textures ready
            gpu.WaitIdle();
            int presents = 0;
            renderer.PresentCallForTests = () =>
            {
                if (Interlocked.Increment(ref presents) == 1)
                {
                    blocked.Set();
                    release.Wait();
                }
            };
            Assert.Equal(1, workload.Run(all, finish: false));
            Assert.True(blocked.Wait(30_000), "the frame was not presented");
            // a wait that only the present can end is ended here
            using var giveUp = new Timer(_ => release.Set(), null, 3_000, Timeout.Infinite);
            workload.Run(all, present: false);
            Assert.Equal(drawsMeanwhile, !release.IsSet);
            release.Set();
            gpu.WaitIdle();

            // the frames after it are presented too, one present each
            for (int i = 0; i < 3; i++)
            {
                workload.Run(all);
            }

            gpu.WaitIdle();
            gpu.Backend = null;
            renderer.Dispose(); // ends with no present in flight
            Assert.Equal(4, presents);
            Assert.Equal(mode == "queue", renderer.PresentsOnOwnQueue > 0);
            Assert.Equal(0, renderer.PresentsWithNoQueueToSpare);
        }
        finally
        {
            release.Set();
            gpu.WaitIdle();
            gpu.Backend?.Dispose();
            gpu.Backend = null;
            options.ReleaseKeptDevice();
        }
    }

    [SoftwareVulkanHeadlessFact]
    public void EveryFrameIsPresentedOnTheOwnQueueAcrossReplacements() => Replacements(spare: true);

    /// <summary>A device with no queue to spare (the software drivers): from the worker, as without the key.</summary>
    [SoftwareVulkanHeadlessFact]
    public void EveryFrameIsPresentedFromTheWorkerWithNoQueueToSpare() => Replacements(spare: false);

    /// <summary>A LoadExec and two state loads, which keep the window's device.</summary>
    private void Replacements(bool spare)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "vkpresentqueuereplace");
        var options = new VulkanRendererOptions { Surface = new HeadlessSurface(), VSync = false };
        GpuQueue gpu = harness.Emu.Gpu;
        try
        {
            var workload = new RendererTextureTests.Workload(harness, multisample: 0);
            VulkanRenderer renderer = Create("queue", options);
            VkCore core = renderer.CoreForTests;
            core.SetPresentQueueForTests(spare ? core.Queue : default);
            if (!spare)
            {
                core.SecondaryQueue = default;
            }

            gpu.Backend = renderer;
            foreach (string step in new[] { "start", "LoadExec", "state load", "second state load" })
            {
                if (step != "start")
                {
                    gpu.ReplaceBackend(() => Create("queue", options), sameTitle: step != "LoadExec");
                    renderer = Assert.IsType<VulkanRenderer>(gpu.Backend);
                    Assert.True(renderer.DeviceKept, step);
                }

                int calls = 0;
                renderer.PresentCallForTests = () => Interlocked.Increment(ref calls);
                int frames = workload.Run(64);
                gpu.WaitIdle();
                Assert.True(frames > 1);
                Assert.Equal(spare ? frames : 0, renderer.PresentsOnOwnQueue);
                Assert.Equal(spare ? 0 : frames, renderer.PresentsWithNoQueueToSpare);
                Assert.InRange(Volatile.Read(ref calls), frames - 1, frames); // the last one may still be in flight
            }
        }
        finally
        {
            gpu.WaitIdle();
            gpu.Backend?.Dispose();
            gpu.Backend = null;
            options.ReleaseKeptDevice();
        }
    }

    [SoftwareVulkanHeadlessFact]
    public void TheKeysLineSaysThePresentsHaveAQueueOfTheirOwn() => KeysLine("queue", spare: true, "queue (a queue of its own)");

    /// <summary>"queue" asked on a device with no queue to spare: the line says what the presents really use.</summary>
    [SoftwareVulkanHeadlessFact]
    public void TheKeysLineSaysThereIsNoQueueToSpare() => KeysLine("queue", spare: false, "worker (no queue to spare)");

    [SoftwareVulkanHeadlessFact]
    public void TheKeysLineSaysThePresentThreadSharesTheRenderersQueue() => KeysLine("1", spare: true, "thread (the renderer's queue)");

    [SoftwareVulkanHeadlessFact]
    public void TheKeysLineSaysTheWorkerPresentsWithoutTheKey() => KeysLine(null, spare: true, "worker,");

    /// <summary>The F8 capture's context.txt after a few presents, and the present thread's name among the host threads
    /// (PERF clusters and the PERF thread lines) for as long as that thread lives.</summary>
    private void KeysLine(string? mode, bool spare, string path)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "vkpresentkeys");
        var options = new VulkanRendererOptions { Surface = new HeadlessSurface(), VSync = false };
        GpuQueue gpu = harness.Emu.Gpu;
        try
        {
            var workload = new RendererTextureTests.Workload(harness, multisample: 0);
            VulkanRenderer renderer = Create(mode, options);
            VkCore core = renderer.CoreForTests;
            core.SetPresentQueueForTests(spare ? core.Queue : default);
            if (!spare)
            {
                core.SecondaryQueue = default;
            }

            gpu.Backend = renderer;
            // each acquire waits for the present before it: after two frames the present thread has run
            Assert.True(workload.Run(64) > 1);
            gpu.WaitIdle();

            Assert.Contains($"{EnvVars.PresentThread} {path}", VitaSharp.Core.Capture.CaptureContext.Describe(harness.Emu, "stop"));
            bool onItsThread = mode == "1" || (mode == "queue" && spare);
            Assert.Equal(onItsThread, NativeThread.Names.Values.Contains("VitaSharp present"));
        }
        finally
        {
            gpu.WaitIdle();
            gpu.Backend?.Dispose();
            gpu.Backend = null;
            options.ReleaseKeptDevice();
        }

        Assert.DoesNotContain("VitaSharp present", NativeThread.Names.Values);
    }

    /// <summary>The second queue belongs to the PSP compat core's GE once that shares the device; the third one never
    /// does.</summary>
    [SoftwareVulkanFact]
    public void TheSecondQueueIsOnlyTakenWhileNobodyElseSubmitsThere()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        VkCore core = new(null, false);
        try
        {
            core.SecondaryQueue = default;
            core.SetPresentQueueForTests(default);
            Assert.False(core.TryGetPresentQueue(out _, out _));
            core.SecondaryQueue = core.Queue;
            Assert.True(core.TryGetPresentQueue(out _, out object queueLock));
            Assert.Same(core.SecondaryQueueLock, queueLock);
            core.AddUser();
            Assert.False(core.TryGetPresentQueue(out _, out _));
            core.SetPresentQueueForTests(core.Queue);
            Assert.True(core.TryGetPresentQueue(out _, out queueLock));
            Assert.NotSame(core.SecondaryQueueLock, queueLock);
            core.Dispose();
        }
        finally
        {
            core.Dispose();
        }
    }

    /// <summary>The device is made with a queue for the presents only with the key: without it, the queues are the ones
    /// it always had.</summary>
    [Theory]
    [InlineData(1u, false, 1u)]
    [InlineData(1u, true, 1u)]
    [InlineData(2u, false, 2u)]
    [InlineData(2u, true, 2u)]
    [InlineData(3u, false, 2u)]
    [InlineData(16u, false, 2u)]
    [InlineData(16u, true, 3u)]
    public void AQueueForThePresentsIsOnlyCreatedWithTheKey(uint available, bool presentsOnOwnQueue, uint created) =>
        Assert.Equal(created, VkCore.QueuesToCreate(available, presentsOnOwnQueue));

    [Theory]
    [InlineData(null, "Worker")]
    [InlineData("", "Worker")]
    [InlineData("0", "Worker")]
    [InlineData("1", "Thread")]
    [InlineData("queue", "Queue")]
    [InlineData("Queue", "Queue")]
    [InlineData(" QUEUE ", "Queue")]
    [InlineData("queue\r", "Queue")]
    [InlineData(" 1 ", "Thread")]
    [InlineData("11", "Worker")]
    [InlineData("que ue", "Worker")]
    public void TheKeySelectsWhereThePresentsAreMade(string? value, string mode) =>
        Assert.Equal(mode, VulkanRenderer.PresentModeFrom(value).ToString());
}
