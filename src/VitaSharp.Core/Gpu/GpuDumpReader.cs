using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Pull reader of a GPU dump: <see cref="Next"/> moves to the next memory update, command or idle point. Program
/// descriptions are consumed internally. Spans and draw commands stay valid until the following <see cref="Next"/>.
/// </summary>
public sealed class GpuDumpReader : IDisposable
{
    private readonly Stream _input;
    private readonly GpuDumpCodec _codec = new();
    private readonly DumpCursor _cur = new();
    private readonly DrawCommand _draw = new();
    private byte[] _chunk = new byte[1 << 20];
    private byte[]? _scratch;

    public GpuDumpHeader Header { get; }
    public uint Version { get; }
    /// <summary>The end chunk's summary (null until the reader reached it, or when the dump was cut short).</summary>
    public GpuDumpHeader? Summary { get; private set; }

    public GpuDumpRecord Kind { get; private set; }
    /// <summary>Memory: guest address and bytes.</summary>
    public uint Address { get; private set; }
    public ReadOnlySpan<byte> Data => _cur.Data.AsSpan(_dataOffset, _dataLength);
    private int _dataOffset, _dataLength;
    /// <summary>Command records: the command (draws are reused between records).</summary>
    public GpuCommand? Command { get; private set; }
    /// <summary>Present records: host microseconds since the dump started, guest frame, renderer present number.</summary>
    public (long Micros, long GuestFrame, long Present) PresentInfo { get; private set; }

    public long Records { get; private set; }
    public long CompressedBytesRead => _input.Position;

    public GpuDumpReader(string path) : this(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20)) { }

    public GpuDumpReader(Stream input)
    {
        _input = input;
        if (GpuDumpCodec.TryReadFileHeader(input, out GpuDumpHeader? header, out uint v))
        {
            Header = header;
        }
        else
        {
            // cut inside the header (the recording process died at once): a dump without records
            Header = new GpuDumpHeader();
            v = GpuDumpFormat.Version;
            EndsInsideHeader = true;
        }

        Version = v;
        _codec.ReadVersion = v;
    }

    /// <summary>The file ends inside its header (a recording cut at its very start): <see cref="Next"/> finds nothing.</summary>
    public bool EndsInsideHeader { get; }

    /// <summary>False at the end of the dump.</summary>
    /// <summary>The draw's uniform blocks go into a <see cref="UniformArena"/> slice, as a live draw's (a renderer binds
    /// them in place); the slice is given back when the next draw is read.</summary>
    private static void MoveUniformsToArena(DrawCommand d)
    {
        // the chunk spans are heap memory a renderer frees when it ends (UniformArena.Access)
        using (UniformArena.Access())
        {
            MoveUniformsToArenaInScope(d);
        }
    }

    private static void MoveUniformsToArenaInScope(DrawCommand d)
    {
        // dumps hold each stage's whole uniform layout; split slots (ShaderGenerator.SplitUniformSlots) are bound apart
        if (d.VertexProgram.Info.HasSplit)
        {
            SplitRecorded(d, d.VertexProgram.Info, ref d.VertexUniforms, ref d.VertexUniformsOffset, ref d.VertexUniformsLength, 0);
        }

        if (d.FragmentProgram.Info is { HasSplit: true } fi)
        {
            SplitRecorded(d, fi, ref d.FragmentUniforms, ref d.FragmentUniformsOffset, ref d.FragmentUniformsLength, 2);
        }

        int v = d.VertexUniformsLength, f = d.FragmentUniformsLength, va = UniformArena.Align(v);
        if (v + f == 0)
        {
            return;
        }

        byte[] vu = d.VertexUniforms, fu = d.FragmentUniforms;
        UniformChunk uniformChunk = d.UniformChunk = UniformArena.Rent(va + f, out int off);
        vu.AsSpan(d.VertexUniformsOffset, v).CopyTo(uniformChunk.Span.Slice(off));
        fu.AsSpan(d.FragmentUniformsOffset, f).CopyTo(uniformChunk.Span.Slice(off + va));
        d.VertexUniformsOffset = off;
        d.FragmentUniformsOffset = off + va;
    }

    /// <summary>A recorded stage's uniform data (the whole layout) becomes the compact data plus the split slots' slices.</summary>
    private static void SplitRecorded(DrawCommand d, Gxm.GxmProgramInfo info, ref byte[] data, ref int offset, ref int length, int stage)
    {
        Span<byte> src = data.AsSpan(offset, length);
        byte[] compact = new byte[info.DataBytes];
        foreach (UniformBufferSlot uniformBufferSlot in info.UniformSlots)
        {
            int n = Math.Max(0, Math.Min(uniformBufferSlot.ByteSize, src.Length - uniformBufferSlot.ByteOffset));
            if (uniformBufferSlot.IsSplit)
            {
                UniformChunk uniformChunk = UniformArena.Rent(uniformBufferSlot.ByteSize, out int off, clear: false);
                Span<byte> dst = uniformChunk.Span.Slice(off, uniformBufferSlot.ByteSize);
                dst.Clear();
                if (n > 0)
                {
                    src.Slice(uniformBufferSlot.ByteOffset, n).CopyTo(dst);
                }

                d.SetSplit(stage + uniformBufferSlot.Split, uniformChunk, off, uniformBufferSlot.ByteSize);
                UniformArena.Release(uniformChunk);
            }
            else if (n > 0 && uniformBufferSlot.DataOffset < compact.Length)
            {
                src.Slice(uniformBufferSlot.ByteOffset, Math.Min(n, compact.Length - uniformBufferSlot.DataOffset)).CopyTo(compact.AsSpan(uniformBufferSlot.DataOffset));
            }
        }
        data = compact;
        offset = 0;
        length = compact.Length;
    }

    public bool Next()
    {
        if (EndsInsideHeader)
        {
            return false;
        }

        while (true)
        {
            while (_cur.AtEnd)
            {
                if (!GpuDumpCodec.ReadChunk(_input, ref _chunk, ref _scratch, out byte type, out int len))
                {
                    return false;
                }

                if (type == GpuDumpFormat.ChunkEnd)
                {
                    Summary = GpuDumpHeader.Parse(System.Text.Encoding.UTF8.GetString(_chunk, 0, len));
                    continue;
                }
                if (type != GpuDumpFormat.ChunkRecords)
                {
                    continue; // unknown chunk types from newer writers are skipped
                }

                _cur.Reset(_chunk, len);
            }
            var kind = (GpuDumpRecord)_cur.U8();
            Records++;
            Kind = kind;
            Command = null;
            switch (kind)
            {
                case GpuDumpRecord.Memory:
                    Address = _cur.U32();
                    _dataLength = _cur.VarInt();
                    _dataOffset = _cur.Skip(_dataLength);
                    return true;
                case GpuDumpRecord.BackendState:
                    _dataLength = _cur.VarInt();
                    _dataOffset = _cur.Skip(_dataLength);
                    return true;
                case GpuDumpRecord.ProgramInfo or GpuDumpRecord.VertexProgram or GpuDumpRecord.FragmentProgram:
                    _codec.ReadDefinition(kind, _cur);
                    continue;
                case GpuDumpRecord.Process:
                    _codec.ReadPid = _cur.VarInt();
                    continue;
                case GpuDumpRecord.Idle:
                    return true;
                default:
                    if (kind == GpuDumpRecord.Draw)
                    {
                        _draw.ReleaseUniforms();
                    }

                    Command = _codec.ReadCommand(kind, _cur, _draw);
                    if (kind == GpuDumpRecord.Draw)
                    {
                        MoveUniformsToArena(_draw);
                    }

                    if (kind == GpuDumpRecord.Present)
                    {
                        PresentInfo = GpuDumpCodec.ReadPresentInfo(_cur);
                    }

                    return true;
            }
        }
    }

    public void Dispose()
    {
        _draw.ReleaseUniforms();
        _input.Dispose();
    }

    /// <summary>Rewrites a dump with another Brotli quality (chunks are re-encoded, records are untouched).
    /// Returns (chunks, raw bytes, seconds spent compressing).</summary>
    public static (int Chunks, long RawBytes, double Seconds) Recompress(string input, string output, int quality)
    {
        using var inp = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        GpuDumpHeader header = GpuDumpCodec.ReadFileHeader(inp, out uint version);
        using var outp = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        GpuDumpCodec.WriteFileHeader(outp, header, version);
        byte[] buf = new byte[1 << 20];
        byte[]? scratch = null, scratch2 = null;
        int chunks = 0;
        long raw = 0, ticks = 0;
        while (GpuDumpCodec.ReadChunk(inp, ref buf, ref scratch, out byte type, out int len))
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            GpuDumpCodec.WriteChunk(outp, type, buf.AsSpan(0, len), quality, ref scratch2);
            ticks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            chunks++;
            raw += len;
        }
        return (chunks, raw, ticks / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    /// <summary>
    /// <see cref="Recompress(string, string, int)"/> on <paramref name="threads"/> threads below normal priority: a batch
    /// of chunks is read (any codec), compressed at once with Brotli at <paramref name="quality"/> and written in order,
    /// so the output is the same file the serial one writes. <paramref name="amendSummary"/> may add keys to the end
    /// summary. Returns (chunks, raw bytes, seconds of compression summed over the threads).
    /// </summary>
    public static (int Chunks, long RawBytes, double Seconds) Recompress(string input, string output, int quality, int threads, Action<GpuDumpHeader>? amendSummary = null)
    {
        threads = Math.Max(1, threads);
        using var inp = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        GpuDumpHeader header = GpuDumpCodec.ReadFileHeader(inp, out uint version);
        using var outp = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        GpuDumpCodec.WriteFileHeader(outp, header, version);
        byte[][] raw = new byte[threads][];
        int[] lengths = new int[threads];
        byte[] types = new byte[threads];
        byte[][] encoded = new byte[threads][];
        byte[]?[] scratch = new byte[]?[threads];
        long[] ticks = new long[threads];
        byte[]? readScratch = null;
        int chunks = 0;
        long rawBytes = 0;
        for (int i = 0; i < threads; i++)
        {
            raw[i] = new byte[1 << 20];
        }

        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < threads)
            {
                if (!GpuDumpCodec.ReadChunk(inp, ref raw[count], ref readScratch, out types[count], out lengths[count]))
                {
                    more = false;
                    break;
                }

                if (types[count] == GpuDumpFormat.ChunkEnd && amendSummary != null)
                {
                    var summary = GpuDumpHeader.Parse(System.Text.Encoding.UTF8.GetString(raw[count], 0, lengths[count]));
                    amendSummary(summary);
                    byte[] text = System.Text.Encoding.UTF8.GetBytes(summary.Text);
                    raw[count] = text;
                    lengths[count] = text.Length;
                }

                count++;
            }

            if (count == 1)
            {
                EncodeOne(0);
            }
            else if (count > 1)
            {
                var workers = new Thread[count - 1];
                for (int i = 1; i < count; i++)
                {
                    int index = i;
                    workers[i - 1] = new Thread(() => EncodeOne(index)) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "GPU dump recompress" };
                    workers[i - 1].Start();
                }

                ThreadPriority before = Thread.CurrentThread.Priority;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                try
                {
                    EncodeOne(0);
                }
                finally
                {
                    Thread.CurrentThread.Priority = before;
                }

                foreach (Thread worker in workers)
                {
                    worker.Join();
                }
            }

            for (int i = 0; i < count; i++)
            {
                if (encoded[i] == null)
                {
                    throw new InvalidDataException("GPU dump: a chunk could not be recompressed");
                }

                outp.Write(encoded[i]);
                encoded[i] = null!;
                chunks++;
                rawBytes += lengths[i];
            }
        }

        return (chunks, rawBytes, ticks.Sum() / (double)System.Diagnostics.Stopwatch.Frequency);

        void EncodeOne(int index)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            encoded[index] = GpuDumpCodec.EncodeChunk(types[index], raw[index].AsSpan(0, lengths[index]), quality, ref scratch[index]);
            ticks[index] += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
    }
}
