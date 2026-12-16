using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// GPU dump file (".vsgd"): the exact command stream the GPU worker executed, with the guest memory the backend read,
/// so a frame can be replayed draw by draw without the game (see docs/notes/gpu-dump.md).
/// <code>
/// file   = "VSGPUDMP" u32 version u32 headerBytes header(UTF-8 "key: value" lines) chunk*
/// chunk  = u8 type u32 rawBytes u32 storedBytes u8 codec payload      (codec 0 = stored, 1 = Brotli)
///          type 1 = records, type 2 = end (UTF-8 "key: value" summary)
/// record = u8 kind ...                                                 (records never span chunks)
/// </code>
/// All integers little endian; "var" = unsigned LEB128.
/// </summary>
public static class GpuDumpFormat
{
    public static ReadOnlySpan<byte> Magic => "VSGPUDMP"u8;
    /// <summary>Format version: readers accept files up to this version. 2: the mask update byte of a fragment program
    /// record is a flag byte (bit 0 mask update, bit 1 a u32 + u8 texture coordinate remap follows); version 1 files
    /// read the same. 3: bit 1 of a scene's force-load byte says the load surface's depth and stencil addresses follow
    /// (sceGxmBeginSceneEx with another load surface); older files read the same. 4:
    /// a begin scene record ends with the two YUV profiles (u8 CSC0, u8 CSC1); earlier files read as the profiles
    /// sceGxmCreateContext sets. 5: a colour surface ends with a u8: bit 0 the output register size and the dither mode
    /// are known, bit 1 64-bit registers, bit 2 dither; earlier files read as not known.</summary>
    public const uint Version = 5;
    public const string Extension = ".vsgd";

    public const byte ChunkRecords = 1, ChunkEnd = 2;
    /// <summary>Chunk codecs. 2 = Zstandard (ZstdSharp, managed): the recorder's fast codec while a recording runs
    /// (files written before it hold only 0 and 1 and read the same).</summary>
    public const byte CodecStored = 0, CodecBrotli = 1, CodecZstd = 2;
}

/// <summary>Record kinds inside a records chunk.</summary>
public enum GpuDumpRecord : byte
{
    /// <summary>var-less u32 address, var length, bytes: guest memory as the backend read it, applied before the next record.</summary>
    Memory = 1,
    /// <summary>var id, u32 guest address, var length, GXP bytes.</summary>
    ProgramInfo = 2,
    /// <summary>var id, var info id, u32 handle, attributes, streams.</summary>
    VertexProgram = 3,
    /// <summary>var id, var info id + 1 (0 = none), u32 handle, blend, output format, MSAA mode, flags (bit 0 mask
    /// update, bit 1 texture coordinate remap), the packed remap's low u32 and high u8 when bit 1 is set.</summary>
    FragmentProgram = 4,
    /// <summary>var length, bytes: the recording backend's GPU-only state at the start (<see cref="IGpuBackend.ExportDumpState"/>).</summary>
    BackendState = 5,
    BeginScene = 0x10,
    Draw = 0x11,
    EndScene = 0x12,
    Finish = 0x13,
    MidSceneFlush = 0x14,
    /// <summary>display frame, then var host microseconds since the dump started, var guest frame, var renderer present number.</summary>
    Present = 0x15,
    Signal = 0x16,
    /// <summary>u32 write address, u32 write size (a GPU transfer done on the CPU; its effect reaches the dump through later reads).</summary>
    Callback = 0x17,
    /// <summary>var pid: the commands from here on are that process's (<see cref="GpuCommand.Pid"/>; dumps of sessions with
    /// several processes, whose scenes the renderer keeps apart).</summary>
    Process = 0x18,
    /// <summary>The queue ran empty and the backend's Idle ran.</summary>
    Idle = 0x20,
}

/// <summary>Growable little-endian byte buffer (no allocation per record).</summary>
public sealed class DumpBuffer
{
    private byte[] _buf;

    public DumpBuffer(int capacity = 1 << 16) => _buf = new byte[Math.Max(capacity, 16)];
    /// <summary>Writes into <paramref name="buffer"/> (grown by copying when it is too small).</summary>
    public DumpBuffer(byte[] buffer) => _buf = buffer;

    public int Length { get; private set; }
    public byte[] Buffer => _buf;
    public ReadOnlySpan<byte> Span => _buf.AsSpan(0, Length);
    public void Clear() => Length = 0;
    public void Truncate(int length) => Length = Math.Min(Length, length);

    private Span<byte> Grow(int n)
    {
        if (Length + n > _buf.Length)
        {
            Array.Resize(ref _buf, Math.Max(_buf.Length * 2, Length + n));
        }

        Span<byte> s = _buf.AsSpan(Length, n);
        Length += n;
        return s;
    }

    public void U8(byte v) => Grow(1)[0] = v;
    public void Bool(bool v) => U8(v ? (byte)1 : (byte)0);
    public void U16(ushort v) => BinaryPrimitives.WriteUInt16LittleEndian(Grow(2), v);
    public void U32(uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Grow(4), v);
    public void I32(int v) => BinaryPrimitives.WriteInt32LittleEndian(Grow(4), v);
    public void F32(float v) => BinaryPrimitives.WriteSingleLittleEndian(Grow(4), v);

    public void Var(ulong v)
    {
        while (v >= 0x80)
        {
            U8((byte)(v | 0x80));
            v >>= 7;
        }
        U8((byte)v);
    }

    public void Bytes(ReadOnlySpan<byte> data) => data.CopyTo(Grow(data.Length));
    public void Append(DumpBuffer other) => Bytes(other.Span);
}

/// <summary>Sequential reader over a byte array (a decompressed chunk).</summary>
public sealed class DumpCursor
{
    public byte[] Data = [];
    public int Position, End;

    public void Reset(byte[] data, int length)
    {
        Data = data;
        Position = 0;
        End = length;
    }
    public bool AtEnd => Position >= End;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (Position + n > End)
        {
            throw new InvalidDataException("GPU dump record truncated");
        }

        Span<byte> s = Data.AsSpan(Position, n);
        Position += n;
        return s;
    }

    public byte U8() => Take(1)[0];
    public bool Bool() => U8() != 0;
    public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public int I32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
    public float F32() => BinaryPrimitives.ReadSingleLittleEndian(Take(4));

    public ulong Var()
    {
        ulong v = 0;
        for (int shift = 0; ; shift += 7)
        {
            byte b = U8();
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return v;
            }

            if (shift > 63)
            {
                throw new InvalidDataException("GPU dump varint too long");
            }
        }
    }

    public int VarInt() => checked((int)Var());
    /// <summary>The next <paramref name="n"/> bytes, as an offset into <see cref="Data"/>.</summary>
    public int Skip(int n)
    {
        int p = Position;
        Take(n);
        return p;
    }
    public ReadOnlySpan<byte> BytesSpan(int n) => Take(n);
}

/// <summary>"key: value" header/summary lines (values are single-line; newlines are replaced).</summary>
public sealed class GpuDumpHeader
{
    public readonly List<KeyValuePair<string, string>> Entries = new();

    public string? this[string key]
    {
        get
        {
            foreach (KeyValuePair<string, string> e in Entries)
            {
                if (e.Key == key)
                {
                    return e.Value;
                }
            }

            return null;
        }
        set
        {
            Entries.RemoveAll(e => e.Key == key);
            if (value != null)
            {
                Entries.Add(new(key, value));
            }
        }
    }

    public void Add(string key, string? value)
    {
        if (value != null)
        {
            this[key] = value;
        }
    }

    public string Text
    {
        get
        {
            var sb = new StringBuilder();
            foreach ((string? k, string? v) in Entries)
            {
                sb.Append(k).Append(": ").Append(v.Replace("\r", "").Replace("\n", " | ")).Append('\n');
            }

            return sb.ToString();
        }
    }

    public static GpuDumpHeader Parse(string text)
    {
        var h = new GpuDumpHeader();
        foreach (string line in text.Split('\n'))
        {
            int c = line.IndexOf(": ", StringComparison.Ordinal);
            if (c > 0)
            {
                h.Entries.Add(new(line[..c], line[(c + 2)..]));
            }
        }
        return h;
    }

    public long Long(string key, long fallback = 0) => long.TryParse(this[key], out long v) ? v : fallback;
}

/// <summary>
/// Serialises GPU commands into records and back. The writer side keeps program identities (objects already
/// described in this dump); the reader side rebuilds the program objects.
/// </summary>
public sealed class GpuDumpCodec
{
    // ---- writer state
    private readonly Dictionary<object, int> _ids = new(ReferenceEqualityComparer.Instance);
    private int _nextInfo, _nextVp, _nextFp;

    // ---- reader state
    private readonly List<GxmProgramInfo> _infos = new();
    private readonly List<GxmVertexProgram> _vertexPrograms = new();
    private readonly List<GxmFragmentProgram> _fps = new();

    public int ProgramCount => _ids.Count + _infos.Count;

    private readonly UniformBlocks _uniforms = new();
    /// <summary>Writer: the whole-layout uniform block of a stage with split slots (<see cref="RecordedUniforms"/>).</summary>
    private byte[] _recordedScratch = [];
    /// <summary>Uniform block statistics (writer): blocks written inline, as references, as deltas; bytes before/after.</summary>
    public (long Inline, long Refs, long Deltas, long RawBytes, long StoredBytes) UniformStats => _uniforms.Stats;

    /// <summary>
    /// Draw uniform blocks (often several KB, mostly repeated): each block is written as
    /// <c>var length</c> then <c>u8 mode</c>: 0 = inline bytes, 1 = the same as block (current id - var distance),
    /// 2 = like block (current id - var distance) with <c>var runs</c> x (var skip, var length, bytes) changed.
    /// Every non-empty block that is not a reference gets the next id; both sides keep the last <see cref="Window"/>
    /// blocks. The delta base is the previous block of the same program and stage.
    /// </summary>
    private sealed class UniformBlocks
    {
        private const int Window = 4096;
        private readonly byte[][] _ring = new byte[Window][];
        private readonly ulong[] _hash = new ulong[Window];
        private int _next;
        private readonly Dictionary<ulong, int> _byHash = new();
        private readonly Dictionary<int, int> _lastOfStream = new();
        public (long Inline, long Refs, long Deltas, long RawBytes, long StoredBytes) Stats;

        private bool Live(int id) => id >= 0 && _next - id <= Window && _next - id > 0;

        private int Add(byte[] content, ulong hash)
        {
            int id = _next++;
            int slot = id % Window;
            if (_ring[slot] != null && _byHash.TryGetValue(_hash[slot], out int old) && old == id - Window)
            {
                _byHash.Remove(_hash[slot]);
            }

            _ring[slot] = content;
            _hash[slot] = hash;
            _byHash[hash] = id;
            return id;
        }

        /// <summary>Writer: arrays of blocks that left the window, by length (<see cref="AddCopy"/>).</summary>
        private readonly Dictionary<int, Stack<byte[]>> _freeByLength = new();

        /// <summary>Writer: adds a copy of <paramref name="data"/>. The writer never hands its blocks out, so the array
        /// of the block leaving the window is free: it goes to the free arrays of its length, and the copy takes one of
        /// the data's length from there. Blocks have the few lengths of the programs' layouts, so once the window is
        /// full the recorder allocates nothing per block (it used to allocate every block anew: ~15 MB/frame).</summary>
        private int AddCopy(ReadOnlySpan<byte> data, ulong hash)
        {
            if (_ring[_next % Window] is { } evicted)
            {
                if (!_freeByLength.TryGetValue(evicted.Length, out Stack<byte[]>? sameLength))
                {
                    sameLength = new Stack<byte[]>();
                    _freeByLength[evicted.Length] = sameLength;
                }

                sameLength.Push(evicted);
            }

            byte[] content = _freeByLength.TryGetValue(data.Length, out Stack<byte[]>? free) && free.TryPop(out byte[]? reused) ? reused : new byte[data.Length];
            data.CopyTo(content);
            return Add(content, hash);
        }

        public void Write(DumpBuffer w, ReadOnlySpan<byte> data, int stream)
        {
            w.Var((uint)data.Length);
            if (data.Length == 0)
            {
                return;
            }

            int start = w.Length;
            ulong hash = System.IO.Hashing.XxHash3.HashToUInt64(data);
            if (_byHash.TryGetValue(hash, out int same) && Live(same) && _ring[same % Window].AsSpan().SequenceEqual(data))
            {
                w.U8(1);
                w.Var((uint)(_next - same));
                Stats.Refs++;
            }
            else
            {
                if (_lastOfStream.TryGetValue(stream, out int baseId) && Live(baseId) && _ring[baseId % Window].Length == data.Length && TryDelta(w, _ring[baseId % Window], data, _next - baseId))
                {
                    Stats.Deltas++;
                }
                else
                {
                    w.U8(0);
                    w.Bytes(data);
                    Stats.Inline++;
                }
                // copied after the delta is written: the array taken may be the delta's base (a block a window back)
                _lastOfStream[stream] = AddCopy(data, hash);
            }
            Stats.RawBytes += data.Length;
            Stats.StoredBytes += w.Length - start;
        }

        /// <summary>Writes a delta when it is smaller than half the block.</summary>
        private static bool TryDelta(DumpBuffer w, byte[] baseBlock, ReadOnlySpan<byte> data, int distance)
        {
            Span<byte> b = baseBlock.AsSpan();
            int start = w.Length;
            w.U8(2);
            w.Var((uint)distance);
            int countAt = w.Length;
            // runs are counted afterwards: reserve a fixed 3-byte varint
            w.U8(0x80);
            w.U8(0x80);
            w.U8(0);
            int runs = 0, pos = 0, prevEnd = 0, budget = data.Length / 2;
            // compared in 8-byte words (uniform blocks are vectors of floats): a run is a stretch of differing words,
            // ended by two equal words in a row
            ReadOnlySpan<ulong> dw = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data);
            Span<ulong> bw = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(b[..data.Length]);
            int words = dw.Length;
            while (pos < data.Length)
            {
                int wi = pos >> 3;
                int same = dw[wi..].CommonPrefixLength(bw[wi..]);
                wi += same;
                pos = wi << 3;
                if (wi >= words)
                {
                    // tail bytes after the last whole word
                    pos = Math.Max(pos, words << 3);
                    if (pos >= data.Length || data[pos..].SequenceEqual(b[pos..data.Length]))
                    {
                        break;
                    }
                }
                int endWord = wi + 1;
                while (endWord < words && !(dw[endWord] == bw[endWord] && (endWord + 1 >= words || dw[endWord + 1] == bw[endWord + 1])))
                {
                    endWord++;
                }

                int end = endWord >= words ? data.Length : endWord << 3;
                if (end - pos > budget)
                {
                    w.Truncate(start);
                    return false;
                }
                int skip = pos - prevEnd;
                w.Var((uint)skip);
                w.Var((uint)(end - pos));
                w.Bytes(data[pos..end]);
                prevEnd = end;
                pos = end;
                runs++;
                if (w.Length - start > budget || runs > 0x1FFFFF)
                {
                    w.Truncate(start);
                    return false;
                }
            }
            Span<byte> span = w.Buffer.AsSpan(countAt, 3);
            span[0] = (byte)(runs | 0x80);
            span[1] = (byte)((runs >> 7) | 0x80);
            span[2] = (byte)(runs >> 14);
            return true;
        }

        public byte[] Read(DumpCursor r)
        {
            int len = r.VarInt();
            if (len == 0)
            {
                return [];
            }

            byte mode = r.U8();
            switch (mode)
            {
                case 0:
                {
                    byte[] content = r.BytesSpan(len).ToArray();
                    Add(content, 0);
                    return content;
                }
                case 1:
                {
                    int id = _next - r.VarInt();
                    if (!Live(id))
                    {
                        throw new InvalidDataException("GPU dump: uniform reference outside the window");
                    }

                    return _ring[id % Window];
                }
                case 2:
                {
                    int id = _next - r.VarInt();
                    if (!Live(id) || _ring[id % Window].Length != len)
                    {
                        throw new InvalidDataException("GPU dump: bad uniform delta base");
                    }

                    byte[] content = (byte[])_ring[id % Window].Clone();
                    int runs = r.VarInt(), pos = 0;
                    for (int i = 0; i < runs; i++)
                    {
                        pos += r.VarInt();
                        int n = r.VarInt();
                        r.BytesSpan(n).CopyTo(content.AsSpan(pos));
                        pos += n;
                    }
                    Add(content, 0);
                    return content;
                }
            }
            throw new InvalidDataException($"GPU dump: unknown uniform block mode {mode}");
        }
    }

    // =========================================================== writing

    private int InfoId(GxmProgramInfo info, DumpBuffer w)
    {
        if (_ids.TryGetValue(info, out int id))
        {
            return id;
        }

        id = _ids[info] = _nextInfo++;
        w.U8((byte)GpuDumpRecord.ProgramInfo);
        w.Var((uint)id);
        w.U32(info.Address);
        w.Var((uint)info.Program.Data.Length);
        w.Bytes(info.Program.Data);
        return id;
    }

    private int VertexProgramId(GxmVertexProgram gxmVertexProgram, DumpBuffer w)
    {
        if (_ids.TryGetValue(gxmVertexProgram, out int id))
        {
            return id;
        }

        int info = InfoId(gxmVertexProgram.Info, w);
        id = _ids[gxmVertexProgram] = _nextVp++;
        w.U8((byte)GpuDumpRecord.VertexProgram);
        w.Var((uint)id);
        w.Var((uint)info);
        w.U32(gxmVertexProgram.Handle);
        w.Var((uint)gxmVertexProgram.Attributes.Length);
        foreach (GxmVertexAttribute gxmVertexAttribute in gxmVertexProgram.Attributes)
        {
            w.U16(gxmVertexAttribute.StreamIndex);
            w.U16(gxmVertexAttribute.Offset);
            w.U8(gxmVertexAttribute.Format);
            w.U8(gxmVertexAttribute.ComponentCount);
            w.U16(gxmVertexAttribute.RegIndex);
        }
        w.Var((uint)gxmVertexProgram.Streams.Length);
        foreach (GxmVertexStream gxmVertexStream in gxmVertexProgram.Streams)
        {
            w.U16(gxmVertexStream.Stride);
            w.U16(gxmVertexStream.IndexSource);
        }
        return id;
    }

    private int FragmentProgramId(GxmFragmentProgram gxmFragmentProgram, DumpBuffer w)
    {
        if (_ids.TryGetValue(gxmFragmentProgram, out int id))
        {
            return id;
        }

        int info = gxmFragmentProgram.Info != null ? InfoId(gxmFragmentProgram.Info, w) + 1 : 0;
        id = _ids[gxmFragmentProgram] = _nextFp++;
        w.U8((byte)GpuDumpRecord.FragmentProgram);
        w.Var((uint)id);
        w.Var((uint)info);
        w.U32(gxmFragmentProgram.Handle);
        w.Bool(gxmFragmentProgram.Blend.HasValue);
        if (gxmFragmentProgram.Blend is { } b)
        {
            w.U8(b.ColorMask);
            w.U8(b.ColorFunc);
            w.U8(b.AlphaFunc);
            w.U8(b.ColorSrc);
            w.U8(b.ColorDst);
            w.U8(b.AlphaSrc);
            w.U8(b.AlphaDst);
        }
        w.U32(gxmFragmentProgram.OutputFormat);
        w.U32(gxmFragmentProgram.MultisampleMode);
        ulong remap = gxmFragmentProgram.TexcoordRemap;
        w.U8((byte)((gxmFragmentProgram.IsMaskUpdate ? 1 : 0) | (remap != 0 ? 2 : 0)));
        if (remap != 0)
        {
            w.U32((uint)remap);
            w.U8((byte)(remap >> 32));
        }

        return id;
    }

    /// <summary>
    /// Writes <paramref name="cmd"/>: program descriptions it needs go to <paramref name="defs"/> (first use in this
    /// dump), the command record itself to <paramref name="w"/>. False for command types the format does not know.
    /// </summary>
    public bool Write(GpuCommand cmd, DumpBuffer defs, DumpBuffer w)
    {
        if (cmd.Pid != _writePid && cmd is DrawCommand or BeginSceneCommand or EndSceneCommand or FinishCommand or MidSceneFlushCommand
                or SignalCommand or CallbackCommand or PresentCommand)
        {
            w.U8((byte)GpuDumpRecord.Process);
            w.Var((uint)cmd.Pid);
            _writePid = cmd.Pid;
        }
        switch (cmd)
        {
            case DrawCommand d:
                // reads the draw's arena chunks (UniformArena.Access)
                using (UniformArena.Access())
                {
                    WriteDraw(d, defs, w);
                }
                return true;
            case BeginSceneCommand b:
                w.U8((byte)GpuDumpRecord.BeginScene);
                w.U32(b.Width);
                w.U32(b.Height);
                w.U32(b.Multisample);
                w.Bool(b.Color != null);
                if (b.Color is { } c)
                {
                    w.U32(c.Data);
                    w.U32(c.Width);
                    w.U32(c.Height);
                    w.U32(c.StrideInPixels);
                    w.U32(c.ColorFormat);
                    w.U32(c.SurfaceType);
                    w.Bool(c.Downscale);
                    w.U32(c.GammaMode);
                    w.U8(c.RegisterBits);
                }
                w.Bool(b.Depth != null);
                if (b.Depth is { } z)
                {
                    w.U32(z.DepthData);
                    w.U32(z.StencilData);
                    w.U32(z.StrideInSamples);
                    w.U32(z.Format);
                    w.U32(z.Type);
                    w.F32(z.BackgroundDepth);
                    w.U8(z.BackgroundStencil);
                    // bit 0: force load; bit 1 (version 3): the load surface's depth and stencil addresses follow
                    w.U8((byte)((z.ForceLoad ? 1 : 0) | (z.LoadsFromOtherSurface ? 2 : 0)));
                    w.Bool(z.ForceStore);
                    if (z.LoadsFromOtherSurface)
                    {
                        w.U32(z.LoadDepthData);
                        w.U32(z.LoadStencilData);
                    }
                }

                w.U8(b.YuvProfiles.Csc0);
                w.U8(b.YuvProfiles.Csc1);
                return true;
            case EndSceneCommand e:
                w.U8((byte)GpuDumpRecord.EndScene);
                w.Var((uint)e.Notifications.Length);
                foreach ((uint a, uint v) in e.Notifications)
                {
                    w.U32(a);
                    w.U32(v);
                }
                return true;
            case FinishCommand:
                w.U8((byte)GpuDumpRecord.Finish);
                return true;
            case MidSceneFlushCommand:
                w.U8((byte)GpuDumpRecord.MidSceneFlush);
                return true;
            case SignalCommand:
                w.U8((byte)GpuDumpRecord.Signal);
                return true;
            case CallbackCommand cb:
                w.U8((byte)GpuDumpRecord.Callback);
                w.U32(cb.WriteAddress);
                w.U32(cb.WriteSize);
                return true;
            case PresentCommand p:
                // the timing fields follow (see WritePresentInfo)
                w.U8((byte)GpuDumpRecord.Present);
                w.U32(p.Frame.Address);
                w.U32(p.Frame.Pitch);
                w.U32(p.Frame.Width);
                w.U32(p.Frame.Height);
                w.U32((uint)p.Frame.Format);
                return true;
        }
        return false;
    }

    /// <summary>Completes a present record: host time since the dump started, guest frame, renderer present number.</summary>
    public static void WritePresentInfo(DumpBuffer w, long micros, long guestFrame, long present)
    {
        w.Var((ulong)Math.Max(0, micros));
        w.Var((ulong)Math.Max(0, guestFrame));
        w.Var((ulong)Math.Max(0, present));
    }

    private static void WriteSide(DumpBuffer w, in SideState sideState)
    {
        w.U8(sideState.DepthFunc);
        w.Bool(sideState.DepthWrite);
        w.U8(sideState.Stencil.Func);
        w.U8(sideState.Stencil.StencilFail);
        w.U8(sideState.Stencil.DepthFail);
        w.U8(sideState.Stencil.DepthPass);
        w.U8(sideState.Stencil.CompareMask);
        w.U8(sideState.Stencil.WriteMask);
        w.U8(sideState.Stencil.Ref);
        w.U8(sideState.PolygonMode);
        w.Bool(sideState.FragmentEnabled);
        w.I32(sideState.DepthBiasFactor);
        w.I32(sideState.DepthBiasUnits);
        w.U8(sideState.PointLineWidth);
        w.Bool(sideState.LineFillLastPixel);
    }

    private static SideState ReadSide(DumpCursor r) => new()
    {
        DepthFunc = r.U8(),
        DepthWrite = r.Bool(),
        Stencil = new StencilState { Func = r.U8(), StencilFail = r.U8(), DepthFail = r.U8(), DepthPass = r.U8(), CompareMask = r.U8(), WriteMask = r.U8(), Ref = r.U8() },
        PolygonMode = r.U8(),
        FragmentEnabled = r.Bool(),
        DepthBiasFactor = r.I32(),
        DepthBiasUnits = r.I32(),
        PointLineWidth = r.U8(),
        LineFillLastPixel = r.Bool(),
    };

    private static void WriteWords(DumpBuffer w, ReadOnlySpan<uint> words)
    {
        uint mask = 0;
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] != 0)
            {
                mask |= 1u << i;
            }
        }

        w.U16((ushort)mask);
        for (int i = 0; i < words.Length; i++)
        {
            if (words[i] != 0)
            {
                w.U32(words[i]);
            }
        }
    }

    private static void ReadWords(DumpCursor r, Span<uint> words)
    {
        uint mask = r.U16();
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = (mask & (1u << i)) != 0 ? r.U32() : 0;
        }
    }

    private static void WriteTextures(DumpBuffer w, GxmTextureDesc[] gxmTextureDescs)
    {
        uint mask = 0;
        for (int i = 0; i < gxmTextureDescs.Length; i++)
        {
            if (gxmTextureDescs[i] != default)
            {
                mask |= 1u << i;
            }
        }

        w.U16((ushort)mask);
        for (int i = 0; i < gxmTextureDescs.Length; i++)
        {
            if (gxmTextureDescs[i] != default)
            {
                w.U32(gxmTextureDescs[i].W0);
                w.U32(gxmTextureDescs[i].W1);
                w.U32(gxmTextureDescs[i].W2);
                w.U32(gxmTextureDescs[i].W3);
            }
        }
    }

    private static void ReadTextures(DumpCursor r, GxmTextureDesc[] gxmTextureDescs)
    {
        uint mask = r.U16();
        for (int i = 0; i < gxmTextureDescs.Length; i++)
        {
            gxmTextureDescs[i] = (mask & (1u << i)) != 0 ? new GxmTextureDesc(r.U32(), r.U32(), r.U32(), r.U32()) : default;
        }
    }

    /// <summary>A stage's uniform data as dumps hold it: the whole layout, the split slots' bytes put back in place, and
    /// zeros where the program cannot read (<see cref="GxmProgramInfo.ReadableSlotBytes"/>). Assassin's Creed III
    /// Liberation binds 16 KB slots of which many programs read 64 bytes, and what the guest left in the rest differs
    /// from draw to draw: it was half of the uniform bytes a dump stored (348 MB of 34 frames, 176 MB without).</summary>
    /// <remarks>The result is either <paramref name="data"/> or a buffer reused by the next call (each stage's block is
    /// written before the next stage's is built).</remarks>
    private ReadOnlySpan<byte> RecordedUniforms(DrawCommand d, GxmProgramInfo info, ReadOnlySpan<byte> data, int stage)
    {
        bool split = info.HasSplit;
        // data of another length than the layout's is not described by it: recorded as it is
        int[]? readable = split || data.Length == info.UniformBytes ? info.ReadableSlotBytes : null;
        if (!split && readable == null)
        {
            return data;
        }

        if (_recordedScratch.Length < info.UniformBytes)
        {
            _recordedScratch = new byte[Math.Max(info.UniformBytes, _recordedScratch.Length * 2)];
        }

        Span<byte> full = _recordedScratch.AsSpan(0, info.UniformBytes);
        full.Clear();
        List<UniformBufferSlot> slots = info.UniformSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            UniformBufferSlot slot = slots[i];
            ReadOnlySpan<byte> bytes = default;
            if (slot.IsSplit)
            {
                bytes = d.SplitSpan(stage + slot.Split);
            }
            else if (slot.DataOffset < data.Length)
            {
                bytes = data[slot.DataOffset..];
            }

            int length = Math.Min(readable != null ? readable[i] : slot.ByteSize, bytes.Length);
            bytes[..length].CopyTo(full[slot.ByteOffset..]);
        }
        return full;
    }

    private void WriteDraw(DrawCommand d, DumpBuffer defs, DumpBuffer w)
    {
        int vp = VertexProgramId(d.VertexProgram, defs), fp = FragmentProgramId(d.FragmentProgram, defs);
        w.U8((byte)GpuDumpRecord.Draw);
        w.Var((uint)vp);
        w.Var((uint)fp);
        ref readonly DrawState s = ref d.State;
        w.U8(s.CullMode);
        w.Bool(s.TwoSided);
        WriteSide(w, s.Front);
        WriteSide(w, s.Back);
        w.Bool(s.ViewportEnabled);
        w.F32(s.VpOffX);
        w.F32(s.VpOffY);
        w.F32(s.VpOffZ);
        w.F32(s.VpScaleX);
        w.F32(s.VpScaleY);
        w.F32(s.VpScaleZ);
        w.U8(s.RegionClipMode);
        w.I32(s.ClipMinX);
        w.I32(s.ClipMinY);
        w.I32(s.ClipMaxX);
        w.I32(s.ClipMaxY);
        w.Bool(s.WBuffer);
        w.Bool(s.WClampEnabled);
        w.F32(s.WClampValue);
        _uniforms.Write(w, RecordedUniforms(d, d.VertexProgram.Info, d.VertexUniformSpan, 0), vp * 2);
        _uniforms.Write(w, d.FragmentProgram.Info is { } fi ? RecordedUniforms(d, fi, d.FragmentUniformSpan, 2) : d.FragmentUniformSpan, fp * 2 + 1);
        WriteWords(w, d.VertexUniformAddrs);
        WriteWords(w, d.FragmentUniformAddrs);
        WriteTextures(w, d.VertexTextures);
        WriteTextures(w, d.FragmentTextures);
        WriteWords(w, d.Streams);
        w.U8(d.PrimitiveType);
        w.U8((byte)((d.Index32 ? 1 : 0) | (d.VisIncrement ? 2 : 0)));
        w.U32(d.IndexAddress);
        w.Var(d.IndexCount);
        w.Var(d.InstanceCount);
        w.U32(d.VisAddress);
    }

    // =========================================================== reading

    /// <summary>Reads a program description record (<paramref name="kind"/> already consumed).</summary>
    public void ReadDefinition(GpuDumpRecord kind, DumpCursor r)
    {
        switch (kind)
        {
            case GpuDumpRecord.ProgramInfo:
            {
                int id = r.VarInt();
                uint address = r.U32();
                byte[] data = r.BytesSpan(r.VarInt()).ToArray();
                var p = new GxpProgram(data, address);
                (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(p);
                Put(_infos, id, new GxmProgramInfo { Address = address, Program = p, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = p.TexturesUsed(), CubeSamplers = p.CubeSamplers() });
                break;
            }
            case GpuDumpRecord.VertexProgram:
            {
                int id = r.VarInt(), info = r.VarInt();
                uint handle = r.U32();
                var attrs = new GxmVertexAttribute[r.VarInt()];
                for (int i = 0; i < attrs.Length; i++)
                {
                    attrs[i] = new GxmVertexAttribute(r.U16(), r.U16(), r.U8(), r.U8(), r.U16());
                }

                var streams = new GxmVertexStream[r.VarInt()];
                for (int i = 0; i < streams.Length; i++)
                {
                    streams[i] = new GxmVertexStream(r.U16(), r.U16());
                }

                Put(_vertexPrograms, id, new GxmVertexProgram { Handle = handle, Info = _infos[info], Attributes = attrs, Streams = streams });
                break;
            }
            case GpuDumpRecord.FragmentProgram:
            {
                int id = r.VarInt(), info = r.VarInt();
                uint handle = r.U32();
                GxmBlendInfo? blend = r.Bool() ? new GxmBlendInfo(r.U8(), r.U8(), r.U8(), r.U8(), r.U8(), r.U8(), r.U8()) : null;
                var fragmentProgram = new GxmFragmentProgram
                {
                    Handle = handle,
                    Info = info > 0 ? _infos[info - 1] : null!,
                    Blend = blend,
                    OutputFormat = r.U32(),
                    MultisampleMode = r.U32(),
                };
                byte flags = r.U8();
                fragmentProgram.IsMaskUpdate = (flags & 1) != 0;
                if ((flags & 2) != 0)
                {
                    uint low = r.U32();
                    fragmentProgram.TexcoordRemap = low | ((ulong)r.U8() << 32);
                }

                Put(_fps, id, fragmentProgram);
                break;
            }
            default:
                throw new InvalidDataException($"not a program record: {kind}");
        }
    }

    private static void Put<T>(List<T> list, int id, T value)
    {
        if (id != list.Count)
        {
            throw new InvalidDataException($"GPU dump program id {id} out of order (expected {list.Count})");
        }

        list.Add(value);
    }

    /// <summary>
    /// Reads a command record (<paramref name="kind"/> already consumed). Draws reuse <paramref name="draw"/> and point
    /// their uniforms into the cursor's buffer, so the command is valid until the cursor moves to another chunk.
    /// </summary>
    public GpuCommand ReadCommand(GpuDumpRecord kind, DumpCursor r, DrawCommand draw)
    {
        GpuCommand gpuCommand = ReadCommandRecord(kind, r, draw);
        gpuCommand.Pid = ReadPid;
        return gpuCommand;
    }

    /// <summary>The process of the commands written last / read next (<see cref="GpuDumpRecord.Process"/>).</summary>
    private int _writePid;
    public int ReadPid;
    /// <summary>The format version of the file being read (<see cref="GpuDumpFormat.Version"/> history).</summary>
    public uint ReadVersion = GpuDumpFormat.Version;

    private GpuCommand ReadCommandRecord(GpuDumpRecord kind, DumpCursor r, DrawCommand draw)
    {
        switch (kind)
        {
            case GpuDumpRecord.Draw:
                return ReadDraw(r, draw);
            case GpuDumpRecord.BeginScene:
            {
                var b = new BeginSceneCommand { Width = r.U32(), Height = r.U32(), Multisample = r.U32() };
                if (r.Bool())
                {
                    b.Color = new ColorSurfaceInfo(r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.U32(), r.Bool(), r.U32());
                    byte registers = ReadVersion >= 5 ? r.U8() : (byte)0;
                    if ((registers & 1) != 0)
                    {
                        b.Color = b.Color with
                        {
                            OutputRegisterSize = (registers & 2) != 0 ? 1u : 0u,
                            Dither = (registers & 4) != 0,
                        };
                    }
                }

                if (r.Bool())
                {
                    uint depthData = r.U32();
                    uint stencilData = r.U32();
                    uint stride = r.U32();
                    uint format = r.U32();
                    uint type = r.U32();
                    float backgroundDepth = r.F32();
                    byte backgroundStencil = r.U8();
                    byte loadFlags = r.U8();
                    bool forceStore = r.Bool();
                    bool otherLoadSurface = (loadFlags & 2) != 0;
                    b.Depth = new DepthSurfaceInfo(depthData, stencilData, stride, format, type, backgroundDepth, backgroundStencil, (loadFlags & 1) != 0, forceStore)
                    {
                        LoadDepthData = otherLoadSurface ? r.U32() : depthData,
                        LoadStencilData = otherLoadSurface ? r.U32() : stencilData,
                    };
                }

                if (ReadVersion >= 4)
                {
                    b.YuvProfiles = new GxmYuvProfiles(r.U8(), r.U8());
                }

                return b;
            }
            case GpuDumpRecord.EndScene:
            {
                var n = new (uint, uint)[r.VarInt()];
                for (int i = 0; i < n.Length; i++)
                {
                    n[i] = (r.U32(), r.U32());
                }

                return new EndSceneCommand { Notifications = n };
            }
            case GpuDumpRecord.Finish:
                return new FinishCommand();
            case GpuDumpRecord.MidSceneFlush:
                return new MidSceneFlushCommand();
            case GpuDumpRecord.Signal:
                return new SignalCommand { Signal = static () => { } };
            case GpuDumpRecord.Callback:
                return new CallbackCommand { WriteAddress = r.U32(), WriteSize = r.U32(), Action = static () => { } };
            case GpuDumpRecord.Present:
                return new PresentCommand { Frame = new DisplayFrame(r.U32(), r.U32(), r.U32(), r.U32(), (DisplayPixelFormat)r.U32()) };
        }
        throw new InvalidDataException($"unknown GPU dump record kind 0x{(byte)kind:X2}");
    }

    public static (long Micros, long GuestFrame, long Present) ReadPresentInfo(DumpCursor r) => ((long)r.Var(), (long)r.Var(), (long)r.Var());

    private DrawCommand ReadDraw(DumpCursor r, DrawCommand d)
    {
        d.Reset();
        d.VertexProgram = _vertexPrograms[r.VarInt()];
        d.FragmentProgram = _fps[r.VarInt()];
        var s = new DrawState { CullMode = r.U8(), TwoSided = r.Bool() };
        s.Front = ReadSide(r);
        s.Back = ReadSide(r);
        s.ViewportEnabled = r.Bool();
        s.VpOffX = r.F32();
        s.VpOffY = r.F32();
        s.VpOffZ = r.F32();
        s.VpScaleX = r.F32();
        s.VpScaleY = r.F32();
        s.VpScaleZ = r.F32();
        s.RegionClipMode = r.U8();
        s.ClipMinX = r.I32();
        s.ClipMinY = r.I32();
        s.ClipMaxX = r.I32();
        s.ClipMaxY = r.I32();
        s.WBuffer = r.Bool();
        s.WClampEnabled = r.Bool();
        s.WClampValue = r.F32();
        d.State = s;
        d.VertexUniforms = _uniforms.Read(r);
        d.VertexUniformsOffset = 0;
        d.VertexUniformsLength = d.VertexUniforms.Length;
        d.FragmentUniforms = _uniforms.Read(r);
        d.FragmentUniformsOffset = 0;
        d.FragmentUniformsLength = d.FragmentUniforms.Length;
        ReadWords(r, d.VertexUniformAddrs);
        ReadWords(r, d.FragmentUniformAddrs);
        ReadTextures(r, d.VertexTextures);
        ReadTextures(r, d.FragmentTextures);
        ReadWords(r, d.Streams);
        d.PrimitiveType = r.U8();
        byte flags = r.U8();
        d.Index32 = (flags & 1) != 0;
        d.VisIncrement = (flags & 2) != 0;
        d.IndexAddress = r.U32();
        d.IndexCount = (uint)r.Var();
        d.InstanceCount = (uint)r.Var();
        d.VisAddress = r.U32();
        return d;
    }

    // =========================================================== chunks

    /// <summary>A whole encoded chunk (header and payload) as a new array (compressing on any thread).</summary>
    public static byte[] EncodeChunk(byte type, ReadOnlySpan<byte> raw, int quality)
    {
        byte[]? scratch = null;
        return EncodeChunk(type, raw, quality, ref scratch);
    }

    /// <summary><see cref="EncodeChunk(byte, ReadOnlySpan{byte}, int)"/> with the compressor's output buffer given
    /// (grown when too small): the GPU dump recorder's compressors keep one each (~33 MB for a recorder chunk), so a
    /// chunk costs only its own array.</summary>
    public static byte[] EncodeChunk(byte type, ReadOnlySpan<byte> raw, int quality, [System.Diagnostics.CodeAnalysis.NotNull] ref byte[]? scratch)
        => EncodeChunk(type, raw, GpuDumpFormat.CodecBrotli, quality, ref scratch);

    /// <summary><see cref="EncodeChunk(byte, ReadOnlySpan{byte}, int, ref byte[])"/> with the codec given:
    /// <see cref="GpuDumpFormat.CodecBrotli"/> at quality <paramref name="level"/>, or <see cref="GpuDumpFormat.CodecZstd"/>
    /// at level <paramref name="level"/> (the recorder's fast codec while recording).</summary>
    public static byte[] EncodeChunk(byte type, ReadOnlySpan<byte> raw, byte codec, int level, [System.Diagnostics.CodeAnalysis.NotNull] ref byte[]? scratch)
    {
        codec = CompressChunk(raw, codec, level, ref scratch, out int written);
        ReadOnlySpan<byte> payload = codec != GpuDumpFormat.CodecStored ? scratch.AsSpan(0, written) : raw;
        byte[] chunk = new byte[ChunkHeaderBytes + payload.Length];
        WriteChunkHeader(chunk, type, raw.Length, payload.Length, codec);
        payload.CopyTo(chunk.AsSpan(ChunkHeaderBytes));
        return chunk;
    }

    /// <summary>Writes <paramref name="raw"/> as a stored chunk (no compression; the same bytes as an
    /// <see cref="EncodeChunk(byte, ReadOnlySpan{byte}, int)"/> whose compression did not help), straight from the
    /// caller's buffer: the GPU dump recorder's writer writes a chunk this way when its compressors are behind.</summary>
    public static void WriteStoredChunk(Stream output, byte type, ReadOnlySpan<byte> raw)
    {
        Span<byte> head = stackalloc byte[ChunkHeaderBytes];
        WriteChunkHeader(head, type, raw.Length, raw.Length, GpuDumpFormat.CodecStored);
        output.Write(head);
        output.Write(raw);
    }

    private const int ChunkHeaderBytes = 10;

    /// <summary>The codec byte of a chunk made by <see cref="EncodeChunk(byte, ReadOnlySpan{byte}, int)"/> (stored
    /// when the compression did not make it smaller).</summary>
    public static byte CodecOf(ReadOnlySpan<byte> chunk) => chunk[ChunkHeaderBytes - 1];

    private static void WriteChunkHeader(Span<byte> head, byte type, int rawLength, int payloadLength, byte codec)
    {
        head[0] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(head[1..], (uint)rawLength);
        BinaryPrimitives.WriteUInt32LittleEndian(head[5..], (uint)payloadLength);
        head[9] = codec;
    }

    /// <summary>Brotli at quality <paramref name="level"/> or Zstandard at level <paramref name="level"/> (by
    /// <paramref name="codec"/>) into <paramref name="scratch"/>: the payload is the first <paramref name="written"/>
    /// bytes of it, or the raw bytes (stored) when that does not help.</summary>
    private static byte CompressChunk(ReadOnlySpan<byte> raw, byte codec, int level, [System.Diagnostics.CodeAnalysis.NotNull] ref byte[]? scratch, out int written)
    {
        bool zstd = codec == GpuDumpFormat.CodecZstd;
        int max = zstd ? ZstdSharp.Compressor.GetCompressBound(raw.Length) : BrotliEncoder.GetMaxCompressedLength(raw.Length);
        if (scratch == null || scratch.Length < max)
        {
            scratch = new byte[Math.Max(max, 1 << 16)];
        }

        if (zstd && raw.Length > 64)
        {
            written = ZstdCompressor(level).Wrap(raw, scratch);
            if (written < raw.Length)
            {
                return GpuDumpFormat.CodecZstd;
            }
        }
        else if (!zstd && level > 0 && raw.Length > 64 && BrotliEncoder.TryCompress(raw, scratch, out written, level, 22) && written < raw.Length)
        {
            return GpuDumpFormat.CodecBrotli;
        }

        written = raw.Length;
        return GpuDumpFormat.CodecStored;
    }

    /// <summary>One Zstandard compressor per thread and level (a compressor holds its context and is not thread safe;
    /// the recorder's compressors and writer each reuse theirs).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static ZstdSharp.Compressor? t_zstdCompressor;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static ZstdSharp.Decompressor? t_zstdDecompressor;

    private static ZstdSharp.Compressor ZstdCompressor(int level)
    {
        ZstdSharp.Compressor? compressor = t_zstdCompressor;
        if (compressor == null || compressor.Level != level)
        {
            compressor?.Dispose();
            compressor = new ZstdSharp.Compressor(level);
            t_zstdCompressor = compressor;
        }

        return compressor;
    }

    /// <summary>Compresses <paramref name="raw"/> into a chunk (Brotli at <paramref name="quality"/>, stored when that does not help).</summary>
    public static void WriteChunk(Stream output, byte type, ReadOnlySpan<byte> raw, int quality, ref byte[]? scratch)
        => WriteChunk(output, type, raw, GpuDumpFormat.CodecBrotli, quality, ref scratch);

    /// <summary><see cref="WriteChunk(Stream, byte, ReadOnlySpan{byte}, int, ref byte[])"/> with the codec given
    /// (see <see cref="EncodeChunk(byte, ReadOnlySpan{byte}, byte, int, ref byte[])"/>).</summary>
    public static void WriteChunk(Stream output, byte type, ReadOnlySpan<byte> raw, byte codec, int level, ref byte[]? scratch)
    {
        codec = CompressChunk(raw, codec, level, ref scratch, out int written);
        ReadOnlySpan<byte> payload = codec != GpuDumpFormat.CodecStored ? scratch.AsSpan(0, written) : raw;
        Span<byte> head = stackalloc byte[ChunkHeaderBytes];
        WriteChunkHeader(head, type, raw.Length, payload.Length, codec);
        output.Write(head);
        output.Write(payload);
    }

    /// <summary>Reads the next chunk into <paramref name="buffer"/>; false at the end of the file (or a truncated tail).</summary>
    public static bool ReadChunk(Stream input, ref byte[] buffer, ref byte[]? scratch, out byte type, out int length)
    {
        type = 0;
        length = 0;
        Span<byte> head = stackalloc byte[10];
        if (input.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
        {
            return false;
        }

        type = head[0];
        length = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(head[1..]));
        int stored = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(head[5..]));
        byte codec = head[9];
        if (buffer.Length < length)
        {
            buffer = new byte[Math.Max(length, buffer.Length * 2)];
        }

        if (codec == GpuDumpFormat.CodecStored)
        {
            if (stored != length)
            {
                throw new InvalidDataException("GPU dump: stored chunk size mismatch");
            }

            return input.ReadAtLeast(buffer.AsSpan(0, length), length, throwOnEndOfStream: false) == length;
        }
        if (codec != GpuDumpFormat.CodecBrotli && codec != GpuDumpFormat.CodecZstd)
        {
            throw new InvalidDataException($"GPU dump: unknown chunk codec {codec}");
        }

        if (scratch == null || scratch.Length < stored)
        {
            scratch = new byte[Math.Max(stored, 1 << 16)];
        }

        if (input.ReadAtLeast(scratch.AsSpan(0, stored), stored, throwOnEndOfStream: false) < stored)
        {
            return false;
        }

        if (codec == GpuDumpFormat.CodecZstd)
        {
            int unwrapped;
            try
            {
                t_zstdDecompressor ??= new ZstdSharp.Decompressor();
                unwrapped = t_zstdDecompressor.Unwrap(scratch.AsSpan(0, stored), buffer.AsSpan(0, length));
            }
            catch (ZstdSharp.ZstdException e)
            {
                throw new InvalidDataException("GPU dump: corrupt compressed chunk", e);
            }

            if (unwrapped != length)
            {
                throw new InvalidDataException("GPU dump: corrupt compressed chunk");
            }

            return true;
        }

        if (!BrotliDecoder.TryDecompress(scratch.AsSpan(0, stored), buffer.AsSpan(0, length), out int got) || got != length)
        {
            throw new InvalidDataException("GPU dump: corrupt compressed chunk");
        }

        return true;
    }

    /// <summary>Writes the file header; <paramref name="version"/> is the records' format version (a copy of another
    /// file's records keeps that file's).</summary>
    public static void WriteFileHeader(Stream output, GpuDumpHeader header, uint version = GpuDumpFormat.Version)
    {
        byte[] text = Encoding.UTF8.GetBytes(header.Text);
        output.Write(GpuDumpFormat.Magic);
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b, version);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], (uint)text.Length);
        output.Write(b);
        output.Write(text);
    }

    public static GpuDumpHeader ReadFileHeader(Stream input, out uint version)
    {
        if (!TryReadFileHeader(input, out GpuDumpHeader? header, out version))
        {
            throw new InvalidDataException("not a VitaSharp GPU dump (bad magic)");
        }

        return header;
    }

    /// <summary>
    /// Reads the file header; false when the file ends inside it (a dump whose process died before its header reached
    /// the file: no records), with what is there of it matching a header. Throws for another file or a newer version.
    /// </summary>
    public static bool TryReadFileHeader(Stream input, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out GpuDumpHeader? header, out uint version)
    {
        header = null;
        version = 0;
        Span<byte> b = stackalloc byte[16];
        int got = input.ReadAtLeast(b, 16, throwOnEndOfStream: false);
        int magicBytes = Math.Min(got, 8);
        if (!b[..magicBytes].SequenceEqual(GpuDumpFormat.Magic[..magicBytes]))
        {
            throw new InvalidDataException("not a VitaSharp GPU dump (bad magic)");
        }

        if (got >= 12)
        {
            version = BinaryPrimitives.ReadUInt32LittleEndian(b[8..]);
            if (version == 0 || version > GpuDumpFormat.Version)
            {
                throw new InvalidDataException($"GPU dump version {version} is newer than this build supports ({GpuDumpFormat.Version})");
            }
        }

        if (got < 16)
        {
            return false;
        }

        int len = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(b[12..]));
        byte[] text = new byte[len];
        if (input.ReadAtLeast(text, len, throwOnEndOfStream: false) < len)
        {
            return false;
        }

        header = GpuDumpHeader.Parse(Encoding.UTF8.GetString(text));
        return true;
    }
}
