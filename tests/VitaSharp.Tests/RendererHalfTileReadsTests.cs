using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>What happens in the middle of a run of half-float draws: reads of the scene's own surfaces, partial colour
/// masks, too many runs, no memory for the image, and no garbage.</summary>
public sealed partial class RendererHalfTileTests
{
    /// <summary>3/1024 is 0.75/255: in 8 bits each draw adds one.</summary>
    private const uint ThreeTiny = 0x1A00;

    /// <summary>A linear 64x64 texture over guest memory.</summary>
    private static uint TextureOver(Stage stage, uint data, uint format)
    {
        uint texture = stage.Harness.Alloc(16);
        Assert.Equal(0, Call(stage.Gxm, "sceGxmTextureInitLinear", texture, data, format, (uint)W, (uint)H, 1u));
        return texture;
    }

    /// <summary>A draw that samples the scene's own colour surface finds what the renderer without runs shows it: the run
    /// is stored first.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("+TileBased")]
    public void SamplingTheScenesOwnSurfaceStoresTheRunFirst(string? gpuQuirks)
    {
        Outcome Scene(bool enabled) => Run("halfown", new Setup(gpuQuirks, Enabled: enabled), stage =>
        {
            uint add = stage.Program(AddGxp(Quarter));
            uint own = TextureOver(stage, stage.Workload.Data, (uint)TexBase.U8U8U8U8);
            stage.Scene(() =>
            {
                stage.Draw(add);
                Assert.Equal(0, Call(stage.Gxm, "sceGxmSetFragmentTexture", stage.Workload.Ctx, 3u, own));
                stage.Draw(stage.Workload.Fp);
                stage.Draw(add);
            });
        });

        Outcome on = Scene(enabled: true), off = Scene(enabled: false);
        Assert.Equal(off.Single(), on.Single());
        Assert.Equal(2, on.Runs);
    }

    /// <summary>A texture over the scene's own surface, bound to a draw that writes no colour, finds the bytes so far; the
    /// registers keep their half floats, as reading memory does nothing to the tile: 2.0 times 0.25 is still 0.5 (begun
    /// again from the stored bytes, 0.25). Killzone Mercenary adds its glow so.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void ReadingTheScenesOwnSurfaceDoesNotRoundTheRun(string? gpuQuirks)
    {
        long stores = -1;
        Outcome outcome = Run("halfownkept", new Setup(gpuQuirks), stage =>
        {
            uint add = stage.Program(AddGxp(Two)), multiply = stage.Program(MultiplyGxp(Quarter));
            uint own = TextureOver(stage, stage.Workload.Data, (uint)TexBase.U8U8U8U8);
            stage.Scene(() =>
            {
                stage.Draw(add);
                stage.DrawWithoutColour(own);
                stage.Draw(multiply);
            });
            stage.Finish();
            stores = Field("_halfTileStores")?.GetValue(stage.Renderer) is int count ? count : -1;
        });
        Assert.InRange((int)outcome.Single(), 127, 128);
        Assert.Equal(1, outcome.Runs);
        Assert.Equal(2, stores); // before the read and at the end of the scene
    }

    /// <summary>Draws that write no colour leave nothing to store: a second read of the surface does not copy it again.</summary>
    [SoftwareVulkanFact]
    public void DrawsWithoutColourAreNotStored()
    {
        long stores = -1;
        Outcome outcome = Run("halfnocolour", new Setup(), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny));
            uint own = TextureOver(stage, stage.Workload.Data, (uint)TexBase.U8U8U8U8);
            stage.Scene(() =>
            {
                stage.Draw(add, 8);
                stage.DrawWithoutColour(own);
                stage.DrawWithoutColour(own);
            });
            stage.Finish();
            stores = Field("_halfTileStores")?.GetValue(stage.Renderer) is int count ? count : -1;
        });
        Assert.Equal(2, outcome.Single());
        Assert.Equal(1, outcome.Runs);
        Assert.Equal(1, stores);
    }

    /// <summary>A draw with fixed blending in the middle of a run blends in the surface's 8 bits, after the run is stored:
    /// 3/1024 (1/255), plus 1/255, plus 3/1024 is 3/255. One run over all three would give 2.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void AFixedBlendInTheMiddleOfARunFindsTheStoredColour(string? gpuQuirks)
    {
        const uint AddOneOne = 0x1111110F; // SceGxmBlendInfo: mask RGBA, ADD, ONE and ONE for colour and alpha
        Outcome outcome = Run("halfblend", new Setup(gpuQuirks), stage =>
        {
            uint texels = stage.Harness.Alloc(W * H * 4);
            for (uint i = 0; i < W * H; i++)
            {
                GuestMemory.W32(texels + i * 4, 0x01010101);
            }

            uint add = stage.Program(AddGxp(Tiny));
            uint blended = stage.Program(RendererTextureTests.SamplingFragmentGxp(), Declared, AddOneOne);
            uint texture = TextureOver(stage, texels, (uint)TexBase.U8U8U8U8);
            stage.Scene(() =>
            {
                Assert.Equal(0, Call(stage.Gxm, "sceGxmSetFragmentTexture", stage.Workload.Ctx, 3u, texture));
                stage.Draw(add, 3);
                stage.Draw(blended);
                stage.Draw(add, 3);
            });
        });
        Assert.Equal(3, outcome.Single());
        Assert.Equal(2, outcome.Runs);
    }

    /// <summary>A read of the scene's own depth or stencil plane between two draws of a run copies that plane, not the
    /// colour: the run goes on. Stored there, 4/1024 twice would still give 2, but two runs.</summary>
    [SoftwareVulkanTheory]
    [InlineData(false, 1f, null)]
    [InlineData(false, 0.75f, null)]
    [InlineData(true, 1f, null)]
    [InlineData(true, 0.75f, null)]
    [InlineData(true, 2f, null)]
    [InlineData(true, 1f, "+TileBased")]
    public void ReadingTheScenesDepthOrStencilLeavesTheRunOpen(bool stencil, float scale, string? gpuQuirks)
    {
        const uint FormatS8 = 0x00022000, FormatS8D24 = 0x01266000, ForceStore = 4;
        const uint TextureU8 = 0x3000; // SCE_GXM_TEXTURE_FORMAT_U8_RRRR
        uint plane = fx.Memory.Alloc(W * H * 4, "halfplane", MemoryRegion.Cdram);
        try
        {
            int planeTextures = 0;
            Outcome outcome = Run("halfdepth", new Setup(gpuQuirks, scale), stage =>
            {
                uint surface = stage.Harness.Alloc(0x20);
                Assert.Equal(0, Call(stage.Gxm, "sceGxmDepthStencilSurfaceInit", surface, stencil ? FormatS8 : FormatS8D24, 0u, (uint)W, stencil ? 0u : plane, stencil ? plane : 0u));
                Invoke(stage.Gxm, "sceGxmDepthStencilSurfaceSetForceStoreMode", surface, ForceStore);
                uint texture = TextureOver(stage, plane, stencil ? TextureU8 : (uint)TexBase.X8U24);
                uint add = stage.Program(AddGxp(Tiny));
                stage.Scene(() => stage.DrawWithoutColour(stage.Workload.Textures[0]), surface);
                stage.Scene(() =>
                {
                    stage.Draw(add, 4);
                    stage.DrawWithoutColour(texture);
                    stage.Draw(add, 4);
                }, surface);
                stage.Finish();
                planeTextures = ((ICollection)Field("_stencilTextures")!.GetValue(stage.Renderer)!).Count;
            });
            Assert.Equal(2, outcome.Single());
            Assert.Equal(1, outcome.Runs);
            Assert.Equal(stencil ? 1 : 0, planeTextures);
        }
        finally
        {
            fx.Memory.Free(plane);
        }
    }

    /// <summary>A scene that keeps breaking its runs copies the surface eight times at most: the first eight runs of
    /// 3/1024 add one each, the draws after them round every 1/1024 away.</summary>
    [SoftwareVulkanFact]
    public void RunsBeyondTheEighthBlendInEightBits()
    {
        Outcome outcome = Run("halfmany", new Setup(), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny)), bytes = stage.Program(NativeHalfGxp([], ParamType.U8), Uchar4);
            stage.Scene(() =>
            {
                for (int i = 0; i < 10; i++)
                {
                    stage.Draw(add, 3);
                    stage.Draw(bytes);
                }
            });
        });
        Assert.Equal(8, outcome.Single());
        Assert.Equal(8, outcome.Runs);
    }

    /// <summary>Draws that write only red, green and blue add up there and leave alpha as it was.</summary>
    [SoftwareVulkanTheory]
    [InlineData(null)]
    [InlineData("-RasterizationOrderColor")]
    [InlineData("+TileBased")]
    public void APartialColourMaskKeepsTheOtherChannels(string? gpuQuirks)
    {
        const byte RedGreenBlue = 0xE; // SCE_GXM_COLOR_MASK_R | G | B
        Outcome outcome = Run("halfmask", new Setup(gpuQuirks, StartWord: 0x40000000), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny), blendInfo: RedGreenBlue);
            stage.Scene(() => stage.Draw(add, 8));
        });
        Assert.All(outcome.Words, word => Assert.Equal(0x40020202u, word));
        Assert.Equal(1, outcome.Runs);
    }

    /// <summary>Without GPU memory for the image the draws blend in the surface's 8 bits, as before: none is dropped.</summary>
    [SoftwareVulkanFact]
    public void WithoutMemoryForTheImageTheDrawsBlendInEightBits()
    {
        long counted = -1;
        Outcome outcome = Run("halfoom", new Setup(Enabled: false), stage =>
        {
            uint add = stage.Program(AddGxp(ThreeTiny));
            stage.Scene(() => stage.Draw(add)); // everything the draws need in 8 bits exists from here on
            stage.Finish();
            Field("_halfTileOn")?.SetValue(stage.Renderer, true);
            var core = (VkCore)Field("_core")!.GetValue(stage.Renderer)!;
            UseUpTheImageMemory(stage.Renderer, core);
            stage.Scene(() => stage.Draw(add, 4));
            stage.Finish();
            counted = Field("_statHalfTileNoMemory")?.GetValue(stage.Renderer) is long scenes ? scenes : -1;
            SetBudgetCap(core, 0); // the picture read back for the test needs memory again
        });
        Assert.Equal(5, outcome.Single());
        Assert.Equal(1, counted);
        Assert.True(outcome.Runs <= 0, $"{outcome.Runs} half-float runs");
        Assert.Equal(0, outcome.Images);
    }

    /// <summary>No page of image memory has room left and no new one can be had.</summary>
    private static void UseUpTheImageMemory(VulkanRenderer renderer, VkCore core)
    {
        var pool = (ImageMemoryPool)Field("_imagePool")!.GetValue(renderer)!;
        core.Reclaim = null;
        SetBudgetCap(core, 1);
        for (ulong size = 16ul << 20; size >= 256; size /= 2)
        {
            try
            {
                while (true)
                {
                    pool.Allocate(new Silk.NET.Vulkan.MemoryRequirements { Size = size, Alignment = 256, MemoryTypeBits = uint.MaxValue }, MemCat.Other);
                }
            }
            catch (VkOutOfMemoryException)
            {
                // no room for this size: the next smaller one
            }
        }
    }

    private static void SetBudgetCap(VkCore core, ulong bytes) => typeof(VkCore).GetField(nameof(VkCore.BudgetCap))!.SetValue(core, bytes);

    /// <summary>Once its image and pipelines exist, a scene with runs allocates nothing more on the GPU worker than the
    /// same scene without them (with pixel interlock each of these draws makes a framebuffer, with and without runs).</summary>
    [SoftwareVulkanFact]
    public void SteadyRunsAllocateNothing()
    {
        const int WarmScenes = 12, MeasuredScenes = 30;
        long allocated = -1;
        Outcome Measure(bool enabled) => Run("halfalloc", new Setup(Enabled: enabled), stage =>
        {
            uint add = stage.Program(AddGxp(Tiny)), bytes = stage.Program(NativeHalfGxp([], ParamType.U8), Uchar4);
            void Scenes(int count)
            {
                for (int i = 0; i < count; i++)
                {
                    stage.Scene(() =>
                    {
                        stage.Draw(add, 2);
                        stage.Draw(bytes);
                        stage.Draw(add, 2);
                    });
                    stage.Present(); // a frame per scene, as in a game: what a frame holds is given back
                }

                stage.Finish();
            }

            StrongBox<long> drawSite = AllocLedger.Site("GPU worker DrawCommand");
            Scenes(WarmScenes);
            long before = Interlocked.Read(ref drawSite.Value);
            Scenes(MeasuredScenes);
            allocated = Interlocked.Read(ref drawSite.Value) - before;
        });

        Measure(enabled: false);
        long without = allocated;
        Outcome outcome = Measure(enabled: true);
        // (the draws of this workload allocate the same without runs, a framebuffer per draw with interlock; the runs
        // themselves add nothing)
        Assert.Equal(without, allocated);
        Assert.Equal(2 * (WarmScenes + MeasuredScenes), outcome.Runs);
    }
}
