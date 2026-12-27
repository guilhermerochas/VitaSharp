using System.Collections.Concurrent;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The per-draw binding setters of libgxm (sceGxmSetVertexStream, sceGxmSet{Vertex,Fragment}UniformBuffer,
/// sceGxmSetFragmentTexture) on the phone's path: on the Vita they are user code storing into the
/// context; here an immediate context keeps those bindings in its guest memory and the setters run as guest code, with
/// no HLE call. FIFA 13 (Android, 11/12): ~630 of these calls a frame, ~1.4 us of HLE dispatch each on the render
/// thread. A draw must see exactly the bindings the C# setters would have given it, and a call the C# version refuses
/// (NULL context or pointer, index out of range) still goes to it and returns the same error.
/// </summary>
[Collection("guest")]
public sealed class GxmGuestBindingsTests : IDisposable
{
    private const uint Width = 64, Height = 64;
    private const uint FallbackIndex = 0x123;
    private const uint InvalidValue = 0x805B0003, InvalidPointer = 0x805B0004;

    private readonly record struct Bindings(uint[] Streams, uint[] VertexUbs, uint[] FragmentUbs, GxmTextureDesc[] FragmentTextures);

    private sealed class Recorder : IGpuBackend
    {
        public readonly ConcurrentQueue<Bindings> Draws = new();

        public void Execute(GpuCommand command)
        {
            if (command is DrawCommand d)
            {
                Draws.Enqueue(new Bindings([.. d.Streams], [.. d.VertexUniformAddrs.AsSpan(0, 14)], [.. d.FragmentUniformAddrs.AsSpan(0, 14)], [.. d.FragmentTextures]));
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

    public GxmGuestBindingsTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        VitaSharp.Core.Hle.HleGuestCode.ContextBindings = true;
        _harness = new HleHarness(fixture, "gxm-guest-bindings");
        _harness.Emu.Gpu.Backend = _rec;
    }

    public void Dispose()
    {
        // the routines were placed in this harness's memory, which its end gives back: the next test places its own
        VitaSharp.Core.Hle.HleGuestCode.Forget(this);
        Call(Gxm, "sceGxmTerminate");
        VitaSharp.Core.Hle.HleGuestCode.ContextBindings = _contextBindings;
        _harness.Dispose();
    }

    private uint Out() => _harness.Word(0);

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

    private readonly record struct Scene(uint Rt, uint Color, uint Sync, uint Vp, uint Fp, uint Indices);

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
        uint attr = _harness.Alloc(8), stream = _harness.Alloc(4), vp = Out(), fp = Out();
        GuestMemory.Write(attr + 5, (byte)3);
        GuestMemory.Write(stream, (ushort)12);
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreateVertexProgram", patcher, GuestMemory.R32(vid), attr, 1u, stream, 1u, new Ptr<uint>(vp)));
        Assert.Equal(0, Call(Gxm, "sceGxmShaderPatcherCreateFragmentProgram", patcher, GuestMemory.R32(fid), 0u, 0u, 0u, GuestMemory.R32(vp), new Ptr<uint>(fp)));
        uint indices = _harness.Alloc(0x10);
        GuestMemory.Write(indices + 2, (ushort)1);
        GuestMemory.Write(indices + 4, (ushort)2);
        _harness.Emu.Running = true;
        return new Scene(rt, color, sync, GuestMemory.R32(vp), GuestMemory.R32(fp), indices);
    }

    /// <summary>Runs the guest-code version of <paramref name="name"/> (Hle/HleGuestCode) on a fresh core; returns r0 and
    /// whether it left for its C# version (the arguments then still in r0-r3).</summary>
    private unsafe uint RunGuest(string name, out bool fellBack, params uint[] args)
    {
        uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(name).First(n => n.Library == "SceGxm").Nid;
        uint code = VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, _fixture.Memory, _ => FallbackIndex, owner: this);
        Assert.True(code != 0, $"{name} has no guest-code version: every call is an HLE call");
        uint trap = _harness.Alloc(0x10), stack = _harness.Alloc(0x100);
        GuestMemory.W32(trap, 0xEF000000); // svc #0: where the routine returns to
        using var core = new CpuCore(new BlockCache());
        CpuState* s = core.State;
        for (int i = 0; i < args.Length; i++)
        {
            s->R[i] = args[i];
        }

        s->R[13] = stack + 0x80;
        s->R[14] = trap;
        s->R[15] = code;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        fellBack = s->SvcImm == FallbackIndex;
        if (fellBack)
        {
            for (int i = 0; i < args.Length; i++)
            {
                Assert.Equal(args[i], s->R[i]); // the C# version's arguments
            }
        }

        return s->R[0];
    }

    /// <summary>A valid call of a binding setter stores without leaving guest code and returns 0.</summary>
    private void Guest(string name, params uint[] args)
    {
        Assert.Equal(0u, RunGuest(name, out bool fellBack, args));
        Assert.False(fellBack, $"{name} went to its C# version (an HLE call)");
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

    private Bindings DrawOne(uint ctx, Scene s, Action<uint> bind)
    {
        int before = _rec.Draws.Count;
        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        Invoke(Gxm, "sceGxmSetVertexProgram", ctx, s.Vp);
        Invoke(Gxm, "sceGxmSetFragmentProgram", ctx, s.Fp);
        bind(ctx);
        Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
        Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
        Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
        _harness.Emu.Gpu.WaitIdle();
        Assert.Equal(before + 1, _rec.Draws.Count);
        return _rec.Draws.ToArray()[^1];
    }

    private static void AssertSame(Bindings want, Bindings got)
    {
        Assert.Equal(want.Streams, got.Streams);
        Assert.Equal(want.VertexUbs, got.VertexUbs);
        Assert.Equal(want.FragmentUbs, got.FragmentUbs);
        Assert.Equal(want.FragmentTextures, got.FragmentTextures);
    }

    /// <summary>Streams, uniform buffers and textures set by the guest-code setters between draws reach each draw exactly
    /// as the C# setters' do, also when the next draw changes some of them; none of those calls is an HLE call.</summary>
    [Fact]
    public void BindingSettersAreGuestCodeAndEachDrawSeesTheSameBindingsAsTheHlePath()
    {
        Scene s = Setup();
        uint guestCtx = Context(), hleCtx = Context();
        uint tex0 = Texture(0x11), tex15 = Texture(0x22), tex3 = Texture(0x33);
        (string Name, uint Index, uint Data)[] first =
        [
            ("sceGxmSetVertexStream", 0, 0x81000000), ("sceGxmSetVertexStream", 15, 0x81000100),
            ("sceGxmSetVertexUniformBuffer", 0, 0x81001000), ("sceGxmSetVertexUniformBuffer", 13, 0x81001100),
            ("sceGxmSetFragmentUniformBuffer", 2, 0x81002000), ("sceGxmSetFragmentUniformBuffer", 13, 0x81002100),
            ("sceGxmSetFragmentTexture", 0, tex0), ("sceGxmSetFragmentTexture", 15, tex15),
        ];
        (string Name, uint Index, uint Data)[] second =
        [
            ("sceGxmSetVertexStream", 0, 0x81000200), ("sceGxmSetVertexUniformBuffer", 0, 0x81001200),
            ("sceGxmSetFragmentUniformBuffer", 7, 0x81002200), ("sceGxmSetFragmentTexture", 3, tex3),
            ("sceGxmSetFragmentTexture", 0, tex3),
        ];

        Bindings hle1 = DrawOne(hleCtx, s, c =>
        {
            foreach ((string name, uint index, uint data) in first)
            {
                Assert.Equal(0, Call(Gxm, name, c, index, data));
            }
        });
        Bindings guest1 = DrawOne(guestCtx, s, c =>
        {
            foreach ((string name, uint index, uint data) in first)
            {
                Guest(name, c, index, data);
            }
        });
        AssertSame(hle1, guest1);
        Assert.Equal(0x81000100u, guest1.Streams[15]);
        Assert.Equal(GxmTextureDesc.Read(tex15), guest1.FragmentTextures[15]);

        // the texture is read at the call: a later change of its words is not seen by the draw
        GuestMemory.W32(tex3, 0xDEADBEEF);
        Bindings hle2 = DrawOne(hleCtx, s, c =>
        {
            foreach ((string name, uint index, uint data) in second)
            {
                Assert.Equal(0, Call(Gxm, name, c, index, data));
            }
        });
        Bindings guest2 = DrawOne(guestCtx, s, c =>
        {
            foreach ((string name, uint index, uint data) in second)
            {
                Guest(name, c, index, data);
            }
        });
        AssertSame(hle2, guest2);
        Assert.Equal(0x81000100u, guest2.Streams[15]); // kept from the first draw
        Assert.Equal(0x81002200u, guest2.FragmentUbs[7]);
    }

    /// <summary>sceGxmDrawPrecomputed: the streams come from the precomputed draw, the uniform buffers and textures from the
    /// precomputed states up to their counts, and what they do not have from the context's bindings.</summary>
    [Fact]
    public void APrecomputedDrawSeesItsStatesAndTheContextBindingsPastTheirCounts()
    {
        Scene s = Setup();
        uint ctx = Context();
        uint draw = _harness.Alloc(0x20), streams = _harness.Alloc(8);
        uint vertexState = _harness.Alloc(0x10), vertexExtra = _harness.Alloc(0x80);
        uint fragmentState = _harness.Alloc(0x10), fragmentExtra = _harness.Alloc(0x80);
        uint kept = Texture(0x77);
        GuestMemory.W32(draw, s.Vp);
        GuestMemory.W32(draw + 8, streams);
        GuestMemory.Write(draw + 12, (ushort)2);
        GuestMemory.W32(draw + 20, s.Indices);
        GuestMemory.W32(draw + 24, 3);
        GuestMemory.W32(draw + 28, 1);
        GuestMemory.W32(streams, 0x81003000);
        GuestMemory.W32(streams + 4, 0x81003100);
        (uint State, uint Program, uint Extra, uint Seed)[] states = [(vertexState, s.Vp, vertexExtra, 0x81004000), (fragmentState, s.Fp, fragmentExtra, 0x81005000)];
        foreach ((uint state, uint program, uint extra, uint seed) in states)
        {
            GuestMemory.W32(state, program);
            GuestMemory.W32(state + 4, extra);
            GuestMemory.Write(state + 8, (ushort)1); // one texture
            GuestMemory.Write(state + 10, (ushort)2); // two uniform buffers
            GuestMemory.W32(state + 12, extra + 16);
            for (uint offset = 0; offset < 24; offset += 4)
            {
                GuestMemory.W32(extra + offset, seed + offset);
            }
        }

        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        Guest("sceGxmSetVertexUniformBuffer", ctx, 0, 0x81006000);
        Guest("sceGxmSetVertexUniformBuffer", ctx, 2, 0x81006100);
        Guest("sceGxmSetFragmentUniformBuffer", ctx, 2, 0x81006200);
        Guest("sceGxmSetFragmentTexture", ctx, 1, kept);
        Invoke(Gxm, "sceGxmSetPrecomputedVertexState", ctx, vertexState);
        Invoke(Gxm, "sceGxmSetPrecomputedFragmentState", ctx, fragmentState);
        Assert.Equal(0, Call(Gxm, "sceGxmDrawPrecomputed", ctx, draw));
        Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
        Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
        _harness.Emu.Gpu.WaitIdle();

        Bindings drawn = Assert.Single(_rec.Draws);
        Assert.Equal((0x81003000u, 0x81003100u, 0u), (drawn.Streams[0], drawn.Streams[1], drawn.Streams[2]));
        Assert.Equal((0x81004010u, 0x81004014u, 0x81006100u), (drawn.VertexUbs[0], drawn.VertexUbs[1], drawn.VertexUbs[2]));
        Assert.Equal((0x81005010u, 0x81005014u, 0x81006200u), (drawn.FragmentUbs[0], drawn.FragmentUbs[1], drawn.FragmentUbs[2]));
        Assert.Equal(new GxmTextureDesc(0x81005000, 0x81005004, 0x81005008, 0x8100500C), drawn.FragmentTextures[0]);
        Assert.Equal(GxmTextureDesc.Read(kept), drawn.FragmentTextures[1]);
    }

    /// <summary>A precomputed draw with its own memory for both states, the counts of entries they may have and the streams.</summary>
    private readonly record struct Precomputed(uint Draw, uint Streams, uint VertexState, uint VertexTables, uint FragmentState, uint FragmentTables);

    private Precomputed MakePrecomputed(Scene s)
    {
        var made = new Precomputed(_harness.Alloc(0x20), _harness.Alloc(0x40), _harness.Alloc(0x10), _harness.Alloc(0x200), _harness.Alloc(0x10), _harness.Alloc(0x200));
        GuestMemory.W32(made.Draw + 8, made.Streams);
        GuestMemory.W32(made.Draw + 20, s.Indices);
        GuestMemory.W32(made.Draw + 24, 3);
        GuestMemory.W32(made.Draw + 28, 1);
        GuestMemory.W32(made.VertexState, s.Vp);
        GuestMemory.W32(made.FragmentState, s.Fp);
        return made;
    }

    /// <summary>Writes one state: <paramref name="textures"/> descriptors at the start of its memory, the buffers 0x100 after,
    /// or the other way round (<paramref name="swapped"/>), every word made from <paramref name="seed"/>.</summary>
    private static void WriteState(uint state, uint tables, uint textures, uint buffers, uint seed, bool swapped)
    {
        uint textureTable = tables + (swapped ? 0x100u : 0u), bufferTable = tables + (swapped ? 0u : 0x100u);
        GuestMemory.W32(state + 4, textureTable);
        GuestMemory.Write(state + 8, (ushort)textures);
        GuestMemory.Write(state + 10, (ushort)buffers);
        GuestMemory.W32(state + 12, bufferTable);
        for (uint word = 0; word < textures * 4; word++)
        {
            GuestMemory.W32(textureTable + word * 4, seed + word);
        }

        for (uint i = 0; i < buffers; i++)
        {
            GuestMemory.W32(bufferTable + i * 4, seed + 0x1000 + i * 16);
        }
    }

    /// <summary>The game rewrites the same two states, the draw and its streams before every draw (FIFA 13: one
    /// SetAllUniformBuffers per state and draw), here or on another thread: entries, counts and where the tables are. Every
    /// draw has what was there at its call, and the context's bindings past the counts.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatesRewrittenBeforeEveryDrawAreReadAtEveryDraw(bool otherThread)
    {
        const uint Draws = 12;
        Scene s = Setup();
        uint ctx = Context();
        Precomputed p = MakePrecomputed(s);
        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        for (uint i = 0; i < 14; i++)
        {
            Guest("sceGxmSetVertexUniformBuffer", ctx, i, 0x8800_0000 + i * 16);
            Guest("sceGxmSetFragmentUniformBuffer", ctx, i, 0x8900_0000 + i * 16);
        }

        Invoke(Gxm, "sceGxmSetPrecomputedVertexState", ctx, p.VertexState);
        Invoke(Gxm, "sceGxmSetPrecomputedFragmentState", ctx, p.FragmentState);
        for (uint draw = 0; draw < Draws; draw++)
        {
            uint seed = 0x8200_0000 + draw * 0x10000;
            void Rewrite()
            {
                WriteState(p.VertexState, p.VertexTables, draw % 3, draw % 5, seed, swapped: draw % 2 == 1);
                WriteState(p.FragmentState, p.FragmentTables, draw % 4, 14 - draw, seed + 0x8000, swapped: draw % 2 == 0);
                GuestMemory.Write(p.Draw + 12, (ushort)(draw % 4));
                for (uint i = 0; i < 4; i++)
                {
                    GuestMemory.W32(p.Streams + i * 4, seed + 0x4000 + i * 16);
                }
            }

            if (otherThread)
            {
                var writer = new Thread(Rewrite);
                writer.Start();
                writer.Join();
            }
            else
            {
                Rewrite();
            }

            Assert.Equal(0, Call(Gxm, "sceGxmDrawPrecomputed", ctx, p.Draw));
        }

        Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
        Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
        _harness.Emu.Gpu.WaitIdle();
        Bindings[] drawn = _rec.Draws.ToArray();
        Assert.Equal((int)Draws, drawn.Length);
        for (uint draw = 0; draw < Draws; draw++)
        {
            uint seed = 0x8200_0000 + draw * 0x10000;
            Bindings got = drawn[draw];
            for (uint i = 0; i < 14; i++)
            {
                Assert.Equal(i < draw % 5 ? seed + 0x1000 + i * 16 : 0x8800_0000 + i * 16, got.VertexUbs[i]);
                Assert.Equal(i < 14 - draw ? seed + 0x9000 + i * 16 : 0x8900_0000 + i * 16, got.FragmentUbs[i]);
            }

            for (uint i = 0; i < 16; i++)
            {
                uint first = seed + 0x8000 + i * 4;
                Assert.Equal(i < draw % 4 ? new GxmTextureDesc(first, first + 1, first + 2, first + 3) : default, got.FragmentTextures[i]);
                Assert.Equal(i < draw % 4 ? seed + 0x4000 + i * 16 : 0, got.Streams[i]);
            }
        }
    }

    /// <summary>PERF draw body: the calls of sceGxmDrawPrecomputed that are timed say what their state stage is made of.</summary>
    [Fact]
    public void ThePrecomputedDrawsTimeThePartsOfTheirState()
    {
        Scene s = Setup();
        uint ctx = Context();
        Precomputed p = MakePrecomputed(s);
        WriteState(p.VertexState, p.VertexTables, 2, 14, 0x8200_0000, swapped: false);
        WriteState(p.FragmentState, p.FragmentTables, 8, 14, 0x8300_0000, swapped: false);
        bool enabled = DrawStageStats.Enabled;
        DrawStageStats.Enabled = true;
        try
        {
            Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
            Invoke(Gxm, "sceGxmSetPrecomputedVertexState", ctx, p.VertexState);
            Invoke(Gxm, "sceGxmSetPrecomputedFragmentState", ctx, p.FragmentState);
            DrawStageStats.Line(0);
            for (int draw = 0; draw < 40 * DrawStageStats.Sample; draw++)
            {
                Assert.Equal(0, Call(Gxm, "sceGxmDrawPrecomputed", ctx, p.Draw));
            }

            Assert.Matches(@"sceGxmDrawPrecomputed 680 calls/frame.*\(us: state \S+ \[context \S+, programs \S+, tables \S+, checks \S+\], uniforms", DrawStageStats.Line(1));
            Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
            Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
            _harness.Emu.Gpu.WaitIdle();
        }
        finally
        {
            DrawStageStats.Enabled = enabled;
            DrawStageStats.Line(0);
        }
    }

    /// <summary>PERF draw body: real calls of both kinds of draw say the parts of their state, uniforms and command
    /// stages.</summary>
    [Fact]
    public void BothKindsOfDrawTimeThePartsOfTheirStages()
    {
        Scene s = Setup();
        uint ctx = Context();
        Precomputed p = MakePrecomputed(s);
        bool enabled = DrawStageStats.Enabled;
        DrawStageStats.Enabled = true;
        try
        {
            Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
            Invoke(Gxm, "sceGxmSetVertexProgram", ctx, s.Vp);
            Invoke(Gxm, "sceGxmSetFragmentProgram", ctx, s.Fp);
            GuestMemory.W32(p.Draw, s.Vp);
            DrawStageStats.Line(0);
            for (int draw = 0; draw < 4 * DrawStageStats.Sample; draw++)
            {
                Assert.Equal(0, Call(Gxm, "sceGxmDraw", ctx, 0u, 0u, s.Indices, 3u));
                Assert.Equal(0, Call(Gxm, "sceGxmDrawPrecomputed", ctx, p.Draw));
            }

            string line = DrawStageStats.Line(1);
            const string Rest = @"uniforms \S+ \[arena \S+, copy \S+, default \S+\], "
                + @"command \S+ \[rent \S+, drawstate \S+, addresses \S+, textures \S+, streams \S+, held \S+\], prefetch";
            Assert.Matches(@"sceGxmDraw 68 calls/frame.*?\(us: state \S+ \[context \S+, tables \S+, checks \S+\], " + Rest, line);
            Assert.Matches(@"sceGxmDrawPrecomputed 68 calls/frame.*\(us: state \S+ \[context \S+, programs \S+, tables \S+, checks \S+\], " + Rest, line);
            Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
            Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
            _harness.Emu.Gpu.WaitIdle();
        }
        finally
        {
            DrawStageStats.Enabled = enabled;
            DrawStageStats.Line(0);
        }
    }

    /// <summary>Fails without the change: the context's bindings were copied to the scratch arrays of the precomputed states
    /// in every precomputed draw, also when the state replaced them or there was none.</summary>
    [Fact]
    public void WithoutAStateAPrecomputedDrawCopiesNoBindings()
    {
        Scene s = Setup();
        uint ctx = Context();
        Precomputed p = MakePrecomputed(s);
        GuestMemory.W32(p.Draw, s.Vp);
        var context = (Core.Gxm.GxmContext)Invoke(Gxm, "Ctx", ctx)!;
        context.PreVertexUbs[3] = context.PreFragmentUbs[3] = 0xBAD;
        context.PreVertexTextures[3] = context.PreFragmentTextures[3] = new GxmTextureDesc(0xBAD, 0, 0, 0);
        Assert.Equal(0, Call(Gxm, "sceGxmBeginScene", ctx, 0u, s.Rt, 0u, 0u, s.Sync, s.Color, 0u));
        Invoke(Gxm, "sceGxmSetFragmentProgram", ctx, s.Fp);
        Guest("sceGxmSetVertexUniformBuffer", ctx, 3, 0x8100_6000);
        Guest("sceGxmSetFragmentUniformBuffer", ctx, 3, 0x8100_6200);
        Assert.Equal(0, Call(Gxm, "sceGxmDrawPrecomputed", ctx, p.Draw));
        Assert.Equal(0, Call(Gxm, "sceGxmEndScene", ctx, 0u, 0u));
        Assert.Equal(0, Call(Gxm, "sceGxmFinish", ctx));
        _harness.Emu.Gpu.WaitIdle();
        Bindings drawn = Assert.Single(_rec.Draws);
        Assert.Equal((0x8100_6000u, 0x8100_6200u), (drawn.VertexUbs[3], drawn.FragmentUbs[3]));
        Assert.Equal((0xBADu, 0xBADu), (context.PreVertexUbs[3], context.PreFragmentUbs[3]));
        Assert.Equal(new GxmTextureDesc(0xBAD, 0, 0, 0), context.PreVertexTextures[3]);
        Assert.Equal(new GxmTextureDesc(0xBAD, 0, 0, 0), context.PreFragmentTextures[3]);
    }

    /// <summary>A call the C# setter refuses goes to it with its arguments untouched and returns its error; the binding
    /// it would have changed is left as it was.</summary>
    [Fact]
    public void InvalidBindingCallsGoToTheHleVersionAndReturnItsError()
    {
        Scene s = Setup();
        uint ctx = Context();
        uint tex = Texture(0x44);
        (string Name, uint Ctx, uint Index, uint Data, uint Error)[] calls =
        [
            ("sceGxmSetVertexStream", ctx, 16, 0x81000000, InvalidValue),
            ("sceGxmSetVertexStream", ctx, 0, 0, InvalidPointer),
            ("sceGxmSetVertexStream", 0, 0, 0x81000000, InvalidPointer),
            ("sceGxmSetVertexStream", ctx, 0xFFFFFFFF, 0x81000000, InvalidValue),
            ("sceGxmSetVertexUniformBuffer", ctx, 14, 0x81000000, InvalidValue),
            ("sceGxmSetVertexUniformBuffer", ctx, 1, 0, InvalidPointer),
            ("sceGxmSetFragmentUniformBuffer", ctx, 14, 0x81000000, InvalidValue),
            ("sceGxmSetFragmentUniformBuffer", 0, 1, 0x81000000, InvalidPointer),
            ("sceGxmSetFragmentTexture", ctx, 16, tex, InvalidValue),
            ("sceGxmSetFragmentTexture", ctx, 1, 0, InvalidPointer),
            ("sceGxmSetFragmentTexture", 0, 20, 0, InvalidPointer),
        ];
        Bindings drawn = DrawOne(ctx, s, c =>
        {
            Guest("sceGxmSetVertexStream", c, 0, 0x81000400);
            foreach ((string name, uint context, uint index, uint data, uint error) in calls)
            {
                RunGuest(name, out bool fellBack, context, index, data);
                Assert.True(fellBack, $"{name}({context:X}, {index}, {data:X}) did not go to its C# version");
                Assert.Equal(error, (uint)Call(Gxm, name, context, index, data));
            }
        });
        Assert.Equal(0x81000400u, drawn.Streams[0]);
        Assert.Equal(0u, drawn.VertexUbs[1]);
        Assert.Equal(default, drawn.FragmentTextures[1]);
    }

    /// <summary>F8 (PERF hle calls): the bindings the guest-code setters stored are counted apart from the calls of the C#
    /// versions; a C# setter's binding on a context with the guest bindings reaches the draw too.</summary>
    [Fact]
    public void TheF8LineCountsGuestCodeSettersApartFromHleCalls()
    {
        Scene s = Setup();
        uint ctx = Context();
        long guestBefore = Interlocked.Read(ref VitaSharp.Core.Gxm.GxmContext.GuestBindingChanges);
        long hleBefore = Interlocked.Read(ref Gxm.BindingSetterHleCalls);
        DrawOne(ctx, s, c =>
        {
            Guest("sceGxmSetVertexStream", c, 0, 0x81000500);
            Guest("sceGxmSetVertexUniformBuffer", c, 1, 0x81000600);
            Guest("sceGxmSetFragmentTexture", c, 2, Texture(0x55));
        });
        Assert.True(Interlocked.Read(ref VitaSharp.Core.Gxm.GxmContext.GuestBindingChanges) - guestBefore >= 3, "the guest-code setters were not counted");
        Assert.Equal(hleBefore, Interlocked.Read(ref Gxm.BindingSetterHleCalls));
        Bindings drawn = DrawOne(ctx, s, c => Assert.Equal(0, Call(Gxm, "sceGxmSetVertexStream", c, 1u, 0x81000700u)));
        Assert.Equal(hleBefore + 1, Interlocked.Read(ref Gxm.BindingSetterHleCalls));
        Assert.Equal((0x81000500u, 0x81000700u), (drawn.Streams[0], drawn.Streams[1]));
        string text = VitaSharp.Core.Util.SessionReport.BindingSettersText(1);
        Assert.Contains("GXM binding setters: in guest code ", text);
        Assert.Contains("HLE calls ", text);
    }

    /// <summary>The desktop's path: no binding setter has a guest-code version (its import is an HLE call, as before),
    /// a new context's flag byte is the old one and its guest memory holds no binding, and the draw sees the C# setters'
    /// bindings. The other context setters keep their guest code.</summary>
    [Fact]
    public void OnTheDesktopTheBindingSettersStayHleCallsAndNothingIsStoredInTheContext()
    {
        Assert.Equal(VitaSharp.Core.Gpu.GpuWorkerDefaults.Phone, _contextBindings);
        VitaSharp.Core.Hle.HleGuestCode.ContextBindings = false;
        Scene s = Setup();
        uint ctx = Context();
        string[] setters = ["sceGxmSetVertexStream", "sceGxmSetVertexUniformBuffer", "sceGxmSetFragmentUniformBuffer", "sceGxmSetFragmentTexture"];
        foreach (string name in setters)
        {
            uint nid = VitaSharp.Core.Hle.NidDatabase.LookupName(name).First(n => n.Library == "SceGxm").Nid;
            Assert.False(VitaSharp.Core.Hle.HleGuestCode.Has(nid), $"{name} is guest code with the key off");
            Assert.Equal(0u, VitaSharp.Core.Hle.HleGuestCode.AddressOf(nid, _fixture.Memory, _ => FallbackIndex, owner: this));
        }

        uint program = VitaSharp.Core.Hle.NidDatabase.LookupName("sceGxmSetVertexProgram").First(n => n.Library == "SceGxm").Nid;
        Assert.NotEqual(0u, VitaSharp.Core.Hle.HleGuestCode.AddressOf(program, _fixture.Memory, _ => FallbackIndex, owner: this));
        Assert.Equal(VitaSharp.Core.Gxm.GxmContext.GuestStateFlag, GuestMemory.Read<byte>(ctx + VitaSharp.Core.Gxm.GxmContext.GuestStateFlagOffset));

        uint texture = Texture(0x66);
        long hleBefore = Interlocked.Read(ref Gxm.BindingSetterHleCalls);
        Bindings drawn = DrawOne(ctx, s, c =>
        {
            Assert.Equal(0, Call(Gxm, "sceGxmSetVertexStream", c, 3u, 0x81000800u));
            Assert.Equal(0, Call(Gxm, "sceGxmSetVertexUniformBuffer", c, 4u, 0x81000900u));
            Assert.Equal(0, Call(Gxm, "sceGxmSetFragmentUniformBuffer", c, 5u, 0x81000A00u));
            Assert.Equal(0, Call(Gxm, "sceGxmSetFragmentTexture", c, 6u, texture));
        });
        Assert.Equal(hleBefore + 4, Interlocked.Read(ref Gxm.BindingSetterHleCalls));
        Assert.Equal((0x81000800u, 0x81000900u, 0x81000A00u), (drawn.Streams[3], drawn.VertexUbs[4], drawn.FragmentUbs[5]));
        Assert.Equal(GxmTextureDesc.Read(texture), drawn.FragmentTextures[6]);
        for (uint offset = VitaSharp.Core.Gxm.GxmContext.StreamsOffset; offset < VitaSharp.Core.Gxm.GxmContext.GuestBindingsSize; offset += 4)
        {
            Assert.Equal(0u, GuestMemory.R32(ctx + offset));
        }
    }

    /// <summary>A deferred context keeps its bindings in C# (its memory may be the game's): the guest-code setters go to
    /// the C# versions, which store the binding.</summary>
    [Fact]
    public void DeferredContextBindingsStayWithTheHleSetters()
    {
        _ = Setup();
        uint p = _harness.Alloc(0x30), o = Out();
        Assert.Equal(0, Call(Gxm, "sceGxmCreateDeferredContext", p, new Ptr<uint>(o)));
        uint deferred = GuestMemory.R32(o);
        RunGuest("sceGxmSetVertexStream", out bool fellBack, deferred, 0, 0x81000000);
        Assert.True(fellBack, "a deferred context's binding was stored by guest code");
        Assert.Equal(0, Call(Gxm, "sceGxmSetVertexStream", deferred, 0u, 0x81000000u));
    }
}
