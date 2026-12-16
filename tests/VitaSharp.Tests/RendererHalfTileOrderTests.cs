using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>Primitive order, the CPU, other processes and a new renderer around the runs of half-float draws.</summary>
public sealed partial class RendererHalfTileTests
{
    /// <summary>An index buffer of <paramref name="triangles"/> triangles, each over the whole surface.</summary>
    private static uint FullSurfaceTriangles(Stage stage, uint triangles)
    {
        uint indices = stage.Harness.Alloc(triangles * 6);
        for (uint i = 0; i < triangles * 3; i++)
        {
            GuestMemory.Write(indices + i * 2, (ushort)(i % 3));
        }

        return indices;
    }

    private static void DrawTriangles(Stage stage, uint program, uint indices, uint triangles)
    {
        Invoke(stage.Gxm, "sceGxmSetFragmentProgram", stage.Workload.Ctx, program);
        Assert.Equal(0, Call(stage.Gxm, "sceGxmDraw", stage.Workload.Ctx, 0u, 0u, indices, triangles * 3));
    }

    /// <summary>Overlapping triangles of one draw each read what the one before wrote: four draws of two triangles
    /// adding 1/1024 leave 8/1024, 2/255.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void OverlappingTrianglesOfOneDrawAddUp(string? gpuQuirks)
    {
        Outcome outcome = Run("halfpair", new Setup(gpuQuirks), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            stage.Scene(() =>
            {
                for (int i = 0; i < 4; i++)
                {
                    DrawTriangles(stage, add, stage.Workload.IdxPair, 2);
                }
            });
        });
        Assert.Equal(2, outcome.Single());
    }

    /// <summary>The same in a draw too large to be drawn in pieces (over 256 triangles; Killzone Mercenary draws 714 over
    /// its light buffer): with pixel interlock it renders whole on the half-float image, in primitive order.
    /// 300/1024 is 74.7/255; a copy taken before the draw would leave 1/1024, 0.</summary>
    [SoftwareVulkanInterlockFact]
    public void ALargeDrawKeepsItsOrderThroughPixelInterlock()
    {
        long interlockDraws = 0;
        Outcome outcome = Run("halflarge", new Setup("-RasterizationOrderColor"), stage =>
        {
            const uint Triangles = 300;
            uint add = stage.Program(AddGxp(Tiny)), indices = FullSurfaceTriangles(stage, Triangles);
            stage.Scene(() => DrawTriangles(stage, add, indices, Triangles));
            stage.Finish();
            interlockDraws = (long)Field("_statInterlockDraws")!.GetValue(stage.Renderer)!;
        });
        Assert.Equal(75, outcome.Single());
        Assert.Equal(1, interlockDraws);
        Assert.Equal(1, outcome.Runs);
    }

    /// <summary>The pipelines the workers build ahead (for submitted draws and at program creation) draw the same.</summary>
    [SoftwareVulkanFact]
    public void PredictedPipelinesDrawTheSame()
    {
        Outcome outcome = Run("halfasync", new Setup(Async: true), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            stage.Scene(() => stage.Draw(add, 8));
        });
        Assert.Equal(2, outcome.Single());
    }

    /// <summary>Reading a byte and writing it back leaves it as it was, all 256 of them, in every channel.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void EveryByteSurvivesARunThatOnlyReadsAndWritesItBack(string? gpuQuirks)
    {
        static uint Word(uint i) => (i & 0xFF) | ((i * 7 & 0xFF) << 8) | ((i * 31 & 0xFF) << 16) | ((255 - (i & 0xFF)) << 24);
        Outcome outcome = Run("halfbytes", new Setup(gpuQuirks), stage =>
        {
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(stage.Workload.Data + i * 4, Word(i));
            }

            uint identity = stage.Program(NativeHalfGxp([]));
            stage.Scene(() => stage.Draw(identity, 2));
        });
        Assert.Equal(1, outcome.Runs);
        Assert.Equal(Enumerable.Range(0, W * H).Select(i => Word((uint)i)), outcome.Words);
    }

    /// <summary>The CPU reads the surface between two scenes: it finds the stored bytes, and the second scene goes on
    /// from them.</summary>
    [SoftwareVulkanFact]
    public void TheCpuReadsTheStoredBytesBetweenScenes()
    {
        uint between = 0;
        Outcome outcome = Run("halfcpu", new Setup(), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            stage.Scene(() => stage.Draw(add, 8));
            stage.Finish();
            between = GuestMemory.R32(stage.Workload.Data + (H / 2 * W + W / 2) * 4);
            stage.Scene(() => stage.Draw(add, 8));
        });
        Assert.Equal(0x02020202u, between);
        Assert.All(outcome.Words, word => Assert.Equal(0x04040404u, word));
    }

    /// <summary>A save state holds the guest's memory and is loaded into a renderer without images: a new renderer that
    /// starts from the bytes the first one stored goes on as the first one would.</summary>
    [SoftwareVulkanFact]
    public void ANewRendererGoesOnFromTheStoredBytes()
    {
        Outcome Scenes(uint startWord, int scenes) => Run("halfstate", new Setup(StartWord: startWord), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            for (int i = 0; i < scenes; i++)
            {
                stage.Scene(() => stage.Draw(add, 3));
            }
        });

        Outcome whole = Scenes(0, 4), first = Scenes(0, 2);
        Outcome second = Scenes(first.Words[0], 2);
        Assert.Equal(4, whole.Single()); // 3/1024 is 0.75/255: each scene stores one more
        Assert.Equal(whole.Words, second.Words);
    }

    /// <summary>The workload's commands as one process's and, before its draw number <paramref name="draw"/> (from 0), a
    /// whole scene of another process. The queue would do neither here: it names processes only when several share the
    /// GPU, and then holds a scene's draws until the scene ends, so the other scene would run before the first draw.</summary>
    private sealed class TwoProcesses(VulkanRenderer renderer, int draw, ColorSurfaceInfo otherSurface) : IGpuBackend
    {
        private const int Pid = 0x1001, OtherPid = 0x1002;
        private readonly IGpuBackend _inner = renderer;
        private int _draws;

        public void Execute(GpuCommand command)
        {
            if (command is DrawCommand && _draws++ == draw)
            {
                _inner.Execute(new BeginSceneCommand { Width = W, Height = H, Color = otherSurface, Space = command.Space, Pid = OtherPid });
                _inner.Execute(new EndSceneCommand { Space = command.Space, Pid = OtherPid });
            }

            if (command is BeginSceneCommand or DrawCommand or EndSceneCommand)
            {
                command.Pid = Pid;
            }

            _inner.Execute(command);
        }

        public void Idle() => _inner.Idle();
        public void Attach(GpuQueue queue) => _inner.Attach(queue);
        public bool DeferSignal(Action signal) => _inner.DeferSignal(signal);
        public void BeforeCallback(CallbackCommand command) => _inner.BeforeCallback(command);
        public bool DeferCallback(CallbackCommand command) => _inner.DeferCallback(command);

        public void Dispose()
        {
            // (the renderer is the test's)
        }
    }

    /// <summary>Another process renders in the middle of the run, into a surface of the same size: the scene goes on
    /// from its own colour. The run is stored before the other process's work (4/1024 twice, each 1/255).</summary>
    [SoftwareVulkanFact]
    public void ASceneSuspendedByAnotherProcessGoesOnFromItsOwnColour()
    {
        if (!GpuQueue.InterleaveScenes)
        {
            return; // (VITASHARP_GPU_SCENE_INTERLEAVE=0: a process never leaves a scene open to another)
        }

        long switches = 0;
        Outcome outcome = Run("halfprocess", new Setup(), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny)), other = stage.Harness.Alloc(W * H * 4);
            stage.Finish();
            stage.Harness.Emu.Gpu.Backend = new TwoProcesses(stage.Renderer, draw: 4, new ColorSurfaceInfo(other, W, H, W, 0, 0, false, 0));
            stage.Scene(() => stage.Draw(add, 8));
            stage.Finish();
            switches = (long)Field("_statSceneSwitches")!.GetValue(stage.Renderer)!;
        });
        Assert.True(switches > 0, "the scene was not suspended");
        Assert.Equal(2, outcome.Single());
        Assert.Equal(2, outcome.Runs);
    }

    /// <summary>The storage image of a run has its own shader variant, key and recipe bit; the RGBA8 one is as it was.</summary>
    [Fact]
    public void TheHalfFloatStorageImageHasItsOwnVariant()
    {
        PropertyInfo? halfImage = typeof(ShaderHints).GetProperty("FetchHalfImage");
        Assert.True(halfImage != null, "no interlock variant for a half-float image");
        var program = new GxpProgram(AddGxp(Tiny), 0x81000000);
        ShaderHints bytes = new([], [], 0, OutputRegisterFormat: Half4, FetchInterlock: true);
        ShaderHints halves = bytes with { };
        halfImage.SetValue(halves, true);
        Assert.Equal(["set3.b6: coherent float 2D, rgba8"], PixelModule.Of(program, bytes).Images);
        Assert.Equal(["set3.b6: coherent float 2D, rgba16f"], PixelModule.Of(program, halves).Images);
        Assert.NotEqual(bytes.Key(), halves.Key());
        Assert.NotEqual(bytes.CanonicalKey(), halves.CanonicalKey());
        var back = ShaderRecipe.Decode(new ShaderRecipe(7, halves.Key(), false, halves).Encode());
        Assert.NotNull(back);
        Assert.True(halfImage.GetValue(back.Hints) is true);
    }
}
