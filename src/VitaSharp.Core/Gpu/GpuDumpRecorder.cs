using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>What to record and where (see <see cref="GpuDumpRecorder.Start"/>).</summary>
public sealed class GpuDumpOptions
{
    public required string Path;
    /// <summary>Title, build, GPU and settings lines written into the file header.</summary>
    public GpuDumpHeader Header = new();
    /// <summary>Builds <see cref="Header"/> on the GPU worker when the recording starts (null: <see cref="Header"/> as
    /// given). A recording armed before the title runs (--gpu-dump-at) knows its title and renderer only then.</summary>
    public Func<GpuDumpHeader>? HeaderAtStart;
    /// <summary>Chooses <see cref="Path"/> when the recording starts (null: <see cref="Path"/> as given): a default file
    /// name carries the title id, known only once the title is loaded.</summary>
    public Func<string>? PathAtStart;
    /// <summary>The queue to record: the emulator's (<see cref="Emulator.Gpu"/>). Null: the first queue to present once
    /// armed, which another emulator in the same process could be.</summary>
    public GpuQueue? Queue;
    /// <summary>Start right after the present that makes the backend's present count reach this value (-1: the next present).</summary>
    public long StartAfterPresent = -1;
    /// <summary>Stop after this many frames (presents); 0 = until <see cref="GpuDumpRecorder.Stop"/>.</summary>
    public long MaxFrames;
    /// <summary>Safety limit on the uncompressed record bytes (stops at the next present once exceeded).</summary>
    public long MaxRawBytes = 8L << 30;
    /// <summary>Brotli quality of the chunks (0 = stored, 1-11).</summary>
    // Brotli quality of the chunks while recording (replay-gpu --recompress shrinks a dump later, as RenderDoc keeps a
    // fast codec while capturing and a strong one for saving). q5 compressed at ~30 MB/s and stalled the GPU worker.
    // GpuDumpCompressBenchmarks on AC III Liberation's records (32 MB chunk): q3 327 ms -> 10.2 MB, q2 136 ms -> 10.0
    // MB, q1 117 ms -> 11.9 MB; at ~16 MB of records per frame q3 took ~165 ms of CPU per recorded frame, q2 ~70.
    public int Quality = 2;
    /// <summary>Uncompressed record bytes per chunk (tests record with small chunks).</summary>
    internal int ChunkBytes { get; init; } = 32 << 20;
    /// <summary>Tests: runs on a compressor before each chunk (a compressor slower than the worker).</summary>
    internal Action? BeforeCompress { get; init; }
    /// <summary>Called once the file is complete (on the writer thread), also when recording failed.</summary>
    public Action<GpuDumpResult>? Finished;
    /// <summary>Called on the GPU worker when recording actually starts.</summary>
    public Action<GpuDumpRecorder>? Started;
    /// <summary>The written chunks reach the system at least this often while recording (0 = only at the end): a
    /// process that dies leaves a dump readable up to its last flushed chunk (the session capture's crash-safe files).
    /// Only when the file goes to the system changes; its bytes are the same.</summary>
    public int FlushIntervalMs;
}

public sealed class GpuDumpResult
{
    public string Path = "";
    public long Frames, Commands, Draws, MemoryRecords, MemoryBytes, RawBytes, FileBytes, ShadowBytes, TapBytes, ComparedBytes, PeakBufferedBytes;
    public (long Inline, long Refs, long Deltas, long RawBytes, long StoredBytes) Uniforms;
    public long FirstPresent, LastPresent;
    public double Seconds, WorkerMs, TapMs, WriterMs, WriterWaitMs;
    /// <summary>The periodic flushes of the file while recording (<see cref="GpuDumpOptions.FlushIntervalMs"/>) and
    /// their time on the writer thread.</summary>
    public long Flushes;
    public double FlushMs;
    public string? Error;

    public override string ToString() =>
        $"{Frames} frames (presents {FirstPresent + 1}-{LastPresent}) in {Seconds:F1} s: {FileBytes / 1048576.0:F1} MB on disk " +
        $"({RawBytes / 1048576.0:F1} MB raw, {MemoryBytes / 1048576.0:F1} MB of guest memory in {MemoryRecords} updates, {Draws} draws, {Commands} commands), " +
        $"{(Seconds > 0 ? FileBytes / 1048576.0 / Seconds : 0):F1} MB/s; recorder cost {WorkerMs / Math.Max(1, Frames):F2} ms/frame on the GPU worker ({TapMs / Math.Max(1, Frames):F2} in memory reads) " +
        $"(+{WriterWaitMs / Math.Max(1, Frames):F2} ms/frame waiting for the writer), " +
        $"{WriterMs / Math.Max(1, Frames):F2} ms/frame compressing (writer thread), {ShadowBytes / 1048576.0:F0} MB shadow memory, at most {PeakBufferedBytes / 1048576.0:F0} MB of chunks buffered; " +
        $"backend reads {TapBytes / 1048576.0 / Math.Max(1, Frames):F1} MB/frame, compared {ComparedBytes / 1048576.0 / Math.Max(1, Frames):F1} MB/frame; " +
        $"uniform blocks {Uniforms.Inline} inline, {Uniforms.Refs} repeated, {Uniforms.Deltas} deltas ({Uniforms.RawBytes / 1048576.0:F0} MB -> {Uniforms.StoredBytes / 1048576.0:F0} MB)";
}

/// <summary>
/// Records the GPU work as the worker executes it, into a GPU dump (<see cref="GpuDumpFormat"/>).
///
/// <para>Memory: every guest read the backend makes on the GPU worker goes through <see cref="GuestMemory.ReadSpan(uint, int)"/>,
/// which calls <see cref="Tap"/> while a recording runs. The recorder keeps a shadow copy of each guest page the backend
/// has read so far (the replay's memory, as of now): the first read of a page stores the whole page, later reads
/// compare the range with the shadow and store only the bytes that changed. Updates are written before the command
/// whose execution read them, so the replay applies them first. Pages the backend never reads cost nothing.</para>
///
/// <para>At the start every guest page is marked dirty (<see cref="DirtyPages"/>), so the renderer re-validates its
/// cached textures in the first frame and the dump gets their contents.</para>
///
/// <para>Off (no recorder): GpuQueue does one static read per command, ReadSpan one static flag check.</para>
/// </summary>
public sealed unsafe class GpuDumpRecorder
{
    private static volatile GpuDumpRecorder? s_current;
    /// <summary>The active (armed or recording) recorder, null when none.</summary>
    public static GpuDumpRecorder? Current => s_current;

    /// <summary>Set while a recording runs: <see cref="GuestMemory.ReadSpan(uint, int)"/> calls <see cref="Tap"/>.</summary>
    public static bool TapEnabled;
    private static int s_tapThread;

    private const int PageShift = 12, PageSize = 1 << PageShift;

    private readonly GpuDumpOptions _options;
    private readonly GpuDumpCodec _codec = new();
    /// <summary>A records buffer holds a whole chunk without growing (growing from 1 MB copied ~64 MB per chunk).</summary>
    internal static int BufferBytesFor(int chunkBytes) => chunkBytes + Math.Max(chunkBytes / 32, 1 << 12);
    private int BufferBytes => BufferBytesFor(_options.ChunkBytes);
    private DumpBuffer _main = new(1 << 12); // the chunk-sized buffer is taken when the recording starts
    private readonly DumpBuffer _cmd = new(1 << 12), _defs = new(1 << 12);
    private byte[]?[]? _shadow;
    private uint[]? _verified;
    private bool _cmdPending, _ranSinceIdle;
    private volatile bool _stopRequested, _stopNow;
    private int _state; // 0 armed, 1 recording, 2 finished

    /// <summary>A thread waits for the GPU worker to finish the recording (<see cref="StopNow"/>).</summary>
    internal bool Stopping => _stopNow && Volatile.Read(ref _state) == 1;

    /// <summary>The queue recorded: <see cref="GpuDumpOptions.Queue"/>, or the first to present after the recorder was
    /// armed. The recorder is one per process and every queue calls its hooks: the commands of another queue running at
    /// the same time (another emulator in the process, as the test suite runs them in parallel) are not this dump's, and
    /// written from their worker at the same time as this one's they can break its records (the likely cause of a CI
    /// run that read "unknown GPU dump record kind 0x00").</summary>
    private volatile GpuQueue? _queue;
    private readonly GpuDumpResult _result = new();
    private long _startTicks, _workerTicks, _waitTicks, _tapTicks;
    /// <summary>Chunks being compressed (in file order): up to <see cref="Compressors"/> at once on the thread pool,
    /// the writer thread writes them in order. At most <see cref="PendingChunks"/> wait; then the GPU worker waits.</summary>
    private readonly BlockingCollection<Task<byte[]>> _out = new(boundedCapacity: PendingChunks);
    internal static int Compressors { get; } = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
    /// <summary>Chunks handed over and not written yet before the GPU worker waits: one per compressor plus two, so
    /// the compressors always have the next chunk while the writer writes. It was 16 (~1 GB of 64 MB buffers): with
    /// a faster worker the queue filled and AC III Liberation's process grew from 2.1 to 3.4-4.0 GB while recording.</summary>
    internal static int PendingChunks { get; } = Compressors + 2;
    /// <summary>Records buffers the compressors give back for the worker's next chunks (more are dropped).</summary>
    internal const int MaxSpares = 2;
    private readonly SemaphoreSlim _compressSlots = new(Compressors);
    private long _compressTicks;
    private readonly ConcurrentBag<byte[]> _spare = new();
    /// <summary>The compressors' output buffers: one per compressor at most (each takes one while it runs).</summary>
    private readonly ConcurrentBag<byte[]> _compressScratch = new();
    private long _buffered, _peakBuffered;
    private volatile bool _waitingForWriter;

    /// <summary>
    /// The most the recorder holds besides the worker's own records buffer and the shadow memory: the chunks handed over
    /// and not written (<see cref="PendingChunks"/>, one more blocked in the hand-over and one being written; each a
    /// records buffer or its compressed chunk), the spare buffers and the compressors' output buffers. Whatever the
    /// compressors' speed: when they fall behind, the GPU worker waits for them (the dump stays complete, since a
    /// replay needs every record; the game runs slower while it records) instead of buffering more.
    /// </summary>
    internal static long MaxBufferedBytes(int chunkBytes)
    {
        long buffer = BufferBytesFor(chunkBytes);
        long compressed = System.IO.Compression.BrotliEncoder.GetMaxCompressedLength((int)buffer);
        return (PendingChunks + 2) * (buffer + 16) + MaxSpares * buffer + Compressors * Math.Max(compressed, 1 << 16);
    }

    /// <summary>Bytes the recorder holds now besides the worker's records buffer and the shadow memory (see
    /// <see cref="MaxBufferedBytes"/>), and the most it held during this recording.</summary>
    internal long BufferedBytes => Interlocked.Read(ref _buffered);
    internal long PeakBufferedBytes => Interlocked.Read(ref _peakBuffered);
    /// <summary>The GPU worker waits for the compressors and the writer (tests).</summary>
    internal bool WaitingForWriter => _waitingForWriter;

    private void Buffered(long delta)
    {
        long now = Interlocked.Add(ref _buffered, delta);
        long peak = Interlocked.Read(ref _peakBuffered);
        while (now > peak)
        {
            long seen = Interlocked.CompareExchange(ref _peakBuffered, now, peak);
            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }
    }
    private Thread? _writer;
    private FileStream? _file;
    private readonly TaskCompletionSource<GpuDumpResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private GpuDumpRecorder(GpuDumpOptions gpuDumpOptions) => _options = gpuDumpOptions;

    public GpuDumpOptions Options => _options;
    public bool Recording => Volatile.Read(ref _state) == 1;
    public long FramesRecorded => Interlocked.Read(ref _result.Frames);
    public Task<GpuDumpResult> Completion => _done.Task;

    /// <summary>Arms a recording (any thread). It starts on the GPU worker at the next present (or the one given in
    /// the options). Null when another recording is active.</summary>
    public static GpuDumpRecorder? Start(GpuDumpOptions options)
    {
        var r = new GpuDumpRecorder(options);
        return Interlocked.CompareExchange(ref s_current, r, null) == null ? r : null;
    }

    /// <summary>Stops at the next present (the dump ends on a frame boundary). Any thread.</summary>
    public void Stop() => _stopRequested = true;

    /// <summary>Stops at the next command or idle point of the GPU worker (emulator shutting down), and waits up to
    /// <paramref name="timeoutMs"/> for the file to be complete.</summary>
    public GpuDumpResult? StopNow(int timeoutMs = 5000)
    {
        _stopNow = true;
        if (Volatile.Read(ref _state) == 0)
        {
            // never started: nothing to write
            Interlocked.CompareExchange(ref s_current, null, this);
            Volatile.Write(ref _state, 2);
            _result.Error = "stopped before the first present";
            _done.TrySetResult(_result);
            return _result;
        }
        return _done.Task.Wait(timeoutMs) ? _done.Task.Result : null;
    }

    // =========================================================== GPU worker hooks (GpuQueue)

    internal void BeforeExecute(GpuQueue queue, GpuCommand cmd)
    {
        if (_state != 1 || queue != _queue)
        {
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        _cmd.Clear();
        _defs.Clear();
        try
        {
            _cmdPending = _codec.Write(cmd, _defs, _cmd);
        }
        catch (Exception e)
        {
            Fail(e);
            return;
        }
        if (_defs.Length > 0)
        {
            _main.Append(_defs);
        }

        _workerTicks += Stopwatch.GetTimestamp() - t0;
    }

    internal void AfterExecute(GpuQueue queue, GpuCommand cmd, IGpuBackend? backend)
    {
        if (_state == 0)
        {
            if (_stopNow || (_options.Queue != null && queue != _options.Queue))
            {
                return;
            }

            if (cmd is PresentCommand && (_options.StartAfterPresent < 0 || PresentCount(backend) >= _options.StartAfterPresent))
            {
                _queue = queue;
                Activate(backend);
            }

            return;
        }
        if (_state != 1 || queue != _queue)
        {
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        _ranSinceIdle = true;
        if (_cmdPending)
        {
            _cmdPending = false;
            if (cmd is PresentCommand)
            {
                // the present number is known only now (the backend counted this present)
                long present = PresentCount(backend);
                GpuDumpCodec.WritePresentInfo(_cmd, (Stopwatch.GetTimestamp() - _startTicks) * 1_000_000 / Stopwatch.Frequency,
                    Hle.Modules.Display.FramesPresented, present);
                _result.LastPresent = present;
            }
            _main.Append(_cmd);
            _result.Commands++;
            if (cmd is DrawCommand)
            {
                _result.Draws++;
            }
        }
        if (cmd is PresentCommand)
        {
            Interlocked.Increment(ref _result.Frames);
            bool limit = (_options.MaxFrames > 0 && _result.Frames >= _options.MaxFrames) || _result.RawBytes + _main.Length > _options.MaxRawBytes;
            Flush();
            if (_stopRequested || _stopNow || limit)
            {
                _workerTicks += Stopwatch.GetTimestamp() - t0;
                Finish();
                return;
            }
        }
        else if (_main.Length > _options.ChunkBytes)
        {
            Flush();
        }

        if (_stopNow)
        {
            _workerTicks += Stopwatch.GetTimestamp() - t0;
            Finish();
            return;
        }
        _workerTicks += Stopwatch.GetTimestamp() - t0;
    }

    /// <summary>The worker ran the backend's Idle (the queue was empty).</summary>
    internal void AfterIdle(GpuQueue queue)
    {
        if (_state != 1 || queue != _queue)
        {
            return;
        }

        if (_stopNow)
        {
            Finish();
            return;
        }
        if (!_ranSinceIdle)
        {
            return;
        }

        _ranSinceIdle = false;
        _main.U8((byte)GpuDumpRecord.Idle);
    }

    private static long PresentCount(IGpuBackend? backend) => backend?.PresentCount ?? -1;

    private void Activate(IGpuBackend? backend)
    {
        try
        {
            if (_options.PathAtStart is { } choosePath)
            {
                _options.Path = choosePath();
            }

            string? dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_options.Path));
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (_options.HeaderAtStart is { } buildHeader)
            {
                _options.Header = buildHeader();
            }

            _file = new FileStream(_options.Path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
            long first = PresentCount(backend);
            if (_options.StartAfterPresent >= 0 && first > _options.StartAfterPresent)
            {
                Log.Warn($"[gpudump] started late: after present #{first}, not #{_options.StartAfterPresent} (armed after that present)");
            }

            _result.Path = _options.Path;
            _result.FirstPresent = _result.LastPresent = first;
            _options.Header["first-present"] = first.ToString();
            _options.Header["first-guest-frame"] = Hle.Modules.Display.FramesPresented.ToString();
            _options.Header["started"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            GpuDumpCodec.WriteFileHeader(_file, _options.Header);
        }
        catch (Exception e)
        {
            Log.Warn($"[gpudump] cannot create {_options.Path}: {e.Message}");
            _result.Error = e.Message;
            Volatile.Write(ref _state, 2);
            Interlocked.CompareExchange(ref s_current, null, this);
            _done.TrySetResult(_result);
            _options.Finished?.Invoke(_result);
            return;
        }
        _main = new DumpBuffer(BufferBytes);
        try
        {
            if (backend?.ExportDumpState() is { } state)
            {
                _main.U8((byte)GpuDumpRecord.BackendState);
                _main.Var((uint)state.Length);
                _main.Bytes(state);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"[gpudump] backend state export failed: {e.Message}");
        }
        _shadow = new byte[]?[1 << (32 - PageShift)];
        _verified = new uint[1 << (32 - PageShift)];
        // every page counts as written once: the renderer re-validates (re-reads) its cached textures next frame
        if (DirtyPages.Enabled && GuestMemory.Base != null)
        {
            MarkMemoryWritten(backend?.GpuNewerRanges() ?? []);
        }

        _writer = new Thread(WriterLoop) { Name = "GPU dump writer", IsBackground = true };
        _writer.Start();
        _startTicks = Stopwatch.GetTimestamp();
        s_tapThread = Environment.CurrentManagedThreadId;
        Volatile.Write(ref _state, 1);
        TapEnabled = true;
        Log.Info($"[gpudump] recording to {_options.Path} from present #{_result.FirstPresent + 1}" + (_options.MaxFrames > 0 ? $" for {_options.MaxFrames} frames" : ""));
        try
        {
            _options.Started?.Invoke(this);
        }
        catch (Exception e)
        {
            Log.Warn($"[gpudump] start callback failed: {e.Message}");
        }
    }

    /// <summary>
    /// Marks every page as written, except the unwritten ones of <paramref name="gpuNewer"/>: marked, the renderer took
    /// them for surfaces the CPU rewrote and loaded their old memory over the picture (Killzone Mercenary's first
    /// recorded frames came out almost black). What the renderer already read there will not be read again, so those
    /// pages go into the dump here.
    /// </summary>
    private void MarkMemoryWritten(IReadOnlyList<(uint Address, uint Length)> gpuNewer)
    {
        byte* table = DirtyPages.Table;
        var kept = new SortedSet<uint>();
        foreach ((uint address, uint length) in gpuNewer)
        {
            // whole pages only: the first and last ones are shared with the memory around the range
            ulong first = ((ulong)address + PageSize - 1) >> PageShift;
            ulong end = ((ulong)address + length) >> PageShift;
            for (ulong page = first; page < end; page++)
            {
                if (table[page] == 0)
                {
                    kept.Add((uint)page);
                }
            }
        }

        // only around the kept pages, never over them: a guest store made while one was marked would not mark it, and
        // taking the mark back would lose that store
        var pages = new Span<byte>(table, (int)DirtyPages.TableBytes);
        int from = 0;
        foreach (uint page in kept)
        {
            pages[from..(int)page].Fill(1);
            from = (int)page + 1;
        }

        pages[from..].Fill(1);
        foreach (uint page in kept)
        {
            uint address = page << PageShift;
            if (GuestMemory.IsMapped(address))
            {
                OnRead(address, PageSize);
            }
        }
    }

    // =========================================================== memory tap

    /// <summary>A guest read through <see cref="GuestMemory.ReadSpan(uint, int)"/> while recording (any thread; only
    /// the GPU worker's reads are recorded).</summary>
    public static void Tap(uint addr, long length)
    {
        if (Environment.CurrentManagedThreadId != s_tapThread || length <= 0)
        {
            return;
        }

        if (s_current is { _state: 1 } r)
        {
            r.OnRead(addr, length);
        }
    }

    /// <summary>A read the backend made from a draw's <see cref="GeometrySnapshot"/> instead of guest memory: the replay's
    /// memory gets the copy's bytes there before the draw, and the pages are compared with guest memory again at the
    /// next read (they hold the copy now, not what the guest has written since).</summary>
    public static void TapCopy(uint addr, ReadOnlySpan<byte> data)
    {
        if (Environment.CurrentManagedThreadId != s_tapThread || data.IsEmpty)
        {
            return;
        }

        if (s_current is { _state: 1 } r)
        {
            r.OnCopyRead(addr, data);
        }
    }

    private void OnCopyRead(uint addr, ReadOnlySpan<byte> data)
    {
        OnRead(addr, data.Length); // pages read for the first time get their guest contents first
        byte[]?[] shadow = _shadow!;
        uint[] verified = _verified!;
        ulong end = (ulong)addr + (ulong)data.Length;
        for (ulong p = addr >> PageShift; p <= (end - 1) >> PageShift; p++)
        {
            uint pa = (uint)(p << PageShift);
            int from = (int)(Math.Max(addr, pa) - addr), to = (int)(Math.Min(end, (ulong)pa + PageSize) - addr);
            if (shadow[p] is { } s)
            {
                data[from..to].CopyTo(s.AsSpan((int)(addr + (uint)from - pa)));
            }

            verified[p] = 0;
        }
        EmitMemory(addr, data);
    }

    private void OnRead(uint addr, long length)
    {
        long t0 = Stopwatch.GetTimestamp();
        byte[]?[] shadow = _shadow!;
        uint[] verified = _verified!;
        // a page whose dirty byte was clear when it was last compared, and is still clear in the same sweep epoch,
        // has not been written since (producers mark after every store): no need to compare it again
        byte* dirty = DirtyPages.Enabled ? DirtyPages.Table : null;
        uint stamp = DirtyPages.Epoch + 1;
        ulong end = Math.Min((ulong)addr + (ulong)length, 1UL << 32);
        _result.TapBytes += (long)(end - addr);
        for (ulong p = addr >> PageShift; p <= (end - 1) >> PageShift; p++)
        {
            if (dirty != null && verified[p] == stamp && dirty[p] == 0)
            {
                continue;
            }

            byte before = dirty != null ? dirty[p] : (byte)1;
            uint pa = (uint)(p << PageShift);
            int a = (int)(Math.Max(addr, pa) - pa), b = (int)(Math.Min(end, (ulong)pa + PageSize) - pa);
            var guest = new ReadOnlySpan<byte>(GuestMemory.Base + pa, PageSize);
            byte[]? s = shadow[p];
            if (s == null)
            {
                // first read of this page: the whole page (the replay may read a little more than we saw)
                s = shadow[p] = new byte[PageSize];
                guest.CopyTo(s);
                _result.ShadowBytes += PageSize;
                EmitMemory(pa, s);
                verified[p] = before == 0 ? stamp : 0;
                continue;
            }
            // the whole page is compared (and so verified), not only the range read
            a = 0;
            b = PageSize;
            ReadOnlySpan<byte> g = guest[a..b];
            Span<byte> sh = s.AsSpan(a, b - a);
            _result.ComparedBytes += b - a;
            verified[p] = before == 0 ? stamp : 0;
            if (g.SequenceEqual(sh))
            {
                continue;
            }

            int first = g.CommonPrefixLength(sh);
            int last = LastMismatchEnd(g, sh);
            if (last <= first)
            {
                continue; // changed back while comparing
            }

            g[first..last].CopyTo(sh[first..]);
            EmitMemory(pa + (uint)(a + first), sh[first..last]);
        }
        long dt = Stopwatch.GetTimestamp() - t0;
        _workerTicks += dt;
        _tapTicks += dt;
    }

    private static int LastMismatchEnd(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y)
    {
        int n = x.Length;
        while (n >= 64 && x.Slice(n - 64, 64).SequenceEqual(y.Slice(n - 64, 64)))
        {
            n -= 64;
        }

        while (n > 0 && x[n - 1] == y[n - 1])
        {
            n--;
        }

        return n;
    }

    private void EmitMemory(uint addr, ReadOnlySpan<byte> data)
    {
        _main.U8((byte)GpuDumpRecord.Memory);
        _main.U32(addr);
        _main.Var((uint)data.Length);
        _main.Bytes(data);
        _result.MemoryRecords++;
        _result.MemoryBytes += data.Length;
    }

    // =========================================================== output

    private void Flush(bool last = false)
    {
        if (_main.Length == 0)
        {
            return;
        }

        _result.RawBytes += _main.Length;
        byte[] data = _main.Buffer;
        int len = _main.Length;
        Buffered(data.Length); // leaves the worker: buffered until its compressor gives it back or drops it
        // hand the buffer over to the writer and continue in a spare one (the compressors give buffers back)
        if (last)
        {
            _main = new DumpBuffer(1 << 12);
        }
        else if (_spare.TryTake(out byte[]? spare))
        {
            Buffered(-spare.Length);
            _main = new DumpBuffer(spare);
        }
        else
        {
            _main = new DumpBuffer(BufferBytes);
        }

        long w0 = Stopwatch.GetTimestamp();
        Task<byte[]> chunk = Compress(GpuDumpFormat.ChunkRecords, data, len, recycle: true);
        if (!_out.TryAdd(chunk))
        {
            // the compressors and the writer are PendingChunks chunks behind: the GPU worker waits for them
            _waitingForWriter = true;
            _out.Add(chunk);
            _waitingForWriter = false;
        }

        long waited = Stopwatch.GetTimestamp() - w0;
        _waitTicks += waited;
        // a cost of the capture, not of the game: the [hitch] line names it apart (dumpWait)
        FrameLedger.Add(FrameLedger.Cat.DumpWait, waited);
        _workerTicks -= waited; // reported separately
    }

    private void Finish()
    {
        if (_state != 1)
        {
            return;
        }

        TapEnabled = false;
        Volatile.Write(ref _state, 2);
        if (_cmdPending)
        {
            _main.Append(_cmd);
            _cmdPending = false;
        }
        Flush(last: true);
        _result.Seconds = (Stopwatch.GetTimestamp() - _startTicks) / (double)Stopwatch.Frequency;
        _result.WorkerMs = _workerTicks * 1000.0 / Stopwatch.Frequency;
        _result.TapMs = _tapTicks * 1000.0 / Stopwatch.Frequency;
        _result.Uniforms = _codec.UniformStats;
        _result.WriterWaitMs = _waitTicks * 1000.0 / Stopwatch.Frequency;
        var summary = new GpuDumpHeader();
        summary["frames"] = _result.Frames.ToString();
        summary["first-present"] = _result.FirstPresent.ToString();
        summary["last-present"] = _result.LastPresent.ToString();
        summary["commands"] = _result.Commands.ToString();
        summary["draws"] = _result.Draws.ToString();
        summary["memory-records"] = _result.MemoryRecords.ToString();
        summary["memory-bytes"] = _result.MemoryBytes.ToString();
        summary["raw-bytes"] = _result.RawBytes.ToString();
        summary["seconds"] = _result.Seconds.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
        summary["recorder-worker-ms"] = _result.WorkerMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        // the worker's waits for the compressors are not in the worker's time above
        summary["recorder-wait-ms"] = _result.WriterWaitMs.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        byte[] text = System.Text.Encoding.UTF8.GetBytes(summary.Text);
        _out.Add(Compress(GpuDumpFormat.ChunkEnd, text, text.Length, recycle: false));
        _out.CompleteAdding();
        _shadow = null;
        _verified = null;
        Interlocked.CompareExchange(ref s_current, null, this);
    }

    private void Fail(Exception exception)
    {
        Log.Warn($"[gpudump] recording failed: {exception}");
        _result.Error ??= exception.Message;
        _stopNow = true;
    }

    private Task<byte[]> Compress(byte type, byte[] data, int len, bool recycle) => Task.Run(() =>
    {
        _compressSlots.Wait(); // at most Compressors chunks at once (a blocked pool thread is fine: PendingChunks + 2 at most)
        try
        {
            _options.BeforeCompress?.Invoke();
            long t0 = Stopwatch.GetTimestamp();
            byte[]? scratch = _compressScratch.TryTake(out byte[]? kept) ? kept : null;
            long scratchBefore = scratch?.Length ?? 0;
            byte[] chunk = GpuDumpCodec.EncodeChunk(type, data.AsSpan(0, len), _options.Quality, ref scratch);
            Buffered(scratch.Length - scratchBefore + chunk.Length);
            _compressScratch.Add(scratch);
            Interlocked.Add(ref _compressTicks, Stopwatch.GetTimestamp() - t0);
            if (recycle && data.Length == BufferBytes && _spare.Count < MaxSpares)
            {
                _spare.Add(data); // stays buffered, as a spare
            }
            else if (recycle)
            {
                Buffered(-data.Length);
            }

            return chunk;
        }
        finally
        {
            _compressSlots.Release();
        }
    });

    /// <summary>The file's buffer goes to the system (writer thread); returns the timestamp after it.</summary>
    private long PeriodicFlush()
    {
        long t0 = Stopwatch.GetTimestamp();
        _file!.Flush();
        long t1 = Stopwatch.GetTimestamp();
        _result.Flushes++;
        _result.FlushMs += (t1 - t0) * 1000.0 / Stopwatch.Frequency;
        return t1;
    }

    private void WriterLoop()
    {
        try
        {
            int interval = _options.FlushIntervalMs > 0 ? _options.FlushIntervalMs : Timeout.Infinite;
            long intervalTicks = _options.FlushIntervalMs * Stopwatch.Frequency / 1000;
            long lastFlush = Stopwatch.GetTimestamp();
            bool unflushed = false;
            while (true)
            {
                if (!_out.TryTake(out Task<byte[]>? chunk, interval))
                {
                    if (_out.IsCompleted)
                    {
                        break;
                    }

                    // no chunk for a whole interval (a game that stopped presenting): what was written goes out now
                    if (unflushed)
                    {
                        lastFlush = PeriodicFlush();
                        unflushed = false;
                    }

                    continue;
                }

                byte[] bytes = chunk.GetAwaiter().GetResult();
                _file!.Write(bytes);
                Buffered(-bytes.Length);
                unflushed = true;
                if (interval != Timeout.Infinite && Stopwatch.GetTimestamp() - lastFlush >= intervalTicks)
                {
                    lastFlush = PeriodicFlush();
                    unflushed = false;
                }
            }

            _file!.Flush();
        }
        catch (Exception e)
        {
            Log.Warn($"[gpudump] writing {_options.Path} failed: {e.Message}");
            _result.Error ??= e.Message;
            _stopNow = true;
            foreach (Task<byte[]> _ in _out.GetConsumingEnumerable())
            {
            } // unblock the worker
        }
        finally
        {
            _result.FileBytes = _file?.Length ?? 0;
            _file?.Dispose();
        }
        _result.WriterMs = Interlocked.Read(ref _compressTicks) * 1000.0 / Stopwatch.Frequency;
        _result.PeakBufferedBytes = PeakBufferedBytes;
        // the buffers go with the recording (the recorder stays referenced by its callers)
        _spare.Clear();
        _compressScratch.Clear();
        Log.Info($"[gpudump] {(_result.Error != null ? "FAILED (" + _result.Error + "): " : "saved")} {_options.Path}: {_result}");
        _done.TrySetResult(_result);
        try
        {
            _options.Finished?.Invoke(_result);
        }
        catch (Exception e)
        {
            Log.Warn($"[gpudump] finished callback failed: {e.Message}");
        }
    }
}
