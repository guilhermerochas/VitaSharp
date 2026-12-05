using VitaSharp.Core.Kernel;
using VitaSharp.Core.Media;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// A movie the game serves through its own file callbacks {arg, open, close, readOffset, size}, the way libscemp4 3.74
/// reads it (decompiled, study only: sceMp4OpenFile near 0x81006750): OpenFile calls only the game's <c>open</c>, on the
/// caller's thread, then makes and starts the thread "avPlayer FileStreaming" (stack 0x4000) and returns; that thread
/// calls <c>size</c> (delaying 90 us until there is one) and then <c>readOffset</c> in sequential blocks of
/// <see cref="CallbackReadBlock"/>. Metal Gear Solid 2's readOffset retries the game's allocator until the thread that
/// called OpenFile frees memory: reading the movie on the caller's thread, before returning, never ended (a busy loop
/// right after "Start Game"). The bytes go to a temp file; the demuxer reads it while it grows
/// (<see cref="GrowingMovieStream"/>), waiting for the bytes it needs.
/// </summary>
public sealed partial class Mp4
{
    /// <summary>The library's streaming thread's name (libscemp4 3.74).</summary>
    internal const string StreamingThreadName = "avPlayer FileStreaming";

    /// <summary>The streaming thread's stack (libscemp4 3.74).</summary>
    const uint StreamingThreadStack = 0x4000;

    /// <summary>The delay between two size calls that gave no size yet (libscemp4 3.74).</summary>
    const uint SizeRetryDelayUs = 90;

    /// <summary>Size calls without a size before the stream gives up (about 1 s of guest time).</summary>
    const int SizeRetries = 11000;

    /// <summary>The delay before calling readOffset again when it returned 0 bytes, "nothing yet" (libscemp4 3.74).</summary>
    const uint EmptyReadRetryDelayUs = 100;

    /// <summary>
    /// Blocks the streaming thread keeps ahead of the demuxer: libscemp4 3.74 gives it a pool of 0x30000 bytes (three
    /// blocks of <see cref="CallbackReadBlock"/>); a block goes back to the pool once the demuxer read past it, and the
    /// thread waits for a free one. Metal Gear Solid 2's readOffset gets its buffers back only as the movie is
    /// consumed: reading megabytes ahead of the demuxer left its allocator without memory (a spin inside readOffset).
    /// </summary>
    internal const int BlocksAhead = 3;

    /// <summary>
    /// The spool of one movie read through the game's callbacks, the way libscemp4 3.74's reader serves its demuxer: the
    /// streaming thread reads sequential blocks from its next offset, at most <see cref="BlocksAhead"/> blocks past the
    /// block the demuxer reads; a demuxer read outside the queued blocks (the header parser jumping to a "moov" atom at
    /// the end of the file) moves the thread's next offset there (the library drops its queue and restarts the stream
    /// at that offset). Blocks stay in the spool file once read. Readers wait through <see cref="WaitFor"/>.
    /// </summary>
    internal sealed class MovieStream
    {
        readonly object _lock = new();
        readonly string _guestPath;
        /// <summary>The blocks queued for the demuxer (the library's pool); a seek drops them.</summary>
        readonly HashSet<long> _blocks = new();

        /// <summary>Every block delivered once (the movie is complete when all were).</summary>
        readonly HashSet<long> _delivered = new();
        long _written;
        long _total = -1;
        long _next;
        long _inFlight = -1;
        long _reader = -1;
        int _seeks;
        bool _drain;
        bool _ended;
        bool _cancelled;
        bool _exited;

        public MovieStream(string tempPath, string guestPath)
        {
            TempPath = tempPath;
            _guestPath = guestPath;
        }

        public string TempPath { get; }

        public GuestThread? Thread;

        public bool Cancelled
        {
            get
            {
                lock (_lock)
                {
                    return _cancelled;
                }
            }
        }

        /// <summary>True when every byte of the movie was read.</summary>
        public bool Complete
        {
            get
            {
                lock (_lock)
                {
                    return CompleteLocked();
                }
            }
        }

        public long Written
        {
            get
            {
                lock (_lock)
                {
                    return _written;
                }
            }
        }

        /// <summary>Times a demuxer read moved the streaming thread to another offset.</summary>
        public int Seeks
        {
            get
            {
                lock (_lock)
                {
                    return _seeks;
                }
            }
        }

        bool CompleteLocked() => _total >= 0 && _delivered.Count >= BlockCount(_total);

        static long BlockCount(long total) => (total + CallbackReadBlock - 1) / CallbackReadBlock;

        static long BlockStart(long offset) => offset - (offset % CallbackReadBlock);

        bool Has(long offset) => _blocks.Contains(offset / CallbackReadBlock);

        /// <summary>The first offset the streaming thread may not read yet: <see cref="BlocksAhead"/> blocks from the
        /// demuxer's block (no limit while draining).</summary>
        long WindowEnd() => _drain ? long.MaxValue : BlockStart(Math.Max(_reader, 0)) + (BlocksAhead * CallbackReadBlock);

        /// <summary>F8: "app0:movie/x.mp4: 0x30000/0x123457 bytes" (how it ended, where the demuxer reads).</summary>
        public string Progress()
        {
            lock (_lock)
            {
                string total = _total >= 0 ? $"0x{_total:X}" : "size not known yet";
                string state = _ended ? (CompleteLocked() ? ", all read" : ", ended early") : "";
                string reader = _reader >= 0 ? $", next block 0x{_next:X}, demuxer at 0x{_reader:X}, {_seeks} seeks" : "";
                return $"SceMp4 streaming {_guestPath}: 0x{_written:X}/{total} bytes{state}{reader}";
            }
        }

        public void SetTotal(long total)
        {
            lock (_lock)
            {
                _total = total;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>
        /// The streaming thread's next block: waits (a guest wait) while it is <see cref="BlocksAhead"/> blocks past the
        /// demuxer's block or past the end. False when the stream is cancelled or every block is read.
        /// </summary>
        public bool NextBlock(out long offset)
        {
            lock (_lock)
            {
                while (true)
                {
                    while (_next < _total && (Has(_next) || _drain && _delivered.Contains(_next / CallbackReadBlock)))
                    {
                        _next += CallbackReadBlock;
                    }

                    if (_cancelled || _drain && CompleteLocked())
                    {
                        offset = 0;
                        return false;
                    }

                    if (_drain && _next >= _total)
                    {
                        // draining: the blocks a seek skipped, from the start
                        _next = 0;
                        continue;
                    }

                    if (_next < _total && _next < WindowEnd())
                    {
                        offset = _next;
                        _inFlight = _next;
                        return true;
                    }

                    WaitOnceLocked();
                }
            }
        }

        /// <summary>The streaming thread wrote <paramref name="count"/> bytes of the block at <paramref name="offset"/>
        /// to the spool; a short block is the end of the movie.</summary>
        public void Delivered(long offset, long count)
        {
            lock (_lock)
            {
                _inFlight = -1;
                _blocks.Add(offset / CallbackReadBlock);
                _delivered.Add(offset / CallbackReadBlock);
                _written += count;
                if (count < CallbackReadBlock && offset + count < _total)
                {
                    _total = offset + count;
                }

                if (_next == offset)
                {
                    _next = offset + CallbackReadBlock;
                }

                Monitor.PulseAll(_lock);
            }
        }

        public void End()
        {
            lock (_lock)
            {
                _ended = true;
                _inFlight = -1;
                Monitor.PulseAll(_lock);
            }
        }

        public void Exited()
        {
            lock (_lock)
            {
                _ended = true;
                _exited = true;
                _inFlight = -1;
                Monitor.PulseAll(_lock);
            }
        }

        public void Cancel()
        {
            lock (_lock)
            {
                _cancelled = true;
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Waits (releasing the emulated core) until the streaming thread has ended.</summary>
        public void WaitExited()
        {
            lock (_lock)
            {
                if (_exited || Thread == null)
                {
                    return;
                }

                using (Scheduler.Block(_lock))
                {
                    while (!_exited)
                    {
                        Monitor.Wait(_lock);
                    }
                }
            }
        }

        /// <summary>The movie's size, waiting for the size call; -1 when the stream ended without one.</summary>
        public long Total()
        {
            lock (_lock)
            {
                if (_total < 0 && !_ended)
                {
                    WaitLocked(() => _total >= 0 || _ended, "the size of the movie");
                }

                return _total;
            }
        }

        /// <summary>
        /// The demuxer reads at <paramref name="position"/>: waits (a guest wait: the emulated core goes to the other
        /// threads) until the block holding it is in the spool, moving the streaming thread there when that block is
        /// neither being read nor the next one; returns the bytes readable there without waiting (0 at the end, or
        /// when the stream ended without that block).
        /// </summary>
        public long WaitFor(long position)
        {
            lock (_lock)
            {
                if (_total < 0 && !_ended)
                {
                    WaitLocked(() => _total >= 0 || _ended, "the size of the movie");
                }

                if (_total < 0 || position >= _total)
                {
                    return 0;
                }

                long block = BlockStart(position);
                _reader = position;

                // the blocks the demuxer read past go back to the pool
                _blocks.RemoveWhere(queued => queued < block / CallbackReadBlock);
                if (_inFlight < 0 && (_next < block || _next >= _total))
                {
                    // the stream stopped elsewhere (the end of a seek): it goes on after the demuxer's block
                    _next = block + CallbackReadBlock;
                }

                Monitor.PulseAll(_lock);
                if (!Has(block))
                {
                    if (_inFlight != block && _next != block)
                    {
                        // outside the queue: the library drops it and restarts the stream at this block, reading
                        // through the game's callbacks again
                        _blocks.Clear();
                        _next = block;
                        _seeks++;
                    }

                    WaitLocked(() => Has(block) || _ended, $"bytes at 0x{position:X}");
                    if (!Has(block))
                    {
                        return 0;
                    }
                }

                return Math.Min(block + CallbackReadBlock, _total) - position;
            }
        }

        /// <summary>Lets the streaming thread read every block without waiting for a reader, and waits until it did or
        /// the stream ended; true when complete (a backend that takes only paths, tests).</summary>
        public bool WaitComplete()
        {
            lock (_lock)
            {
                _drain = true;
                Monitor.PulseAll(_lock);
                if (!_ended && !CompleteLocked())
                {
                    WaitLocked(() => _ended || CompleteLocked(), "the whole movie");
                }

                return CompleteLocked();
            }
        }

        /// <summary>The streaming thread waits for the demuxer (lock held) once; the caller checks again.</summary>
        void WaitOnceLocked()
        {
            using (Scheduler.Blocked blocked = Scheduler.Block(_lock))
            {
                if (!blocked.LeftLock)
                {
                    Monitor.Wait(_lock);
                }
            }
        }

        /// <summary>Blocks the calling guest thread on the stream's lock (held), naming the wait in its F8 entry.</summary>
        void WaitLocked(Func<bool> done, string what)
        {
            GuestThread? self = GuestThread.Current;
            Func<string>? previous = self?.HostActivity;
            if (self != null)
            {
                self.HostActivity = () => $"SceMp4 waiting for {what} from '{StreamingThreadName}' ({Progress()})";
            }

            try
            {
                using (Scheduler.Block(_lock))
                {
                    while (!done())
                    {
                        Monitor.Wait(_lock);
                    }
                }
            }
            finally
            {
                if (self != null)
                {
                    self.HostActivity = previous;
                }
            }
        }
    }

    /// <summary>A read-only view of a spooled movie that grows: reads wait for the bytes they need, the length is the
    /// size the game's callback gave.</summary>
    internal sealed class GrowingMovieStream(MovieStream movie) : Stream
    {
        readonly FileStream _file = new(movie.TempPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => Math.Max(movie.Total(), 0);

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0)
            {
                return 0;
            }

            long available = movie.WaitFor(_position);
            if (available <= 0)
            {
                return 0;
            }

            _file.Position = _position;
            int count = _file.Read(buffer[..(int)Math.Min(buffer.Length, available)]);
            _position += count;
            return count;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _file.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// sceMp4OpenFile's part on the caller's thread: the game's <c>open</c>, then the streaming thread that reads the
    /// movie (<see cref="StreamMovie"/>). Null when the callbacks are incomplete or <c>open</c> failed.
    /// </summary>
    internal MovieStream? StartStreaming(uint cb, string path)
    {
        if (GuestThread.Current is not { } caller)
        {
            return null;
        }

        uint arg = GuestMemory.R32(cb);
        uint open = GuestMemory.R32(cb + 4);
        uint read = GuestMemory.R32(cb + 12);
        uint size = GuestMemory.R32(cb + 16);
        if (open == 0 || read == 0 || size == 0)
        {
            return null;
        }

        uint pathBuf = Emu.Memory.Alloc((uint)path.Length + 1, "mp4 path");
        GuestMemory.WriteCString(pathBuf, path);
        try
        {
            if ((int)caller.CallGuest(open, arg, pathBuf) < 0)
            {
                return null;
            }
        }
        finally
        {
            Emu.Memory.Free(pathBuf);
        }

        string tempPath = TempMovies.NewPath("mp4", Guid.NewGuid().ToString("N"));
        System.IO.File.Create(tempPath).Dispose();
        var movie = new MovieStream(tempPath, path);
        GuestThread thread = Emu.Kernel.CreateThread(StreamingThreadName, 0, caller.Priority, StreamingThreadStack, 0, 0);
        thread.HostActivity = movie.Progress;
        thread.HostBody = self => StreamMovie(self, movie, cb);
        movie.Thread = thread;
        thread.Start(0, 0);
        return movie;
    }

    /// <summary>The "avPlayer FileStreaming" thread: size, then readOffset in sequential blocks into the spool, then
    /// the game's <c>close</c>.</summary>
    void StreamMovie(GuestThread self, MovieStream movie, uint cb)
    {
        uint buffer = 0;
        try
        {
            uint arg = GuestMemory.R32(cb);
            uint close = GuestMemory.R32(cb + 8);
            uint read = GuestMemory.R32(cb + 12);
            uint size = GuestMemory.R32(cb + 16);
            long total = (int)self.CallGuest(size, arg);
            for (int retry = 0; total <= 0 && retry < SizeRetries && !movie.Cancelled; retry++)
            {
                Kernel.Wait.Sleep(SizeRetryDelayUs);
                total = (int)self.CallGuest(size, arg);
            }

            movie.SetTotal(Math.Max(total, 0));
            buffer = Emu.Memory.Alloc(CallbackReadBlock, "mp4 read");
            using (FileStream output = new(movie.TempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                while (movie.NextBlock(out long offset))
                {
                    uint count = (uint)Math.Min(CallbackReadBlock, total - offset);
                    // readOffset(arg, buffer, uint64 offset, size): 0 = nothing yet (the library calls it again after
                    // 100 us), < 0 = an error that ends the stream, a short count = the end of the file
                    int got = (int)self.CallGuest(read, arg, buffer, (uint)offset, (uint)(offset >> 32), count);
                    while (got == 0 && !movie.Cancelled)
                    {
                        Kernel.Wait.Sleep(EmptyReadRetryDelayUs);
                        got = (int)self.CallGuest(read, arg, buffer, (uint)offset, (uint)(offset >> 32), count);
                    }

                    if (got <= 0)
                    {
                        break;
                    }

                    int length = (int)Math.Min((uint)got, count);
                    output.Position = offset;
                    output.Write(GuestMemory.Span(buffer, length));
                    output.Flush();
                    movie.Delivered(offset, length);
                    if (length < count)
                    {
                        break;
                    }
                }
            }

            movie.End();
            if (close != 0)
            {
                self.CallGuest(close, arg);
            }
        }
        finally
        {
            if (buffer != 0)
            {
                Emu.Memory.Free(buffer);
            }

            movie.Exited();
        }
    }

    /// <summary>Tests: the spool of handle <paramref name="handle"/> while it is read through the game's callbacks.</summary>
    internal MovieStream? StreamingOf(int handle)
    {
        lock (_files)
        {
            return _files.GetValueOrDefault(handle)?.Streaming;
        }
    }

    /// <summary>Tests: reads the movie through the game's callbacks as sceMp4OpenFile does and waits for the whole
    /// spool; the temp file's path, or null.</summary>
    internal string? ReadThroughCallbacks(uint cb, string path)
    {
        if (StartStreaming(cb, path) is not { } movie)
        {
            return null;
        }

        movie.WaitComplete();
        movie.WaitExited();
        return movie.TempPath;
    }
}
