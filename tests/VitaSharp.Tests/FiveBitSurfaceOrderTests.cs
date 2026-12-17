using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// U5U6U5 and U1U5U5U5 colour surfaces keep the field order of their format (gxm.h names the fields from the top bits
/// down) wherever the pixels meet memory or a texture: the CPU reading the surface, a texture over it in its own and in
/// the other orders, blending and colour masks over what the CPU stored, a draw over the whole surface and a transfer out
/// of it. Until 14/12/2026 U5U6U5_BGR was stored as RGB and the ABGR, RGBA and BGRA orders of U1U5U5U5 as ARGB.
/// </summary>
[Collection("guest")]
public sealed class FiveBitSurfaceOrderTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const uint Size = 64, Pixels = Size * Size;
    private const uint DepthAlways = 0x00E00000u;
    /// <summary>SceGxmBlendInfo words: ONE + ONE in every component, and no blending with only red written.</summary>
    private const uint Additive = 0x1111110F, RedOnly = 0x00000002;
    /// <summary>A different value in each component: R 0xFF, G 0x84, B 0x42, A 0xFF.</summary>
    private const uint Drawn = 0xFF4284FF;

    /// <summary>A surface format, the shift of each field and the width of green and alpha, from gxm.h.</summary>
    private sealed record Surface(string Name, uint ColorFormat, int Red, int Green, int Blue, int Alpha, int GreenBits, int AlphaBits)
    {
        public bool IsU5U6U5 => AlphaBits == 0;

        public uint Order => (ColorFormat >> 20) & 3;

        /// <summary>An order R5G6B5 and A1R5G5B5 do not hold.</summary>
        public bool Reordered => ColorFormat is not (0x30100000 or 0x40100000);

        /// <summary>The pixel of 5-bit red and blue, full-width green and 1-bit alpha.</summary>
        public ushort Pack(int red, int green, int blue, int alpha) =>
            (ushort)(red << Red | green << Green | blue << Blue | (AlphaBits == 0 ? 0 : alpha << Alpha));

        /// <summary>An 0xAABBGGRR colour as the surface stores it.</summary>
        public ushort Store(uint color) => Pack(Quantize(color & 0xFF, 5), Quantize(color >> 8 & 0xFF, GreenBits), Quantize(color >> 16 & 0xFF, 5), (int)(color >> 31));

        private static int Quantize(uint value, int bits) => (int)((value * ((1u << bits) - 1) + 127) / 255);

        /// <summary>What a texture with this format's fields reads of <paramref name="pixel"/>, as 0xAABBGGRR.</summary>
        public uint Read(ushort pixel)
        {
            uint Field(int shift, int bits) => (uint)((pixel >> shift & (1 << bits) - 1) * 255 / ((1 << bits) - 1));
            return Field(Red, 5) | Field(Green, GreenBits) << 8 | Field(Blue, 5) << 16 | (AlphaBits == 0 ? 0xFFu : Field(Alpha, 1)) << 24;
        }
    }

    private static readonly Surface[] s_surfaces =
    [
        new("U5U6U5_BGR", 0x30000000, 0, 5, 11, 0, 6, 0),
        new("U5U6U5_RGB", 0x30100000, 11, 5, 0, 0, 6, 0),
        new("U1U5U5U5_ABGR", 0x40000000, 0, 5, 10, 15, 5, 1),
        new("U1U5U5U5_ARGB", 0x40100000, 10, 5, 0, 15, 5, 1),
        new("U5U5U5U1_RGBA", 0x40200000, 11, 6, 1, 0, 5, 1),
        new("U5U5U5U1_BGRA", 0x40300000, 1, 6, 11, 0, 5, 1),
    ];

    /// <summary>The machine's GPU, with the formats it renders.</summary>
    [MachineVulkanFact]
    public void EveryOrderIsKeptOnTheMachinesGpu()
    {
        Run();
    }

    /// <summary>The software device (the one CI has).</summary>
    [SoftwareVulkanFact]
    public void EveryOrderIsKeptOnTheSoftwareDevice()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        Run();
    }

    /// <summary>The images of a GPU that cannot render an order's own format (R5G6B5 or A1R5G5B5 with the fields
    /// reordered, else RGBA8) store every pixel they load unchanged; checked without a device.</summary>
    [Fact]
    public void TheConvertedImagesStoreEveryPixelTheyLoad()
    {
        ushort[] pixels = Enumerable.Range(0, 0x10000).Select(value => (ushort)value).ToArray(), stored = new ushort[pixels.Length];
        byte[] rgba8 = new byte[pixels.Length * 4];
        foreach (Surface surface in s_surfaces.Where(surface => surface.Reordered))
        {
            Formats.FiveBitFields fields = Formats.FiveBitFieldsOf(surface.ColorFormat);
            Assert.Equal((surface.Red, surface.Green, surface.Blue, surface.GreenBits, surface.AlphaBits), (fields.Red, fields.Green, fields.Blue, fields.GreenBits, fields.AlphaBits));
            VulkanRenderer.FiveBitToRgba8(pixels, rgba8, in fields);
            VulkanRenderer.Rgba8ToFiveBit(rgba8, stored, in fields);
            Assert.Equal(pixels, stored);
            Silk.NET.Vulkan.Format host = surface.IsU5U6U5 ? Silk.NET.Vulkan.Format.R5G6B5UnormPack16 : Silk.NET.Vulkan.Format.A1R5G5B5UnormPack16;
            Formats.FiveBitFields hostFields = Formats.HostFiveBitFields(surface.ColorFormat);
            ushort[] image = new ushort[pixels.Length];
            VulkanRenderer.ReorderFiveBit(pixels, image, in fields, in hostFields);
            VulkanRenderer.ReorderFiveBit(image, stored, in hostFields, in fields);
            Assert.Equal(pixels, stored);
            Surface hostSurface = s_surfaces.Single(other => !other.Reordered && other.IsU5U6U5 == surface.IsU5U6U5);
            Assert.Equal(hostSurface.Store(Drawn), image[surface.Store(Drawn)]);
            Assert.Equal("load FiveBitReordered store ReorderFiveBit", VulkanRenderer.SurfaceMemoryPath(surface.ColorFormat, host));
            Assert.Equal("load FiveBitWidened store Rgba8ToFiveBit", VulkanRenderer.SurfaceMemoryPath(surface.ColorFormat, Silk.NET.Vulkan.Format.R8G8B8A8Unorm));
        }

        // the orders R5G6B5 and A1R5G5B5 hold are copied as they are, as before
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(0x30100000, Silk.NET.Vulkan.Format.R5G6B5UnormPack16));
        Assert.Equal("load Raw store None", VulkanRenderer.SurfaceMemoryPath(0x40100000, Silk.NET.Vulkan.Format.A1R5G5B5UnormPack16));
    }

    /// <summary>A GPU dump recorded when every order was stored as RGB and ARGB starts its replay with the same colours:
    /// its targets are taken, not left as in guest memory.</summary>
    [SoftwareVulkanFact]
    public void ADumpOfTheOldOrderKeepsItsTargets()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "fivebitdump");
        using var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false });
        foreach (Surface surface in s_surfaces)
        {
            Surface old = s_surfaces.Single(other => !other.Reordered && other.IsU5U6U5 == surface.IsU5U6U5);
            Silk.NET.Vulkan.Format recorded = surface.IsU5U6U5 ? Silk.NET.Vulkan.Format.R5G6B5UnormPack16 : Silk.NET.Vulkan.Format.A1R5G5B5UnormPack16;
            uint address = harness.Alloc(Pixels * 2);
            var state = new Core.Gpu.DumpBuffer();
            foreach (uint value in new uint[] { 2, 1, address, Size, Size, surface.ColorFormat, Size, (uint)recorded, 2, Size, Size, BitConverter.SingleToUInt32Bits(1f) })
            {
                state.U32(value);
            }

            for (uint index = 0; index < Pixels; index++)
            {
                state.U16(old.Store(Drawn));
            }

            renderer.ImportDumpState(state.Span);
            byte[] exported = renderer.ExportDumpState()!;
            int target = 8;
            while (BitConverter.ToUInt32(exported, target) != address)
            {
                target += 40 + (int)(BitConverter.ToUInt32(exported, target + 24) * BitConverter.ToUInt32(exported, target + 28) * BitConverter.ToUInt32(exported, target + 32));
            }

            bool kept = BitConverter.ToInt32(exported, target + 20) == (int)recorded;
            Assert.Equal(kept ? old.Store(Drawn) : surface.Store(Drawn), BitConverter.ToUInt16(exported, target + 40));
        }
    }

    private void Run()
    {
        using var harness = new HleHarness(fixture, "fivebit");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false });
        output.WriteLine($"device: {renderer.DeviceName}");
        var failures = new List<string>();
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(harness);
            try
            {
                harness.Emu.Running = true;
                uint additive = workload.CreateBlendedProgram(Additive), redOnly = workload.CreateBlendedProgram(RedOnly);
                foreach (Surface surface in s_surfaces)
                {
                    Check(harness, workload, surface, additive, redOnly, failures);
                }
            }
            finally
            {
                harness.Emu.Running = false;
                workload.Terminate();
            }
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    private static void Check(HleHarness harness, RendererTextureTests.Workload workload, Surface surface, uint additive, uint redOnly, List<string> failures)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint source = Solid(harness, gxm, Drawn), corner = Corner(harness);
        const uint Inside = (Size - 4) * Size + 3, Outside = 4 * Size + 60;
        void Expect(string what, uint expected, uint shown)
        {
            if (expected != shown)
            {
                failures.Add($"{surface.Name}, {what}: 0x{shown:X4}, gxm.h gives 0x{expected:X4}");
            }
        }

        // the CPU's pixels around the draw are kept, and it reads the drawn ones in the surface's order
        ushort filled = surface.Pack(3, 9, 21, 1), drawn = surface.Store(Drawn);
        (uint color, uint data) = Target(harness, gxm, surface, filled);
        Draw(gxm, workload, color, workload.Fp, corner, source);
        Expect("drawn pixel", drawn, GuestMemory.Read<ushort>(data + Inside * 2));
        Expect("pixel outside the draw", filled, GuestMemory.Read<ushort>(data + Outside * 2));

        // a transfer out of the surface right after the scene
        uint copy = harness.Alloc(Pixels * 2), transferFormat = 0x00030000;
        Draw(gxm, workload, color, workload.Fp, corner, source, finish: false);
        Assert.Equal(0, Call(gxm, "sceGxmTransferCopy", Size, Size, 0u, 0u, 0u, transferFormat, 0u, data, 0u, 0u, (int)Size * 2, transferFormat, 0u, copy, 0u, 0u, (int)Size * 2, 0u, 0u, 0u));
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        Expect("transferred pixel", drawn, GuestMemory.Read<ushort>(copy + Inside * 2));
        Expect("transferred pixel outside the draw", filled, GuestMemory.Read<ushort>(copy + Outside * 2));

        // a draw over the whole surface (a clear)
        Draw(gxm, workload, color, workload.Fp, workload.Verts, source);
        int other = Enumerable.Range(0, (int)Pixels).Count(index => GuestMemory.Read<ushort>(data + (uint)index * 2) != drawn);
        Expect("pixels a whole draw left in another value", 0, (uint)other);

        // a texture over the surface reads the fields of its own order. The orders R5G6B5 and A1R5G5B5 hold are read
        // as they always were, whatever the texture's order: only their own is checked
        uint texture = harness.Alloc(16), texBase = (uint)(surface.IsU5U6U5 ? TexBase.U5U6U5 : TexBase.U1U5U5U5);
        foreach (Surface read in s_surfaces.Where(read => read.IsU5U6U5 == surface.IsU5U6U5))
        {
            bool sameCut = surface.IsU5U6U5 || surface.Order >= 2 == read.Order >= 2;
            if (read != surface && (!sameCut || !surface.Reordered))
            {
                continue;
            }

            Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, texBase | read.Order << 12, Size, Size, 1u));
            Draw(gxm, workload, color, workload.Fp, workload.Verts, source);
            Draw(gxm, workload, workload.Color, workload.Fp, workload.Verts, texture);
            uint shown = GuestMemory.R32(workload.Data + (32 * Size + 32) * 4), expected = read.Read(drawn);
            if (!Near(expected, shown))
            {
                failures.Add($"{surface.Name} as a {read.Name} texture: 0x{shown:X8}, the fields give 0x{expected:X8}");
            }
        }

        // ONE + ONE over the CPU's blue, and red alone written over it
        (color, data) = Target(harness, gxm, surface, surface.Pack(0, 0, 31, 1));
        uint red = Solid(harness, gxm, 0x000000FF);
        Draw(gxm, workload, color, additive, corner, red);
        Expect("blended pixel", surface.Pack(31, 0, 31, 1), GuestMemory.Read<ushort>(data + Inside * 2));
        (color, data) = Target(harness, gxm, surface, filled);
        Draw(gxm, workload, color, redOnly, corner, Solid(harness, gxm, 0xFFFFFFFF));
        Expect("pixel with only red written", surface.Pack(31, 9, 21, 1), GuestMemory.Read<ushort>(data + Inside * 2));
    }

    private static bool Near(uint expected, uint shown)
    {
        for (int shift = 0; shift < 32; shift += 8)
        {
            if (Math.Abs((int)(expected >> shift & 0xFF) - (int)(shown >> shift & 0xFF)) > 2)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A surface whose every pixel the CPU wrote.</summary>
    private static (uint Color, uint Data) Target(HleHarness harness, Gxm gxm, Surface surface, ushort filled)
    {
        uint color = harness.Alloc(0x40), data = harness.Alloc(Pixels * 2);
        for (uint index = 0; index < Pixels; index++)
        {
            GuestMemory.Write(data + index * 2, filled);
        }

        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, surface.ColorFormat, 0u, 0u, 0u, Size, Size, Size, data));
        return (color, data);
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint color, uint fragmentProgram, uint vertices, uint texture, bool finish = true)
    {
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, fragmentProgram);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        if (finish)
        {
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        }
    }

    /// <summary>An 8x8 texture of one 0xAABBGGRR colour.</summary>
    private static uint Solid(HleHarness harness, Gxm gxm, uint color)
    {
        uint texels = harness.Alloc(8 * 8 * 4), texture = harness.Alloc(16);
        for (uint index = 0; index < 64; index++)
        {
            GuestMemory.W32(texels + index * 4, color);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u));
        return texture;
    }

    /// <summary>A triangle over the bottom left eighth of the surface.</summary>
    private static uint Corner(HleHarness harness)
    {
        uint vertices = harness.Alloc(48);
        float[] positions = [-1, -1, 0.5f, 1, 0, -1, 0.5f, 1, -1, 0, 0.5f, 1];
        for (int index = 0; index < positions.Length; index++)
        {
            GuestMemory.Write(vertices + (uint)index * 4, positions[index]);
        }

        return vertices;
    }
}
