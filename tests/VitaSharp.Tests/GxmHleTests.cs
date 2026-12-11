using System.Reflection;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>SceGxm / SceDisplay HLE functions that only touch guest memory (SceScreenShot: ScreenShotTests).</summary>
[Collection("guest")]
public sealed class GxmHleTests(GuestMemoryFixture fixture)
{
    private static object? Call<T>(T module, string name, params object[] args) =>
        typeof(T).GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(module, args);

    private static uint U(object? o) => o switch { uint u => u, int i => (uint)i, bool b => b ? 1u : 0u, _ => 0 };

    [Fact]
    public void ColorSurfaceClipAndDither()
    {
        var gxm = new Gxm();
        uint s = fixture.Memory.Alloc(0x40, "surface");
        uint data = fixture.Memory.Alloc(0x1000, "surfdata");
        uint outs = fixture.Memory.Alloc(0x10, "clipout");
        Assert.Equal(0u, U(Call(gxm, "sceGxmColorSurfaceInit", s, 0u, 0u, 0u, 0u, 640u, 368u, 640u, data)));
        Call(gxm, "sceGxmColorSurfaceGetClip", s, new Ptr<uint>(outs), new Ptr<uint>(outs + 4), new Ptr<uint>(outs + 8), new Ptr<uint>(outs + 12));
        Assert.Equal([0u, 0u, 639u, 367u], [GuestMemory.R32(outs), GuestMemory.R32(outs + 4), GuestMemory.R32(outs + 8), GuestMemory.R32(outs + 12)]);

        Call(gxm, "sceGxmColorSurfaceSetClip", s, 16u, 32u, 300u, 4000u);
        Call(gxm, "sceGxmColorSurfaceGetClip", s, new Ptr<uint>(outs), new Ptr<uint>(outs + 4), new Ptr<uint>(outs + 8), new Ptr<uint>(outs + 12));
        Assert.Equal([16u, 32u, 300u, 367u], [GuestMemory.R32(outs), GuestMemory.R32(outs + 4), GuestMemory.R32(outs + 8), GuestMemory.R32(outs + 12)]);

        Assert.Equal(0u, U(Call(gxm, "sceGxmColorSurfaceGetDitherMode", s)));
        Call(gxm, "sceGxmColorSurfaceSetGammaMode", s, 0x2000u);
        Call(gxm, "sceGxmColorSurfaceSetDitherMode", s, 8u);
        Assert.Equal(8u, U(Call(gxm, "sceGxmColorSurfaceGetDitherMode", s)));
        Assert.Equal(0x2000u, U(Call(gxm, "sceGxmColorSurfaceGetGammaMode", s)));
        Assert.True((bool)Call(gxm, "sceGxmColorSurfaceIsEnabled", s)!);
        // the clip survives the other setters
        Call(gxm, "sceGxmColorSurfaceGetClip", s, new Ptr<uint>(outs), new Ptr<uint>(outs + 4), new Ptr<uint>(outs + 8), new Ptr<uint>(outs + 12));
        Assert.Equal(300u, GuestMemory.R32(outs + 8));
    }

    /// <summary>The firmware accepts a colour surface without memory (attached later with SetData); Zero Time
    /// Dilemma asserts when it is refused. Only the surface pointer is required.</summary>
    [Fact]
    public void ColorSurfaceInitAcceptsNullData()
    {
        var gxm = new Gxm();
        uint s = fixture.Memory.Alloc(0x40, "surface");
        Assert.Equal(0u, U(Call(gxm, "sceGxmColorSurfaceInit", s, 0u, 0u, 0u, 0u, 320u, 204u, 512u, 0u)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmColorSurfaceGetData", s)));
        Assert.Equal(512u, U(Call(gxm, "sceGxmColorSurfaceGetStrideInPixels", s)));
        Call(gxm, "sceGxmColorSurfaceSetData", s, 0x81000000u);
        Assert.Equal(0x81000000u, U(Call(gxm, "sceGxmColorSurfaceGetData", s)));
        Assert.Equal(0x805B0004u, U(Call(gxm, "sceGxmColorSurfaceInit", 0u, 0u, 0u, 0u, 0u, 320u, 204u, 512u, 0u)));
    }

    /// <summary>A colour surface Init never accepted (zeroed memory: no size) gives the scene no colour surface; the
    /// renderer otherwise built a 0x0 target whose zero-byte buffers failed as out of memory (Croixleur Sigma).</summary>
    [Fact]
    public void ColorSurfaceWithoutSizeIsNoColorSurface()
    {
        uint s = fixture.Memory.Alloc(0x40, "surface");
        GuestMemory.Fill(s, 0, 48);
        GuestMemory.W32(s + 16, 0x81000000u);
        Assert.Null(Call(new Gxm(), "ReadColorSurface", s));
        Assert.Equal(0u, U(Call(new Gxm(), "sceGxmColorSurfaceInit", s, 0u, 0u, 0u, 0u, 320u, 204u, 320u, 0x81000000u)));
        ColorSurfaceInfo info = Assert.IsType<VitaSharp.Core.Gpu.ColorSurfaceInfo>(Call(new Gxm(), "ReadColorSurface", s));
        Assert.Equal(320u, info.Width);
    }

    [Fact]
    public void TextureGettersAndStride()
    {
        var gxm = new Gxm();
        uint t = fixture.Memory.Alloc(0x10, "tex");
        Assert.Equal(0u, U(Call(gxm, "sceGxmTextureInitLinearStrided", t, 0x81000000u, 0x0C000000u, 100u, 50u, 512u)));
        Assert.Equal(512u, U(Call(gxm, "sceGxmTextureGetStride", t)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmTextureSetStride", t, 1024u)));
        Assert.Equal(1024u, U(Call(gxm, "sceGxmTextureGetStride", t)));
        Assert.Equal(100u, U(Call(gxm, "sceGxmTextureGetWidth", t)));
        Assert.Equal(unchecked((uint)0x805B0005), U(Call(gxm, "sceGxmTextureSetStride", t, 1026u)));
        Assert.Equal(2u, U(Call(gxm, "sceGxmTextureGetUAddrModeSafe", t)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmTextureSetUAddrModeSafe", t, 0u))); // ignored on strided textures
        Assert.Equal(1024u, U(Call(gxm, "sceGxmTextureGetStride", t)));

        uint l = fixture.Memory.Alloc(0x10, "tex2");
        Assert.Equal(0u, U(Call(gxm, "sceGxmTextureInitLinear", l, 0x81000000u, 0x0C000000u, 64u, 64u, 3u)));
        Assert.Equal(unchecked((uint)0x805B0009), U(Call(gxm, "sceGxmTextureSetStride", l, 256u)));
        Assert.Equal(3u, U(Call(gxm, "sceGxmTextureGetMipmapCountUnsafe", l)));
        Call(gxm, "sceGxmTextureSetUAddrModeSafe", l, 1u);
        Assert.Equal(1u, U(Call(gxm, "sceGxmTextureGetUAddrModeSafe", l)));
        Call(gxm, "sceGxmTextureSetGammaMode", l, 0x08000000u);
        Assert.Equal(0x08000000u, U(Call(gxm, "sceGxmTextureGetGammaMode", l)));
        Call(gxm, "sceGxmTextureSetNormalizeMode", l, 0u);
        Assert.Equal(0u, U(Call(gxm, "sceGxmTextureGetNormalizeMode", l)));
        Call(gxm, "sceGxmTextureSetNormalizeMode", l, 0x80000000u);
        Assert.Equal(0x80000000u, U(Call(gxm, "sceGxmTextureGetNormalizeMode", l)));
    }

    [Fact]
    public void ProgramIsEquivalent()
    {
        var gxm = new Gxm();
        uint a = fixture.Memory.Alloc(0x40, "gxpA"), b = fixture.Memory.Alloc(0x40, "gxpB");
        for (uint i = 0; i < 0x40; i += 4)
        {
            GuestMemory.W32(a + i, i * 7);
            GuestMemory.W32(b + i, i * 7);
        }
        GuestMemory.W32(a + 8, 0x40);
        GuestMemory.W32(b + 8, 0x40);
        Assert.True((bool)Call(gxm, "sceGxmProgramIsEquivalent", a, b)!);
        GuestMemory.W32(b + 0x30, 1);
        Assert.False((bool)Call(gxm, "sceGxmProgramIsEquivalent", a, b)!);
        Assert.False((bool)Call(gxm, "sceGxmProgramIsEquivalent", a, 0u)!);
    }

    [Fact]
    public void DisplayResolutionInfo()
    {
        var d = new Display();
        uint info = fixture.Memory.Alloc(0x20, "resinfo");
        GuestMemory.W32(info, 0x10);
        Assert.Equal(unchecked((int)0x80290001), (int)Call(d, "sceDisplayGetResolutionInfoInternal", 0, info)!);
        GuestMemory.W32(info, 0x1C);
        Assert.Equal(unchecked((int)0x80290000), (int)Call(d, "sceDisplayGetResolutionInfoInternal", 1, info)!);
        Assert.Equal(0, (int)Call(d, "sceDisplayGetResolutionInfoInternal", 0, info)!);
        Assert.Equal(960u, GuestMemory.R32(info + 8));
        Assert.Equal(544u, GuestMemory.R32(info + 12));
        Assert.Equal(59.94005f, GuestMemory.Read<float>(info + 0x18));
    }

    /// <summary>A fragment program with stripped symbols has no sampler parameter: its non-dependent texture reads are
    /// only described by the fragment varying descriptors, and those units count as used (Vita3K get_textures_used),
    /// so precomputed states get a slot for them.</summary>
    [Fact]
    public void TexturesUsedIncludesAnonymousVaryingTextures()
    {
        byte[] gxp = new byte[0x200];
        void W(int o, uint v) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(o), v);
        W(0x14, VitaSharp.Core.Gxm.Shader.GxpProgram.FlagFragment);
        W(0x2C, 0x100 - 0x2C);          // varyings block at 0x100
        gxp[0x100 + 12] = 2;            // two fragment varying descriptors
        W(0x110, 0x20);                 // descriptors at 0x110 + 0x20
        W(0x130, 0xF000);
        W(0x134, 3);  // texture read: texcoord 0 sampled through unit 3
        W(0x140, 0xF00F);
        W(0x144, 5);  // plain varying, no texture (texcoord index 0xF)
        var p = new VitaSharp.Core.Gxm.Shader.GxpProgram(gxp, 0);
        Assert.Empty(p.Parameters);
        Assert.Equal(1u << 3, p.TexturesUsed());
    }

    /// <summary>Precomputed setters validate the index against the hardware limits (16 texture units, 14 uniform
    /// buffers, 16 streams), not against what the program uses: an unused slot is accepted and ignored (Vita3K).
    /// Persona 4 Golden's libgmq sets texture unit 4 on every material state and aborts on INVALID_VALUE.</summary>
    [Fact]
    public void PrecomputedSettersAcceptUnusedSlots()
    {
        const uint InvalidValue = 0x805B0003, InvalidPointer = 0x805B0004;
        var gxm = new Gxm();
        uint state = fixture.Memory.Alloc(0x40, "pstate");
        uint extra = fixture.Memory.Alloc(0x100, "pextra");
        uint tex = fixture.Memory.Alloc(0x10, "ptex");
        GuestMemory.Fill(extra, 0xEE, 0x100);
        for (uint i = 0; i < 4; i++)
        {
            GuestMemory.W32(tex + i * 4, 0x11111111u * (i + 1));
        }
        // 2 textures + 3 uniform buffers (state layout: textures@4 textureCount@8 bufferCount@10 uniformBuffers@12)
        GuestMemory.W32(state + 4, extra);
        GuestMemory.Write(state + 8, (ushort)2);
        GuestMemory.Write(state + 10, (ushort)3);
        GuestMemory.W32(state + 12, extra + 32);

        foreach (string? f in new[] { "sceGxmPrecomputedFragmentStateSetTexture", "sceGxmPrecomputedVertexStateSetTexture" })
        {
            Assert.Equal(0u, U(Call(gxm, f, state, 1u, tex)));
            Assert.Equal(0x22222222u, GuestMemory.R32(extra + 16 + 4));
            Assert.Equal(0u, U(Call(gxm, f, state, 4u, tex)));   // unused unit: ignored
            Assert.Equal(0u, U(Call(gxm, f, state, 15u, tex)));
            Assert.Equal(InvalidValue, U(Call(gxm, f, state, 16u, tex)));
            Assert.Equal(InvalidPointer, U(Call(gxm, f, state, 0u, 0u)));
            Assert.Equal(InvalidPointer, U(Call(gxm, f, 0u, 0u, tex)));
        }
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(extra + 32)); // the uniform buffer slots were not overwritten

        foreach (string? f in new[] { "sceGxmPrecomputedFragmentStateSetUniformBuffer", "sceGxmPrecomputedVertexStateSetUniformBuffer" })
        {
            Assert.Equal(0u, U(Call(gxm, f, state, 2u, 0x81234560u)));
            Assert.Equal(0x81234560u, GuestMemory.R32(extra + 32 + 8));
            Assert.Equal(0u, U(Call(gxm, f, state, 13u, 0x81234560u))); // unused buffer: ignored
            Assert.Equal(InvalidValue, U(Call(gxm, f, state, 14u, 0x81234560u)));
            Assert.Equal(InvalidPointer, U(Call(gxm, f, state, 0u, 0u)));
        }
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(extra + 32 + 12));

        // precomputed draw with 2 streams (streams@8 streamCount@12)
        uint draw = fixture.Memory.Alloc(0x20, "pdraw");
        uint streams = fixture.Memory.Alloc(0x40, "pstreams");
        GuestMemory.Fill(streams, 0xEE, 0x40);
        GuestMemory.W32(draw + 8, streams);
        GuestMemory.Write(draw + 12, (ushort)2);
        Assert.Equal(0u, U(Call(gxm, "sceGxmPrecomputedDrawSetVertexStream", draw, 1u, 0x81000040u)));
        Assert.Equal(0x81000040u, GuestMemory.R32(streams + 4));
        Assert.Equal(0u, U(Call(gxm, "sceGxmPrecomputedDrawSetVertexStream", draw, 5u, 0x81000040u)));
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(streams + 20)); // no slot for stream 5: not written
        Assert.Equal(InvalidValue, U(Call(gxm, "sceGxmPrecomputedDrawSetVertexStream", draw, 16u, 0x81000040u)));
        Assert.Equal(InvalidPointer, U(Call(gxm, "sceGxmPrecomputedDrawSetVertexStream", draw, 0u, 0u)));
    }

    /// <summary>NID 0x8FF68274 (imported by Wipeout 2048) is the old-SDK sceGxmPrecomputedVertexStateSetAllTextures:
    /// libgxm_es4 binds it to the vertex state's texture words, a null state or array is INVALID_POINTER, and only the
    /// textures the program samples are copied.</summary>
    [Fact]
    public void PrecomputedVertexSetAllTexturesOldNid()
    {
        const uint InvalidPointer = 0x805B0004;
        uint[] nids = typeof(Gxm).GetMethod("sceGxmPrecomputedVertexStateSetAllTextures", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetCustomAttributes<VitaSharp.Core.Hle.HleAttribute>().Select(a => a.Nid).ToArray();
        Assert.Contains(0x8FF68274u, nids);
        Assert.Contains(0u, nids);   // and the current NID (0xC40C9127) by name

        var gxm = new Gxm();
        uint state = fixture.Memory.Alloc(0x40, "pstate");
        uint extra = fixture.Memory.Alloc(0x100, "pextra");
        uint textures = fixture.Memory.Alloc(0x40, "ptextures");
        GuestMemory.Fill(extra, 0xEE, 0x100);
        for (uint i = 0; i < 16; i++)
        {
            GuestMemory.W32(textures + i * 4, 0x01010101u * (i + 1));
        }
        // 2 textures (state layout: textures@4 textureCount@8)
        GuestMemory.W32(state + 4, extra);
        GuestMemory.Write(state + 8, (ushort)2);

        Assert.Equal(0u, U(Call(gxm, "sceGxmPrecomputedVertexStateSetAllTextures", state, textures)));
        Assert.Equal(0x01010101u, GuestMemory.R32(extra));
        Assert.Equal(0x08080808u, GuestMemory.R32(extra + 28));
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(extra + 32));   // no third texture slot: not written
        Assert.Equal(InvalidPointer, U(Call(gxm, "sceGxmPrecomputedVertexStateSetAllTextures", state, 0u)));
        Assert.Equal(InvalidPointer, U(Call(gxm, "sceGxmPrecomputedVertexStateSetAllTextures", 0u, textures)));
    }

    /// <summary>The guest-code versions of libgxm's precomputed-state calls (Hle/HleGuestCode) return and store exactly
    /// what their C# versions do, checks in the same order; the context setters store into the context's guest
    /// words and bytes that GxmContext reads back.</summary>
    [Fact]
    public unsafe void GuestCodeMatchesHle()
    {
        if (!VitaSharp.Core.Hle.HleGuestCode.Enabled)
        {
            return;
        }

        var gxm = new Gxm();
        uint trap = fixture.Memory.Alloc(0x10, "gctrap");
        GuestMemory.W32(trap, 0xEF000000); // svc #0: where the routine returns to
        uint state = fixture.Memory.Alloc(0x40, "gcstate"), extra = fixture.Memory.Alloc(0x100, "gcextra");

        const uint FallbackIndex = 0x123; // the SVC a routine leaves to C# with
        uint stack = fixture.Memory.Alloc(0x100, "gcstack");
        bool fellBack = false;
        float[]? floats = null; // s0.. for the next RunGuest
        uint RunGuest(string name, params uint[] args)
        {
            uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(name).First(n => n.Library == "SceGxm").Nid;
            uint code = VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, fixture.Memory, _ => FallbackIndex);
            Assert.NotEqual(0u, code);
            using var core = new VitaSharp.Core.Cpu.CpuCore(new VitaSharp.Core.Cpu.BlockCache());
            CpuState* s = core.State;
            uint sp = stack + 0x80;
            for (int i = 0; i < args.Length; i++)
            {
                if (i < 4)
                {
                    s->R[i] = args[i];
                }
                else
                {
                    GuestMemory.W32(sp + (uint)(i - 4) * 4, args[i]);
                }
            }
            s->R[13] = sp;
            s->R[14] = trap;
            s->R[15] = code;
            s->Thumb = 0;
            if (floats != null)
            {
                for (int i = 0; i < floats.Length; i++)
                {
                    ((float*)s->D)[i] = floats[i];
                }
            }

            floats = null;
            Assert.Equal(VitaSharp.Core.Cpu.ExitReason.Svc, core.Run());
            fellBack = s->SvcImm == FallbackIndex;
            Assert.Equal(sp, s->R[13]);
            if (fellBack)
            {
                for (int i = 0; i < Math.Min(args.Length, 4); i++)
                {
                    Assert.Equal(args[i], s->R[i]); // the C# version's arguments
                }
            }
            else
            {
                Assert.Equal(0u, s->SvcImm);
            }

            return s->R[0];
        }
        void Reset(ushort buffers)
        {
            GuestMemory.Fill(extra, 0xEE, 0x100);
            GuestMemory.W32(state + 4, extra);
            GuestMemory.Write(state + 8, (ushort)0);
            GuestMemory.Write(state + 10, buffers);
            GuestMemory.W32(state + 12, extra);
        }

        foreach (string? f in new[] { "sceGxmPrecomputedVertexStateSetUniformBuffer", "sceGxmPrecomputedFragmentStateSetUniformBuffer" })
        {
            foreach ((uint st, uint idx, uint data) in new[] { (state, 2u, 0x81234560u), (state, 5u, 0x81234560u), (state, 13u, 0x81u), (state, 14u, 0u),
                (state, 0xFFFFFFFFu, 1u), (0u, 1u, 1u), (state, 1u, 0u), (0u, 20u, 0u) })
            {
                Reset(3);
                uint want = U(Call(gxm, f, st, idx, data));
                byte[] mem = GuestMemory.ReadSpan(extra, 0x100).ToArray();
                Reset(3);
                Assert.Equal(want, RunGuest(f, st, idx, data));
                Assert.Equal(mem, GuestMemory.ReadSpan(extra, 0x100).ToArray());
            }
        }

        foreach (string? f in new[] { "sceGxmPrecomputedVertexStateGetDefaultUniformBuffer", "sceGxmPrecomputedFragmentStateGetDefaultUniformBuffer" })
        {
            foreach (ushort buffers in new ushort[] { 3, 14, 15 })
            {
                Reset(buffers);
                GuestMemory.W32(extra + 56, 0x8EC00040);
                Assert.Equal(U(Call(gxm, f, state)), RunGuest(f, state));
            }
        }

        uint ctx = fixture.Memory.Alloc(0x40, "gcctx");
        GuestMemory.Fill(ctx, 0, 0x40);
        var c = new VitaSharp.Core.Gxm.GxmContext { Handle = ctx };
        RunGuest("sceGxmSetPrecomputedVertexState", ctx, 0x81000100);
        RunGuest("sceGxmSetPrecomputedFragmentState", ctx, 0x81000200);
        RunGuest("sceGxmSetPrecomputedFragmentState", 0, 0x81000300); // NULL context: ignored
        Assert.Equal((0x81000100u, 0x81000200u), (c.PrecomputedVertexState, c.PrecomputedFragmentState));
        RunGuest("sceGxmSetCullMode", ctx, 2);                // SCE_GXM_CULL_CCW
        RunGuest("sceGxmSetFrontPolygonMode", ctx, 0x00008000); // SCE_GXM_POLYGON_MODE_LINE
        RunGuest("sceGxmSetBackPolygonMode", ctx, 0x00010000);  // SCE_GXM_POLYGON_MODE_POINT
        c.SyncGuestState();
        Assert.Equal((2, 1, 2), ((int)c.State.CullMode, (int)c.State.Front.PolygonMode, (int)c.State.Back.PolygonMode));

        // context state setters: a context without the guest layout goes to C#; with it, the stores are read back by Sync
        if (VitaSharp.Core.Hle.HleGuestCode.ContextState)
        {
            RunGuest("sceGxmSetVertexProgram", ctx, 0x81000400);
            Assert.True(fellBack);
            RunGuest("sceGxmSetVertexProgram", 0, 0x81000400); // NULL: ignored, no fallback
            Assert.False(fellBack);
            uint gctx = fixture.Memory.Alloc(VitaSharp.Core.Gxm.GxmContext.GuestSize, "gcctx2");
            GuestMemory.Fill(gctx, 0, VitaSharp.Core.Gxm.GxmContext.GuestSize);
            var vp = new VitaSharp.Core.Gxm.GxmVertexProgram { Handle = 0x81000400, Info = null!, Attributes = [], Streams = [] };
            var g = new VitaSharp.Core.Gxm.GxmContext { Handle = gctx, GuestState = true, ResolveVertexProgram = h => h == vp.Handle ? vp : null };
            g.PublishGuestState();
            g.SyncGuestState();
            DrawState before = g.State;
            Assert.Equal(before, new VitaSharp.Core.Gxm.GxmContext { Handle = 0 }.State); // the defaults survive the round trip
            void Run(string f, params uint[] a)
            {
                RunGuest(f, [gctx, .. a]);
                Assert.False(fellBack, f);
            }
            Run("sceGxmSetVertexProgram", 0x81000400);
            Run("sceGxmSetFragmentProgram", 0x81000500);
            Run("sceGxmSetFrontVisibilityTestIndex", 7);
            Run("sceGxmSetBackVisibilityTestIndex", 9);
            Run("sceGxmSetFrontDepthFunc", 2u << 22);
            Run("sceGxmSetBackDepthFunc", 5u << 22);
            Run("sceGxmSetFrontDepthWriteEnable", 1); // SCE_GXM_DEPTH_WRITE_DISABLED
            Run("sceGxmSetBackDepthWriteEnable", 0);
            Run("sceGxmSetFrontFragmentProgramEnable", 1);
            Run("sceGxmSetBackFragmentProgramEnable", 0);
            Run("sceGxmSetFrontStencilFunc", 3u << 25, 1, 2, 0xB, 0x3C, 0xC3); // two-sided off: the back side too
            Run("sceGxmSetFrontStencilRef", 0x55);
            Run("sceGxmSetRegionClip", 0x80000000, 4, 6, 100, 200);
            floats = [1.5f, 2.5f, -3.5f, 4.5f, 0.25f, 0.75f];
            Run("sceGxmSetViewport");
            g.SyncGuestState();
            DrawState st = g.State;
            Assert.Same(vp, g.VertexProgram);
            Assert.Null(g.FragmentProgram); // not registered
            Assert.Equal((7u, 9u), (g.VisFrontIndex, g.VisBackIndex));
            Assert.Equal((2, 5), ((int)st.Front.DepthFunc, (int)st.Back.DepthFunc));
            Assert.Equal((false, true, false, true), (st.Front.DepthWrite, st.Back.DepthWrite, st.Front.FragmentEnabled, st.Back.FragmentEnabled));
            StencilState fs = st.Front.Stencil;
            Assert.Equal((3, 1, 2, 3, 0x3C, 0xC3, 0x55), ((int)fs.Func, (int)fs.StencilFail, (int)fs.DepthFail, (int)fs.DepthPass, (int)fs.CompareMask, (int)fs.WriteMask, (int)fs.Ref));
            Assert.Equal(fs, st.Back.Stencil);
            Assert.Equal((2, 4, 6, 100, 200), ((int)st.RegionClipMode, st.ClipMinX, st.ClipMinY, st.ClipMaxX, st.ClipMaxY));
            Assert.Equal((1.5f, 2.5f, -3.5f, 4.5f, 0.25f, 0.75f), (st.VpOffX, st.VpScaleX, st.VpOffY, st.VpScaleY, st.VpOffZ, st.VpScaleZ));
            Assert.True(g.ViewportSet && g.RegionClipSet);
            // two-sided on: the front stencil calls leave the back side alone
            Run("sceGxmSetTwoSidedEnable", 1);
            Run("sceGxmSetBackStencilFunc", 1u << 25, 4, 5, 6, 0x11, 0x22);
            Run("sceGxmSetBackStencilRef", 0x66);
            Run("sceGxmSetFrontStencilFunc", 7u << 25, 0, 0, 0, 0xFF, 0xFF);
            Run("sceGxmSetFrontStencilRef", 0x77);
            g.SyncGuestState();
            StencilState bs = g.State.Back.Stencil;
            Assert.True(g.State.TwoSided);
            Assert.Equal((1, 4, 5, 6, 0x11, 0x22, 0x66), ((int)bs.Func, (int)bs.StencilFail, (int)bs.DepthFail, (int)bs.DepthPass, (int)bs.CompareMask, (int)bs.WriteMask, (int)bs.Ref));
            Assert.Equal((7, 0x77), ((int)g.State.Front.Stencil.Func, (int)g.State.Front.Stencil.Ref));
        }

        // program parameter queries: a parameter table at +0x28 (relative) with 3 entries
        uint prog = fixture.Memory.Alloc(0x100, "gcprog");
        GuestMemory.Fill(prog, 0, 0x100);
        GuestMemory.W32(prog + 0x24, 3);
        GuestMemory.W32(prog + 0x28, 0x18); // table at prog + 0x40
        Assert.Equal(prog + 0x40 + 2 * 16, RunGuest("sceGxmProgramGetParameter", prog, 2));
        Assert.Equal(0u, RunGuest("sceGxmProgramGetParameter", prog, 3));
        Assert.False(fellBack);
        RunGuest("sceGxmProgramGetParameter", 0, 0);
        Assert.True(fellBack);
        uint pparam = prog + 0x40 + 16;
        foreach ((int b4, int b5, int b6, int b7) in new[] { (0x30, 0x23, 9, 0x15), (0x01, 0x14, 7, 0x03), (0xA0, 0xF0, 0xFF, 0xFF) })
        {
            GuestMemory.W32(pparam, 0x80);
            GuestMemory.Write(pparam + 4, (byte)b4);
            GuestMemory.Write(pparam + 5, (byte)b5);
            GuestMemory.Write(pparam + 6, (byte)b6);
            GuestMemory.Write(pparam + 7, (byte)b7);
            GuestMemory.W32(pparam + 8, 0x11223344);
            GuestMemory.W32(pparam + 12, 0x55);
            foreach (string? f in new[] { "sceGxmProgramParameterGetName", "sceGxmProgramParameterGetCategory", "sceGxmProgramParameterGetType",
                "sceGxmProgramParameterGetComponentCount", "sceGxmProgramParameterGetContainerIndex", "sceGxmProgramParameterGetSemantic",
                "sceGxmProgramParameterGetSemanticIndex", "sceGxmProgramParameterGetArraySize", "sceGxmProgramParameterGetResourceIndex",
                "sceGxmProgramParameterIsSamplerCube" })
            {
                Assert.Equal(U(Call(gxm, f, pparam)), RunGuest(f, pparam));
                Assert.False(fellBack, f);
            }
        }
        Assert.Equal(0u, RunGuest("sceGxmProgramParameterGetName", 0));

        // sceGxmPrecomputedDrawSetVertexStream: errors in the C# order, streams without a slot not written
        uint pdraw = fixture.Memory.Alloc(0x20, "gcpdraw"), slots = fixture.Memory.Alloc(0x40, "gcslots");
        foreach ((uint st, uint idx, uint data) in new[] { (pdraw, 1u, 0x81000040u), (pdraw, 5u, 0x81000040u), (pdraw, 16u, 0x81000040u), (pdraw, 0u, 0u),
            (0u, 1u, 1u), (0u, 20u, 0u), (pdraw, 20u, 0u) })
        {
            GuestMemory.Fill(slots, 0xEE, 0x40);
            GuestMemory.W32(pdraw + 8, slots);
            GuestMemory.Write(pdraw + 12, (ushort)2);
            uint want = U(Call(gxm, "sceGxmPrecomputedDrawSetVertexStream", st, idx, data));
            byte[] mem = GuestMemory.ReadSpan(slots, 0x40).ToArray();
            GuestMemory.Fill(slots, 0xEE, 0x40);
            Assert.Equal(want, RunGuest("sceGxmPrecomputedDrawSetVertexStream", st, idx, data));
            Assert.False(fellBack);
            Assert.Equal(mem, GuestMemory.ReadSpan(slots, 0x40).ToArray());
        }

        uint tex = fixture.Memory.Alloc(0x10, "gctex");
        foreach (string? f in new[] { "sceGxmTextureSetUAddrModeSafe", "sceGxmTextureSetVAddrModeSafe" })
        {
            foreach ((uint type, uint mode) in new[] { (0x00000000u, 1u), (0x60000000u, 0xFFu), (0xC0000000u, 3u), (0x80000000u, 2u) })
            {
                GuestMemory.W32(tex, 0x12345678);
                GuestMemory.W32(tex + 4, type | 0x00ABCDEF);
                uint want = U(Call(gxm, f, tex, mode));
                uint w0 = GuestMemory.R32(tex);
                GuestMemory.W32(tex, 0x12345678);
                Assert.Equal(want, RunGuest(f, tex, mode));
                Assert.False(fellBack);
                Assert.Equal(w0, GuestMemory.R32(tex));
                Assert.Equal(U(Call(gxm, f, 0u, mode)), RunGuest(f, 0u, mode));
            }
        }

        // sceGxmSetUniformDataF: parameter (category@4 low nibble = 1 uniform, type@4 high nibble, components@5 low
        // nibble, array size@8, resource index@12)
        uint param = fixture.Memory.Alloc(0x10, "gcparam"), src = fixture.Memory.Alloc(0x40, "gcsrc"), ub = fixture.Memory.Alloc(0x100, "gcub");
        for (uint i = 0; i < 16; i++)
        {
            GuestMemory.W32(src + i * 4, 0x3F800000 + i * 0x1111);
        }

        foreach ((int b4, int comps, uint arraySize, uint offset, uint count, bool fast) in new[]
        {
            (0x01, 4, 1u, 0u, 4u, true), (0x01, 4, 1u, 2u, 2u, true), (0x01, 1, 8u, 3u, 5u, true), (0x01, 3, 1u, 0u, 0u, true),
            (0x01, 3, 4u, 1u, 7u, false), (0x11, 4, 1u, 0u, 4u, false), (0x02, 4, 1u, 0u, 4u, false),
            (0x01, 4, 3u, 2u, 9u, true), (0x01, 2, 6u, 3u, 7u, true), (0x11, 4, 3u, 0u, 8u, false),
        })
        {
            GuestMemory.Write(param + 4, (byte)b4);
            GuestMemory.Write(param + 5, (byte)comps);
            GuestMemory.W32(param + 8, arraySize);
            GuestMemory.W32(param + 12, 5);
            GuestMemory.Fill(ub, 0xEE, 0x100);
            uint want = U(Call(gxm, "sceGxmSetUniformDataF", ub, param, offset, count, src));
            byte[] mem = GuestMemory.ReadSpan(ub, 0x100).ToArray();
            GuestMemory.Fill(ub, 0xEE, 0x100);
            uint got = RunGuest("sceGxmSetUniformDataF", ub, param, offset, count, src);
            Assert.True((!fast && (b4 & 0xF) == 1) == fellBack, $"b4={b4:X} comps={comps} array={arraySize} offset={offset} count={count} fellBack={fellBack}");
            if (fellBack)
            {
                continue; // the C# version runs
            }

            Assert.Equal(want, got);
            Assert.Equal(mem, GuestMemory.ReadSpan(ub, 0x100).ToArray());
        }
        foreach ((uint b, uint p, uint s) in new[] { (0u, param, src), (ub, 0u, src), (ub, param, 0u) })
        {
            Assert.Equal(U(Call(gxm, "sceGxmSetUniformDataF", b, p, 0u, 1u, s)), RunGuest("sceGxmSetUniformDataF", b, p, 0u, 1u, s));
        }
    }

    /// <summary>sceGxmPrecomputed{Vertex,Fragment}StateSetAllUniformBuffers runs as guest code (FIFA 13 calls it ~680
    /// times per frame on its render thread): the routine returns without any SVC into the HLE dispatcher, and leaves the
    /// state's buffer array and R0 exactly as the C# version does, for 0, 1, 14, 15 and 0xFFFF buffer slots (at most the
    /// 14 non-default ones are written), a NULL state or array (INVALID_POINTER, nothing written), an unaligned array
    /// and an array that overlaps the destination (both copy forward, word by word).</summary>
    [Fact]
    public unsafe void SetAllUniformBuffersRunsAsGuestCode()
    {
        string? key = Environment.GetEnvironmentVariable("VITASHARP_GXM_GUEST_SETALLUB");
        if (!VitaSharp.Core.Hle.HleGuestCode.Enabled || key is "0" or "off")
        {
            return;
        }

        var gxm = new Gxm();
        uint trap = fixture.Memory.Alloc(0x10, "sauTrap");
        GuestMemory.W32(trap, 0xEF000000); // svc #0: where the routine returns to
        uint state = fixture.Memory.Alloc(0x40, "sauState");
        uint area = fixture.Memory.Alloc(0x200, "sauArea"); // the buffer array at +0x40, the source arrays around it
        uint stack = fixture.Memory.Alloc(0x100, "sauStack");
        uint destination = area + 0x40;

        void Reset(ushort buffers)
        {
            for (uint i = 0; i < 0x200; i += 4)
            {
                GuestMemory.W32(area + i, 0x81000000u + i);
            }

            GuestMemory.Fill(state, 0xCC, 0x40);
            GuestMemory.Write(state + 10, buffers);
            GuestMemory.W32(state + 12, destination);
        }

        foreach (string name in new[] { "sceGxmPrecomputedVertexStateSetAllUniformBuffers", "sceGxmPrecomputedFragmentStateSetAllUniformBuffers" })
        {
            uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(name).First(n => n.Library == "SceGxm").Nid;
            Assert.True(VitaSharp.Core.Hle.HleGuestCode.Has(nid), name + " has no guest-code routine: every call goes through the HLE dispatcher");
            uint code = VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, fixture.Memory, _ => 0x123);
            Assert.NotEqual(0u, code);

            var cases = new (uint State, uint Array, ushort Buffers)[]
            {
                (state, area + 0x100, 0), (state, area + 0x100, 1), (state, area + 0x100, 14), (state, area + 0x100, 15),
                (state, area + 0x100, 0xFFFF), (0, area + 0x100, 14), (state, 0, 14), (state, area + 0x102, 14),
                (state, area + 0x44, 14), (state, area + 0x3C, 14), (state, destination, 14),
            };
            foreach ((uint argState, uint argArray, ushort buffers) in cases)
            {
                Reset(buffers);
                uint want = U(Call(gxm, "PrecomputedSetAllUniformBuffers", argState, argArray));
                byte[] wantArea = GuestMemory.ReadSpan(area, 0x200).ToArray();
                byte[] wantState = GuestMemory.ReadSpan(state, 0x40).ToArray();

                Reset(buffers);
                using var core = new VitaSharp.Core.Cpu.CpuCore(new VitaSharp.Core.Cpu.BlockCache());
                CpuState* s = core.State;
                s->R[0] = argState;
                s->R[1] = argArray;
                s->R[13] = stack + 0x80;
                s->R[14] = trap;
                s->R[15] = code;
                s->Thumb = 0;
                Assert.Equal(VitaSharp.Core.Cpu.ExitReason.Svc, core.Run());
                string label = $"{name} state 0x{argState:X} array 0x{argArray:X} buffers {buffers}";
                Assert.True(s->SvcImm == 0, label + ": left guest code for the HLE dispatcher");
                Assert.Equal(stack + 0x80, s->R[13]);
                Assert.True(want == s->R[0], $"{label}: R0 0x{s->R[0]:X8}, C# 0x{want:X8}");
                Assert.Equal(wantArea, GuestMemory.ReadSpan(area, 0x200).ToArray());
                Assert.Equal(wantState, GuestMemory.ReadSpan(state, 0x40).ToArray());
            }
        }
    }

    /// <summary>F8: a function bound to guest code has no HLE call count, so the "PERF hle calls" line names it with the
    /// number of imports bound to it (an A/B of VITASHARP_GXM_GUEST_SETALLUB shows where the calls went).</summary>
    [Fact]
    public void PerfHleCallsLineNamesGuestCodeFunctions()
    {
        Assert.Equal("", VitaSharp.Core.Util.SessionReport.GuestCodePart(""));
        Assert.Equal("; in guest code, no HLE call (imports bound): f x2", VitaSharp.Core.Util.SessionReport.GuestCodePart("f x2"));
        if (!VitaSharp.Core.Hle.HleGuestCode.Enabled
            || Environment.GetEnvironmentVariable("VITASHARP_GXM_GUEST_SETALLUB") is "0" or "off")
        {
            return;
        }

        const string Name = "sceGxmPrecomputedFragmentStateSetAllUniformBuffers";
        uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(Name).First(n => n.Library == "SceGxm").Nid;
        static long Bound()
        {
            string summary = VitaSharp.Core.Hle.HleGuestCode.BoundSummary();
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(summary, Name + @" x(\d+)");
            return match.Success ? long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
        }

        long before = Bound();
        Assert.NotEqual(0u, VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, fixture.Memory, _ => 0x123));
        Assert.NotEqual(0u, VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, fixture.Memory, _ => 0x123));
        Assert.Equal(before + 2, Bound());
    }

    /// <summary>sceGxmDraw with a precomputed vertex/fragment state set reads the uniform buffers (including the
    /// default one, slot 14) and textures from the state, not from the context; with the state set back to NULL it
    /// reads the context again. WRC 4 fills each object's default uniform buffer inside its precomputed state and draws
    /// with sceGxmDraw.</summary>
    [Fact]
    public void ImmediateDrawUsesPrecomputedState()
    {
        var c = new VitaSharp.Core.Gxm.GxmContext { Handle = fixture.Memory.Alloc(0x40, "ctx") };
        c.VertexUniformBuffers[14] = 0x8100_0000;
        c.VertexUniformBuffers[0] = 0x8100_0100;
        c.FragmentUniformBuffers[14] = 0x8100_0200;
        c.FragmentTextures[0] = new VitaSharp.Core.Gpu.GxmTextureDesc(1, 2, 3, 4);

        // vertex state: 0 textures, 15 buffers (default buffer in slot 14); fragment state: 1 texture, 15 buffers
        uint vState = fixture.Memory.Alloc(0x20, "vstate"), vExtra = fixture.Memory.Alloc(0x100, "vextra");
        uint fState = fixture.Memory.Alloc(0x20, "fstate"), fExtra = fixture.Memory.Alloc(0x100, "fextra");
        foreach ((uint s, uint e, int tc) in new[] { (vState, vExtra, 0), (fState, fExtra, 1) })
        {
            GuestMemory.Fill(e, 0, 0x100);
            GuestMemory.W32(s + 4, e);
            GuestMemory.Write(s + 8, (ushort)tc);
            GuestMemory.Write(s + 10, (ushort)15);
            GuestMemory.W32(s + 12, e + (uint)tc * 16);
        }
        GuestMemory.W32(vExtra + 14 * 4, 0x8EC0_0040);
        GuestMemory.W32(fExtra + 16 + 14 * 4, 0x8EC0_0200);
        for (uint i = 0; i < 4; i++)
        {
            GuestMemory.W32(fExtra + i * 4, 0x10 + i);
        }

        c.PrecomputedVertexState = vState;
        c.PrecomputedFragmentState = fState;
        VitaSharp.Core.Hle.Modules.Gxm.ImmediateDrawState(c, out uint[]? vUbs, out uint[]? fUbs, out _, out GxmTextureDesc[]? fTex);
        Assert.Equal(0x8EC0_0040u, vUbs[14]);
        Assert.Equal(0x8EC0_0200u, fUbs[14]);
        Assert.Equal(new VitaSharp.Core.Gpu.GxmTextureDesc(0x10, 0x11, 0x12, 0x13), fTex[0]);
        Assert.Equal(0x8100_0000u, c.VertexUniformBuffers[14]); // the context's own state is untouched

        c.PrecomputedVertexState = c.PrecomputedFragmentState = 0;
        VitaSharp.Core.Hle.Modules.Gxm.ImmediateDrawState(c, out vUbs, out fUbs, out _, out fTex);
        Assert.Equal(0x8100_0000u, vUbs[14]);
        Assert.Equal(0x8100_0100u, vUbs[0]);
        Assert.Equal(0x8100_0200u, fUbs[14]);
        Assert.Equal(new VitaSharp.Core.Gpu.GxmTextureDesc(1, 2, 3, 4), fTex[0]);
    }

    /// <summary>A command list draw keeps only the visibility index; the word is resolved against the visibility buffer
    /// of the immediate context executing the list (sceGxmSetVisibilityBuffer is immediate-only, Vita3K). Tearaway's
    /// job workers record visibility tests on deferred contexts: with the deferred context's (absent) buffer, no result
    /// was ever written and the game hid the tested objects every other frame.</summary>
    [Fact]
    public void DeferredVisibilityResolvesAgainstExecutingContext()
    {
        MethodInfo resolve = typeof(Gxm).GetMethod("VisibilityAddress", BindingFlags.Static | BindingFlags.NonPublic)!;
        var imm = new VitaSharp.Core.Gxm.GxmContext { Handle = 1, VisBuffer = 0x608C_1000, VisStride = 0x800 };
        var deferred = new VitaSharp.Core.Gxm.GxmContext { Handle = 2, Deferred = true };
        Assert.Equal(0x608C_1004u, U(resolve.Invoke(null, [imm, 1u])));
        Assert.Equal(0u, U(resolve.Invoke(null, [imm, 0x200u])));     // past the per-core stride
        Assert.Equal(0u, U(resolve.Invoke(null, [deferred, 1u])));    // no buffer of its own
    }

    /// <summary>GXP parameter semantics (SceGxmProgramParameter +6 semantic, +7 semantic index; vita-headers
    /// SceGxmParameterSemantic, Vita3K sceGxmProgramFindParameterBySemantic/ParameterGetSemantic): only vertex
    /// attributes have a semantic, the index is the low nibble, NONE never matches, and the old-SDK `_`-prefixed
    /// NIDs (0xAAFD61D5, 0x7FFFDD7A) are bound to the same functions.</summary>
    [Fact]
    public void ProgramParameterSemantics()
    {
        const uint Position = 11, Color = 6, TexCoord = 14;
        var gxm = new Gxm();
        uint prog = fixture.Memory.Alloc(0x200, "gxpsem");
        GuestMemory.Fill(prog, 0, 0x200);
        GuestMemory.W32(prog + 8, 0x200);            // size
        GuestMemory.W32(prog + 0x24, 4);             // parameter count
        GuestMemory.W32(prog + 0x28, 0x100 - 0x28);  // parameters at +0x100 (16 bytes each)
        GuestMemory.W32(prog + 0x2C, 0x1C0 - 0x2C);  // empty varyings block
        uint nameAt = 0x180;
        void Param(int i, string name, uint category, uint components, uint semantic, uint semanticIndex, uint resource)
        {
            uint p = prog + 0x100 + (uint)i * 16;
            GuestMemory.W32(p, prog + nameAt - p);
            foreach (char ch in name)
            {
                GuestMemory.Write(prog + nameAt++, (byte)ch);
            }

            nameAt++;
            GuestMemory.Write(p + 4, (byte)category);            // type F32 (0) in the high nibble
            GuestMemory.Write(p + 5, (byte)components);
            GuestMemory.Write(p + 6, (byte)semantic);
            GuestMemory.Write(p + 7, (byte)semanticIndex);
            GuestMemory.W32(p + 8, 1);
            GuestMemory.W32(p + 12, resource);
        }
        Param(0, "wvp", 1, 4, Position, 0, 0);       // a uniform with a stray semantic byte: never a match
        Param(1, "aPos", 0, 3, Position, 0, 0);
        Param(2, "aCol", 0, 4, Color, 0, 4);
        Param(3, "aUv1", 0, 2, TexCoord, 0x21, 8);    // index 1 (high nibble ignored)
        uint P(int i) => prog + 0x100 + (uint)i * 16;

        Assert.Equal(0u, U(Call(gxm, "sceGxmProgramParameterGetSemantic", P(0))));
        Assert.Equal(Position, U(Call(gxm, "sceGxmProgramParameterGetSemantic", P(1))));
        Assert.Equal(Color, U(Call(gxm, "sceGxmProgramParameterGetSemantic", P(2))));
        Assert.Equal(TexCoord, U(Call(gxm, "sceGxmProgramParameterGetSemantic", P(3))));
        Assert.Equal(1u, U(Call(gxm, "sceGxmProgramParameterGetSemanticIndex", P(3))));
        Assert.Equal(0u, U(Call(gxm, "sceGxmProgramParameterGetSemanticIndex", P(2))));

        Assert.Equal(P(1), U(Call(gxm, "sceGxmProgramFindParameterBySemantic", prog, Position, 0u)));
        Assert.Equal(P(2), U(Call(gxm, "sceGxmProgramFindParameterBySemantic", prog, Color, 0u)));
        Assert.Equal(P(3), U(Call(gxm, "sceGxmProgramFindParameterBySemantic", prog, TexCoord, 1u)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmProgramFindParameterBySemantic", prog, TexCoord, 0u)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmProgramFindParameterBySemantic", prog, 0u, 0u)));
        Assert.Equal(0u, U(Call(gxm, "sceGxmProgramFindParameterBySemantic", 0u, Position, 0u)));

        uint[] Nids(string method) => typeof(Gxm).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .GetCustomAttributes<VitaSharp.Core.Hle.HleAttribute>().Select(a => a.Nid).ToArray();
        Assert.Contains(0xAAFD61D5u, Nids("sceGxmProgramParameterGetSemantic"));
        Assert.Contains(0x7FFFDD7Au, Nids("sceGxmProgramFindParameterBySemantic"));
        Assert.Contains(0u, Nids("sceGxmProgramParameterGetSemantic"));     // and the current NID by name
    }
}
