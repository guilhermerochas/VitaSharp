using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>GPU dump format round trips (codec, chunks, header) and an end-to-end recording through a GpuQueue.</summary>
[Collection("guest")]
public sealed class GpuDumpTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vitasharp-gpudump-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch { }
    }

    private static GxmProgramInfo Info(bool fragment, byte seed)
    {
        byte[] data = new byte[0xC0];
        data[0x14] = fragment ? (byte)1 : (byte)0;
        data[0xBF] = seed;
        var p = new GxpProgram(data, 0x81000000u + seed);
        (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(p);
        return new GxmProgramInfo { Address = 0x81000000u + seed, Program = p, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = 0, CubeSamplers = 0 };
    }

    private static readonly GxmVertexProgram s_vertexProgram = new()
    {
        Handle = 0x1234,
        Info = Info(false, 1),
        Attributes = [new GxmVertexAttribute(0, 0, 3, 3, 0), new GxmVertexAttribute(1, 12, 5, 2, 4)],
        Streams = [new GxmVertexStream(20, 0), new GxmVertexStream(8, 1)],
    };

    private static readonly GxmFragmentProgram s_fragmentProgram = new()
    {
        Handle = 0x5678,
        Info = Info(true, 2),
        Blend = new GxmBlendInfo(0xF, 1, 2, 3, 4, 5, 6),
        OutputFormat = 0x80000000,
        MultisampleMode = 2,
        // a ForGles remap whose last entry sets the packed value's high byte
        TexcoordRemap = GxmTexcoordRemap.Pack([3, 1, 2, 0, 4, 5, 6, 7, 8, 0]),
    };

    internal static DrawCommand Draw(byte[] vu, byte[] fu, uint index)
    {
        var d = new DrawCommand { VertexProgram = s_vertexProgram, FragmentProgram = s_fragmentProgram };
        d.Reset();
        d.State.CullMode = 2;
        d.State.Front = SideState.Default;
        d.State.Back = SideState.Default with
        {
            DepthBiasUnits = -7
        };
        d.State.VpScaleX = 480.5f;
        d.State.ClipMaxY = 543;
        d.State.WClampValue = 0.25f;
        d.VertexUniforms = vu;
        d.VertexUniformsLength = vu.Length;
        d.FragmentUniforms = fu;
        d.FragmentUniformsLength = fu.Length;
        d.VertexUniformAddrs[0] = 0x81100000;
        d.FragmentUniformAddrs[14] = 0x62000000;
        d.FragmentTextures[3] = new GxmTextureDesc(1, 2, 0x81200000, 4);
        d.Streams[0] = index + 0x100;
        d.Streams[1] = index + 0x200;
        d.PrimitiveType = 3;
        d.Index32 = true;
        d.IndexAddress = index;
        d.IndexCount = 99;
        d.InstanceCount = 2;
        d.VisAddress = 0x81300004;
        d.VisIncrement = true;
        return d;
    }

    private static void AssertSameDraw(DrawCommand a, DrawCommand b)
    {
        Assert.Equal(a.VertexProgram.Handle, b.VertexProgram.Handle);
        Assert.Equal(a.VertexProgram.Attributes, b.VertexProgram.Attributes);
        Assert.Equal(a.VertexProgram.Streams, b.VertexProgram.Streams);
        Assert.Equal(a.VertexProgram.Info.Program.Data, b.VertexProgram.Info.Program.Data);
        Assert.Equal(a.FragmentProgram.Blend, b.FragmentProgram.Blend);
        Assert.Equal(a.FragmentProgram.MultisampleMode, b.FragmentProgram.MultisampleMode);
        Assert.Equal(a.FragmentProgram.IsMaskUpdate, b.FragmentProgram.IsMaskUpdate);
        Assert.Equal(a.FragmentProgram.TexcoordRemap, b.FragmentProgram.TexcoordRemap);
        Assert.Equal(a.State, b.State);
        Assert.Equal(a.VertexUniformSpan.ToArray(), b.VertexUniformSpan.ToArray());
        Assert.Equal(a.FragmentUniformSpan.ToArray(), b.FragmentUniformSpan.ToArray());
        Assert.Equal(a.VertexUniformAddrs, b.VertexUniformAddrs);
        Assert.Equal(a.FragmentUniformAddrs, b.FragmentUniformAddrs);
        Assert.Equal(a.FragmentTextures, b.FragmentTextures);
        Assert.Equal(a.VertexTextures, b.VertexTextures);
        Assert.Equal(a.Streams, b.Streams);
        Assert.Equal((a.PrimitiveType, a.Index32, a.IndexAddress, a.IndexCount, a.InstanceCount, a.VisAddress, a.VisIncrement),
                     (b.PrimitiveType, b.Index32, b.IndexAddress, b.IndexCount, b.InstanceCount, b.VisAddress, b.VisIncrement));
    }

    [Fact]
    public void CommandsRoundTripThroughAFile()
    {
        var rnd = new Random(5);
        byte[] Bytes(int n)
        {
            byte[] b = new byte[n];
            rnd.NextBytes(b);
            return b;
        }
        byte[] vu1 = Bytes(4096);
        byte[] vu2 = (byte[])vu1.Clone();
        vu2[100] ^= 0xFF;
        vu2[3000] ^= 1;     // small change: delta
        byte[] vu3 = Bytes(4096);                                               // all new: inline
        byte[] fu = Bytes(64);                                                  // repeated: references
        var cmds = new List<GpuCommand>
        {
            new BeginSceneCommand { Width = 960, Height = 544, Multisample = 2,
                Color = new ColorSurfaceInfo(0x60000000, 960, 544, 960, 0x1000, 2, true, 1),
                Depth = new DepthSurfaceInfo(0x61000000, 0, 960, 0x4000, 1, 0.5f, 7, true, false),
                YuvProfiles = new GxmYuvProfiles(GxmYuv.Bt709FullRange, GxmYuv.Bt601FullRange) },
            Draw(vu1, fu, 0x81400000), Draw(vu2, fu, 0x81500000), Draw(vu3, fu, 0x81600000), Draw(vu1, [], 0x81700000),
            new MidSceneFlushCommand(),
            new EndSceneCommand { Notifications = [(0x81000010, 5), (0x81000014, 6)] },
            // sceGxmBeginSceneEx with another load surface: its addresses survive the round trip
            new BeginSceneCommand { Width = 960, Height = 544,
                Depth = new DepthSurfaceInfo(0x61000000, 0x61200000, 960, 0x4000, 1, 0.5f, 7, true, true) { LoadDepthData = 0x61400000, LoadStencilData = 0x61600000 } },
            new EndSceneCommand(),
            // a second Ex scene, same store surface, another load surface (only its depth moves): read back as its own
            new BeginSceneCommand { Width = 960, Height = 544,
                Depth = new DepthSurfaceInfo(0x61000000, 0x61200000, 960, 0x4000, 1, 0.25f, 3, true, false) { LoadDepthData = 0x61800000, LoadStencilData = 0x61200000 } },
            new EndSceneCommand(),
            new CallbackCommand { WriteAddress = 0x62000000, WriteSize = 4096, Action = () => { } },
            new SignalCommand { Signal = () => { } },
            new FinishCommand(),
            new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, DisplayPixelFormat.A2B10G10R10) },
        };
        byte[] memory = Bytes(300);

        var codec = new GpuDumpCodec();
        var body = new DumpBuffer();
        var defs = new DumpBuffer();
        var rec = new DumpBuffer();
        body.U8((byte)GpuDumpRecord.Memory);
        body.U32(0x81400000);
        body.Var((uint)memory.Length);
        body.Bytes(memory);
        foreach (GpuCommand c in cmds)
        {
            defs.Clear();
            rec.Clear();
            Assert.True(codec.Write(c, defs, rec));
            body.Append(defs);
            body.Append(rec);
            if (c is PresentCommand)
            {
                GpuDumpCodec.WritePresentInfo(body, 33_333, 4300, 4301);
            }
        }
        Assert.Equal((3L, 3L, 1L), (codec.UniformStats.Inline, codec.UniformStats.Refs, codec.UniformStats.Deltas));

        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "a.vsgd");
        var header = new GpuDumpHeader();
        header["title-id"] = "PCSC00045";
        header["renderer.0"] = "GPU: test\nsecond line";
        using (FileStream f = File.Create(path))
        {
            GpuDumpCodec.WriteFileHeader(f, header);
            byte[]? scratch = null;
            // split in two chunks (one compressed, one stored) at a record boundary
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkRecords, body.Span, 3, ref scratch);
            var tail = new DumpBuffer();
            tail.U8((byte)GpuDumpRecord.Idle);
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkRecords, tail.Span, 0, ref scratch);
            var end = new GpuDumpHeader { ["frames"] = "1" };
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkEnd, System.Text.Encoding.UTF8.GetBytes(end.Text), 3, ref scratch);
        }

        using var r = new GpuDumpReader(path);
        Assert.Equal("PCSC00045", r.Header["title-id"]);
        Assert.Equal("GPU: test | second line", r.Header["renderer.0"]);
        Assert.True(r.Next());
        Assert.Equal(GpuDumpRecord.Memory, r.Kind);
        Assert.Equal(0x81400000u, r.Address);
        Assert.Equal(memory, r.Data.ToArray());
        foreach (GpuCommand expected in cmds)
        {
            Assert.True(r.Next());
            GpuCommand got = r.Command!;
            Assert.Equal(expected.GetType(), got.GetType());
            switch (expected)
            {
                case DrawCommand d:
                    AssertSameDraw(d, (DrawCommand)got);
                    break;
                case BeginSceneCommand b:
                    var gb = (BeginSceneCommand)got;
                    Assert.Equal((b.Width, b.Height, b.Multisample, b.Color, b.Depth, b.YuvProfiles),
                        (gb.Width, gb.Height, gb.Multisample, gb.Color, gb.Depth, gb.YuvProfiles));
                    break;
                case EndSceneCommand e:
                    Assert.Equal(e.Notifications, ((EndSceneCommand)got).Notifications);
                    break;
                case CallbackCommand cb:
                    Assert.Equal((cb.WriteAddress, cb.WriteSize), (((CallbackCommand)got).WriteAddress, ((CallbackCommand)got).WriteSize));
                    break;
                case PresentCommand p:
                    Assert.Equal(p.Frame, ((PresentCommand)got).Frame);
                    Assert.Equal((33_333L, 4300L, 4301L), r.PresentInfo);
                    break;
            }
        }
        Assert.True(r.Next());
        Assert.Equal(GpuDumpRecord.Idle, r.Kind);
        Assert.False(r.Next());
        Assert.Equal("1", r.Summary?["frames"]);
    }

    [Fact]
    public void TruncatedFileReadsUpToTheCut()
    {
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "t.vsgd");
        using (FileStream f = File.Create(path))
        {
            GpuDumpCodec.WriteFileHeader(f, new GpuDumpHeader { ["title-id"] = "X" });
            byte[]? scratch = null;
            var b = new DumpBuffer();
            b.U8((byte)GpuDumpRecord.Finish);
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkRecords, b.Span, 3, ref scratch);
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkRecords, new byte[5000], 3, ref scratch);
        }
        byte[] bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes[..^10]); // the last chunk is cut short
        using var r = new GpuDumpReader(path);
        Assert.True(r.Next());
        Assert.IsType<FinishCommand>(r.Command);
        Assert.False(r.Next());
        Assert.Null(r.Summary);
    }

    /// <summary>A version 2 file's begin scene record has no YUV profiles: it reads as sceGxmCreateContext's (CSC0
    /// BT.601 standard, CSC1 BT.709 standard), and the next record still lines up; a recompressed or cut copy keeps
    /// the version its records were written in.</summary>
    [Fact]
    public void AVersion2BeginSceneReadsTheContextDefaultsAndCopiesKeepTheVersion()
    {
        var body = new DumpBuffer();
        body.U8((byte)GpuDumpRecord.BeginScene);
        body.U32(64);
        body.U32(32);
        body.U32(0);
        body.Bool(false);
        body.Bool(false);
        body.U8((byte)GpuDumpRecord.Finish);
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "v2.vsgd");
        using (FileStream f = File.Create(path))
        {
            GpuDumpCodec.WriteFileHeader(f, new GpuDumpHeader(), version: 2);
            byte[]? scratch = null;
            GpuDumpCodec.WriteChunk(f, GpuDumpFormat.ChunkRecords, body.Span, 3, ref scratch);
        }

        string copy = Path.Combine(_dir, "v2-copy.vsgd");
        GpuDumpReader.Recompress(path, copy, 1);
        foreach (string file in new[] { path, copy })
        {
            using var r = new GpuDumpReader(file);
            Assert.Equal(2u, r.Version);
            Assert.True(r.Next());
            BeginSceneCommand begin = Assert.IsType<BeginSceneCommand>(r.Command);
            Assert.Equal((64u, 32u), (begin.Width, begin.Height));
            Assert.Equal(new GxmYuvProfiles(GxmYuv.Bt601Standard, GxmYuv.Bt709Standard), begin.YuvProfiles);
            Assert.True(r.Next());
            Assert.IsType<FinishCommand>(r.Command);
        }
    }

    /// <summary>
    /// A GPU dump recorded with a flush interval (the session capture's, so a process that dies leaves its dump) reaches
    /// the disk while it records: the frames presented so far read from the file before the recording ends, and the
    /// finished file holds the same records as one recorded without it (the flush changes when the bytes go out, not
    /// the bytes). Without it the chunks stayed in the 1 MB file buffer until the end.
    /// </summary>
    [Fact]
    public async Task ADumpWithAFlushIntervalIsOnDiskWhileItRecords()
    {
        uint buf = fixture.Memory.Alloc(0x4000, "gpudump flush test");
        GuestMemory.Fill(buf, 0x21, 0x4000);
        Directory.CreateDirectory(_dir);
        var records = new Dictionary<int, byte[]>();
        foreach (int interval in new[] { 1000, 0 })
        {
            using var queue = new GpuQueue();
            queue.Backend = new FakeBackend();
            string path = Path.Combine(_dir, $"flush{interval}.vsgd");
            var frame = new DisplayFrame(0x60000000, 960, 960, 544, 0);
            var rec = GpuDumpRecorder.Start(new GpuDumpOptions { Path = path, Queue = queue, FlushIntervalMs = interval });
            Assert.NotNull(rec);
            queue.Submit(new PresentCommand { Frame = frame }); // the recording starts after it
            for (int f = 0; f < 3; f++)
            {
                DrawCommand d = Draw([1, 2, 3], [], buf + (uint)(f * 0x1000));
                d.IndexCount = 0x100;
                queue.Submit(d);
                queue.Submit(new PresentCommand { Frame = frame });
            }

            queue.WaitIdle();
            if (interval > 0)
            {
                HleHarness.Until(() => PresentsOnDisk(path) == 3, "the dump's frames to reach the disk while recording");
            }

            rec!.Stop();
            queue.Submit(new PresentCommand { Frame = frame });
            queue.WaitIdle();
            GpuDumpResult result = await rec.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Null(result.Error);
            Assert.Equal(4, result.Frames);
            Assert.True(interval > 0 ? result.Flushes >= 1 : result.Flushes == 0, $"{result.Flushes} periodic flushes with an interval of {interval} ms");
            records[interval] = RecordBytes(path);
        }

        Assert.Equal(records[0], records[1000]);
    }

    /// <summary>The presents readable from a dump as it is on disk now (shared with its writer).</summary>
    private static int PresentsOnDisk(string path)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            bytes = copy.ToArray();
        }
        catch (IOException)
        {
            return 0;
        }

        try
        {
            int presents = 0;
            using var reader = new GpuDumpReader(new MemoryStream(bytes));
            while (reader.Next())
            {
                if (reader.Kind == GpuDumpRecord.Present)
                {
                    presents++;
                }
            }

            return presents;
        }
        catch (InvalidDataException)
        {
            return 0; // the header is not on disk yet (and the reader of a cut header threw before)
        }
    }

    /// <summary>The records of a dump (kinds, memory addresses and bytes, draws' index addresses): what a replay sees.</summary>
    private static byte[] RecordBytes(string path)
    {
        using var reader = new GpuDumpReader(path);
        var all = new MemoryStream();
        while (reader.Next())
        {
            if (reader.Kind == GpuDumpRecord.Idle)
            {
                continue; // the queue ran empty between two commands: how fast the host submitted them, not their contents
            }

            all.WriteByte((byte)reader.Kind);
            if (reader.Kind == GpuDumpRecord.Memory)
            {
                all.Write(BitConverter.GetBytes(reader.Address));
                all.Write(reader.Data);
            }
            else if (reader.Command is DrawCommand draw)
            {
                all.Write(BitConverter.GetBytes(draw.IndexAddress));
            }
        }

        return all.ToArray();
    }

    [Fact]
    public void RejectsOtherFilesAndNewerVersions()
    {
        Assert.Throws<InvalidDataException>(() => new GpuDumpReader(new MemoryStream(new byte[64])));
        var ms = new MemoryStream();
        GpuDumpCodec.WriteFileHeader(ms, new GpuDumpHeader());
        byte[] b = ms.ToArray();
        b[8] = (byte)(GpuDumpFormat.Version + 1);
        Assert.Throws<InvalidDataException>(() => new GpuDumpReader(new MemoryStream(b)));
    }

    internal sealed class FakeBackend : IGpuBackend
    {
        public long Presents;
        public long PresentCount => Presents;
        public byte[]? ExportDumpState() => [1, 2, 3];
        public void Execute(GpuCommand command)
        {
            switch (command)
            {
                case DrawCommand d:
                    _ = GuestMemory.ReadSpan(d.IndexAddress, (int)d.IndexCount);
                    break; // the backend reads guest memory
                case PresentCommand:
                    Presents++;
                    break;
            }
        }
        public void Dispose()
        {
        }
    }

    /// <summary>
    /// replay-gpu --async-shaders=on --prefetch-ahead=N (Renderer.Vulkan PrefetchLookahead, used by GpuDumpPlayer): the
    /// replay's submitting side hands command k of present interval p to the shader prefetch just before command k of
    /// interval p - N executes, as a game's submitting thread runs ahead of the GPU thread. Every command is prefetched
    /// once, in the recorded order, never after it executed, and the lead stays N presents however the intervals differ
    /// in length; at the end of the dump the lookahead stops. Without it the replay had no prefetch at all, so the
    /// first-use stalls it measured were those of a game whose GPU thread builds every pipeline itself.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReplayLookaheadPrefetchesEachCommandItsPresentsAhead(int frames)
    {
        uint buf = fixture.Memory.Alloc(0x1000, "gpudump lookahead");
        GuestMemory.Fill(buf, 0x33, 0x1000);
        using var queue = new GpuQueue();
        queue.Backend = new FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, $"ahead{frames}.vsgd");
        var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
        int[] drawsPerFrame = [3, 1, 4, 2];
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions { Path = path, MaxFrames = drawsPerFrame.Length, Header = new GpuDumpHeader { ["title-id"] = "TEST" } });
        Assert.NotNull(rec);
        queue.Submit(present);
        for (int frame = 0; frame < drawsPerFrame.Length; frame++)
        {
            for (int k = 0; k < drawsPerFrame[frame]; k++)
            {
                DrawCommand draw = Draw([1, 2, 3], [], buf);
                draw.IndexCount = (uint)(frame * 10 + k + 1); // the draw's identity in the replay
                queue.Submit(draw);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });
        }
        queue.Submit(new PresentCommand { Frame = present.Frame });
        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);

        static string Name(GpuCommand command) => command is DrawCommand d ? $"draw {d.IndexCount}" : command.GetType().Name;
        // the recorded commands, each with its present interval and its 1-based place in it (the present is the last)
        var recorded = new List<(string Name, int Interval, int Place)>();
        using (var plain = new GpuDumpReader(path))
        {
            int interval = 0, place = 0;
            while (plain.Next())
            {
                if (plain.Command is not { } command)
                {
                    continue;
                }

                place++;
                recorded.Add((Name(command), interval, place));
                if (command is PresentCommand)
                {
                    interval++;
                    place = 0;
                }
            }
        }
        Assert.Contains(recorded, c => c.Name.StartsWith("draw", StringComparison.Ordinal));

        var prefetched = new List<string>();
        using var main = new GpuDumpReader(path);
        using var ahead = new GpuDumpReader(path);
        var lookahead = new PrefetchLookahead(ahead, command => prefetched.Add(Name(command)), frames);
        long presents = 0, frameCommands = 0;
        int index = 0;
        while (main.Next())
        {
            if (main.Command is not { } command)
            {
                continue;
            }

            frameCommands++;
            lookahead.Advance(presents, frameCommands);
            (string name, int interval, int place) = recorded[index];
            Assert.Equal(name, Name(command));
            // prefetched so far: every command up to place `place` of interval `interval + frames`, in the recorded order
            int expected = recorded.Count(c => c.Interval < interval + frames || c.Interval == interval + frames && c.Place <= place);
            Assert.True(expected > index, "the command about to execute is prefetched");
            Assert.Equal(recorded.Take(expected).Select(c => c.Name), prefetched);
            if (command is PresentCommand)
            {
                presents++;
                frameCommands = 0;
            }

            index++;
        }
        Assert.Equal(recorded.Select(c => c.Name), prefetched);
        Assert.Equal(recorded.Count, lookahead.Prefetched);
    }

    /// <summary>
    /// When the writer falls behind the GPU worker, the recorder holds a bounded amount of chunks: the worker waits
    /// for it once <see cref="GpuDumpRecorder.PendingChunks"/> wait, and the dump still has every draw (records are
    /// never dropped: a replay needs all of them). With 16 pending chunks of 64 MB buffers a fast worker grew AC III
    /// Liberation's process from 2.1 to 3.4-4.0 GB while it recorded. Here a writer held back by the test plays a
    /// slow disk, with small chunks (compressors that fall behind no longer stop the worker: the writer stores those
    /// chunks uncompressed, GpuDumpRecorderTests).
    /// </summary>
    [Fact]
    public async Task ARecorderWhoseCompressorsFallBehindHoldsBoundedMemoryAndKeepsEveryDraw()
    {
        const int ChunkBytes = 16 << 10;
        const int Draws = 400;
        uint buf = fixture.Memory.Alloc(Draws * 0x1000, "gpudump bounded test");
        GuestMemory.Fill(buf, 0x33, Draws * 0x1000);
        using var queue = new GpuQueue();
        queue.Backend = new FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "bounded.vsgd");
        using var writer = new ManualResetEventSlim(false);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = path,
            MaxFrames = 1,
            ChunkBytes = ChunkBytes,
            BeforeWrite = () => writer.Wait(),
        });
        Assert.NotNull(rec);
        try
        {
            var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
            queue.Submit(present); // the recording starts after it
            for (int i = 0; i < Draws; i++)
            {
                DrawCommand d = Draw([1, 2, 3], [], buf + (uint)(i * 0x1000));
                d.IndexCount = 0x1000; // a new page per draw: ~4 KB of records each, a chunk every 4 draws
                queue.Submit(d);
            }
            queue.Submit(new PresentCommand { Frame = present.Frame });

            // the worker stops at the bound instead of buffering the ~100 chunks
            Assert.True(SpinWait.SpinUntil(() => rec!.WaitingForWriter, TimeSpan.FromSeconds(30)), "the GPU worker never waited for the writer");
            // the held chunks' records buffers, as before, plus what the compressors (now running) hold: their output
            // buffers and the compressed chunks (each well under 4 KB: these records compress to almost nothing)
            int buffer = GpuDumpRecorder.BufferBytesFor(ChunkBytes);
            long pendingLimit = (GpuDumpRecorder.PendingChunks + 2) * (buffer + 16L)
                + GpuDumpRecorder.Compressors * (long)Math.Max(System.IO.Compression.BrotliEncoder.GetMaxCompressedLength(buffer), 1 << 16)
                + (GpuDumpRecorder.PendingChunks + 2) * 4096L;
            Assert.True(rec!.BufferedBytes <= pendingLimit, $"{rec.BufferedBytes} bytes of chunks held while the writer waits (limit {pendingLimit})");
        }
        finally
        {
            writer.Set();
        }

        GpuDumpResult result = await rec.Completion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Null(result.Error);
        Assert.Equal(Draws, result.Draws);
        Assert.True(result.PeakBufferedBytes <= GpuDumpRecorder.MaxBufferedBytes(ChunkBytes),
            $"at most {result.PeakBufferedBytes} bytes buffered (limit {GpuDumpRecorder.MaxBufferedBytes(ChunkBytes)})");
        int draws = 0;
        using var r = new GpuDumpReader(path);
        while (r.Next())
        {
            if (r.Kind == GpuDumpRecord.Draw)
            {
                draws++;
            }
        }
        Assert.Equal(Draws, draws);
    }

    /// <summary>
    /// A recording keeps to its emulator's queue while another queue in the process runs (the test suite runs
    /// emulators side by side): the other queue's presents neither start nor end it, and its draws are not recorded.
    /// Without the queue given, the first queue to present is the recorded one. The recorder is one per process and
    /// every queue calls its hooks; the commands of another queue went into the dump, written from that queue's
    /// worker at the same time as the recorded one's (a CI run under coverage read "unknown GPU dump record kind
    /// 0x00" in two tests that record a dump).
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordingKeepsToItsQueueWhileAnotherQueueRuns(bool queueGiven)
    {
        uint buf = fixture.Memory.Alloc(0x3000, "gpudump two queues");
        GuestMemory.Fill(buf, 0x44, 0x3000);
        using var mine = new GpuQueue();
        mine.Backend = new FakeBackend();
        using var other = new GpuQueue();
        other.Backend = new FakeBackend();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "two-queues.vsgd");
        var frame = new DisplayFrame(0x60000000, 960, 960, 544, 0);
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions { Path = path, Queue = queueGiven ? mine : null, MaxFrames = 1 });
        Assert.NotNull(rec);
        void OtherFrame()
        {
            DrawCommand d = Draw([9, 9, 9], [], buf + 0x2000);
            d.IndexCount = 0x40;
            other.Submit(d);
            other.Submit(new PresentCommand { Frame = frame });
            other.WaitIdle();
        }

        if (queueGiven)
        {
            OtherFrame(); // before the recording: its present does not start it (without the queue given it would)
            Assert.False(rec!.Recording);
        }

        mine.Submit(new PresentCommand { Frame = frame }); // the recording starts after it
        mine.WaitIdle();
        OtherFrame(); // while recording: neither its draw nor its present is this dump's
        DrawCommand d1 = Draw([1, 2, 3], [], buf + 0x100);
        d1.IndexCount = 0x40;
        mine.Submit(d1);
        mine.Submit(new PresentCommand { Frame = frame });
        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);
        Assert.Equal((1L, 1L), (result.Frames, result.Draws));
        using var r = new GpuDumpReader(path);
        var draws = new List<uint>();
        while (r.Next())
        {
            if (r.Command is DrawCommand got)
            {
                draws.Add(got.IndexAddress);
            }
        }
        Assert.Equal([buf + 0x100], draws);
    }

    [Fact]
    public async Task RecorderStoresWhatTheBackendReadAndOnlyChangesLater()
    {
        uint buf = fixture.Memory.Alloc(0x3000, "gpudump test");
        GuestMemory.Fill(buf, 0x11, 0x3000);
        using var queue = new GpuQueue();
        var backend = new FakeBackend();
        queue.Backend = backend;
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "rec.vsgd");
        var present = new PresentCommand { Frame = new DisplayFrame(0x60000000, 960, 960, 544, 0) };
        // armed: starts after the first present, records 2 frames
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions { Path = path, MaxFrames = 2, Header = new GpuDumpHeader { ["title-id"] = "TEST" } });
        Assert.NotNull(rec);
        DrawCommand d1 = Draw([1, 2, 3], [], buf + 0x100);
        d1.IndexCount = 0x40;
        queue.Submit(present);
        queue.Submit(d1);
        queue.WaitIdle();
        GuestMemory.Fill(buf + 0x120, 0x22, 4); // the CPU changes 4 bytes the next draw reads
        DrawCommand d2 = Draw([1, 2, 3], [], buf + 0x100);
        d2.IndexCount = 0x40;
        queue.Submit(d2);
        queue.Submit(new PresentCommand { Frame = present.Frame });
        queue.Submit(new PresentCommand { Frame = present.Frame });
        GpuDumpResult result = await rec!.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);
        Assert.Equal(2, result.Frames);
        Assert.Null(GpuDumpRecorder.Current);

        using var r = new GpuDumpReader(path);
        Assert.Equal("1", r.Header["first-present"]);
        uint page = (buf + 0x100) & ~0xFFFu;
        var seen = new List<string>();
        while (r.Next())
        {
            seen.Add(r.Kind switch
            {
                GpuDumpRecord.Memory => $"mem {r.Address - page:X}+{r.Data.Length}={r.Data[0]:X2}",
                GpuDumpRecord.BackendState => $"state {r.Data.Length}",
                GpuDumpRecord.Present => $"present {r.PresentInfo.Present}",
                _ => r.Kind.ToString(),
            });
        }
        // first read: the whole page; second read: only the 4 changed bytes; idle points may come in between
        Assert.Equal(["state 3", "mem 0+4096=11", "Draw", $"mem {buf + 0x120 - page:X}+4=22", "Draw", "present 2", "present 3"], seen.Where(s => s != "Idle"));
    }

    /// <summary>
    /// --gpu-dump-at=F1:F2 arms the recorder before the title runs (no title id, no renderer yet), so it starts exactly
    /// after present F1-1 however fast the title's first frames come; the header (the title, the renderer) is built when
    /// it starts. It used to be armed by a thread that waited for the title and the renderer and built the header
    /// first: on a slow CI runner (macOS) the title's frames ran past F1 meanwhile, the dump started late and missed the
    /// frames it was asked for.
    /// </summary>
    [Fact]
    public async Task ScheduledDumpIsArmedBeforeTheTitleRunsAndStartsAtItsFrame()
    {
        var emu = new VitaSharp.Core.Emulator(new VitaSharp.Core.EmulatorOptions { FsRoot = _dir, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        try
        {
            Directory.CreateDirectory(_dir);
            string path = Path.Combine(_dir, "scheduled.vsgd");
            VitaSharp.Desktop.GpuDumpControl.StartScheduled(emu, () => null, [$"--gpu-dump-at=3:4:{path}"]);
            GpuDumpRecorder? rec = GpuDumpRecorder.Current;
            Assert.NotNull(rec); // armed when the call returns, before the title is loaded
            Assert.Equal((2L, 2L), (rec.Options.StartAfterPresent, rec.Options.MaxFrames));
            emu.TitleId = "VSTS00001"; // the title loads after the recorder is armed

            GpuQueue queue = emu.Gpu; // the recording is of the emulator's queue
            queue.Backend = new FakeBackend();
            var frame = new DisplayFrame(0x60000000, 960, 960, 544, 0);
            for (int i = 0; i < 6; i++)
            {
                queue.Submit(new PresentCommand { Frame = frame }); // the title's frames, as fast as they come
            }

            GpuDumpResult result = await rec.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(result.Error);
            Assert.Equal(2, result.Frames);
            using var r = new GpuDumpReader(path);
            Assert.Equal("2", r.Header["first-present"]); // presents 3 and 4
            Assert.Equal("VSTS00001", r.Header["title-id"]);
        }
        finally
        {
            GpuDumpRecorder.Current?.StopNow();
            emu.Dispose();
        }
    }

    /// <summary>A recording armed after the present it should start after starts at the next present and says so.</summary>
    [Fact]
    public async Task ARecordingArmedLateStartsAtTheNextPresent()
    {
        using var queue = new GpuQueue();
        var backend = new FakeBackend();
        queue.Backend = backend;
        var frame = new DisplayFrame(0x60000000, 960, 960, 544, 0);
        for (int i = 0; i < 3; i++)
        {
            queue.Submit(new PresentCommand { Frame = frame });
        }

        queue.WaitIdle();
        Directory.CreateDirectory(_dir);
        string path = Path.Combine(_dir, "late.vsgd");
        int headers = 0;
        var rec = GpuDumpRecorder.Start(new GpuDumpOptions
        {
            Path = "",
            PathAtStart = () => path,
            HeaderAtStart = () => new GpuDumpHeader { ["title-id"] = $"LATE{++headers}" },
            StartAfterPresent = 1,
            MaxFrames = 1,
        });
        Assert.NotNull(rec);
        Assert.Equal(0, headers); // built when the recording starts, not when it is armed
        queue.Submit(new PresentCommand { Frame = frame });
        queue.Submit(new PresentCommand { Frame = frame });
        GpuDumpResult result = await rec.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);
        Assert.Equal((path, 1L), (result.Path, result.Frames));
        using var r = new GpuDumpReader(path);
        Assert.Equal("4", r.Header["first-present"]);
        Assert.Equal("LATE1", r.Header["title-id"]);
    }

    /// <summary>The uniform block window of <see cref="GpuDumpCodec"/> (4096 blocks), as the writer and the reader keep it.</summary>
    private const int UniformWindow = 4096;

    private static readonly GxmVertexProgram s_rareVertexProgram = new()
    {
        Handle = 0x9ABC,
        Info = Info(false, 3),
        Attributes = s_vertexProgram.Attributes,
        Streams = s_vertexProgram.Streams,
    };

    /// <summary>
    /// The recorder's uniform blocks round-trip at the edges of the window, now that the writer copies each new block
    /// into the array of the block leaving the window: a program whose previous block is exactly a window back gets a
    /// delta against it (the array the new block then takes), repeats of blocks still in the window are references,
    /// and a block that left the window is written again. Every draw read back has the bytes that were recorded.
    /// </summary>
    [Fact]
    public void UniformBlocksRoundTripAcrossTheWindowEdge()
    {
        var rnd = new Random(11);
        byte[] Bytes(int n)
        {
            byte[] b = new byte[n];
            rnd.NextBytes(b);
            return b;
        }

        byte[] rare = Bytes(512);
        byte[] rareAgain = (byte[])rare.Clone();
        rareAgain[40] ^= 0x5A; // a small change: a delta against the block a window back
        var blocks = new List<(GxmVertexProgram Program, byte[] Uniforms)> { (s_rareVertexProgram, rare) };
        byte[]? previous = null;
        for (int i = 1; i < UniformWindow; i++)
        {
            // one new block per draw in between (deltas against the previous one, or all new)
            byte[] b = previous != null && i % 3 != 0 ? (byte[])previous.Clone() : Bytes(512);
            b[8 + rnd.Next(504)] ^= 0xFF;
            BitConverter.TryWriteBytes(b.AsSpan(0, 4), i); // each block differs from every other one
            blocks.Add((s_vertexProgram, b));
            previous = b;
        }
        blocks.Add((s_rareVertexProgram, rareAgain)); // its base is block 0, exactly a window back
        blocks.Add((s_vertexProgram, blocks[2].Uniforms)); // still in the window: a reference
        blocks.Add((s_vertexProgram, rare)); // out of the window: written again
        blocks.Add((s_vertexProgram, previous!)); // in the window: a reference

        var codec = new GpuDumpCodec();
        var body = new DumpBuffer(1 << 22);
        var defs = new DumpBuffer();
        var rec = new DumpBuffer();
        foreach ((GxmVertexProgram program, byte[] uniforms) in blocks)
        {
            DrawCommand d = Draw(uniforms, [], 0x81400000);
            d.VertexProgram = program;
            defs.Clear();
            rec.Clear();
            Assert.True(codec.Write(d, defs, rec));
            body.Append(defs);
            body.Append(rec);
        }
        Assert.Equal(2L, codec.UniformStats.Refs);

        var stream = new MemoryStream();
        GpuDumpCodec.WriteFileHeader(stream, new GpuDumpHeader());
        byte[]? scratch = null;
        GpuDumpCodec.WriteChunk(stream, GpuDumpFormat.ChunkRecords, body.Span, 1, ref scratch);
        stream.Position = 0;
        using var r = new GpuDumpReader(stream);
        int index = 0;
        while (r.Next())
        {
            var got = (DrawCommand)r.Command!;
            Assert.True(blocks[index].Uniforms.AsSpan().SequenceEqual(got.VertexUniformSpan), $"draw {index}: other uniform bytes");
            Assert.Equal(blocks[index].Program.Handle, got.VertexProgram.Handle);
            index++;
        }
        Assert.Equal(blocks.Count, index);
    }

    /// <summary>
    /// The recorder's compressor threads (<see cref="GpuDumpCodec.EncodeChunk(byte, ReadOnlySpan{byte}, int, ref byte[])"/>)
    /// reuse their ~33 MB output buffer between chunks: a chunk costs its own array and nothing more (a new output
    /// buffer and a growing stream per chunk were ~12 MB/frame of garbage while AC III Liberation recorded). The chunk
    /// still reads back as written.
    /// </summary>
    [Fact]
    public void EncodingAChunkAllocatesOnlyTheChunk()
    {
        byte[] raw = new byte[4 << 20];
        for (int i = 0; i < raw.Length; i += 64)
        {
            raw[i] = (byte)(i >> 6); // compressible, as records are
        }

        byte[]? output = null;
        GpuDumpCodec.EncodeChunk(GpuDumpFormat.ChunkRecords, raw, 2, ref output); // the first chunk sizes the output buffer
        long before = ThreadAllocations.Start();
        byte[] chunk = GpuDumpCodec.EncodeChunk(GpuDumpFormat.ChunkRecords, raw, 2, ref output);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < chunk.Length + 4096, $"{allocated} bytes allocated for a chunk of {chunk.Length} bytes ({raw.Length} raw)");

        byte[] buffer = [];
        byte[]? scratch = null;
        Assert.True(GpuDumpCodec.ReadChunk(new MemoryStream(chunk), ref buffer, ref scratch, out byte type, out int length));
        Assert.Equal(GpuDumpFormat.ChunkRecords, type);
        Assert.True(raw.AsSpan().SequenceEqual(buffer.AsSpan(0, length)));
    }

    /// <summary>
    /// A Zstandard chunk (codec 2, the recorder's fast codec while recording) reads back as written, next to Brotli and
    /// stored ones in the same file; cut inside it, the reader stops at the chunks before it (a capture whose process
    /// died while recording keeps them). Dumps written before the codec (Brotli and stored only) read as before.
    /// </summary>
    [Fact]
    public void AZstdChunkReadsBackNextToBrotliAndStoredOnesAndACutOneEndsTheFile()
    {
        byte[] raw = new byte[1 << 20];
        for (int i = 0; i < raw.Length; i += 64)
        {
            raw[i] = (byte)(i >> 6);
        }

        var file = new MemoryStream();
        byte[]? scratch = null;
        GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkRecords, raw, GpuDumpFormat.CodecBrotli, 2, ref scratch);
        long zstdAt = file.Length;
        GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkRecords, raw, GpuDumpFormat.CodecZstd, GpuDumpRecorder.FastLevel, ref scratch);
        long zstdEnd = file.Length;
        GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkRecords, raw, 0, ref scratch);
        byte[] bytes = file.ToArray();
        Assert.Equal(GpuDumpFormat.CodecZstd, bytes[zstdAt + 9]);
        Assert.True(zstdEnd - zstdAt < raw.Length / 4, $"the Zstandard chunk took {zstdEnd - zstdAt} bytes for {raw.Length}");

        byte[] buffer = [];
        byte[]? readScratch = null;
        var input = new MemoryStream(bytes);
        for (int chunk = 0; chunk < 3; chunk++)
        {
            Assert.True(GpuDumpCodec.ReadChunk(input, ref buffer, ref readScratch, out byte type, out int length), $"chunk {chunk} did not read");
            Assert.Equal(GpuDumpFormat.ChunkRecords, type);
            Assert.True(raw.AsSpan().SequenceEqual(buffer.AsSpan(0, length)), $"chunk {chunk} reads other bytes");
        }

        Assert.False(GpuDumpCodec.ReadChunk(input, ref buffer, ref readScratch, out _, out _));
        // cut inside the Zstandard chunk: the Brotli one before it reads, then the file ends
        var cut = new MemoryStream(bytes[..(int)(zstdAt + (zstdEnd - zstdAt) / 2)]);
        Assert.True(GpuDumpCodec.ReadChunk(cut, ref buffer, ref readScratch, out _, out _));
        Assert.False(GpuDumpCodec.ReadChunk(cut, ref buffer, ref readScratch, out _, out _));
    }

    /// <summary>
    /// The recompression at the stop of a recording (several threads, <see cref="GpuDumpReader.Recompress(string, string, int, int, Action{GpuDumpHeader})"/>)
    /// writes the same file as the serial replay-gpu --recompress, whatever the number of threads and the chunks' codecs
    /// (Zstandard, Brotli, stored), and may add keys to the end summary only.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(8)]
    public void TheParallelRecompressionWritesTheSameFileAsTheSerialOne(int threads)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vitasharp-recompress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string input = Path.Combine(dir, "in.vsgd");
            var rnd = new Random(5);
            using (FileStream file = File.Create(input))
            {
                GpuDumpCodec.WriteFileHeader(file, new GpuDumpHeader { ["title-id"] = "TEST00000" });
                byte[]? scratch = null;
                for (int chunk = 0; chunk < 7; chunk++)
                {
                    byte[] raw = new byte[(chunk + 1) * 40_000];
                    for (int i = 0; i < raw.Length; i += 16)
                    {
                        raw[i] = (byte)rnd.Next(4);
                    }

                    byte codec = chunk % 3 == 0 ? GpuDumpFormat.CodecZstd : GpuDumpFormat.CodecBrotli;
                    GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkRecords, raw, codec, chunk % 3 == 2 ? 0 : 1, ref scratch);
                }

                var endSummary = new GpuDumpHeader { ["frames"] = "7" };
                GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkEnd, System.Text.Encoding.UTF8.GetBytes(endSummary.Text), GpuDumpFormat.CodecZstd, 1, ref scratch);
            }

            string serial = Path.Combine(dir, "serial.vsgd");
            string parallel = Path.Combine(dir, "parallel.vsgd");
            GpuDumpReader.Recompress(input, serial, 2);
            (int chunks, _, _) = GpuDumpReader.Recompress(input, parallel, 2, threads);
            Assert.Equal(8, chunks);
            Assert.True(File.ReadAllBytes(serial).AsSpan().SequenceEqual(File.ReadAllBytes(parallel)), $"{threads} threads wrote another file");

            string amended = Path.Combine(dir, "amended.vsgd");
            GpuDumpReader.Recompress(input, amended, 2, threads, s => s["recorded-bytes"] = "123");
            GpuDumpHeader? summary = null;
            using (FileStream file = File.OpenRead(amended))
            {
                GpuDumpCodec.ReadFileHeader(file, out _);
                byte[] buffer = [];
                byte[]? scratch = null;
                while (GpuDumpCodec.ReadChunk(file, ref buffer, ref scratch, out byte type, out int length))
                {
                    if (type == GpuDumpFormat.ChunkEnd)
                    {
                        summary = GpuDumpHeader.Parse(System.Text.Encoding.UTF8.GetString(buffer, 0, length));
                    }
                }
            }

            Assert.NotNull(summary);
            Assert.Equal("7", summary!["frames"]);
            Assert.Equal("123", summary["recorded-bytes"]);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Recording allocates nothing per uniform block once the window is full: the recorder runs on the GPU worker,
    /// where AC III Liberation's ~14 MB of uniform blocks per frame used to be a new array each (about 15 MB/frame of
    /// garbage while a capture recorded, with gen2 collections that pause the guest threads too).
    /// </summary>
    [Fact]
    public void EncodingUniformBlocksAllocatesNothingOnceTheWindowIsFull()
    {
        var rnd = new Random(12);
        var codec = new GpuDumpCodec();
        var body = new DumpBuffer(64 << 20);
        var defs = new DumpBuffer();
        var rec = new DumpBuffer(1 << 16);
        byte[] uniforms = new byte[4096];
        byte[] fragment = new byte[256];
        DrawCommand d = Draw(uniforms, fragment, 0x81400000);
        void WriteDraws(int count)
        {
            for (int i = 0; i < count; i++)
            {
                rnd.NextBytes(uniforms); // every block new: inline, a new entry in the window
                fragment[i % fragment.Length]++; // a small change: a delta
                defs.Clear();
                rec.Clear();
                codec.Write(d, defs, rec);
                body.Append(rec);
            }
        }

        WriteDraws(UniformWindow); // fills the window (2 blocks per draw)
        body.Clear();
        long before = ThreadAllocations.Start();
        WriteDraws(1000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 4096, $"{allocated} bytes allocated for 1000 draws (2000 uniform blocks, {1000 * (4096 + 256)} bytes of them)");
    }
}
