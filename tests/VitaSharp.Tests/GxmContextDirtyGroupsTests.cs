using System.Collections.Concurrent;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The dirty groups of an immediate context's guest layout (Gxm/GxmObjects.cs GxmContext.DirtyOffset): the setters that
/// are guest code (Hle/HleGuestCode) store into the context's guest memory, and every draw used to read all of it again
/// (~560 bytes; FIFA 13 on the phone: 0.62-0.85 us a draw, ~840 draws a frame). Each setter now marks its group and a
/// draw reads only the marked groups. The context is opaque to the game (vita-headers: <c>typedef struct SceGxmContext
/// SceGxmContext;</c>) and here its memory is ours (sceGxmCreateContext allocates it, not the game's host memory), so the
/// setters are its only writers. A draw must still see every value a setter wrote, a save state load and a new context
/// read everything, and a draw with no setter before it reads nothing.
/// </summary>
[Collection("guest")]
public sealed class GxmContextDirtyGroupsTests : IDisposable
{
    private const uint Width = 64, Height = 64;
    private const uint FallbackIndex = 0x123;

    private readonly record struct Drawn(uint VertexProgram, uint FragmentProgram, DrawState State, uint[] Streams, uint[] VertexUbs, uint[] FragmentUbs, GxmTextureDesc[] FragmentTextures);

    private sealed class Recorder : IGpuBackend
    {
        public readonly ConcurrentQueue<Drawn> Draws = new();

        public void Execute(GpuCommand command)
        {
            if (command is DrawCommand d)
            {
                Draws.Enqueue(new Drawn(d.VertexProgram.Handle, d.FragmentProgram.Handle, d.State, [.. d.Streams], [.. d.VertexUniformAddrs.AsSpan(0, 14)], [.. d.FragmentUniformAddrs.AsSpan(0, 14)], [.. d.FragmentTextures]));
            }
        }

        public void Dispose()
        {
        }
    }

    private readonly GuestMemoryFixture _fixture;
    private readonly HleHarness _harness;
    private readonly Recorder _rec = new();
    private readonly bool _contextBindings = VitaSharp.Core.Hle.HleGuestCode.ContextBindings;
    private Gxm Gxm => _harness.Module<Gxm>();

    public GxmContextDirtyGroupsTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        VitaSharp.Core.Hle.HleGuestCode.ContextBindings = true;
        _harness = new HleHarness(fixture, "gxm-context-dirty");
        _harness.Emu.Gpu.Backend = _rec;
    }

    public void Dispose()
    {
        VitaSharp.Core.Hle.HleGuestCode.Forget(this);
        Call(Gxm, "sceGxmTerminate");
        VitaSharp.Core.Hle.HleGuestCode.ContextBindings = _contextBindings;
        _harness.Dispose();
    }

    private uint Out() => _harness.Word(0);

    private GxmContext ContextOf(uint handle) => (GxmContext)Invoke(Gxm, "Ctx", handle)!;

    private uint Context()
    {
        uint p = _harness.Alloc(0x24), o = Out();
        GuestMemory.W32(p + 8, _harness.Alloc(0x1000));
        GuestMemory.W32(p + 12, 0x1000);
        GuestMemory.W32(p + 16, _harness.Alloc(0x4000));
        GuestMemory.W32(p + 20, 0x4000);
        GuestMemory.W32(p + 24, _harness.Alloc(0x4000));
        GuestMemory.W32(p + 28, 0x4000);
        Assert.Equal(0, Call(Gxm, "sceGxmCreateContext", p, new Ptr<uint>(o)));
        return GuestMemory.R32(o);
    }

    private uint Program(bool fragment)
    {
        ulong[] code = fragment ? [] : [0x6081000460600003, 0x50C9000A20200180];
        uint size = 0x100 + (uint)code.Length * 8;
        uint p = _harness.Alloc(size);
        GuestMemory.W32(p, 0x00505847);
        GuestMemory.W32(p + 8, size);
        if (fragment)
        {
            GuestMemory.W32(p + 0x14, GxpProgram.FlagFragment);
        }

        GuestMemory.W32(p + 0x3C, (uint)code.Length);
        GuestMemory.W32(p + 0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            GuestMemory.W32(p + 0x100 + (uint)i * 8, (uint)code[i]);
            GuestMemory.W32(p + 0x104 + (uint)i * 8, (uint)(code[i] >> 32));
        }

        return p;
    }

    private readonly record struct Scene(uint Rt, uint Color, uint Sync, uint Vp, uint Fp, uint OtherFp, uint Indices);

    private Scene Setup()
    {
        uint init = _harness.Alloc(0x14);
        GuestMemory.W32(init + 4, 2);
        GuestMemory.W32(init + 16, 0x200000);
        Assert.Equal(0, Call(Gxm, "sceGxmInitialize", init));
        uint rtp = _harness.Alloc(0x14), o = Out();
        GuestMemory.Write(rtp + 4, (ushort)Width);
        GuestMemory.Write(rtp + 6, (ushort)Height);
        GuestMemory.Write(rtp + 8, (ushort)1);
        GuestMemory.W32(rtp + 16, 0x1234);
        Assert.Equal(0, Call(Gxm, "sceGxmCreateRenderTarget", rtp, new Ptr<uint>(o)));
        uint rt = GuestMemory.R32(o);
        uint color = _harness.Alloc(0x40), data = _harness.Alloc(Width * Height * 4);
        Assert.Equal(0, Call(Gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, 0u, 0u, Width, Height, Width, data));
        Assert.Equal(0, Call(Gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(o)));
        uint sync = GuestMemory.R32(o);
        uint pp = _harness.Alloc(0x40);
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreate", pp, new Ptr<uint>(o)));
        uint patcher = GuestMemory.R32(o);
        uint vid = Out(), fid = Out();
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherRegisterProgram", patcher, Program(false), new Ptr<uint>(vid)));
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherRegisterProgram", patcher, Program(true), new Ptr<uint>(fid)));
        uint attr = _harness.Alloc(8), stream = _harness.Alloc(4), vp = Out(), fp = Out(), otherFp = Out();
        GuestMemory.Write(attr + 5, (byte)3);
        GuestMemory.Write(stream, (ushort)12);
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreateVertexProgram", patcher, GuestMemory.R32(vid), attr, 1u, stream, 1u, new Ptr<uint>(vp)));
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(fid), 0u, 0u, 0u, GuestMemory.R32(vp), new Ptr<uint>(fp)));
        uint blend = _harness.Alloc(4);
        GuestMemory.W32(blend, 0x0000000F);
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(fid), 0u, 0u, blend, GuestMemory.R32(vp), new Ptr<uint>(otherFp)));
        Assert.NotEqual(GuestMemory.R32(fp), GuestMemory.R32(otherFp));
        uint indices = _harness.Alloc(0x10);
        GuestMemory.Write(indices + 2, (ushort)1);
        GuestMemory.Write(indices + 4, (ushort)2);
        _harness.Emu.Running = true;
        return new Scene(rt, color, sync, GuestMemory.R32(vp), GuestMemory.R32(fp), GuestMemory.R32(otherFp), indices);
    }

    /// <summary>Runs the guest-code version of <paramref name="name"/> (Hle/HleGuestCode) on a fresh core with r0-r3 from
    /// <paramref name="args"/> and the rest on the stack; asserts it stayed in guest code.</summary>
    private unsafe void Guest(string name, params uint[] args)
    {
        uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(name).First(n => n.Library == "SceGxm").Nid;
        uint code = VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, _fixture.Memory, _ => FallbackIndex, owner: this);
        Assert.True(code != 0, $"{name} has no guest-code version: every call is an HLE call");
        uint trap = _harness.Alloc(0x10), stack = _harness.Alloc(0x100);
        GuestMemory.W32(trap, 0xEF000000); // svc #0: where the routine returns to
        for (int i = 4; i < args.Length; i++)
        {
            GuestMemory.W32(stack + 0x80 + (uint)(i - 4) * 4, args[i]);
        }

        using var core = new CpuCore(new BlockCache());
        CpuState* s = core.State;
        for (int i = 0; i < Math.Min(args.Length, 4); i++)
        {
            s->R[i] = args[i];
        }

        s->R[13] = stack + 0x80;
        s->R[14] = trap;
        s->R[15] = code;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        Assert.False(s->SvcImm == FallbackIndex, $"{name} went to its C# version (an HLE call)");
    }

    private uint Texture(uint seed)
    {
        uint t = _harness.Alloc(0x10);
        for (uint i = 0; i < 4; i++)
        {
            GuestMemory.W32(t + i * 4, seed * 0x01010101 + i);
        }

        return t;
    }

    /// <summary>Begins a scene on <paramref name="ctx"/> with the programs bound by guest code and one draw, so the groups
    /// the scene's start and the setters marked are read.</summary>
    private void Begin(uint ctx, Scene s)
    {
        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        Guest("sceGxmSetVertexProgram", ctx, s.Vp);
        Guest("sceGxmSetFragmentProgram", ctx, s.Fp);
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
    }

    private void End(uint ctx)
    {
        Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
        Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
        _harness.Emu.Gpu.WaitIdle();
    }

    private Drawn DrawAndWait(uint ctx, Scene s)
    {
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        End(ctx);
        Drawn drawn = _rec.Draws.ToArray()[^1];
        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        return drawn;
    }

    /// <summary>The regression: a draw with no setter since the previous draw reads none of the context's guest layout
    /// (before: all six groups, ~560 bytes, at every draw).</summary>
    [Fact]
    public void TwoDrawsWithNoSetterBetweenThemReadNoGroupTheSecondTime()
    {
        Scene s = Setup();
        uint ctx = Context();
        Begin(ctx, s);
        GxmContext c = ContextOf(ctx);
        long before = c.GroupsRead;
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        Assert.Equal(0, c.LastGroupsRead);
        Assert.Equal(0, c.GroupsRead - before);
        End(ctx);
        Drawn[] draws = _rec.Draws.ToArray();
        Assert.Equal(3, draws.Length);
        Assert.All(draws, d => Assert.Equal((s.Vp, s.Fp), (d.VertexProgram, d.FragmentProgram)));
    }

    /// <summary>Each guest-code setter marks only its own group, and the next draw sees the value it wrote.</summary>
    [Fact]
    public void EachSetterMarksOnlyItsGroupAndTheNextDrawSeesTheNewValue()
    {
        Scene s = Setup();
        uint ctx = Context();
        uint texture = Texture(0x5A);
        Begin(ctx, s);
        GxmContext c = ContextOf(ctx);
        (string Name, uint[] Args, int Group, Func<Drawn, bool> Seen)[] cases =
        [
            ("sceGxmSetFragmentProgram", [ctx, s.OtherFp], GxmContext.GroupPrograms, d => d.FragmentProgram == s.OtherFp),
            ("sceGxmSetVertexProgram", [ctx, s.Vp], GxmContext.GroupPrograms, d => d.VertexProgram == s.Vp),
            ("sceGxmSetFrontDepthFunc", [ctx, 3u << 22], GxmContext.GroupState, d => d.State.Front.DepthFunc == 3),
            ("sceGxmSetBackDepthWriteEnable", [ctx, 1u], GxmContext.GroupState, d => !d.State.Back.DepthWrite),
            ("sceGxmSetTwoSidedEnable", [ctx, 1u], GxmContext.GroupState, d => d.State.TwoSided),
            ("sceGxmSetBackStencilRef", [ctx, 0x77u], GxmContext.GroupState, d => d.State.Back.Stencil.Ref == 0x77),
            ("sceGxmSetFrontStencilFunc", [ctx, 5u << 25, 1u, 2u, 3u, 0xF0u, 0x0Fu], GxmContext.GroupState, d => d.State.Front.Stencil.Func == 5 && d.State.Front.Stencil.CompareMask == 0xF0),
            ("sceGxmSetRegionClip", [ctx, 2u << 30, 1u, 2u, 30u, 40u], GxmContext.GroupState, d => (d.State.RegionClipMode, d.State.ClipMinX, d.State.ClipMaxY) == (2, 1, 40)),
            ("sceGxmSetFrontVisibilityTestIndex", [ctx, 9u], GxmContext.GroupState, _ => c.VisFrontIndex == 9),
            ("sceGxmSetVertexStream", [ctx, 3u, 0x81000300u], GxmContext.GroupStreams, d => d.Streams[3] == 0x81000300),
            ("sceGxmSetVertexUniformBuffer", [ctx, 13u, 0x81001300u], GxmContext.GroupVertexUniformBuffers, d => d.VertexUbs[13] == 0x81001300),
            ("sceGxmSetFragmentUniformBuffer", [ctx, 4u, 0x81002400u], GxmContext.GroupFragmentUniformBuffers, d => d.FragmentUbs[4] == 0x81002400),
            ("sceGxmSetFragmentTexture", [ctx, 7u, texture], GxmContext.GroupFragmentTextures, d => d.FragmentTextures[7] == GxmTextureDesc.Read(texture)),
        ];
        foreach ((string name, uint[] args, int group, Func<Drawn, bool> seen) in cases)
        {
            Guest(name, args);
            Drawn drawn = DrawAndWait(ctx, s);
            Assert.True(seen(drawn), $"the draw after {name} did not see its value");
        }

        // the groups, each setter alone between two draws (the scene's start marks groups of its own: measured inside one)
        foreach ((string name, uint[] args, int group, Func<Drawn, bool> _) in cases)
        {
            Guest(name, args);
            Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
            Assert.True(c.LastGroupsRead == 1 << group, $"{name}: groups read 0x{c.LastGroupsRead:X2}, expected 0x{1 << group:X2}");
        }

        End(ctx);
    }

    /// <summary>A new context, and every context after a save state load, reads all its groups at the first sync, with the
    /// values it had.</summary>
    [Fact]
    public void ANewContextAndASaveStateLoadReadEveryGroup()
    {
        Scene s = Setup();
        uint ctx = Context();
        GxmContext fresh = ContextOf(ctx);
        fresh.SyncGuestState();
        Assert.Equal(GxmContext.AllGroups, fresh.LastGroupsRead);
        Begin(ctx, s);
        Guest("sceGxmSetVertexStream", ctx, 5u, 0x81000500u);
        Guest("sceGxmSetFrontDepthFunc", ctx, 4u << 22);
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        End(ctx);

        var writer = new VitaSharp.Core.SaveState.SnapshotWriter();
        ((VitaSharp.Core.SaveState.ISnapshotState)Gxm).SaveState(writer);
        ((VitaSharp.Core.SaveState.ISnapshotState)Gxm).LoadState(new VitaSharp.Core.SaveState.SnapshotReader(writer.Data.ToArray()));
        GxmContext loaded = ContextOf(ctx);
        Assert.NotSame(fresh, loaded);
        loaded.SyncGuestState();
        Assert.Equal(GxmContext.AllGroups, loaded.LastGroupsRead);
        Assert.Equal(0x81000500u, loaded.Streams[5]);
        Assert.Equal(4, loaded.State.Front.DepthFunc);
        Assert.Equal(s.Fp, loaded.FragmentProgram?.Handle);
        loaded.SyncGuestState();
        Assert.Equal(0, loaded.LastGroupsRead);

        // a context destroyed and created again (the same memory may come back) reads everything too
        Assert.Equal(0, Call(Gxm, "sceGxmDestroyContext", ctx));
        uint again = Context();
        GxmContext recreated = ContextOf(again);
        recreated.SyncGuestState();
        Assert.Equal(GxmContext.AllGroups, recreated.LastGroupsRead);
        Assert.Equal(0u, recreated.Streams[5]);
    }

    /// <summary>A sync allocates nothing, with or without marked groups (PERF allocated: 0 bytes a draw).</summary>
    [Fact]
    public void ASyncAllocatesNothing()
    {
        Setup();
        uint ctx = Context();
        GxmContext c = ContextOf(ctx);
        for (int i = 0; i < 64; i++)
        {
            GuestMemory.Write(ctx + GxmContext.DirtyOffset + (uint)(i % 6), (byte)1);
            c.SyncGuestState();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
        {
            if ((i & 1) == 0)
            {
                GuestMemory.Write(ctx + GxmContext.DirtyOffset + (uint)(i % 6), (byte)1);
            }

            c.SyncGuestState();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>F8: the PERF hle calls line says how many groups each sync read again.</summary>
    [Fact]
    public void ThePerfLineSaysTheGroupsReadPerSync()
    {
        Assert.Equal("GXM context syncs 840/frame, groups re-read 0.50/sync (420/frame)", VitaSharp.Core.Util.SessionReport.ContextSyncText(8400, 4200, 10));
        Assert.Equal("GXM context syncs 0/frame, groups re-read 0.00/sync (0/frame)", VitaSharp.Core.Util.SessionReport.ContextSyncText(0, 0, 0));
        Scene s = Setup();
        uint ctx = Context();
        Begin(ctx, s);
        long syncs = GxmContext.GuestStateSyncs;
        long groups = GxmContext.GuestGroupsRead;
        Guest("sceGxmSetVertexStream", ctx, 1u, 0x81000100u);
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        Assert.True(GxmContext.GuestStateSyncs - syncs >= 1, "the draw's sync was not counted");
        Assert.True(GxmContext.GuestGroupsRead - groups >= 1, "the group the setter marked was not counted");
        End(ctx);
    }
}
