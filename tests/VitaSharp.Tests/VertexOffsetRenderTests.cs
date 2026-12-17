using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Draws whose lowest index is not 0 (meshes drawn in pieces out of one vertex buffer). The renderer uploads the vertices
/// from that index on and draws with a negative vertexOffset; the macOS CI runner's Apple paravirtual GPU loses such
/// draws once the vertices lie further into the upload ring (the test game's bench/uniform_blocks_same_then_other). There the
/// indices are rewritten instead: the same picture, with a vertexOffset of 0.
/// </summary>
[Collection("guest")]
public sealed class VertexOffsetRenderTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const string Quirk = "AvoidNegativeVertexOffset";
    /// <summary>SCE_GXM_PRIMITIVE_TRIANGLES / _TRIANGLE_FAN, SCE_GXM_INDEX_FORMAT_U32 and SCE_GXM_TEXTURE_FORMAT_U8U8U8U8_ABGR.</summary>
    private const uint Triangles = 0, Fan = 4u << 26, Index32 = 1u << 24, TexAbgr = 0x0C000000;
    private const uint Black = 0xFF000000u, Blue = 0xFFFF0000u;

    /// <summary>The quirk belongs to the paravirtual device alone: no other GPU, a real Apple one included, changes path.</summary>
    [Theory]
    [InlineData("Apple Paravirtual device", GpuQuirkTable.VendorApple, GpuQuirkTable.DriverMoltenVk, true)]
    [InlineData("Apple M2", GpuQuirkTable.VendorApple, GpuQuirkTable.DriverMoltenVk, false)]
    [InlineData("NVIDIA GeForce GTX 1650", GpuQuirkTable.VendorNvidia, GpuQuirkTable.DriverNvidiaProprietary, false)]
    [InlineData("Mali-G57", GpuQuirkTable.VendorArm, GpuQuirkTable.DriverArmProprietary, false)]
    [InlineData("Adreno (TM) 740", GpuQuirkTable.VendorQualcomm, GpuQuirkTable.DriverQualcommProprietary, false)]
    public void OnlyTheAppleParavirtualDeviceAvoidsNegativeVertexOffsets(string name, uint vendor, uint driver, bool expected)
    {
        var device = new GpuDeviceInfo { DeviceName = name, VendorId = vendor, DriverId = driver, DriverVersion = GpuQuirkTable.MakeVersion(1, 4, 2) };
        GpuCapabilities capabilities = GpuQuirkTable.Select(device);
        Assert.Equal(expected, capabilities.Quirks.ToString().Contains(Quirk, StringComparison.Ordinal));
        Assert.Equal(expected, capabilities.QuirkReasons.Any(reason => reason.StartsWith(Quirk, StringComparison.Ordinal)));
    }

    /// <summary>The right half of the surface, drawn with vertices 4-7 of a buffer whose vertices 0-3 cover the left half: the
    /// right half alone is drawn, with the indices rewritten on a device with the quirk and as they are elsewhere.</summary>
    [SoftwareVulkanTheory]
    [InlineData(false, Triangles)]
    [InlineData(true, Triangles)]
    [InlineData(false, Triangles | Index32)]
    [InlineData(true, Triangles | Index32)]
    [InlineData(true, Fan)]
    public void APieceOfAVertexBufferIsDrawnInItsPlace(bool quirk, uint primitiveAndIndexFormat)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fx, "vkvertexoffset");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuQuirks = quirk ? "+" + Quirk : null });
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            uint data = DrawRightHalf(harness, primitiveAndIndexFormat & ~Index32, primitiveAndIndexFormat & Index32);
            Assert.Equal(Black, GuestMemory.R32(data + (H / 2 * W + W / 4) * 4));
            Assert.Equal(Blue, GuestMemory.R32(data + (H / 2 * W + W * 3 / 4) * 4));
            // the F8 capture's renderer line says how many draws took the path. The paravirtual device of a macOS runner has
            // the quirk without being asked (OnlyTheAppleParavirtualDeviceAvoidsNegativeVertexOffsets says which ones do)
            bool rewrites = renderer.CoreForTests.Caps.Has(GpuQuirk.AvoidNegativeVertexOffset);
            Assert.True(rewrites || !quirk);
            Assert.Contains($"indices rewritten for a zero vertex offset in {(rewrites ? 1 : 0)} draws", renderer.Report() ?? "");
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>Returns the surface's memory after the scene was written back.</summary>
    private static uint DrawRightHalf(HleHarness harness, uint primitive, uint indexFormat)
    {
        Gxm gxm = harness.Module<Gxm>();
        var workload = new RendererTextureTests.Workload(harness);
        for (uint i = 0; i < W * H; i++)
        {
            GuestMemory.W32(workload.Data + i * 4, Black);
        }

        uint texture = harness.Alloc(16), texels = harness.Alloc(8 * 8 * 4);
        for (uint i = 0; i < 64; i++)
        {
            GuestMemory.W32(texels + i * 4, Blue);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, TexAbgr, 8u, 8u, 1u));
        float[] vertices =
        [
            -1, -1, 0.5f, 1, 0, -1, 0.5f, 1, 0, 1, 0.5f, 1, -1, 1, 0.5f, 1,
            0, -1, 0.5f, 1, 1, -1, 0.5f, 1, 1, 1, 0.5f, 1, 0, 1, 0.5f, 1,
        ];
        uint vertexBuffer = harness.Alloc((uint)vertices.Length * 4);
        for (int i = 0; i < vertices.Length; i++)
        {
            GuestMemory.Write(vertexBuffer + (uint)i * 4, vertices[i]);
        }

        uint[] indices = primitive == Fan ? [4, 5, 6, 7] : [4, 5, 6, 4, 6, 7];
        uint indexBuffer = harness.Alloc(32);
        for (uint i = 0; i < indices.Length; i++)
        {
            if (indexFormat == Index32)
            {
                GuestMemory.W32(indexBuffer + i * 4, indices[i]);
            }
            else
            {
                GuestMemory.Write(indexBuffer + i * 2, (ushort)indices[i]);
            }
        }

        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x00E00000u); // ALWAYS
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertexBuffer));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, primitive, indexFormat, indexBuffer, (uint)indices.Length));
        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
        harness.Emu.Gpu.WaitIdle();
        workload.Terminate();
        return workload.Data;
    }
}
