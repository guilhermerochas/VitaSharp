using System.Reflection;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A small block of values a game draws into a corner of an atlas and reads with the CPU, below and above native scale.
/// Killzone Mercenary reduces its picture's luminance to 30x17 floats, one per pixel of a U8U8U8U8 target of 384x512 at
/// (128, 162), and computes its exposure from them. At 0.75x the block's right edge falls on 118.5 attachment pixels:
/// its last column was not drawn and the game read the clear colour there, 00 00 00 FF, the float -1.7e38. The sum went
/// to minus infinity and the game stayed dark.
/// </summary>
[Collection("guest")]
public sealed class RendererCpuReadBlockTests(GuestMemoryFixture fx)
{
    private const uint BufferBytes = 0x40000;
    private const uint OutputUchar4 = 1;
    private const uint DepthAlways = 0x01C00000;
    private const uint ClipOutside = 0x80000000;
    /// <summary>Black with alpha 1, the clear colour under the block: as a float -1.7e38.</summary>
    private const uint Background = 0xFF000000;
    private const int Frames = 4;
    /// <summary>The exposure of a scaled run may differ from the one at 1x by this much (relative).</summary>
    private const double ExposureMargin = 0.005;
    private const string Mad32Pattern = "11010ppp-nssdercbooo00iga0000kttffhhjjjjjjjlllllllmmmmmmmqqqqqqq";

    private readonly record struct Block(int X, int Y, int Width, int Height);

    /// <summary>How the block's program writes its value.</summary>
    public enum Content
    {
        /// <summary>The value, the same for every pixel; nothing else.</summary>
        Constant,
        /// <summary>The value plus the pixel's x in its tile, in the last bits: every column has its own.</summary>
        PerColumn,
        /// <summary>The value plus the pixel's y in its tile.</summary>
        PerRow,
        /// <summary>The value plus the pixel's tile: x | y &lt;&lt; 8.</summary>
        PerTile,
        /// <summary>The value, and a byte stored to memory at the pixel's tile (Killzone Mercenary's program stores by
        /// its position: VulkanRenderer.KeepTargetNative).</summary>
        StoresByPosition,
    }

    /// <summary><see cref="Blocks"/> of a program that does not store by position. Below native scale a target too large
    /// to be copied back whole (768x512) is still scaled and its block can miss a column: not covered by
    /// KeepBlockTargetNative, which is limited to the targets copied back whole.</summary>
    public static TheoryData<float, int, int, int, int, int, string?> BlocksOfTargetsCopiedWhole()
    {
        TheoryData<float, int, int, int, int, int, string?> data = [];
        foreach (object?[] row in Blocks())
        {
            float scale = (float)row[0]!;
            int targetWidth = (int)row[1]!;
            if (scale >= 1f || targetWidth == 384)
            {
                data.Add(scale, targetWidth, (int)row[2]!, (int)row[3]!, (int)row[4]!, (int)row[5]!, (string?)row[6]);
            }
        }

        return data;
    }

    public static TheoryData<float, int, int, int, int, int, string?> Blocks()
    {
        TheoryData<float, int, int, int, int, int, string?> data = [];
        // the game's block (its right edge on a half pixel at 0.75), one on whole pixels, one with odd edges
        (int X, int Y, int Width, int Height)[] rectangles = [(128, 162, 30, 17), (128, 160, 32, 16), (129, 161, 31, 15)];
        foreach (float scale in new[] { 0.5f, 0.75f, 1f, 2f })
        {
            foreach ((int x, int y, int width, int height) in rectangles)
            {
                // 384x512 is copied back whole, 768x512 only its small drawn rectangles
                data.Add(scale, 384, x, y, width, height, null);
                data.Add(scale, 768, x, y, width, height, null);
            }

            data.Add(scale, 384, 128, 162, 30, 17, "+TileBased");
            data.Add(scale, 768, 128, 162, 30, 17, "+TileBased");
        }

        return data;
    }

    /// <summary>Every value the CPU reads is the one drawn, at every internal resolution, when the program also stores by
    /// its pixel's position (the game's case).</summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(Blocks))]
    public void ABlockOfAProgramThatStoresByPositionReadsBackWhole(float scale, int targetWidth, int x, int y, int width, int height, string? gpuQuirks) =>
        AssertBlock(Content.StoresByPosition, scale, targetWidth, new Block(x, y, width, height), gpuQuirks);

    /// <summary>The same block from a program that stores nothing: the game may read any small block it drew.</summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(BlocksOfTargetsCopiedWhole))]
    public void ABlockOfAPlainProgramReadsBackWhole(float scale, int targetWidth, int x, int y, int width, int height, string? gpuQuirks) =>
        AssertBlock(Content.Constant, scale, targetWidth, new Block(x, y, width, height), gpuQuirks);

    /// <summary>Each column of the block has its own value: filling a missing column with its neighbour's is not enough.</summary>
    [SoftwareVulkanTheory]
    [MemberData(nameof(BlocksOfTargetsCopiedWhole))]
    public void EachPixelOfABlockReadsBackItsOwnValue(float scale, int targetWidth, int x, int y, int width, int height, string? gpuQuirks) =>
        AssertBlock(Content.PerColumn, scale, targetWidth, new Block(x, y, width, height), gpuQuirks);

    /// <summary>
    /// A target drawn whole keeps the internal resolution, and a program that only draws its position (G23, G24, G43)
    /// sees the pixel of the console there: at 1x and above every pixel its own; below, the guest pixel under the centre
    /// of the attachment pixel that covers it. The attachment's own coordinate (4 at x 5, 0.75x) is wrong.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(0.5f, Content.PerColumn)]
    [InlineData(0.5f, Content.PerRow)]
    [InlineData(0.5f, Content.PerTile)]
    [InlineData(0.75f, Content.PerColumn)]
    [InlineData(0.75f, Content.PerRow)]
    [InlineData(0.75f, Content.PerTile)]
    [InlineData(1f, Content.PerColumn)]
    [InlineData(1f, Content.PerRow)]
    [InlineData(1f, Content.PerTile)]
    [InlineData(2f, Content.PerColumn)]
    [InlineData(2f, Content.PerRow)]
    [InlineData(2f, Content.PerTile)]
    public void APixelReadsItsPositionInGuestPixels(float scale, Content content)
    {
        Block whole = new(0, 0, 384, 512);
        uint[] got = [];
        string report = "";
        Run($"cpureadposition{scale}{content}", scale, null, whole.Width, content, scene =>
        {
            for (int frame = 0; frame < 2; frame++)
            {
                scene.Draw(() => scene.FillWithProgram(0));
            }

            got = scene.Read(whole);
        }, inspect: renderer => report = ScaleReport(renderer));

        int GuestPixel(int position) => scale >= 1f ? position : (int)((MathF.Floor((position + 0.5f) * scale) + 0.5f) / scale);
        List<string> wrong = [];
        for (int index = 0; index < got.Length; index++)
        {
            int x = GuestPixel(index % whole.Width);
            int y = GuestPixel(index / whole.Width);
            int want = content == Content.PerColumn ? x & 15 : content == Content.PerRow ? y & 15 : x / 16 | y / 16 << 8;
            if (got[index] != want)
            {
                wrong.Add($"({index % whole.Width}, {index / whole.Width}) {got[index]:X}, want {want:X}");
            }
        }

        Assert.True(wrong.Count == 0, $"{content}, scale {scale}: {wrong.Count} of {got.Length} pixels wrong: {string.Join("; ", wrong.Take(4))}");
        // the F8 report names the case
        Assert.Equal(scale < 1f, report.Contains("2 draws of 1 programs read the pixel position on a scaled target", StringComparison.Ordinal));
        Assert.DoesNotContain("kept native", report, StringComparison.Ordinal);
    }

    /// <summary>
    /// The whole loop: a dark picture of three parts is reduced to the block (one float per pixel), the CPU averages the
    /// floats, sets the exposure, and the next frame's picture is drawn with it. The exposure settles on the one of
    /// native scale within <see cref="ExposureMargin"/>. With one column of the clear colour in the block the average is
    /// far below zero and the exposure stays at its lowest.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(1f, Content.StoresByPosition)]
    [InlineData(0.5f, Content.StoresByPosition)]
    [InlineData(0.75f, Content.StoresByPosition)]
    [InlineData(2f, Content.StoresByPosition)]
    [InlineData(0.5f, Content.Constant)]
    [InlineData(0.75f, Content.Constant)]
    public void TheExposureOfADarkPictureIsTheOneOfNativeScale(float scale, Content content)
    {
        const float MiddleGrey = 0.18f;
        const float LowestExposure = 1f;
        const float HighestExposure = 16f;
        const int Parts = 3;
        float[] luminance = [0.01f, 0.02f, 0.06f];
        Block block = new(128, 162, 30, 17);
        float exposure = LowestExposure;
        float shown = 0;
        Run($"cpureadloop{scale}{content}", scale, null, 384, content, scene =>
        {
            for (int frame = 0; frame < Frames; frame++)
            {
                float used = exposure;
                scene.Draw(() =>
                {
                    scene.Fill();
                    for (int part = 0; part < Parts; part++)
                    {
                        Block piece = new(block.X + part * block.Width / Parts, block.Y, block.Width / Parts, block.Height);
                        scene.Rectangle(piece, BitConverter.SingleToUInt32Bits(luminance[part]));
                    }

                    // the picture with the exposure of the frame before, as one pixel value in the atlas's first corner
                    scene.Rectangle(new Block(0, 0, 64, 64), BitConverter.SingleToUInt32Bits(luminance[2] * used));
                });
                float[] values = scene.Read(block).Select(BitConverter.UInt32BitsToSingle).ToArray();
                double average = values.Average(value => (double)value);
                exposure = Math.Clamp((float)(MiddleGrey / average), LowestExposure, HighestExposure);
                if (average <= 0)
                {
                    exposure = LowestExposure;
                }

                shown = BitConverter.UInt32BitsToSingle(scene.Read(new Block(32, 32, 1, 1))[0]);
            }
        });

        double native = MiddleGrey / luminance.Average(value => (double)value);
        Assert.True(Math.Abs(exposure - native) <= native * ExposureMargin, $"scale {scale}, {content}: exposure {exposure}, at native scale {native}");
        double wantShown = luminance[2] * native;
        Assert.True(Math.Abs(shown - wantShown) <= wantShown * ExposureMargin, $"scale {scale}, {content}: the last frame shows {shown}, want {wantShown}");
    }

    /// <summary>
    /// Which targets leave the internal resolution below native: one with a draw limited to a small block, and no other.
    /// A scene drawn whole keeps its scale (the cost of the rule is the atlas only), also in a target as small as a
    /// block, and so does a target whose scene loads its depth, which it shares with scaled scenes.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(0.75f, 384, true, false, true)]
    [InlineData(0.5f, 384, true, false, true)]
    [InlineData(0.75f, 384, false, false, false)]
    [InlineData(0.75f, 384, true, true, false)]
    [InlineData(0.75f, 64, false, false, false)]
    [InlineData(0.75f, 768, true, false, false)]
    [InlineData(1f, 384, true, false, false)]
    [InlineData(2f, 384, true, false, false)]
    public void OnlyATargetWithASmallBlockIsKeptNative(float scale, int targetWidth, bool block, bool depthLoaded, bool native)
    {
        string report = "";
        Run($"cpureadnative{scale}{targetWidth}{block}{depthLoaded}", scale, null, targetWidth, Content.Constant, scene =>
        {
            for (int frame = 0; frame < Frames; frame++)
            {
                scene.Draw(() =>
                {
                    scene.Fill();
                    if (block)
                    {
                        scene.Rectangle(new Block(128, 162, 30, 17), 0x3F000000);
                    }
                });
            }
        }, depthLoaded, renderer => report = ScaleReport(renderer));

        Assert.DoesNotContain("pixel position", report, StringComparison.Ordinal);

        Assert.Equal(native, report.Contains("(1 targets kept native)", StringComparison.Ordinal));
        Assert.Equal(native, report.Contains("kept native", StringComparison.Ordinal));
        if (native)
        {
            // the first scene is still scaled; each of the others renders the whole atlas at the guest's size
            long extra = (long)(targetWidth * 512 * (1 - scale * scale)) * (Frames - 1) / 1000;
            Assert.Contains($"{Frames - 1} scenes on them with {extra} k pixels more", report, StringComparison.Ordinal);
        }
    }

    /// <summary>The F8 report of a scaled run shows the 30x17 block of (128,162) as it arrived in memory, one column short
    /// (and one row early: guest row 161 reads the attachment row that 162 does), and the invalid values next to it; a picture drawn whole, or the atlas at guest size, shows nothing.</summary>
    [SoftwareVulkanTheory]
    [InlineData(0.75f, false, "29x18 at (128,161)")]
    [InlineData(0.75f, true, null)]
    [InlineData(1f, false, null)]
    public void TheReportShowsTheFloatBlocksOfScaledTargets(float scale, bool keepNative, string? block)
    {
        string report = "";
        DebugMode.CaptureStarted(); // as the F8 capture does
        try
        {
            Run($"cpureadreport{scale}{keepNative}", scale, null, 384, Content.Constant, scene =>
            {
                scene.Draw(scene.Fill);
                for (int frame = 0; frame < Frames; frame++)
                {
                    scene.Draw(() =>
                    {
                        scene.Fill();
                        scene.Rectangle(new Block(128, 162, 30, 17), 0x3F000000);
                    });
                }
            }, inspect: renderer => report = (string)typeof(VulkanRenderer).GetMethod("FloatBlockReport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, null)!, keepBlocks: keepNative);
        }
        finally
        {
            DebugMode.CaptureStopped();
        }

        if (block == null)
        {
            // at guest size from the second scene with the block on: at most the first one is counted
            Assert.True(report.Length == 0 || report.Contains("targets: 1 with", StringComparison.Ordinal), report);
            return;
        }

        Assert.Contains($"targets: {Frames} with ", report, StringComparison.Ordinal);
        Assert.Contains($"last {block} of 0x", report, StringComparison.Ordinal);
        Assert.Contains($"384x512, {29 * 18} values, {64 * 64 - 29 * 18} NaN, infinite or below -1e30 in the 64x64", report, StringComparison.Ordinal);
    }

    /// <summary>What counts as a float block: not 8-bit colours, not a few stray values.</summary>
    [Fact]
    public void OnlyPlausibleFloatsMakeABlock()
    {
        const int Side = 16;
        uint[] words = new uint[Side * Side];
        Array.Fill(words, Background);
        Assert.Null(VulkanRenderer.FindFloatBlock(words, Side));
        Array.Fill(words, 0x80604020u);
        Assert.Null(VulkanRenderer.FindFloatBlock(words, Side));

        Array.Fill(words, Background);
        for (int row = 2; row < 7; row++)
        {
            for (int column = 3; column < 8; column++)
            {
                words[row * Side + column] = BitConverter.SingleToUInt32Bits(0.25f + column);
            }
        }

        words[4 * Side + 5] = 0x7FC00000; // a NaN inside
        Assert.Equal(new VulkanRenderer.FloatBlock(3, 2, 5, 5, 24, Side * Side - 24), VulkanRenderer.FindFloatBlock(words, Side));
        Array.Fill(words, Background, 3 * Side, 13 * Side);
        Assert.Null(VulkanRenderer.FindFloatBlock(words, Side)); // five values left
    }

    private static string ScaleReport(VulkanRenderer renderer) =>
        (string)typeof(VulkanRenderer).GetMethod("ResScaleReport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(renderer, null)!;

    private void AssertBlock(Content content, float scale, int targetWidth, Block block, string? gpuQuirks)
    {
        uint value = BitConverter.SingleToUInt32Bits(0.734375f);
        uint[] got = [];
        Run($"cpuread{content}{scale}{targetWidth}{block.X}{block.Width}{gpuQuirks}", scale, gpuQuirks, targetWidth, content, scene =>
        {
            // the target may change its size from the second scene on: the last frame is the one that counts
            for (int frame = 0; frame < Frames; frame++)
            {
                scene.Draw(() =>
                {
                    scene.Fill();
                    scene.Rectangle(block, value);
                });
            }

            got = scene.Read(block);
        });

        List<string> wrong = [];
        for (int index = 0; index < got.Length; index++)
        {
            int column = index % block.Width;
            uint want = content == Content.PerColumn ? value + (uint)((block.X + column) & 15) : value;
            if (got[index] != want)
            {
                wrong.Add($"({column}, {index / block.Width}) {got[index]:X8} = {BitConverter.UInt32BitsToSingle(got[index])}, want {want:X8}");
            }
        }

        Assert.True(wrong.Count == 0, $"{content}, scale {scale}, target {targetWidth}x512, block {block}, GPU quirks {gpuQuirks ?? "of the device"}: "
            + $"{wrong.Count} of {got.Length} values wrong: {string.Join("; ", wrong.Take(4))}");
    }

    // ------------------------------------------------------------------ the scenes

    private sealed class Scene(HleHarness harness, Gxm gxm, RendererTextureTests.Workload workload, uint target, uint surface, uint depth, uint data,
        uint values, uint plain, uint blockProgram, int width, int height)
    {
        private uint _used;

        /// <summary>One scene on the atlas, ended and waited for: what it rendered is in guest memory.</summary>
        public void Draw(Action draws)
        {
            _used = 0;
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, target, 0u, 0u, 0u, surface, depth));
            draws();
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            harness.Emu.Gpu.WaitIdle();
        }

        public void Fill() => Rectangle(new Block(0, 0, width, height), Background, plain, wholeClip: true);

        /// <summary>The whole target drawn by the program of the block.</summary>
        public void FillWithProgram(uint value) => Rectangle(new Block(0, 0, width, height), value, blockProgram, wholeClip: true);

        /// <summary>The block as games draw it: the region clip around its 64x64 cells, the quad on its pixels.</summary>
        public void Rectangle(Block block, uint value) => Rectangle(block, value, blockProgram, wholeClip: false);

        private void Rectangle(Block block, uint value, uint program, bool wholeClip)
        {
            const int Cell = 64;
            uint buffer = values + _used * BufferBytes;
            _used++;
            GuestMemory.W32(buffer, value);
            uint vertices = harness.Alloc(6 * 16);
            float left = block.X * 2f / width - 1;
            float right = (block.X + block.Width) * 2f / width - 1;
            float top = 1 - block.Y * 2f / height;
            float bottom = 1 - (block.Y + block.Height) * 2f / height;
            float[] corners = [left, top, right, top, left, bottom, right, top, right, bottom, left, bottom];
            for (uint corner = 0; corner < 6; corner++)
            {
                GuestMemory.Write(vertices + corner * 16, corners[corner * 2]);
                GuestMemory.Write(vertices + corner * 16 + 4, corners[corner * 2 + 1]);
                GuestMemory.Write(vertices + corner * 16 + 8, 0.5f);
                GuestMemory.Write(vertices + corner * 16 + 12, 1f);
            }

            uint indices = harness.Alloc(12);
            for (uint index = 0; index < 6; index++)
            {
                GuestMemory.Write(indices + index * 2, (ushort)index);
            }

            int clipX = wholeClip ? 0 : block.X / Cell * Cell;
            int clipY = wholeClip ? 0 : block.Y / Cell * Cell;
            int clipWidth = wholeClip ? width : Cell;
            int clipHeight = wholeClip ? height : Cell;
            Invoke(gxm, "sceGxmSetRegionClip", workload.Ctx, ClipOutside, (uint)clipX, (uint)clipY, (uint)(clipX + clipWidth - 1), (uint)(clipY + clipHeight - 1));
            Invoke(gxm, "sceGxmSetViewport", workload.Ctx, width / 2f, width / 2f, height / 2f, height / -2f, 0.5f, 0.5f);
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, program);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
            Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, buffer));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, indices, 6u));
        }

        /// <summary>The block's words as the CPU finds them in the surface's memory.</summary>
        public uint[] Read(Block block)
        {
            uint[] words = new uint[block.Width * block.Height];
            for (int row = 0; row < block.Height; row++)
            {
                for (int column = 0; column < block.Width; column++)
                {
                    words[row * block.Width + column] = GuestMemory.R32(data + (uint)(((block.Y + row) * width + block.X + column) * 4));
                }
            }

            return words;
        }
    }

    private static byte[] BlockGxp(Content content)
    {
        ulong load = RendererMemoryStoreTests.LoadWordToPa0(0);
        switch (content)
        {
            case Content.PerColumn:
            case Content.PerRow:
            case Content.PerTile:
                int register = content == Content.PerColumn ? GlobalRegisters.QuadrantX : content == Content.PerRow ? GlobalRegisters.TileY : GlobalRegisters.TileXY;
                // I32MAD2 pa0 = pa0 * #1 + the register
                ulong position = UsseEncoding.Encode(Mad32Pattern, ('r', 1), ('c', 1), ('k', 1), ('t', 2), ('f', 2), ('h', 1), ('m', 1),
                    ('q', 0x40 | (uint)register));
                return RendererMemoryStoreTests.BufferProgramGxp([load, position, RendererMemoryStoreTests.s_movPa0ToO0], nativeColour: true);
            case Content.StoresByPosition:
                const uint StoresAt = 0x4000; // past the value, whatever the tile
                byte[] gxp = RendererMemoryStoreTests.BufferProgramGxp([.. RendererStencilMemoryTests.StorePerTileCode(), load, RendererMemoryStoreTests.s_movPa0ToO0], nativeColour: true);
                RendererMemoryStoreTests.OffsetLiteral(gxp, 0xE8, StoresAt);
                return gxp;
            default:
                return RendererMemoryStoreTests.ReadingGxp(0);
        }
    }

    private void Run(string tag, float scale, string? gpuQuirks, int targetWidth, Content content, Action<Scene> scenes, bool depthLoaded = false, Action<VulkanRenderer>? inspect = null, bool keepBlocks = true)
    {
        int height = targetWidth < 384 ? targetWidth : 512;
        const uint Buffers = 8;
        bool before = VulkanRenderer.KeepBlockTargets;
        VulkanRenderer.KeepBlockTargets = keepBlocks;
        using IDisposable driver = SoftwareVulkan.Use();
        VulkanRenderer renderer = new(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = false,
            AsyncPipelines = false,
            GpuQuirks = gpuQuirks,
            ResScale = scale,
        });
        using HleHarness harness = new(fx, tag);
        uint data = fx.Memory.Alloc((uint)(targetWidth * height * 4), "cpureadatlas", MemoryRegion.Cdram);
        uint depthData = fx.Memory.Alloc((uint)(targetWidth * height * 4), "cpureaddepth", MemoryRegion.Cdram);
        uint values = fx.Memory.Alloc(BufferBytes * Buffers, "cpureadvalues", MemoryRegion.Cdram);
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            RendererTextureTests.Workload workload = new(harness);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint parameters = harness.Alloc(0x14);
                uint result = harness.Word(0);
                GuestMemory.Write(parameters + 4, (ushort)targetWidth);
                GuestMemory.Write(parameters + 6, (ushort)height);
                GuestMemory.Write(parameters + 8, (ushort)1);
                Assert.Equal(0, Call(gxm, "sceGxmCreateRenderTarget", parameters, new Ptr<uint>(result)));
                uint target = GuestMemory.R32(result);
                uint surface = harness.Alloc(0x40);
                Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, (uint)targetWidth, (uint)height, (uint)targetWidth, data));
                uint depth = 0;
                if (depthLoaded)
                {
                    depth = harness.Alloc(0x20);
                    Assert.Equal(0, Call(gxm, "sceGxmDepthStencilSurfaceInit", depth, 0x00044000u, 0u, (uint)targetWidth, depthData, 0u));
                    Invoke(gxm, "sceGxmDepthStencilSurfaceSetForceLoadMode", depth, 2u);
                }

                uint plain = workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingGxp(0), OutputUchar4);
                uint block = workload.CreateFragmentProgram(BlockGxp(content), OutputUchar4);
                scenes(new Scene(harness, gxm, workload, target, surface, depth, data, values, plain, block, targetWidth, height));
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
            VulkanRenderer.KeepBlockTargets = before;
            fx.Memory.Free(values);
            fx.Memory.Free(depthData);
            fx.Memory.Free(data);
        }
    }
}
