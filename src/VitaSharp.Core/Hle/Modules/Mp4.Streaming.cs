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

    /// <summary>The spool of one movie read through the game's callbacks: bytes written so far, the size once known,
    /// the end (all read, a failed read, or a close). Readers wait for bytes through <see cref="WaitFor"/>.</summary>
    internal sealed class MovieStream
    {
        readonly object _lock = new();
        readonly string _guestPath;
        long _written;
        long _total = -1;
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
                    return _ended && _total >= 0 && _written >= _total;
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

        /// <summary>F8: "app0:movie/x.mp4 0x30000/0x123457 bytes" (and how it ended).</summary>
        public string Progress()
        {
            lock (_lock)
            {
                string total = _total >= 0 ? $"0x{_total:X}" : "size not known yet";
                string state = _ended ? (_total >= 0 && _written >= _total ? ", all read" : ", ended early") : "";
                return $"SceMp4 streaming {_guestPath}: 0x{_written:X}/{total} bytes{state}";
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

        public void Wrote(long count)
        {
            lock (_lock)
            {
                _written += count;
                Monitor.PulseAll(_lock);
            }
        }

        public void End()
        {
            lock (_lock)
            {
                _ended = true;
                Monitor.PulseAll(_lock);
            }
        }

        public void Exited()
        {
            lock (_lock)
            {
                _ended = true;
                _exited = true;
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

                using (Scheduler.Block())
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

        /// <summary>Waits (a guest wait: the emulated core goes to the other threads) until the bytes up to
        /// <paramref name="end"/> are written or the stream ended; returns the bytes written.</summary>
        public long WaitFor(long end)
        {
            lock (_lock)
            {
                if (_written < end && !_ended)
                {
                    WaitLocked(() => _written >= end || _ended, $"bytes up to 0x{end:X}");
                }

                return _written;
            }
        }

        /// <summary>Waits until every byte is read or the stream ended; true when complete.</summary>
        public bool WaitComplete()
        {
            lock (_lock)
            {
                if (!_ended)
                {
                    WaitLocked(() => _ended, "the whole movie");
                }

                return _total >= 0 && _written >= _total;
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
                using (Scheduler.Block())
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

            long available = movie.WaitFor(_position + 1) - _position;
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
                for (long offset = 0; offset < total && !movie.Cancelled; offset += CallbackReadBlock)
                {
                    uint count = (uint)Math.Min(CallbackReadBlock, total - offset);
                    // readOffset(arg, buffer, uint64 offset, size)
                    if ((int)self.CallGuest(read, arg, buffer, (uint)offset, (uint)(offset >> 32), count) < 0)
                    {
                        break;
                    }

                    output.Write(GuestMemory.Span(buffer, (int)count));
                    output.Flush();
                    movie.Wrote(count);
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
