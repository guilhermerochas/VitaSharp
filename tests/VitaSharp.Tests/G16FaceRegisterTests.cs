using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// G16 in a fragment program is the facing of the primitive: non-zero on the front faces of a draw with culling on,
/// 0 in a draw without culling. Zero Time Dilemma's two-sided HemiRimBump/toon lighting tests it (VTST G16 != 0) and
/// negates the normal when it is 0 (checked against a real Vita, with culling on); Tearaway's two-sided paper matches
/// the Vita with 0 in its draws without culling. The program here is the TestGame's gfx/face_g16_* program: one VBW
/// OR of G16 with 0xFF00 into o0, declared U32 on a U8U8U8U8 surface (the word stored as it is).
/// </summary>
[Collection("guest")]
public sealed class G16FaceRegisterTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint Background = 0x11111111;

    /// <summary>VBW OR, 32-bit: o0 = G16 | 0xFF00, end of program
    /// ("01ooopppsnrydecxaaaaittttthhbwkkffggjjjjjjjlllllllmmmmmmmqqqqqqq": op 010 with b set, source 1 in the special
    /// bank (c, bank 1) number 0x50 = global 16, source 2 an immediate (x, bank 2), destination o0).</summary>
    internal const ulong VbwOrG16 = (1ul << 62) | (2ul << 59) | (1ul << 50) | (1ul << 49) | (1ul << 48) | (3ul << 36) | (1ul << 35)
        | (1ul << 32) | (1ul << 30) | (2ul << 28) | (0x7Eul << 14) | (0x50ul << 7);

    private const string FaceExpression = "Select(LogicalAnd(FrontFacing, FOrdGreaterThan(rinfo[8], 0.5)), 1u, 0u)"; // 8: face_cull

    [Fact]
    public void TheFacingIsReadFromG16InAFragmentProgram()
    {
        GeneratedShader gen = RegisterModules.Translate(FaceProgram(), new ShaderHints([], [], 0x00000000, false, 0));
        SpirvReader module = RegisterModules.Read(gen);
        Assert.Contains($"BitwiseOr({FaceExpression}, 65280u)", RegisterModules.StoredValues(module));
        // the facing never counts without the draw's culling
        Assert.Single(module.Find(SpirvOp.Load), load => module.Place(load.Operands[0]) == "FrontFacing");
        Assert.Empty(gen.Warnings);
    }

    [Fact]
    public void TheEncodingIsTheOrOfG16WithTheImmediate()
    {
        // the fields the decoder reads (UsseTranslator.Misc.cs Vbw): op, source 1 global 16, immediate 0xFF00
        Assert.Equal(0b010ul, (VbwOrG16 >> 59) & 7);
        Assert.Equal(1ul, (VbwOrG16 >> 35) & 1);
        Assert.Equal(0x50ul, (VbwOrG16 >> 7) & 0x7F);
        Assert.Equal(0xFF00ul, (VbwOrG16 & 0x7F) | (((VbwOrG16 >> 14) & 0x7F) << 7) | (((VbwOrG16 >> 36) & 3) << 14));
    }

    /// <summary>
    /// The pixels: the quad drawn without culling stores 0xFF00 (G16 = 0); with CW and with CCW culling exactly one of
    /// the two modes keeps the quad, and it stores 0xFF01 (a front face, G16 = 1), the other leaves the background.
    /// </summary>
    [SoftwareVulkanFact]
    public void TheQuadStoresItsFacing()
    {
        uint none = DrawWithCull(0u);              // SCE_GXM_CULL_NONE
        uint cw = DrawWithCull(1u);                // SCE_GXM_CULL_CW
        uint ccw = DrawWithCull(2u);               // SCE_GXM_CULL_CCW
        Assert.Equal(0x0000FF00u, none);
        Assert.True((cw == 0x0000FF01u && ccw == Background) || (ccw == 0x0000FF01u && cw == Background),
            $"CW {cw:X8}, CCW {ccw:X8}: one mode keeps the quad as a front face (0000FF01), the other culls it ({Background:X8})");
    }

    /// <summary>
    /// The neighbour with the opposite winding (the TestGame's second rectangle): the front winding is fixed, the cull
    /// mode only chooses which winding is dropped. CW culling keeps the front faces (0xFF01, Zero Time Dilemma's draws);
    /// CCW culling keeps the other winding, the back faces, which store 0xFF00.
    /// </summary>
    [SoftwareVulkanFact]
    public void TheFacingIsTheWindingNotTheSideTheCullModeKeeps()
    {
        uint frontWithCw = DrawWithCull(1u);
        uint frontWithCcw = DrawWithCull(2u);
        uint backWithNone = DrawWithCull(0u, reversed: true);
        uint backWithCw = DrawWithCull(1u, reversed: true);
        uint backWithCcw = DrawWithCull(2u, reversed: true);
        Assert.Equal(0x0000FF01u, frontWithCw);
        Assert.Equal(Background, frontWithCcw);
        Assert.Equal(0x0000FF00u, backWithNone);
        Assert.Equal(Background, backWithCw);
        Assert.Equal(0x0000FF00u, backWithCcw);
    }

    /// <summary>One scene of the quad (<paramref name="reversed"/>: its winding reversed) with the face program in the given cull mode over a U8U8U8U8 surface filled with
    /// <see cref="Background"/>; the word at the centre.</summary>
    private uint DrawWithCull(uint cullMode, bool reversed = false)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        VulkanRenderer renderer = new(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false });
        using HleHarness harness = new(fx, "g16face");
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(harness);
            try
            {
                Gxm gxm = harness.Module<Gxm>();
                uint program = workload.CreateFragmentProgram(FaceGxp(), 0u);
                int bytes = W * H * 4;
                uint data = harness.Alloc((uint)bytes);
                Span<byte> memory = GuestMemory.Span(data, bytes);
                for (int i = 0; i < bytes; i += 4)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(memory[i..], Background);
                }

                uint indices = workload.IdxPair;
                if (reversed)
                {
                    indices = harness.Alloc(12);
                    for (int i = 0; i < 6; i++)
                    {
                        GuestMemory.Write(indices + (uint)i * 2, (ushort)(2 - i % 3));
                    }
                }

                uint surface = harness.Alloc(0x40);
                Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", surface, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
                workload.Color = surface;
                Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, surface, 0u));
                Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
                Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, program);
                Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, 0x01C00000u); // SCE_GXM_DEPTH_FUNC_ALWAYS
                Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, cullMode);
                Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, workload.Verts));
                Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, indices, 6u));
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                harness.Emu.Gpu.WaitIdle();
                return GuestMemory.R32(data + (uint)((H / 2 * W + W / 2) * 4));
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
        }
    }

    /// <summary>A native-colour fragment program declared U32 x1 whose only instruction is <see cref="VbwOrG16"/>.</summary>
    internal static GxpProgram FaceProgram() => new(FaceGxp(), 0x81000000);

    /// <summary>The bytes of <see cref="FaceProgram"/>.</summary>
    internal static byte[] FaceGxp()
    {
        byte[] bytes = new byte[0x108];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), 0x00505847);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x14), GxpProgram.FlagFragment | GxpProgram.FlagNativeColorUsed);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x2C), 0x60 - 0x2C); // varyings at 0x60
        bytes[0x60 + 10] = (byte)ParamType.U32;
        bytes[0x60 + 11] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x3C), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0x40), 0x100 - 0x40); // primary program at 0x100
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(0x100), VbwOrG16);
        return bytes;
    }
}
