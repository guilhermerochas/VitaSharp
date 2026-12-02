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
        Assert.Contains("activity=[SceMp4 streaming app0:movie/none.mp4: 0x10000/0x29000 bytes]", described);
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
}
