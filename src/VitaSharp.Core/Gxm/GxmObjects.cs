using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Gxm;

/// <summary>Parsed GXP program shared by every patched program created from it (keyed by guest address).</summary>
public sealed class GxmProgramInfo
{
    public required uint Address;
    public required GxpProgram Program;
    public required List<UniformBufferSlot> UniformSlots;
    public required int UniformBytes;
    private int _dataBytes = -1;
    /// <summary>Bytes of the per-draw uniform data: <see cref="UniformBytes"/> without the split slots when
    /// <see cref="ShaderGenerator.SplitUniformSlots"/> (they are bound apart, see <see cref="UniformBufferSlot.Split"/>).</summary>
    public int DataBytes => !ShaderGenerator.SplitUniformSlots ? UniformBytes : _dataBytes >= 0 ? _dataBytes : _dataBytes = ShaderGenerator.DataBytes(UniformSlots);
    /// <summary>The program has slots read from split bindings.</summary>
    public bool HasSplit => ShaderGenerator.SplitUniformSlots && UniformSlots.Exists(s => s.Split >= 0);
    private int _reuseBytes = -1;
    private bool _reuseBytesForSplit;

    /// <summary>The per-draw data of the stage may be read again by another draw: no slot's header is written into it per
    /// draw by the renderer (mapped slots), and its bound buffers (0-13, not split) take <paramref name="minBytes"/>
    /// or more.</summary>
    public bool ReusableBlock(int minBytes)
    {
        if (_reuseBytes < 0 || _reuseBytesForSplit != ShaderGenerator.SplitUniformSlots)
        {
            int bytes = 0;
            foreach (UniformBufferSlot slot in UniformSlots)
            {
                if (slot.Mapped)
                {
                    bytes = 0;
                    break;
                }

                if (slot.GuestIndex < 14 && !slot.IsSplit)
                {
                    bytes += slot.ByteSize;
                }
            }

            _reuseBytesForSplit = ShaderGenerator.SplitUniformSlots;
            _reuseBytes = bytes;
        }

        return _reuseBytes >= minBytes;
    }

    private int[]? _readableSlotBytes;
    private bool _readableSlotBytesKnown;
    /// <summary>The bytes the program can read of each slot of <see cref="UniformSlots"/>, null when it can read them
    /// all (<see cref="ShaderGenerator.ReadableSlotBytes"/>; found on first use, by the GPU dump recorder).</summary>
    public int[]? ReadableSlotBytes
    {
        get
        {
            if (!_readableSlotBytesKnown)
            {
                _readableSlotBytes = ShaderGenerator.ReadableSlotBytes(Program, UniformSlots);
                _readableSlotBytesKnown = true;
            }

            return _readableSlotBytes;
        }
    }
    public required uint TexturesUsed;
    /// <summary>Texture units the program samples as cube maps (samplerCube parameters).</summary>
    public uint CubeSamplers;

    private static readonly ConcurrentDictionary<uint, GxmProgramInfo> s_cache = new();

    /// <summary>Programs parsed so far (tests).</summary>
    internal static int CachedCount => s_cache.Count;

    /// <summary>
    /// Forgets every parsed program: the emulated system that loaded them ended (<see cref="Emulator.Dispose"/> of the
    /// first process). Keyed by guest address and static (one emulated system per host process), the cache otherwise
    /// kept the programs of every earlier session alive: each renderer test of the suite left its programs behind.
    /// </summary>
    public static void Clear()
    {
        s_cache.Clear();
        s_byContent.Clear();
    }

    /// <summary>The parsed programs by content (hash and size of their bytes): a program registered again at another
    /// address (Killzone: Mercenary registers the programs of each streamed level part from the buffer it loaded them
    /// into) reuses the parse instead of copying and parsing the same bytes again (~18 KB per frame in gameplay).</summary>
    private static readonly ConcurrentDictionary<(ulong Hash, int Size), GxmProgramInfo> s_byContent = new();

    private static long s_parsed, s_reused;

    /// <summary>Programs parsed from guest memory, and programs found already parsed at another address (PERF gxm
    /// programs).</summary>
    public static long ParsedCount => Interlocked.Read(ref s_parsed);

    public static long ReusedCount => Interlocked.Read(ref s_reused);

    /// <summary>Every distinct program (by content) the session registered, ordered by hash: the F8 capture's
    /// shaders.tsv. Programs registered at several addresses appear once.</summary>
    public static List<GxpProgram> DistinctPrograms()
    {
        var programs = new List<GxpProgram>(s_byContent.Count);
        foreach (KeyValuePair<(ulong Hash, int Size), GxmProgramInfo> entry in s_byContent)
        {
            programs.Add(entry.Value.Program);
        }

        programs.Sort((a, b) => a.Hash != b.Hash ? a.Hash.CompareTo(b.Hash) : a.Data.Length.CompareTo(b.Data.Length));
        return programs;
    }

    /// <summary>Registers a parsed program as if the guest had (tests: the capture's shaders.tsv without a GPU).</summary>
    internal static void RegisterForTest(uint address, GxpProgram program)
    {
        (ulong Hash, int Size) key = (System.IO.Hashing.XxHash64.HashToUInt64(program.Data), program.Data.Length);
        var info = new GxmProgramInfo { Address = address, Program = program, UniformSlots = [], UniformBytes = 0, TexturesUsed = 0 };
        s_byContent[key] = info;
        s_cache[address] = info;
    }

    /// <summary>The program at <paramref name="address"/> if it was parsed already (a registered program), else null:
    /// nothing is read from guest memory.</summary>
    public static GxmProgramInfo? Parsed(uint address) => address != 0 && s_cache.TryGetValue(address, out GxmProgramInfo? info) ? info : null;

    /// <summary>The size of the program at <paramref name="address"/> (its header's size field; 4 KB when that is not
    /// plausible).</summary>
    private static int GuestSize(uint address)
    {
        uint size = GuestMemory.R32(address + 8);
        if (size == 0 || size > 16 * 1024 * 1024)
        {
            size = 0x1000;
        }

        return (int)size;
    }

    public static GxmProgramInfo Get(uint address)
    {
        if (s_cache.TryGetValue(address, out GxmProgramInfo? info))
        {
            // programs can be unloaded and another one loaded at the same address: verify the size/flags quickly
            if (GuestMemory.R32(address + 8) == (uint)info.Program.Data.Length && GuestMemory.R32(address + 0x14) == info.Program.Flags)
            {
                return info;
            }
        }
        ReadOnlySpan<byte> code = GuestMemory.ReadSpan(address, GuestSize(address));
        (ulong Hash, int Size) key = (System.IO.Hashing.XxHash64.HashToUInt64(code), code.Length);
        if (s_byContent.TryGetValue(key, out GxmProgramInfo? same) && code.SequenceEqual(same.Program.Data))
        {
            // the same program at another address: the parse is shared, only the address is this one's
            info = new GxmProgramInfo { Address = address, Program = same.Program, UniformSlots = same.UniformSlots, UniformBytes = same.UniformBytes, TexturesUsed = same.TexturesUsed, CubeSamplers = same.CubeSamplers };
            Interlocked.Increment(ref s_reused);
        }
        else
        {
            var p = new GxpProgram(code.ToArray(), address);
            (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(p);
            info = new GxmProgramInfo { Address = address, Program = p, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = p.TexturesUsed(), CubeSamplers = p.CubeSamplers() };
            s_byContent[key] = info;
            Interlocked.Increment(ref s_parsed);
        }

        s_cache[address] = info;
        return info;
    }
}

/// <summary>Numbers the vertex and fragment program objects (<see cref="GxmPatchedProgram.CreationId"/>).</summary>
internal static class GxmProgramIds
{
    private static uint s_last;

    public static uint Next() => Interlocked.Increment(ref s_last);
}

public sealed class GxmVertexProgram : GxmPatchedProgram
{
    public required GxmVertexAttribute[] Attributes;
    public required GxmVertexStream[] Streams;
    public int RefCount = 1;
    /// <summary>Backend-owned cache slot (compiled shader module etc.).</summary>
    public object? BackendData;
}

/// <summary>Reads a guest SceGxmBlendInfo (<see cref="GxmBlendInfo"/>, defined with the shader translator).</summary>
public static class GxmBlendInfoReader
{
    public static GxmBlendInfo? Read(uint addr)
    {
        if (addr == 0)
        {
            return null;
        }

        return GxmBlendInfo.FromWord(GuestMemory.R32(addr));
    }
}

public sealed class GxmFragmentProgram : GxmPatchedProgram
{
    public GxmBlendInfo? Blend;
    public uint OutputFormat;      // SceGxmOutputRegisterFormat
    public uint MultisampleMode;
    public bool IsMaskUpdate;
    /// <summary>sceGxmShaderPatcherCreateFragmentProgramForGles's texture coordinate remap (fragment TEXCOORDi reads
    /// the vertex program's TEXCOORD[remap[i]]), packed by <see cref="GxmTexcoordRemap"/>: 0 for the identity.</summary>
    public ulong TexcoordRemap;
    public int RefCount = 1;
    public object? BackendData;
}

public sealed class GxmSyncObject
{
    public required uint Handle;
    /// <summary>Times the buffer was queued for display (the new buffer of sceGxmDisplayQueueAddEntry) and how many of
    /// those displays are over (a later entry naming it as the old buffer flipped). Guarded by the object itself.</summary>
    public long Queued, Released;
    /// <summary>The GPU fence after the last scene that rendered into the buffer (its fragment sync object) since the
    /// buffer was last queued for display, or null when there is none or other work (a transfer naming the sync object)
    /// came after it. The display queue entry that shows the buffer waits for this fence, as libgxm waits for the
    /// buffer's sync object, not for everything submitted before the entry. Guarded by the object itself.</summary>
    public GpuQueue.Fence? RenderedFence;
}

public sealed class GxmRenderTarget
{
    public required uint Handle;
    public ushort Width, Height, ScenesPerFrame;
    public uint MultisampleMode;
    public int DriverMemBlock;
}

/// <summary>Immediate GXM context state.</summary>
public sealed class GxmContext
{
    public readonly uint[] StreamScratch = new uint[16];
    /// <summary>sceGxmDrawPrecomputed scratch copies of the bound uniform buffers/textures (copied into the draw command).</summary>
    public readonly uint[] PreVertexUbs = new uint[15], PreFragmentUbs = new uint[15];
    public readonly GxmTextureDesc[] PreVertexTextures = new GxmTextureDesc[16], PreFragmentTextures = new GxmTextureDesc[16];
    public required uint Handle;
    public uint VdmRing, VdmRingSize, VertexRing, VertexRingSize, FragmentRing, FragmentRingSize;
    public uint VertexRingUsed, FragmentRingUsed;
    public bool VertexDefaultReserved, FragmentDefaultReserved;

    public bool InScene;

    /// <summary>The context words libgxm 3.74's SceGxmInternalForTest entries set (+0x530, the halves at +0x536 /
    /// +0x534, +0x538, +0x53C / +0x540 of its context), with sceGxmCreateContext's values. No HLE path reads them.</summary>
    public uint TestControl = 0x80, TestBytePair = 0xE9, TestMode = 1, TestModeValue;
    public ushort TestRangeLow, TestRangeHigh = 1000;

    public GxmRenderTarget? RenderTarget;
    public uint FragmentSyncObject;

    public DrawState State;
    public GxmVertexProgram? VertexProgram;
    public GxmFragmentProgram? FragmentProgram;
    public readonly uint[] VertexUniformBuffers = new uint[15];
    public readonly uint[] FragmentUniformBuffers = new uint[15];
    public readonly uint[] Streams = new uint[16];
    public readonly GxmTextureDesc[] FragmentTextures = new GxmTextureDesc[16];
    public readonly GxmTextureDesc[] VertexTextures = new GxmTextureDesc[16];
    /// <summary>The bound precomputed states live in the context's own guest memory (its first two words; nothing else
    /// of ours is stored there), so sceGxmSetPrecomputed*State can be guest code (Hle/HleGuestCode).</summary>
    public const uint PrecomputedVertexStateOffset = 0, PrecomputedFragmentStateOffset = 4;
    public uint PrecomputedVertexState
    {
        get => GuestMemory.R32(Handle + PrecomputedVertexStateOffset);
        set => GuestMemory.W32(Handle + PrecomputedVertexStateOffset, value);
    }
    public uint PrecomputedFragmentState
    {
        get => GuestMemory.R32(Handle + PrecomputedFragmentStateOffset);
        set => GuestMemory.W32(Handle + PrecomputedFragmentStateOffset, value);
    }
    /// <summary>Guest bytes of the cull mode and the front/back polygon modes (set by sceGxmSetCullMode and
    /// sceGxmSet{Front,Back}PolygonMode, which may be guest code); <see cref="SyncGuestState"/> copies them into
    /// <see cref="State"/> before a draw reads it. Zero is the default of all three.</summary>
    public const uint CullModeOffset = 8, FrontPolygonModeOffset = 9, BackPolygonModeOffset = 10;

    // The rest of the state the hot setters write (Killzone: ~1,100 calls per frame) lives in the context's guest memory
    // too when the context has the guest layout (GuestStateFlagOffset = 1: immediate contexts, whose 128 bytes are ours),
    // so those setters can be guest code (Hle/HleGuestCode) instead of a round trip into C# per call. The bytes are the
    // only copy of these fields then: SyncGuestState reads them into State and the fields below wherever the context
    // state is read, and a C# writer of them edits between SyncGuestState and PublishGuestState.
    /// <summary>Byte: 1 = the fields below live in guest memory (guest-code setters write them).</summary>
    public const uint GuestStateFlagOffset = 11;
    /// <summary>Words: the bound vertex / fragment program handles, the front / back visibility test indices.</summary>
    public const uint VertexProgramOffset = 12, FragmentProgramOffset = 16, VisFrontIndexOffset = 20, VisBackIndexOffset = 24;
    /// <summary>Bytes: two-sided mode (0/1), depth functions (SceGxmDepthFunc &gt;&gt; 22), depth writes and fragment
    /// programs enabled (0/1), <see cref="SetFlagsOffset"/> (bit 0 viewport set, bit 1 region clip set), the region clip
    /// mode (SceGxmRegionClipMode &gt;&gt; 30).</summary>
    public const uint TwoSidedOffset = 28, FrontDepthFuncOffset = 29, BackDepthFuncOffset = 30, FrontDepthWriteOffset = 31,
        BackDepthWriteOffset = 32, FrontFragmentEnableOffset = 33, BackFragmentEnableOffset = 34, SetFlagsOffset = 35,
        RegionClipModeOffset = 43;
    /// <summary>Stencil state per side, 7 bytes: func (SceGxmStencilFunc &gt;&gt; 25), stencil fail, depth fail, depth pass
    /// ops (&amp; 7), compare mask, write mask, reference.</summary>
    public const uint FrontStencilOffset = 36, BackStencilOffset = 44;
    /// <summary>Region clip min x, min y, max x, max y (words); the viewport's x offset, x scale, y offset, y scale,
    /// z offset, z scale (floats, sceGxmSetViewport's order).</summary>
    public const uint ClipOffset = 64, ViewportOffset = 80;
    /// <summary>Guest bytes of the state layout above (contexts of older save states have only these).</summary>
    public const uint GuestSize = 128;
    public const byte ViewportSetFlag = 1, RegionClipSetFlag = 2;
    /// <summary>Bits of the <see cref="GuestStateFlagOffset"/> byte: the state above / the bindings below live in guest
    /// memory.</summary>
    public const byte GuestStateFlag = 1, GuestBindingsFlag = 2;

    // The bindings the per-draw setters write (FIFA 13: ~630 calls per frame of sceGxmSetVertexStream,
    // sceGxmSet{Vertex,Fragment}UniformBuffer and sceGxmSetFragmentTexture) live in the context's guest memory too when
    // GuestBindingsFlag is set, so those setters are guest code (Hle/HleGuestCode) storing a word or a 16-byte texture;
    // SyncGuestState copies them into Streams, the uniform buffers 0-13 and FragmentTextures. The default uniform buffers
    // (slot 14) and the vertex textures stay C# fields only.
    /// <summary>Words: vertex streams 0-15, vertex uniform buffers 0-13, fragment uniform buffers 0-13; then the
    /// fragment textures 0-15 (16 bytes each).</summary>
    public const uint StreamsOffset = 128, VertexUniformBuffersOffset = 192, FragmentUniformBuffersOffset = 248, FragmentTexturesOffset = 304;
    /// <summary>Uniform buffers a binding setter may set (0-13; 14 is the default one).</summary>
    public const int BoundUniformBuffers = 14;
    /// <summary>Guest bytes an immediate context's handle points to (the state and the bindings).</summary>
    public const uint GuestBindingsSize = FragmentTexturesOffset + 16 * 16;

    /// <summary>The fields above live in guest memory (<see cref="GuestStateFlagOffset"/>).</summary>
    public bool GuestState;
    /// <summary>The bindings live in guest memory too (<see cref="GuestBindingsFlag"/>; needs <see cref="GuestState"/>).</summary>
    public bool GuestBindings;
    /// <summary>F8 (PERF hle calls): bindings found changed by <see cref="SyncGuestState"/>, i.e. the guest-code binding
    /// setters seen at draws (all contexts, since the start).</summary>
    public static long GuestBindingChanges;

    /// <summary>The groups of the guest layout <see cref="SyncGuestState"/> reads (bit = 1 &lt;&lt; group): the bound programs,
    /// the rest of the state (visibility indices, depth, stencil, region clip, viewport), the vertex streams, the vertex
    /// uniform buffers, the fragment uniform buffers, the fragment textures.</summary>
    public const int GroupPrograms = 0, GroupState = 1, GroupStreams = 2, GroupVertexUniformBuffers = 3,
        GroupFragmentUniformBuffers = 4, GroupFragmentTextures = 5;
    /// <summary>Every group (<see cref="GroupPrograms"/> .. <see cref="GroupFragmentTextures"/>).</summary>
    public const byte AllGroups = 0x3F;
    /// <summary>The groups without the bindings (a context whose bindings are C# fields only).</summary>
    public const byte StateGroups = (1 << GroupPrograms) | (1 << GroupState);
    /// <summary>Bytes 56-63 (free in the state layout): one byte per group, non-zero = a setter wrote the group since the
    /// last <see cref="SyncGuestState"/>.</summary>
    public const uint DirtyOffset = 56;
    /// <summary>Groups the last <see cref="SyncGuestState"/> read from guest memory (tests, F8).</summary>
    public byte LastGroupsRead;
    /// <summary>Groups read from guest memory by this context's <see cref="SyncGuestState"/> calls.</summary>
    public long GroupsRead;
    /// <summary>F8 (PERF hle calls): <see cref="SyncGuestState"/> calls on contexts with the guest layout and the groups
    /// they read from guest memory (all contexts, since the start; plain adds: a statistic, two render threads at once
    /// may lose a count).</summary>
    public static long GuestStateSyncs, GuestGroupsRead;

    /// <summary>The next <see cref="SyncGuestState"/> reads every group (context creation, a save state load).</summary>
    public void MarkAllDirty() => _syncAll = true;

    /// <summary>The next sync reads every group whatever the marks say (set at creation and by <see cref="MarkAllDirty"/>).</summary>
    private bool _syncAll = true;

    /// <summary>Resolve a program handle the guest stored (Gxm's registered programs; null = unknown, as the setters did).</summary>
    public Func<uint, GxmVertexProgram?>? ResolveVertexProgram;
    public Func<uint, GxmFragmentProgram?>? ResolveFragmentProgram;
    private uint _syncedVp, _syncedFp;

    private static void ReadStencil(ulong v, ref StencilState stencilState)
    {
        stencilState.Func = (byte)v;
        stencilState.StencilFail = (byte)(v >> 8);
        stencilState.DepthFail = (byte)(v >> 16);
        stencilState.DepthPass = (byte)(v >> 24);
        stencilState.CompareMask = (byte)(v >> 32);
        stencilState.WriteMask = (byte)(v >> 40);
        stencilState.Ref = (byte)(v >> 48);
    }

    private static void WriteStencil(uint a, in StencilState stencilState)
    {
        GuestMemory.Write(a, stencilState.Func);
        GuestMemory.Write(a + 1, stencilState.StencilFail);
        GuestMemory.Write(a + 2, stencilState.DepthFail);
        GuestMemory.Write(a + 3, stencilState.DepthPass);
        GuestMemory.Write(a + 4, stencilState.CompareMask);
        GuestMemory.Write(a + 5, stencilState.WriteMask);
        GuestMemory.Write(a + 6, stencilState.Ref);
    }

    /// <summary>Copies the state guest code may have written into <see cref="State"/>, the programs, the visibility indices
    /// and the set flags.</summary>
    public unsafe void SyncGuestState()
    {
        uint h = Handle;
        byte* memory = GuestMemory.Base; // looked up once: every draw comes through here
        uint w = GuestMemory.ReadAt<uint>(memory, h + CullModeOffset);
        State.CullMode = (byte)w;
        State.Front.PolygonMode = (byte)(w >> 8);
        State.Back.PolygonMode = (byte)(w >> 16);
        if (!GuestState)
        {
            return;
        }

        byte groups = TakeDirtyGroups(memory, h);
        if (!GuestBindings)
        {
            groups &= StateGroups;
        }

        LastGroupsRead = groups;
        GuestStateSyncs++;
        if ((groups & (1 << GroupPrograms)) != 0)
        {
            uint vp = GuestMemory.ReadAt<uint>(memory, h + VertexProgramOffset), fp = GuestMemory.ReadAt<uint>(memory, h + FragmentProgramOffset);
            if (vp != _syncedVp || (vp != 0 && VertexProgram == null))
            {
                _syncedVp = vp;
                VertexProgram = vp == 0 ? null : ResolveVertexProgram?.Invoke(vp);
            }
            if (fp != _syncedFp || (fp != 0 && FragmentProgram == null))
            {
                _syncedFp = fp;
                FragmentProgram = fp == 0 ? null : ResolveFragmentProgram?.Invoke(fp);
            }
        }
        else
        {
            ResolvePendingPrograms();
        }

        if (groups == 0)
        {
            return;
        }

        int groupCount = System.Numerics.BitOperations.PopCount(groups);
        GroupsRead += groupCount;
        GuestGroupsRead += groupCount;
        if ((groups & (1 << GroupState)) != 0)
        {
            SyncGuestFixedState(memory, h);
        }

        if ((groups & ~StateGroups) != 0)
        {
            SyncGuestBindings(h, groups);
        }
    }

    /// <summary>The groups marked since the last sync (their bytes at <see cref="DirtyOffset"/>, cleared in one atomic
    /// exchange: a setter on another thread storing its mark meanwhile is seen now or at the next sync, never lost),
    /// or every group after <see cref="MarkAllDirty"/>.</summary>
    private unsafe byte TakeDirtyGroups(byte* memory, uint h)
    {
        ref ulong marks = ref *(ulong*)(memory + h + DirtyOffset); // 8-byte aligned: the handle is 16-byte aligned
        ulong dirty = Volatile.Read(ref marks);
        if (dirty != 0)
        {
            dirty = Interlocked.Exchange(ref marks, 0);
            DirtyPages.Mark(memory, h + DirtyOffset);
        }

        if (_syncAll)
        {
            _syncAll = false;
            return AllGroups;
        }

        byte groups = 0;
        for (int group = GroupPrograms; group <= GroupFragmentTextures; group++)
        {
            if (((dirty >> (group * 8)) & 0xFF) != 0)
            {
                groups |= (byte)(1 << group);
            }
        }

        return groups;
    }

    /// <summary>A program handle stored while it was not registered yet is looked up again at each sync until it is found
    /// (as the sync did when it read the handles every time).</summary>
    private void ResolvePendingPrograms()
    {
        if (_syncedVp != 0 && VertexProgram == null)
        {
            VertexProgram = ResolveVertexProgram?.Invoke(_syncedVp);
        }

        if (_syncedFp != 0 && FragmentProgram == null)
        {
            FragmentProgram = ResolveFragmentProgram?.Invoke(_syncedFp);
        }
    }

    /// <summary>The state group: visibility indices, depth, set flags, stencils, region clip, viewport.</summary>
    private unsafe void SyncGuestFixedState(byte* memory, uint h)
    {
        VisFrontIndex = GuestMemory.ReadAt<uint>(memory, h + VisFrontIndexOffset);
        VisBackIndex = GuestMemory.ReadAt<uint>(memory, h + VisBackIndexOffset);
        ulong b = GuestMemory.ReadAt<ulong>(memory, h + TwoSidedOffset); // bytes 28..35
        State.TwoSided = (byte)b != 0;
        State.Front.DepthFunc = (byte)(b >> 8);
        State.Back.DepthFunc = (byte)(b >> 16);
        State.Front.DepthWrite = (byte)(b >> 24) != 0;
        State.Back.DepthWrite = (byte)(b >> 32) != 0;
        State.Front.FragmentEnabled = (byte)(b >> 40) != 0;
        State.Back.FragmentEnabled = (byte)(b >> 48) != 0;
        byte flags = (byte)(b >> 56);
        ViewportSet = (flags & ViewportSetFlag) != 0;
        RegionClipSet = (flags & RegionClipSetFlag) != 0;
        ReadStencil(GuestMemory.ReadAt<ulong>(memory, h + FrontStencilOffset), ref State.Front.Stencil);
        ReadStencil(GuestMemory.ReadAt<ulong>(memory, h + BackStencilOffset), ref State.Back.Stencil);
        State.RegionClipMode = GuestMemory.ReadAt<byte>(memory, h + RegionClipModeOffset);
        uint c = h + ClipOffset;
        State.ClipMinX = (int)GuestMemory.ReadAt<uint>(memory, c);
        State.ClipMinY = (int)GuestMemory.ReadAt<uint>(memory, c + 4);
        State.ClipMaxX = (int)GuestMemory.ReadAt<uint>(memory, c + 8);
        State.ClipMaxY = (int)GuestMemory.ReadAt<uint>(memory, c + 12);
        uint v = h + ViewportOffset;
        State.VpOffX = GuestMemory.ReadAt<float>(memory, v);
        State.VpScaleX = GuestMemory.ReadAt<float>(memory, v + 4);
        State.VpOffY = GuestMemory.ReadAt<float>(memory, v + 8);
        State.VpScaleY = GuestMemory.ReadAt<float>(memory, v + 12);
        State.VpOffZ = GuestMemory.ReadAt<float>(memory, v + 16);
        State.VpScaleZ = GuestMemory.ReadAt<float>(memory, v + 20);
    }

    /// <summary>Copies the bindings of the marked <paramref name="groups"/> guest code wrote into the C# arrays, counting
    /// the changed ones.</summary>
    private void SyncGuestBindings(uint h, byte groups)
    {
        int changed = 0;
        if ((groups & (1 << GroupStreams)) != 0)
        {
            changed += CopyWords(GuestWords(h + StreamsOffset, Streams.Length), Streams);
        }

        if ((groups & (1 << GroupVertexUniformBuffers)) != 0)
        {
            changed += CopyWords(GuestWords(h + VertexUniformBuffersOffset, BoundUniformBuffers), VertexUniformBuffers.AsSpan(0, BoundUniformBuffers));
        }

        if ((groups & (1 << GroupFragmentUniformBuffers)) != 0)
        {
            changed += CopyWords(GuestWords(h + FragmentUniformBuffersOffset, BoundUniformBuffers), FragmentUniformBuffers.AsSpan(0, BoundUniformBuffers));
        }

        if ((groups & (1 << GroupFragmentTextures)) != 0)
        {
            ReadOnlySpan<GxmTextureDesc> textures = MemoryMarshal.Cast<uint, GxmTextureDesc>(GuestWords(h + FragmentTexturesOffset, FragmentTextures.Length * 4));
            for (int i = 0; i < textures.Length; i++)
            {
                if (textures[i] != FragmentTextures[i])
                {
                    FragmentTextures[i] = textures[i];
                    changed++;
                }
            }
        }

        if (changed != 0)
        {
            Interlocked.Add(ref GuestBindingChanges, changed);
        }
    }

    private static ReadOnlySpan<uint> GuestWords(uint address, int count) =>
        MemoryMarshal.Cast<byte, uint>(GuestMemory.ReadSpan(address, count * 4));

    /// <summary>Fills <paramref name="into"/> with the first of <paramref name="words"/>; returns how many changed.</summary>
    private static int CopyWords(ReadOnlySpan<uint> words, Span<uint> into)
    {
        int changed = 0;
        for (int i = 0; i < into.Length; i++)
        {
            if (words[i] != into[i])
            {
                into[i] = words[i];
                changed++;
            }
        }

        return changed;
    }

    /// <summary>Binding setters' C# versions (a context without the guest bindings, or a guest-code setter's argument
    /// check failing over to C#): the C# array and, with <see cref="GuestBindings"/>, the guest copy.</summary>
    public void SetStream(uint index, uint data)
    {
        Streams[index] = data;
        if (GuestBindings)
        {
            GuestMemory.W32(Handle + StreamsOffset + index * 4, data);
        }
    }

    public void SetUniformBuffer(bool fragment, uint index, uint data)
    {
        (fragment ? FragmentUniformBuffers : VertexUniformBuffers)[index] = data;
        if (GuestBindings && index < BoundUniformBuffers)
        {
            GuestMemory.W32(Handle + (fragment ? FragmentUniformBuffersOffset : VertexUniformBuffersOffset) + index * 4, data);
        }
    }

    public void SetFragmentTexture(uint index, GxmTextureDesc texture)
    {
        FragmentTextures[index] = texture;
        if (GuestBindings)
        {
            WriteTexture(Handle + FragmentTexturesOffset + index * 16, texture);
        }
    }

    private static void WriteTexture(uint address, GxmTextureDesc texture)
    {
        GuestMemory.W32(address, texture.W0);
        GuestMemory.W32(address + 4, texture.W1);
        GuestMemory.W32(address + 8, texture.W2);
        GuestMemory.W32(address + 12, texture.W3);
    }

    private void PublishGuestBindings(uint h)
    {
        for (uint i = 0; i < Streams.Length; i++)
        {
            GuestMemory.W32(h + StreamsOffset + i * 4, Streams[i]);
        }

        for (uint i = 0; i < BoundUniformBuffers; i++)
        {
            GuestMemory.W32(h + VertexUniformBuffersOffset + i * 4, VertexUniformBuffers[i]);
            GuestMemory.W32(h + FragmentUniformBuffersOffset + i * 4, FragmentUniformBuffers[i]);
        }

        for (uint i = 0; i < FragmentTextures.Length; i++)
        {
            WriteTexture(h + FragmentTexturesOffset + i * 16, FragmentTextures[i]);
        }
    }

    /// <summary>Writes <see cref="State"/>, the programs, the visibility indices and the set flags into the guest copy
    /// (context creation, a save state load, a C# writer after <see cref="SyncGuestState"/>); nothing without the guest
    /// layout.</summary>
    public void PublishGuestState()
    {
        if (!GuestState)
        {
            return;
        }

        uint h = Handle;
        GuestMemory.Write(h + CullModeOffset, State.CullMode);
        GuestMemory.Write(h + FrontPolygonModeOffset, State.Front.PolygonMode);
        GuestMemory.Write(h + BackPolygonModeOffset, State.Back.PolygonMode);
        GuestMemory.Write(h + GuestStateFlagOffset, (byte)(GuestStateFlag | (GuestBindings ? GuestBindingsFlag : 0)));
        if (GuestBindings)
        {
            PublishGuestBindings(h);
        }

        GuestMemory.W32(h + VertexProgramOffset, _syncedVp = VertexProgram?.Handle ?? 0);
        GuestMemory.W32(h + FragmentProgramOffset, _syncedFp = FragmentProgram?.Handle ?? 0);
        GuestMemory.W32(h + VisFrontIndexOffset, VisFrontIndex);
        GuestMemory.W32(h + VisBackIndexOffset, VisBackIndex);
        GuestMemory.Write(h + TwoSidedOffset, (byte)(State.TwoSided ? 1 : 0));
        GuestMemory.Write(h + FrontDepthFuncOffset, State.Front.DepthFunc);
        GuestMemory.Write(h + BackDepthFuncOffset, State.Back.DepthFunc);
        GuestMemory.Write(h + FrontDepthWriteOffset, (byte)(State.Front.DepthWrite ? 1 : 0));
        GuestMemory.Write(h + BackDepthWriteOffset, (byte)(State.Back.DepthWrite ? 1 : 0));
        GuestMemory.Write(h + FrontFragmentEnableOffset, (byte)(State.Front.FragmentEnabled ? 1 : 0));
        GuestMemory.Write(h + BackFragmentEnableOffset, (byte)(State.Back.FragmentEnabled ? 1 : 0));
        GuestMemory.Write(h + SetFlagsOffset, (byte)((ViewportSet ? ViewportSetFlag : 0) | (RegionClipSet ? RegionClipSetFlag : 0)));
        WriteStencil(h + FrontStencilOffset, in State.Front.Stencil);
        WriteStencil(h + BackStencilOffset, in State.Back.Stencil);
        GuestMemory.Write(h + RegionClipModeOffset, State.RegionClipMode);
        uint c = h + ClipOffset;
        GuestMemory.W32(c, (uint)State.ClipMinX);
        GuestMemory.W32(c + 4, (uint)State.ClipMinY);
        GuestMemory.W32(c + 8, (uint)State.ClipMaxX);
        GuestMemory.W32(c + 12, (uint)State.ClipMaxY);
        uint v = h + ViewportOffset;
        GuestMemory.Write(v, State.VpOffX);
        GuestMemory.Write(v + 4, State.VpScaleX);
        GuestMemory.Write(v + 8, State.VpOffY);
        GuestMemory.Write(v + 12, State.VpScaleY);
        GuestMemory.Write(v + 16, State.VpOffZ);
        GuestMemory.Write(v + 20, State.VpScaleZ);
    }
    /// <summary>Visibility test state (sceGxmSet*VisibilityTest*, sceGxmSetVisibilityBuffer).</summary>
    public bool VisFrontEnable, VisBackEnable, VisFrontIncrement = true, VisBackIncrement = true;
    public uint VisFrontIndex, VisBackIndex, VisBuffer, VisStride;
    /// <summary>Razor user marker nesting (sceGxmPush/PopUserMarker), debug only.</summary>
    public int MarkerDepth;
    /// <summary>sceGxmSetYuvProfile for the two colour space converters (CSC0, CSC1): BT601 standard / BT709 standard
    /// after sceGxmCreateContext (libgxm 3.74).</summary>
    public readonly byte[] YuvProfile = [0, 1];

    // ---- deferred contexts (sceGxmCreateDeferredContext): draws are recorded into command lists
    public bool Deferred, InCommandList, ViewportSet, RegionClipSet;
    public uint VdmCallback, VertexCallback, FragmentCallback, CallbackData;
    public uint VdmBuffer, VdmBufferSize, VdmUsed, VdmListStart;
    /// <summary>4 guest bytes receiving the size written by the memory callbacks.</summary>
    public uint SizeScratch;
    public List<DrawRecipe>? Recording;

    public GxmContext()
    {
        State.Front = SideState.Default;
        State.Back = SideState.Default;
        State.ViewportEnabled = true;
    }
}

public sealed class GxmShaderPatcher
{
    public required uint Handle;
    public uint UserData;
    public uint HostAlloc, HostFree, BufferAlloc, BufferFree, VertexUsseAlloc, VertexUsseFree, FragmentUsseAlloc, FragmentUsseFree;
    public uint BufferMem, BufferMemSize, VertexUsseMem, VertexUsseMemSize, FragmentUsseMem, FragmentUsseMemSize;
    public readonly Dictionary<uint, uint> Registered = new();   // id -> program address
    public readonly Dictionary<(uint Program, ulong AttrHash), GxmVertexProgram> VertexCache = new();
    public readonly Dictionary<(uint Program, uint Format, uint Msaa, ulong Blend, uint VertexProgram), GxmFragmentProgram> FragmentCache = new();
}

/// <summary>A draw recorded by a deferred context: everything sceGxmDraw captures, with uniform buffer addresses (the
/// data is read when the command list is executed, as the GPU reads it by pointer).</summary>
public sealed class DrawRecipe
{
    public required GxmVertexProgram Vp;
    public required GxmFragmentProgram Fp;
    public DrawState State;
    public readonly uint[] VUbs = new uint[15], FUbs = new uint[15], Streams = new uint[16];
    public readonly GxmTextureDesc[] VTex = new GxmTextureDesc[16], FTex = new GxmTextureDesc[16];
    public uint PrimType, IndexType, IndexData, IndexCount, InstanceCount;
    /// <summary>Visibility test of the draw: the index and op only, the word is resolved against the visibility buffer
    /// of the immediate context that executes the list.</summary>
    public bool VisEnabled, VisIncrement;
    public uint VisIndex;
    /// <summary>The deferred context set its own viewport / region clip before this draw; otherwise the executing
    /// immediate context's ones are used.</summary>
    public bool ViewportSet, RegionClipSet;
}

/// <summary>A finished command list (SceGxmCommandList words: "VSCL", id, owner).</summary>
public sealed class RecordedCommandList
{
    public required uint Id, Owner;
    public required DrawRecipe[] Draws;
    public uint VdmStart, VdmEnd;
    /// <summary>Recency stamp (creation or last execution): the table evicts the least recently used list.</summary>
    public long LastUse;
}
