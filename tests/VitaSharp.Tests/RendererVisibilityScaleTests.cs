using System.Reflection;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// GXM visibility tests below and above native scale. Killzone Mercenary tests about 70 boxes a frame in 128x64 pixels
/// of a 384x192 target. At 0.75x a box of one console pixel may lie between the pixel centres: it answered 0 there and 1
/// at 1x.
/// </summary>
[Collection("guest")]
public sealed class RendererVisibilityScaleTests(GuestMemoryFixture fx)
{
    private const uint OutputUchar4 = 1;
    private const uint DepthAlways = 0x01C00000;
    private const uint DepthLessEqual = 0x00C00000;
    private const uint DepthWriteOff = 0x00100000;
    private const uint ClipOutside = 0x80000000;
    private const uint OpIncrement = 0;
    private const uint OpSet = 1;
    private const uint VisibilityStride = 256;
    private const uint Marker = 0xDEADBEEF;
    private const int Frames = 3;
    /// <summary>One-pixel boxes at every phase of a 4x4 block: 0.75x repeats every 4 pixels, 0.5x every 2.</summary>
    private const int Phases = 4;
    private const float OccluderDepth = 0.25f;
    private const float BoxDepth = 0.5f;

    private readonly record struct Box(int X, int Y, int Width, int Height)
    {
        public int Pixels => Width * Height;
    }

    private static readonly Box s_occluder = new(64, 0, 32, 64);
    private static readonly Box s_largeBox = new(8, 32, 20, 10);

    /// <summary>The boxes of a scene and whether the occluder hides them.</summary>
    private static List<(Box Box, bool Hidden)> Boxes()
    {
        List<(Box Box, bool Hidden)> boxes = [];
        for (int index = 0; index < Phases * Phases; index++)
        {
            boxes.Add((new Box(40 + index % Phases, 20 + index / Phases, 1, 1), false));
            boxes.Add((new Box(72 + index % Phases, 20 + index / Phases, 1, 1), true));
        }

        boxes.Add((s_largeBox, false));
        boxes.Add((s_largeBox with { X = 70 }, true));
        return boxes;
    }

    /// <summary>Every box gets the console's answer: the pixels it shows (INCREMENT) or 1 (SET), 0 behind the occluder.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0.5f, OpSet)]
    [InlineData(0.5f, OpIncrement)]
    [InlineData(0.75f, OpSet)]
    [InlineData(0.75f, OpIncrement)]
    [InlineData(1f, OpSet)]
    [InlineData(1f, OpIncrement)]
    [InlineData(2f, OpSet)]
    [InlineData(2f, OpIncrement)]
    public void ABoxOfOnePixelIsVisibleAtEveryScale(float scale, uint operation)
    {
        List<(Box Box, bool Hidden)> boxes = Boxes();
        uint[] answers = [];
        int tests = 0;
        int visible = 0;
        Run($"visscale{scale}{operation}", scale, 384, 192, depthLoaded: false, scene =>
        {
            // the target may change its size from the second scene on: the last frame is the one that counts
            for (int frame = 0; frame < Frames; frame++)
            {
                answers = scene.Test(boxes.Select(entry => entry.Box), operation);
            }
        }, renderer => (tests, visible) = (FrameCount(renderer, "_fVisTests"), FrameCount(renderer, "_fVisVisible")));

        List<string> wrong = [];
        for (int index = 0; index < boxes.Count; index++)
        {
            (Box box, bool hidden) = boxes[index];
            uint want = hidden ? 0u : operation == OpSet ? 1u : (uint)box.Pixels;
            if (answers[index] != want)
            {
                wrong.Add($"{box}{(hidden ? " (hidden)" : "")} {answers[index]}, want {want}");
            }
        }

        Assert.True(wrong.Count == 0, $"scale {scale}, operation {operation}: {wrong.Count} of {boxes.Count} answers wrong: {string.Join("; ", wrong)}");
        // what the F8 timeline shows (nothing was presented: all the scenes count); the first scene is still scaled
        Assert.Equal(boxes.Count * Frames, tests);
        int shown = boxes.Count(entry => !entry.Hidden);
        Assert.InRange(visible, shown * (Frames - 1), shown * Frames);
    }

    /// <summary>A screen-sized target with counted tests (a sun flare's points) keeps the internal resolution, and its
    /// counts are the console's pixels.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0.5f)]
    [InlineData(0.75f)]
    [InlineData(1f)]
    [InlineData(2f)]
    public void AScreenSizedTargetKeepsItsScaleAndCountsConsolePixels(float scale)
    {
        Box box = new(100, 80, 40, 20);
        uint[] answers = [];
        string report = "";
        Run($"visscreen{scale}", scale, 960, 544, depthLoaded: false, scene =>
        {
            for (int frame = 0; frame < Frames; frame++)
            {
                answers = scene.Test([box], OpIncrement);
            }
        }, renderer => report = ScaleReport(renderer));

        Assert.Equal((uint)box.Pixels, answers[0]);
        Assert.DoesNotContain("kept native", report, StringComparison.Ordinal);
    }

    /// <summary>Only a small target with visibility tests, below native scale, whose depth is not shared with other
    /// scenes is made at guest size.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0.75f, true, false, true)]
    [InlineData(0.5f, true, false, true)]
    [InlineData(0.75f, false, false, false)]
    [InlineData(0.75f, true, true, false)]
    [InlineData(1f, true, false, false)]
    [InlineData(2f, true, false, false)]
    public void OnlyASmallTargetWithVisibilityTestsIsKeptNative(float scale, bool tested, bool depthLoaded, bool native)
    {
        string report = "";
        Run($"visnative{scale}{tested}{depthLoaded}", scale, 384, 192, depthLoaded, scene =>
        {
            for (int frame = 0; frame < Frames; frame++)
            {
                scene.Test([s_largeBox], OpSet, tested);
            }
        }, renderer => report = ScaleReport(renderer));

        Assert.Equal(native, report.Contains("(1 targets kept native)", StringComparison.Ordinal));
        Assert.Equal(native, report.Contains("kept native", StringComparison.Ordinal));
    }

    private static int FrameCount(VulkanRenderer renderer, string field) =>
        (int)typeof(VulkanRenderer).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;

    private static string ScaleReport(VulkanRenderer renderer) =>
        (string)typeof(VulkanRenderer).GetMethod("ResScaleReport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, null)!;

    private sealed class Scene(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, uint target, uint surface, uint depth,
        uint program, uint visibility, int width, int height)
    {
        /// <summary>One scene: the occluder, then each box with its own index; the answers once the GPU is done.</summary>
        public uint[] Test(IEnumerable<Box> boxes, uint operation, bool tested = true)
        {
            uint context = workload.Ctx;
            for (uint word = 0; word < VisibilityStride / 4; word++)
            {
                GuestMemory.W32(visibility + word * 4, Marker);
            }

            Assert.Equal(0, Call(gxm, "sceGxmSetVisibilityBuffer", context, visibility, VisibilityStride));
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", context, 0u, target, 0u, 0u, 0u, surface, depth));
            // the part of the target the tests use, as the game: larger than the small blocks KeepBlockTargetNative looks for
            Invoke(gxm, "sceGxmSetRegionClip", context, ClipOutside, 0u, 0u, (uint)(Math.Min(width, 256) - 1), 127u);
            Invoke(gxm, "sceGxmSetViewport", context, width / 2f, width / 2f, height / 2f, height / -2f, 0.5f, 0.5f);
            Invoke(gxm, "sceGxmSetVertexProgram", context, workload.Vp);
            Invoke(gxm, "sceGxmSetFragmentProgram", context, program);
            Invoke(gxm, "sceGxmSetCullMode", context, 0u);
            Invoke(gxm, "sceGxmSetFrontVisibilityTestEnable", context, 0u);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", context, DepthAlways);
            Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", context, 0u);
            Draw(s_occluder, OccluderDepth);

            Invoke(gxm, "sceGxmSetFrontDepthFunc", context, DepthLessEqual);
            Invoke(gxm, "sceGxmSetFrontDepthWriteEnable", context, DepthWriteOff);
            Invoke(gxm, "sceGxmSetFrontVisibilityTestOp", context, operation);
            Invoke(gxm, "sceGxmSetFrontVisibilityTestEnable", context, tested ? 1u : 0u);
            uint count = 0;
            foreach (Box box in boxes)
            {
                Invoke(gxm, "sceGxmSetFrontVisibilityTestIndex", context, count);
                Draw(box, BoxDepth);
                count++;
            }

            Invoke(gxm, "sceGxmSetFrontVisibilityTestEnable", context, 0u);
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", context, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", context));
            harness.Emu.Gpu.WaitIdle();
            uint[] answers = new uint[count];
            for (uint index = 0; index < count; index++)
            {
                answers[index] = GuestMemory.R32(visibility + index * 4);
            }

            return answers;
        }

        private void Draw(Box box, float screenDepth)
        {
            float left = box.X * 2f / width - 1;
            float right = (box.X + box.Width) * 2f / width - 1;
            float top = 1 - box.Y * 2f / height;
            float bottom = 1 - (box.Y + box.Height) * 2f / height;
            float[] corners = [left, top, right, top, left, bottom, right, top, right, bottom, left, bottom];
            uint vertices = harness.Alloc(6 * 16);
            uint indices = harness.Alloc(12);
            for (uint corner = 0; corner < 6; corner++)
            {
                GuestMemory.Write(vertices + corner * 16, corners[corner * 2]);
                GuestMemory.Write(vertices + corner * 16 + 4, corners[corner * 2 + 1]);
                GuestMemory.Write(vertices + corner * 16 + 8, screenDepth * 2 - 1);
                GuestMemory.Write(vertices + corner * 16 + 12, 1f);
                GuestMemory.Write(indices + corner * 2, (ushort)corner);
            }

            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, indices, 6u));
        }
    }

    private void Run(string tag, float scale, int width, int height, bool depthLoaded, Action<Scene> scenes, Action<VulkanRenderer>? inspect = null)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, ResScale = scale });
        using HleHarness harness = new(fx, tag);
        uint bytes = (uint)(width * height * 4);
        uint data = fx.Memory.Alloc(bytes, "viscolor", MemoryRegion.Cdram);
        uint depthData = fx.Memory.Alloc(bytes, "visdepth", MemoryRegion.Cdram);
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            RendererTextureTests.Workload workload = new(harness);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint parameters = harness.Alloc(0x14);
                uint result = harness.Word(0);
                GuestMemory.Write(parameters + 4, (ushort)width);
                GuestMemory.Write(parameters + 6, (ushort)height);
                GuestMemory.Write(parameters + 8, (ushort)1);
                Assert.Equal(0, Call(gxm, "sceGxmCreateRenderTarget", parameters, new Ptr<uint>(result)));
                uint target = GuestMemory.R32(result);
                uint surface = harness.Alloc(0x40);
                Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, (uint)width, (uint)height, (uint)width, data));
                uint depth = harness.Alloc(0x20);
                Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, 0x00044000u, 0u, (uint)width, depthData, 0u));
                if (depthLoaded)
                {
                    Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
                }

                uint program = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), OutputUchar4);
                Assert.Equal(0, Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, harness.Alloc(16)));
                uint visibility = harness.Alloc(VisibilityStride * 4);
                scenes(new Scene(harness, gxm, workload, target, surface, depth, program, visibility, width, height));
                inspect?.Invoke(renderer);
            }
            finally
            {
                workload.Terminate();
            }
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
            fx.Memory.Free(depthData);
            fx.Memory.Free(data);
        }
    }
}
