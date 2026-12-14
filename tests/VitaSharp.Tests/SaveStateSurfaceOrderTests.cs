using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// 16-bit colour surfaces across a save state. A game draws its glyphs once into such a surface and samples it for the
/// rest of the session (Killzone: Mercenary's HUD texts, red only, in U4U4U4U4_ABGR): while the renderer lives the sample
/// comes from its image, after a state load it comes from the guest memory the state kept. Until 7de661f50 (03/12/2026)
/// the four U4U4U4U4 orders were all stored as RGBA on the GPUs that render 4-bit formats, so the texts vanished at the
/// first load. Each surface is drawn once, the state is saved, the memory is overwritten, the state is loaded with
/// another renderer, and the bytes it brings back and a texture of the surface's own order show the glyph.
/// </summary>
[Collection("guest")]
public sealed class SaveStateSurfaceOrderTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const uint Size = 64;
    private const uint DepthAlways = 0x00E00000u;
    /// <summary>Opaque nowhere: a glyph has its coverage in red and nothing in the other components.</summary>
    private const uint RedOnly = 0x000000FFu;
    private const ushort Garbage = 0x5AA5;

    /// <summary>A 16-bit surface format of gxm.h, the texture format with the same fields, and the bits its red field
    /// takes (the name lists the fields from the top bits down).</summary>
    /// <param name="Open">the renderer still stores this order as another one (every U5U6U5 as RGB, every U1U5U5U5 as
    /// ARGB): what it gives is written to the test's output, not asserted</param>
    private sealed record Surface(string Name, uint ColorFormat, uint TextureFormat, ushort RedBits, bool Open = false);

    private static readonly Surface[] s_surfaces =
    [
        new("U4U4U4U4_ABGR", 0x50000000, (uint)TexBase.U4U4U4U4, 0x000F),
        new("U4U4U4U4_ARGB", 0x50100000, (uint)TexBase.U4U4U4U4 | 1 << 12, 0x0F00),
        new("U4U4U4U4_RGBA", 0x50200000, (uint)TexBase.U4U4U4U4 | 2 << 12, 0xF000),
        new("U4U4U4U4_BGRA", 0x50300000, (uint)TexBase.U4U4U4U4 | 3 << 12, 0x00F0),
        new("U5U6U5_BGR", 0x30000000, (uint)TexBase.U5U6U5, 0x001F, Open: true),
        new("U5U6U5_RGB", 0x30100000, (uint)TexBase.U5U6U5 | 1 << 12, 0xF800),
        new("U1U5U5U5_ABGR", 0x40000000, (uint)TexBase.U1U5U5U5, 0x001F, Open: true),
        new("U1U5U5U5_ARGB", 0x40100000, (uint)TexBase.U1U5U5U5 | 1 << 12, 0x7C00),
        new("U5U5U5U1_RGBA", 0x40200000, (uint)TexBase.U1U5U5U5 | 2 << 12, 0xF800, Open: true),
        new("U5U5U5U1_BGRA", 0x40300000, (uint)TexBase.U1U5U5U5 | 3 << 12, 0x003E, Open: true),
    ];

    /// <summary>On the machine's GPU: Intel renders ARGB, RGBA and BGRA of the 4-bit orders itself, NVIDIA none.</summary>
    [MachineVulkanFact]
    public void AGlyphDrawnBeforeTheStateIsThereAfterItOnTheMachinesGpu()
    {
        DrawSaveLoadSample();
    }

    /// <summary>On the software device (the one CI has).</summary>
    [SoftwareVulkanFact]
    public void AGlyphDrawnBeforeTheStateIsThereAfterItOnTheSoftwareDevice()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        DrawSaveLoadSample();
    }

    private void DrawSaveLoadSample()
    {
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            // the title's segment is fixed at the start of user memory: blocks other tests left there go
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        using var harness = new HleHarness(fixture, "ssorder");
        harness.Emu.LoadTitle(SyntheticTitle.Install(harness.Root));
        harness.Emu.Start();
        GpuQueue gpu = harness.Emu.Gpu;
        var options = new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false };
        var first = new VulkanRenderer(options);
        output.WriteLine($"device: {first.DeviceName}");
        gpu.Backend = first;
        try
        {
            string state = Path.Combine(harness.Root, "state.vss");
            Gxm gxm = harness.Module<Gxm>();
            var workload = new RendererTextureTests.Workload(harness);
            uint glyph = Solid(harness, gxm);
            uint corner = Corner(harness);
            uint[] pixels = new uint[s_surfaces.Length];
            for (int index = 0; index < s_surfaces.Length; index++)
            {
                pixels[index] = harness.Alloc(Size * Size * 2);
                uint color = harness.Alloc(0x40);
                Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, s_surfaces[index].ColorFormat, 0u, 0u, 0u, Size, Size, Size, pixels[index]));
                DrawScene(gxm, workload, color, corner, glyph);
                uint view = harness.Alloc(16);
                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", view, pixels[index], s_surfaces[index].TextureFormat, Size, Size, 1u));
                DrawScene(gxm, workload, workload.Color, workload.Verts, view);
                uint before = Sampled(workload.Data, 3, Size - 3);
                Assert.True(s_surfaces[index].Open || before >= 0xFD, $"{s_surfaces[index].Name}: red is 0x{before:X2} in the session that drew the glyph");
            }

            SaveStates.Save(harness.Emu, state, timeoutMs: 60_000);
            foreach (uint surface in pixels)
            {
                for (uint offset = 0; offset < Size * Size * 2; offset += 2)
                {
                    GuestMemory.Write(surface + offset, Garbage);
                }
            }

            SaveStates.Load(harness.Emu, state, () => new VulkanRenderer(options));
            Assert.NotSame(first, gpu.Backend);

            var failures = new List<string>();
            uint texture = harness.Alloc(16);
            for (int index = 0; index < s_surfaces.Length; index++)
            {
                Surface surface = s_surfaces[index];
                var wrong = new List<string>();
                // what the state kept: the glyph's pixel (bottom left) and one outside it (top right)
                ushort inside = GuestMemory.Read<ushort>(pixels[index] + ((Size - 4) * Size + 3) * 2);
                ushort outside = GuestMemory.Read<ushort>(pixels[index] + (4 * Size + 60) * 2);
                if (inside != surface.RedBits || outside != 0)
                {
                    wrong.Add($"{surface.Name}: the state has 0x{inside:X4} in the glyph and 0x{outside:X4} outside; gxm.h gives 0x{surface.RedBits:X4} and 0x0000");
                }

                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, pixels[index], surface.TextureFormat, Size, Size, 1u));
                DrawScene(gxm, workload, workload.Color, workload.Verts, texture);
                uint shown = Sampled(workload.Data, 3, Size - 3);
                uint around = Sampled(workload.Data, 61, 5);
                if (shown < 0xFD || around > 2)
                {
                    wrong.Add($"{surface.Name}: sampled after the load, red is 0x{shown:X2} in the glyph and 0x{around:X2} outside; drawn 0xFF and 0x00");
                }

                if (surface.Open)
                {
                    output.WriteLine("open: " + (wrong.Count == 0 ? $"{surface.Name} is right now: assert it" : string.Join("; ", wrong)));
                }
                else
                {
                    failures.AddRange(wrong);
                }
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        }
        finally
        {
            harness.Emu.Stop();
            gpu.WaitIdle();
            IGpuBackend? last = gpu.Backend;
            gpu.Backend = null;
            last?.Dispose();
            options.ReleaseKeptDevice();
        }
    }

    /// <summary>The red the last scene shows of texel (<paramref name="x"/>, <paramref name="y"/>). The workload's vertex
    /// program gives the clip position as the texture coordinate, so the whole texture is in the target's top right
    /// quarter, upside down.</summary>
    private static uint Sampled(uint target, uint x, uint y)
    {
        uint column = Size / 2 + x / 2, row = Size / 2 - 1 - y / 2;
        return GuestMemory.R32(target + (row * Size + column) * 4) & 0xFF;
    }

    private static void DrawScene(Gxm gxm, RendererTextureTests.Workload workload, uint color, uint vertices, uint texture)
    {
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>An 8x8 texture of the glyph's colour.</summary>
    private static uint Solid(HleHarness harness, Gxm gxm)
    {
        uint texels = harness.Alloc(8 * 8 * 4), texture = harness.Alloc(16);
        for (uint index = 0; index < 64; index++)
        {
            GuestMemory.W32(texels + index * 4, RedOnly);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u));
        return texture;
    }

    /// <summary>The glyph's shape: a triangle over the bottom left eighth of the surface.</summary>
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
