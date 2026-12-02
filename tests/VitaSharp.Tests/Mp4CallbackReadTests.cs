using VitaSharp.Core;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// sceMp4OpenFile with the game's own file callbacks {arg, open, close, readOffset, size} (Mp4.ReadThroughCallbacks):
/// the movie is read the way libscemp4 3.74 reads it, sequentially in blocks of at most 0x10000 bytes. The guest reader
/// here is a host model of Metal Gear Solid 3's movie reader (seen in its code at 0x81685A44): a 512 KB ring kept filled
/// up to 256 KB past the last offset read, refilled only while some bytes past that offset are buffered; a read that
/// finds none would loop forever in the game (the black screen after skipping a cutscene with X), so the model returns
/// an error there instead and the test reports it. No game data: the file is a byte pattern.
/// </summary>
[Collection("guest")]
public sealed class Mp4CallbackReadTests(GuestMemoryFixture fixture)
{
    private const uint RingSize = 0x80000;
    private const uint Lookahead = 0x40000;
    private const uint FillChunk = 0x8000;

    private static byte Pattern(long offset) => (byte)((offset * 7) + 3);

    /// <summary>The game's ring-buffer reader: what it buffered and every read the library made.</summary>
    private sealed class RingReader(uint total)
    {
        public readonly uint Total = total;
        public long Received;
        public long Window;
        public readonly List<(long Offset, uint Size)> Reads = [];
        public readonly List<string> Violations = [];

        public void Open()
        {
            // the reader starts streaming at open: the first 256 KB are buffered before the first read
            Received = Math.Min(Lookahead, Total);
        }

        public int Read(uint buffer, long offset, uint size)
        {
            Reads.Add((offset, size));
            long available = Received - Window;
            if (available < Lookahead && Received < Total)
            {
                if (available == 0)
                {
                    Violations.Add($"read at 0x{offset:X} found nothing buffered past 0x{Window:X}: the game's refill loop never ends");
                    return -1;
                }

                while (Received - Window < Lookahead && Received < Total)
                {
                    Received = Math.Min(Received + FillChunk, Total);
                }
            }

            if (offset + size > Received || offset < Received - RingSize)
            {
                Violations.Add($"read 0x{offset:X}+0x{size:X} outside the buffered bytes 0x{Math.Max(0, Received - RingSize):X}..0x{Received:X}");
            }

            for (uint i = 0; i < size; i++)
            {
                GuestMemory.Write(buffer + i, Pattern(offset + i));
            }

            Window = Math.Max(Window, offset);
            return (int)size;
        }
    }

    private sealed class Harness : IDisposable
    {
        public readonly Emulator Emu;
        private readonly string _root;
        private uint _next;

        public Harness(GuestMemoryFixture fixture)
        {
            _root = Path.Combine(Path.GetTempPath(), "vitasharp-mp4cb-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            Emu = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
            _next = Emu.Memory.Alloc(0x1000, "mp4 callback test stubs");
        }

        public uint Host(string name, Action<HleContext> body)
        {
            uint address = _next;
            _next += 16;
            Linker.WriteHleStub(address, Emu.Hle.RegisterHostFunction(name, body), 0);
            Emu.Code.Invalidate(address, 16);
            return address;
        }

        public uint HleStub(uint nid, string library)
        {
            uint address = _next;
            _next += 16;
            Linker.WriteHleStub(address, Emu.Hle.GetHleFunctionIndex(nid, 0, library), nid);
            Emu.Code.Invalidate(address, 16);
            return address;
        }

        /// <summary>The callbacks struct of <paramref name="reader"/>: {arg, open, close, readOffset, size}.</summary>
        public uint Callbacks(RingReader reader, Action<GuestThread>? inRead = null)
        {
            uint open = Host("mp4cbtest:open", c =>
            {
                reader.Open();
                c.Return(0);
            });
            uint close = Host("mp4cbtest:close", c => c.Return(0));
            uint read = Host("mp4cbtest:read", c =>
            {
                inRead?.Invoke(c.Thread);
                // readOffset(arg, buffer, uint64 offset in r2:r3, size on the stack)
                long offset = (long)HleContext.ArgU64(c, 2);
                c.Return(reader.Read(c.Gpr(1), offset, c.Gpr(4)));
            });
            uint size = Host("mp4cbtest:size", c => c.Return(reader.Total));
            uint callbacks = Emu.Memory.Alloc(20, "mp4 callbacks");
            GuestMemory.W32(callbacks, 0x1234);
            GuestMemory.W32(callbacks + 4, open);
            GuestMemory.W32(callbacks + 8, close);
            GuestMemory.W32(callbacks + 12, read);
            GuestMemory.W32(callbacks + 16, size);
            return callbacks;
        }

        public void Run(Action<GuestThread> body)
        {
            Exception? failure = null;
            GuestThread thread = Emu.Kernel.CreateThread("mp4cb-test", 0, 0x10000100, 0x10000, 0, 0x70000);
            thread.HostBody = t =>
            {
                try
                {
                    body(t);
                }
                catch (Exception e)
                {
                    failure = e;
                }
            };
            thread.Start(0, 0);
            Assert.True(thread.WaitForExit(60_000), "test thread did not finish");
            Emu.Kernel.DeleteThread(thread);
            if (failure != null)
            {
                throw new Xunit.Sdk.XunitException(failure.ToString());
            }
        }

        public void Dispose()
        {
            Emu.Dispose();
            try
            {
                Directory.Delete(_root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    private static string? Spool(Harness harness, RingReader reader)
    {
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        uint callbacks = harness.Callbacks(reader);
        string? path = null;
        harness.Run(_ => path = mp4.ReadThroughCallbacks(callbacks, "app0:movie/test.mp4"));
        return path;
    }

    /// <summary>The reported pattern: a movie larger than the ring, read through a reader that serves only what it
    /// buffered. With 256 KB reads the second read ran past the buffered bytes and the third found none (a hang).</summary>
    [Theory]
    [InlineData(0x123457u)] // larger than the ring, not a multiple of the block
    [InlineData(0x80000u)] // exactly the ring
    [InlineData(0x10001u)] // one byte past one block
    [InlineData(0x9000u)] // smaller than one block
    public void ARingBufferReaderGetsEveryByteWithoutAStall(uint total)
    {
        using var harness = new Harness(fixture);
        var reader = new RingReader(total);
        string? path = Spool(harness, reader);
        try
        {
            Assert.Empty(reader.Violations);
            Assert.NotNull(path);
            byte[] spooled = File.ReadAllBytes(path!);
            Assert.Equal((int)total, spooled.Length);
            for (int i = 0; i < spooled.Length; i++)
            {
                if (spooled[i] != Pattern(i))
                {
                    Assert.Fail($"byte 0x{i:X} of the spooled movie is 0x{spooled[i]:X2}, expected 0x{Pattern(i):X2}");
                }
            }
        }
        finally
        {
            if (path != null)
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>The library's read pattern itself: sequential, contiguous, blocks of at most 0x10000 bytes, the last
    /// one partial.</summary>
    [Fact]
    public void ReadsAreSequentialBlocksOfTheLibrarySize()
    {
        using var harness = new Harness(fixture);
        const uint Total = 0x2345F;
        var reader = new RingReader(Total);
        string? path = Spool(harness, reader);
        try
        {
            Assert.Equal(Mp4.CallbackReadBlock, 0x10000u);
            long expected = 0;
            foreach ((long offset, uint size) in reader.Reads)
            {
                Assert.Equal(expected, offset);
                Assert.True(size is > 0 and <= Mp4.CallbackReadBlock, $"read of 0x{size:X} bytes");
                expected += size;
            }

            Assert.Equal(Total, (uint)expected);
        }
        finally
        {
            if (path != null)
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>A failing read (negative) ends the copy at once: no read after it.</summary>
    [Fact]
    public void AFailingReadEndsTheCopy()
    {
        using var harness = new Harness(fixture);
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        int reads = 0;
        uint open = harness.Host("mp4cbtest:open", c => c.Return(0));
        uint read = harness.Host("mp4cbtest:read", c =>
        {
            reads++;
            c.Return(reads == 2 ? -1 : (int)c.Gpr(4));
        });
        uint size = harness.Host("mp4cbtest:size", c => c.Return(0x50000u));
        uint callbacks = harness.Emu.Memory.Alloc(20, "mp4 callbacks");
        GuestMemory.W32(callbacks + 4, open);
        GuestMemory.W32(callbacks + 12, read);
        GuestMemory.W32(callbacks + 16, size);
        string? path = null;
        harness.Run(_ => path = mp4.ReadThroughCallbacks(callbacks, "app0:movie/test.mp4"));
        try
        {
            Assert.Equal(2, reads);
        }
        finally
        {
            if (path != null)
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>F8: the streaming thread inside the game's readOffset names the call it is in and the movie's progress
    /// (bytes read of the size), and the thread that opened the movie is no longer inside a callback.</summary>
    [Fact]
    public void TheStreamingThreadNamesTheCallbackAndTheBytesRead()
    {
        using var harness = new Harness(fixture);
        var reader = new RingReader(0x29000);
        string? described = null;
        uint callbacks = harness.Callbacks(reader, thread =>
        {
            if (described == null && reader.Reads.Count == 1)
            {
                described = thread.Describe();
            }
        });
        uint readAddress = GuestMemory.R32(callbacks + 12);
        uint openFile = harness.HleStub(0x05474AF0, "SceMp4");
        uint closeFile = harness.HleStub(CloseFileNid, "SceMp4");
        uint path = harness.Emu.Memory.Alloc(32, "mp4 path");
        GuestMemory.WriteCString(path, "app0:movie/none.mp4");
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        harness.Run(thread =>
        {
            int handle = (int)thread.CallGuest(openFile, path, callbacks, 0, 0, 0, 0, 0);
            Assert.True(handle > 0);
            Assert.True(mp4.StreamingOf(handle)!.WaitComplete());
            thread.CallGuest(closeFile, (uint)handle);
        });
        Assert.NotNull(described);
        Assert.StartsWith($"'{Mp4.StreamingThreadName}'", described);
        Assert.Contains($"host code (lr 0x", described);
        Assert.Contains($"-> 0x{readAddress:X8}", described);
        Assert.Contains("activity=[SceMp4 streaming app0:movie/none.mp4: 0x10000/0x29000 bytes", described);
    }

    /// <summary>F8/log: the movie's open and close are lines of their own, so a capture shows whether the game closed a
    /// movie when the player skipped it (MGS3's opening, skipped with START) and where the stream was at that moment.
    /// Without them only the names of the streaming threads appeared.</summary>
    [Fact]
    public void OpenAndCloseOfAMovieAreLogged()
    {
        using var harness = new Harness(fixture);
        var reader = new RingReader(0x29000);
        uint callbacks = harness.Callbacks(reader, _ => { });
        uint openFile = harness.HleStub(0x05474AF0, "SceMp4");
        uint closeFile = harness.HleStub(CloseFileNid, "SceMp4");
        uint path = harness.Emu.Memory.Alloc(32, "mp4 path");
        GuestMemory.WriteCString(path, "app0:movie/skip.mp4");
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        int handle = 0;
        List<string> lines = LogCapture.Lines(VitaSharp.Core.Util.LogLevel.Info, () =>
        {
            harness.Run(thread =>
            {
                handle = (int)thread.CallGuest(openFile, path, callbacks, 0, 0, 0, 0, 0);
                Assert.True(handle > 0);
                Assert.True(mp4.StreamingOf(handle)!.WaitComplete());
                thread.CallGuest(closeFile, (uint)handle);
            });
        });
        Assert.Contains(lines, line => line.Contains($"[mp4] open handle {handle}: app0:movie/skip.mp4 (read through the game's callbacks)"));
        string close = Assert.Single(lines, line => line.Contains($"[mp4] close handle {handle}:"));
        Assert.Contains("app0:movie/skip.mp4, before the end of stream", close);
        Assert.Contains("0x29000/0x29000 bytes, all read", close);
        Assert.Contains("streaming thread stopped", close);
    }

    /// <summary>sceMp4CloseFile.</summary>
    private const uint CloseFileNid = 0x920623C8;

    /// <summary>
    /// Metal Gear Solid 2's pattern: its readOffset retries the game's allocator until the thread that called
    /// sceMp4OpenFile runs again and frees memory. libscemp4 calls only `open` on the caller's thread and reads on its
    /// "avPlayer FileStreaming" thread, so OpenFile returns, the caller frees, and the reads go on. Reading on the
    /// caller's thread, inside OpenFile, never ended (the model reports it instead of looping).
    /// </summary>
    [Fact]
    public void OpenFileReturnsBeforeTheReadsAndTheReadsWaitForTheCaller()
    {
        using var harness = new Harness(fixture);
        const uint Total = 0x2345F;
        var reader = new RingReader(Total);
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        GuestThread? caller = null;
        bool callerFreed = false;
        string? openThread = null;
        var readThreads = new HashSet<string>();
        var violations = new List<string>();
        uint open = harness.Host("mp4cbtest:open", c =>
        {
            openThread = c.Thread.Name;
            reader.Open();
            c.Return(0);
        });
        uint read = harness.Host("mp4cbtest:read", c =>
        {
            lock (readThreads)
            {
                readThreads.Add(c.Thread.Name);
            }

            // the game's allocator: memory comes only once the caller of OpenFile has run again
            while (!Volatile.Read(ref callerFreed))
            {
                if (ReferenceEquals(c.Thread, caller))
                {
                    violations.Add("readOffset ran on the caller's thread inside sceMp4OpenFile: its allocator never gets memory");
                    c.Return(-1);
                    return;
                }

                VitaSharp.Core.Kernel.Wait.Sleep(100);
            }

            c.Return(reader.Read(c.Gpr(1), (long)HleContext.ArgU64(c, 2), c.Gpr(4)));
        });
        uint size = harness.Host("mp4cbtest:size", c => c.Return(reader.Total));
        uint callbacks = harness.Emu.Memory.Alloc(20, "mp4 callbacks");
        GuestMemory.W32(callbacks + 4, open);
        GuestMemory.W32(callbacks + 12, read);
        GuestMemory.W32(callbacks + 16, size);
        uint openFile = harness.HleStub(0x05474AF0, "SceMp4");
        uint closeFile = harness.HleStub(CloseFileNid, "SceMp4");
        uint path = harness.Emu.Memory.Alloc(32, "mp4 path");
        GuestMemory.WriteCString(path, "app0:movie/test.mp4");
        harness.Run(thread =>
        {
            caller = thread;
            int handle = (int)thread.CallGuest(openFile, path, callbacks, 0, 0, 0, 0, 0);
            Assert.True(handle > 0, $"sceMp4OpenFile = 0x{handle:X8}");
            Volatile.Write(ref callerFreed, true);
            Mp4.MovieStream movie = mp4.StreamingOf(handle)!;
            Assert.True(movie.WaitComplete(), movie.Progress());
            byte[] spooled = File.ReadAllBytes(movie.TempPath);
            Assert.Equal((int)Total, spooled.Length);
            for (int i = 0; i < spooled.Length; i++)
            {
                if (spooled[i] != Pattern(i))
                {
                    Assert.Fail($"byte 0x{i:X} of the spooled movie is 0x{spooled[i]:X2}, expected 0x{Pattern(i):X2}");
                }
            }

            thread.CallGuest(closeFile, (uint)handle);
            Assert.False(File.Exists(movie.TempPath));
        });
        Assert.Empty(violations);
        Assert.Empty(reader.Violations);
        Assert.Equal("mp4cb-test", openThread);
        Assert.Equal([Mp4.StreamingThreadName], readThreads);
    }

    /// <summary>
    /// The callbacks of a reader that gets its buffers back only as the demuxer consumes the movie (Metal Gear Solid 2's
    /// readOffset retries its allocator until then): a read more than <paramref name="limit"/> bytes past the demuxer's
    /// position would spin forever in the game, so the model records it and fails the read.
    /// </summary>
    private static uint ConsumerBoundCallbacks(Harness harness, uint total, Func<long> demuxerAt, long limit, List<string> violations, List<long> reads, int emptyFirst = 0)
    {
        var emptyLeft = new Dictionary<long, int>();
        uint open = harness.Host("mp4cbtest:open", c => c.Return(0));
        uint read = harness.Host("mp4cbtest:read", c =>
        {
            uint buffer = c.Gpr(1);
            long offset = (long)HleContext.ArgU64(c, 2);
            uint size = c.Gpr(4);
            lock (reads)
            {
                reads.Add(offset);
            }

            if (offset >= demuxerAt() + limit)
            {
                lock (violations)
                {
                    violations.Add($"read at 0x{offset:X} is 0x{offset - demuxerAt():X} bytes past the demuxer: the game's allocator never gets memory");
                }

                c.Return(-1);
                return;
            }

            // "nothing yet": readOffset returns 0 bytes the first times for a block
            int left = emptyLeft.GetValueOrDefault(offset, emptyFirst);
            if (left > 0)
            {
                emptyLeft[offset] = left - 1;
                c.Return(0);
                return;
            }

            for (uint i = 0; i < size; i++)
            {
                GuestMemory.Write(buffer + i, Pattern(offset + i));
            }

            c.Return(size);
        });
        uint sizeCallback = harness.Host("mp4cbtest:size", c => c.Return(total));
        uint callbacks = harness.Emu.Memory.Alloc(20, "mp4 callbacks");
        GuestMemory.W32(callbacks + 4, open);
        GuestMemory.W32(callbacks + 12, read);
        GuestMemory.W32(callbacks + 16, sizeCallback);
        return callbacks;
    }

    private static void AssertPattern(ReadOnlySpan<byte> bytes, long offset)
    {
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != Pattern(offset + i))
            {
                Assert.Fail($"byte 0x{offset + i:X} read as 0x{bytes[i]:X2}, expected 0x{Pattern(offset + i):X2}");
            }
        }
    }

    /// <summary>
    /// libscemp4 3.74's reader: the streaming thread stays at most three blocks (its 0x30000 pool) past the block the
    /// demuxer reads, and a demuxer read outside the queue (the header parser jumping to a "moov" atom at the end of
    /// the file) moves the stream there. Metal Gear Solid 2's movie has its moov at the end and its readOffset gets
    /// buffers back only as the movie is consumed: reading the whole file ahead stopped at 10 MB with the demuxer
    /// waiting for the last bytes (the collection logo after "Start Game").
    /// </summary>
    [Fact]
    public void TheStreamFollowsTheDemuxerAndStaysThreeBlocksAhead()
    {
        using var harness = new Harness(fixture);
        const uint Total = 0x123457;
        long demuxerAt = 0;
        var violations = new List<string>();
        var reads = new List<long>();
        uint callbacks = ConsumerBoundCallbacks(harness, Total, () => Volatile.Read(ref demuxerAt), PoolBlocks * Mp4.CallbackReadBlock, violations, reads);
        uint openFile = harness.HleStub(0x05474AF0, "SceMp4");
        uint closeFile = harness.HleStub(CloseFileNid, "SceMp4");
        uint path = harness.Emu.Memory.Alloc(32, "mp4 path");
        GuestMemory.WriteCString(path, "app0:movie/test.mp4");
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        harness.Run(thread =>
        {
            int handle = (int)thread.CallGuest(openFile, path, callbacks, 0, 0, 0, 0, 0);
            Assert.True(handle > 0, $"sceMp4OpenFile = 0x{handle:X8}");
            Mp4.MovieStream movie = mp4.StreamingOf(handle)!;
            using var stream = new Mp4.GrowingMovieStream(movie);
            byte[] bytes = new byte[0x1000];

            // the header: "ftyp" at the start, then the "moov" atom at the end of the file
            Assert.Equal(0x100, stream.Read(bytes, 0, 0x100));
            AssertPattern(bytes.AsSpan(0, 0x100), 0);
            Volatile.Write(ref demuxerAt, Total - 0x40);
            stream.Position = Total - 0x40;
            Assert.Equal(0x40, stream.Read(bytes, 0, 0x1000));
            AssertPattern(bytes.AsSpan(0, 0x40), Total - 0x40);

            // then the samples, from the start of "mdat" to the end
            long position = 0x100;
            Volatile.Write(ref demuxerAt, position);
            stream.Position = position;
            while (position < Total)
            {
                int count = stream.Read(bytes, 0, bytes.Length);
                Assert.True(count > 0, $"read at 0x{position:X} ended early ({movie.Progress()})");
                AssertPattern(bytes.AsSpan(0, count), position);
                position += count;
                Volatile.Write(ref demuxerAt, position);
            }

            thread.CallGuest(closeFile, (uint)handle);
        });
        Assert.Empty(violations);
        lock (reads)
        {
            // the seek back from the "moov" atom drops the queue: block 0 is read again through the callbacks
            Assert.Equal(2, reads.Count(offset => offset == 0));
            Assert.All(reads, offset => Assert.Equal(0, offset % Mp4.CallbackReadBlock));
        }
    }

    /// <summary>libscemp4 3.74's pool (three blocks) plus the block being read.</summary>
    private const long PoolBlocks = 4;

    /// <summary>A readOffset that returns 0 bytes ("nothing yet") is called again for the same block (libscemp4 3.74
    /// waits 100 us and retries); the spool never takes the buffer's old contents as movie bytes.</summary>
    [Fact]
    public void AnEmptyReadIsRetriedForTheSameBlock()
    {
        using var harness = new Harness(fixture);
        const uint Total = 0x2345F;
        var violations = new List<string>();
        var reads = new List<long>();
        uint callbacks = ConsumerBoundCallbacks(harness, Total, () => 0, long.MaxValue / 2, violations, reads, emptyFirst: 2);
        Mp4 mp4 = harness.Emu.Hle.Modules.OfType<Mp4>().Single();
        string? spool = null;
        harness.Run(_ => spool = mp4.ReadThroughCallbacks(callbacks, "app0:movie/test.mp4"));
        try
        {
            Assert.Empty(violations);
            Assert.NotNull(spool);
            byte[] bytes = File.ReadAllBytes(spool!);
            Assert.Equal((int)Total, bytes.Length);
            AssertPattern(bytes, 0);
            Assert.Equal(3 * 3, reads.Count);
        }
        finally
        {
            if (spool != null)
            {
                File.Delete(spool);
            }
        }
    }

    /// <summary>
    /// The time conversions as libscemp4 3.74 computes them (0x810003b0 and 0x810003c2): TimeToPTS takes 1/10000 s
    /// (the unit of StartFileStreaming's duration), time * 90000 / 10000 with a wrapping 64-bit product; PTSToTime is
    /// pts / 90000, whole seconds. The old HLE used microseconds both ways (7 s came out as 630 ticks, not 630000).
    /// </summary>
    [Fact]
    public void TimeConversionsUseTheLibraryUnits()
    {
        var module = new Mp4();
        const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        ulong Convert(string name, ulong value)
        {
            return (ulong)typeof(Mp4).GetMethod(name, Flags)!.Invoke(module, [value])!;
        }

        ulong TimeToPts(ulong time) => Convert("sceMp4TimeToPTS", time);
        ulong PtsToTime(ulong pts) => Convert("sceMp4PTSToTime", pts);

        Assert.Equal(630000UL, TimeToPts(70000));
        Assert.Equal(9UL, TimeToPts(1));
        Assert.Equal(0UL, TimeToPts(0));
        Assert.Equal(unchecked(ulong.MaxValue * 90000UL) / 10000UL, TimeToPts(ulong.MaxValue));
        Assert.Equal(7UL, PtsToTime(630000));
        Assert.Equal(0UL, PtsToTime(89999));
        Assert.Equal(1UL, PtsToTime(90000));
        Assert.Equal(ulong.MaxValue / 90000UL, PtsToTime(ulong.MaxValue));
    }
}
