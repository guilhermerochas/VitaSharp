using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The copy by page (<see cref="GeometrySnapshot.PageCopies"/>): the geometry copy of a held scene starts from the copy an earlier scene left in the pool
/// and copies only the pages written since (FIFA 13 on the phone: 7.8 MB per held scene, 95 % of it the bytes of the
/// scene before). Whatever wrote the memory, and whenever the dirty pages were swept around the write, the draws read the
/// bytes a whole copy would hold. The renderer sweeps the marks every frame; here the tests do.
/// </summary>
[Collection("guest")]
public sealed class GeometrySnapshotDeltaTests : IDisposable
{
    private const uint Page = GuestMemory.PageSize;
    private const ushort Stride = 16;
    private readonly GuestMemoryFixture _fixture;
    private readonly HleHarness _h;
    private readonly bool _pageCopies = GeometrySnapshot.PageCopies;

    public GeometrySnapshotDeltaTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        GeometrySnapshot.PageCopies = true; // before the harness writes guest memory, as at the emulator's start
        _h = new HleHarness(fixture, "geometry-snapshot-delta");
    }

    public void Dispose()
    {
        GeometrySnapshot.VerifyPages = DirtyPages.Verify;
        _h.Dispose();
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0xDE17A,
        Info = Info(),
        Attributes = [new GxmVertexAttribute(0, 0, 3, 3, 0)],
        Streams = [new GxmVertexStream(Stride, 0)],
    };

    private static GxmProgramInfo Info()
    {
        byte[] data = new byte[0xC0];
        var program = new GxpProgram(data, 0x81000000u);
        (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(program);
        return new GxmProgramInfo { Address = 0x81000000u, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = 0, CubeSamplers = 0 };
    }

    /// <summary>Page-aligned guest memory holding <paramref name="seed"/>'s pattern.</summary>
    private uint Buffer(uint pages, uint seed)
    {
        uint block = _h.Alloc((pages + 1) * Page);
        uint buffer = (block + Page - 1) & ~(Page - 1);
        for (uint offset = 0; offset < pages * Page; offset += 4)
        {
            GuestMemory.Write(buffer + offset, (seed * 0x01000193u) ^ offset);
        }

        return buffer;
    }

    /// <summary>A draw whose copied range is [<paramref name="vertices"/>, + <paramref name="bytes"/>) (and its own
    /// indices): 32-bit indices 0 and the last vertex, with the 32 bytes the snapshot reads from that vertex on.</summary>
    private DrawCommand Draw(uint vertices, uint bytes)
    {
        uint indices = _h.Alloc(4 * Page) + 2 * Page; // away from other ranges: never merged with one
        GuestMemory.Write(indices, 0u);
        GuestMemory.Write(indices + 4, (bytes - 32) / Stride);
        var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = 2, Index32 = true };
        draw.Streams[0] = vertices;
        return draw;
    }

    /// <summary>Two sweeps: the writes up to here are older than the grace of any copy made from now on.</summary>
    private static void Settle()
    {
        DirtyPages.Sweep();
        DirtyPages.Sweep();
    }

    private static void Release(GeometrySnapshot snapshot, List<DrawCommand> scene)
    {
        foreach (DrawCommand draw in scene)
        {
            draw.Geometry = null;
            snapshot.Release();
        }
    }

    /// <summary>A held scene: kicked, its copy compared with guest memory (what a whole copy holds), its draws run.
    /// Returns the bytes copied.</summary>
    private static long Kick(List<DrawCommand> scene)
    {
        long before = GeometrySnapshot.CopiedBytes;
        GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
        long copied = GeometrySnapshot.CopiedBytes - before;
        AssertWhole(snapshot, scene);
        Release(snapshot, scene);
        return copied;
    }

    private static void AssertWhole(GeometrySnapshot snapshot, List<DrawCommand> scene)
    {
        foreach (DrawCommand draw in scene)
        {
            Assert.True(snapshot.TryGet(draw.IndexAddress, 8, out ReadOnlySpan<byte> indices));
            Assert.True(indices.SequenceEqual(GuestMemory.ReadSpan(draw.IndexAddress, 8)), "the indices are not the kick's");
            int length = (int)(GuestMemory.Read<uint>(draw.IndexAddress + 4) * Stride) + 32;
            Assert.True(snapshot.TryGet(draw.Streams[0], length, out ReadOnlySpan<byte> vertices));
            int same = vertices.CommonPrefixLength(GuestMemory.ReadSpan(draw.Streams[0], length));
            Assert.True(same == length, $"the copy differs from guest memory at byte 0x{same:X} of 0x{length:X}");
        }
    }

    private static uint CopiedWord(GeometrySnapshot snapshot, uint address)
    {
        Assert.True(snapshot.TryGet(address, 4, out ReadOnlySpan<byte> word));
        return BitConverter.ToUInt32(word);
    }

    [Fact]
    public void OnlyTheWrittenPagesOfAHeldSceneAreCopiedAgain()
    {
        uint buffer = Buffer(64, 1);
        List<DrawCommand> scene = [Draw(buffer, 64 * Page)];
        Settle();
        long first = Kick(scene);
        Assert.True(first >= 64 * Page, $"the first held scene copied {first} bytes");
        DirtyPages.Sweep();
        GuestMemory.Fill(buffer + 20 * Page + 64, 0x5A, 1024);
        long second = Kick(scene);
        Assert.True(second <= 3 * Page, $"one page of 64 written: {second / 1024} KB copied, the first scene {first / 1024} KB");
        Assert.True(second >= Page);
        Settle();
        Kick(scene); // the write is as recent as the copy before (one sweep of grace)
        Settle();
        Assert.Equal(0, Kick(scene));
    }

    [Fact]
    public void WithTheSwitchOffEveryRangeIsCopiedWhole()
    {
        uint buffer = Buffer(64, 2);
        List<DrawCommand> scene = [Draw(buffer, 64 * Page)];
        Kick(scene);
        GeometrySnapshot.PageCopies = false;
        long kept = GeometrySnapshot.KeptBytes;
        for (int kick = 0; kick < 3; kick++)
        {
            Settle();
            Assert.True(Kick(scene) >= 64 * Page);
        }

        Assert.Equal(kept, GeometrySnapshot.KeptBytes);

        // a span handed out while the switch was off was not recorded: switched on again, no earlier copy counts
        Span<byte> handedOut = GuestMemory.Span(buffer + 5 * Page, 16);
        Settle();
        Kick(scene);
        GeometrySnapshot.PageCopies = true;
        handedOut.Fill(0x77);
        Settle();
        Assert.True(Kick(scene) >= 64 * Page);
    }

    /// <summary>A store marks the page it starts in: the page it reaches into is copied too, marked or swept.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStoreAcrossAPageEndCopiesBothPages(bool swept)
    {
        uint buffer = Buffer(16, 3);
        // the second scene starts at the page the store reaches into: the marked page is outside its ranges
        List<DrawCommand> whole = [Draw(buffer, 16 * Page)];
        List<DrawCommand> upper = [Draw(buffer + 8 * Page, 8 * Page)];
        ulong value = 0x1122_3344_5566_7788ul;
        foreach (List<DrawCommand> scene in new[] { whole, upper })
        {
            Settle();
            Kick(scene);
            Settle();
            Kick(scene);
            GuestMemory.Write(buffer + 8 * Page - 4, ++value << 24);
            if (swept)
            {
                DirtyPages.Sweep();
            }

            long copied = Kick(scene);
            Assert.True(copied is > 0 and <= 4 * Page, $"{copied} bytes copied");
        }
    }

    /// <summary>
    /// The hole a copy by page must not have: a writable span, reference or pointer marks its page when it is made, the
    /// marks are swept and scenes are kicked while the call is still busy (a decoder, a wait), and only then the data
    /// lands, unmarked. The next kick copies it, however many sweeps went by.
    /// </summary>
    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 5)]
    [InlineData(1, 5)]
    [InlineData(2, 5)]
    [InlineData(3, 5)]
    public void DataThatLandsLongAfterItsMarkIsCopied(int writer, int scenesMeanwhile)
    {
        uint buffer = Buffer(16, 4);
        uint target = buffer + 6 * Page + 128;
        List<DrawCommand> scene = [Draw(buffer, 16 * Page)];
        Settle();
        Kick(scene);
        Span<byte> span = writer switch
        {
            0 => GuestMemory.Span(target, 16),
            1 => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref GuestMemory.Ref<uint>(target), 1)),
            2 => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref new Ptr<uint>(target).Value, 1)),
            _ => new Ptr<byte>(target).AsSpan(16),
        };
        for (int i = 0; i < scenesMeanwhile; i++)
        {
            Settle();
            Kick(scene);
        }

        Settle();
        span.Fill(0xD7);
        GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
        Assert.Equal(0xD7D7_D7D7u, CopiedWord(snapshot, target));
        Release(snapshot, scene);
        Settle();
        Assert.True(Kick(scene) <= 2 * Page); // only the page handed out, from now on at every kick
    }

    /// <summary>A file read into a vertex buffer marks again once the data landed, also a short one: the new bytes are
    /// copied, and the buffer is static again after (a stadium's meshes come from files).</summary>
    [Fact]
    public void AVertexBufferReadFromAFileIsStaticAfterwards()
    {
        byte[] file = new byte[3 * Page + 100];
        new Random(5).NextBytes(file);
        string directory = Path.Combine(_h.Root, "ux0", "data");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "mesh.bin"), file);
        uint buffer = Buffer(16, 5);
        List<DrawCommand> scene = [Draw(buffer, 16 * Page)];
        Settle();
        Kick(scene);
        IoFileMgr io = _h.Module<IoFileMgr>();
        int read = 0, readAt = 0;
        _h.OnGuest(_ =>
        {
            int fd = io.sceIoOpen("ux0:data/mesh.bin", 1, 0);
            read = io.sceIoRead(fd, buffer + 4 * Page, 8 * Page);
            readAt = io.sceIoPread(fd, buffer + 12 * Page, Page, 64);
        });
        Assert.Equal(file.Length, read);
        Assert.Equal((int)Page, readAt);
        Assert.True(GuestMemory.ReadSpan(buffer + 4 * Page, read).SequenceEqual(file));
        Assert.True(Kick(scene) >= 4 * Page);
        Settle();
        Kick(scene);
        Settle();
        Assert.False(DirtyPages.IsHandedOut(buffer, 16 * Page));
        Assert.Equal(0, Kick(scene));
    }

    /// <summary>A writer that throws half way has marked what it wrote.</summary>
    [Fact]
    public void ABulkWriteThatThrowsMarksAgain()
    {
        uint buffer = Buffer(4, 6);
        Settle();
        Action write = () => WriteHalfAndThrow(buffer);
        Assert.Throws<IOException>(write);
        Assert.True(DirtyPages.MarkedNow(buffer, 2 * Page));
        Assert.False(DirtyPages.MarkedNow(buffer + 2 * Page, Page));
    }

    private static void WriteHalfAndThrow(uint buffer)
    {
        using var landing = new DirtyPages.BulkWrite(buffer, (int)(2 * Page));
        Span<byte> target = landing.Span;
        Settle();
        target[..8].Fill(1);
        throw new IOException();
    }

    /// <summary>The renderer writes the words a shader stored without marking them (its own mirror keeps them): the
    /// copy of a later scene has them.</summary>
    [Fact]
    public void WordsAShaderStoredAreCopied()
    {
        uint buffer = Buffer(8, 7);
        List<DrawCommand> scene = [Draw(buffer, 8 * Page)];
        Settle();
        Kick(scene);
        Settle();
        Kick(scene);
        byte[] stored = GuestMemory.ReadSpan(buffer + 3 * Page, (int)Page).ToArray();
        stored.AsSpan(256, 64).Fill(0x99);
        Assert.Equal(64, VulkanRenderer.PublishStored(stored, buffer + 3 * Page, DirtyPages.Epoch + 1));
        Assert.True(Kick(scene) <= 2 * Page);
    }

    /// <summary>Two held scenes a frame: each finds its own copy, and one written page is copied for its scene only.</summary>
    [Fact]
    public void AlternatingScenesKeepTheirOwnCopies()
    {
        List<DrawCommand> shadow = [Draw(Buffer(32, 8), 32 * Page)];
        uint mainBuffer = Buffer(48, 9);
        List<DrawCommand> main = [Draw(mainBuffer, 48 * Page)];
        long late = 0;
        for (int frame = 0; frame < 12; frame++)
        {
            Settle();
            GeometrySnapshot first = GeometrySnapshot.Take(shadow)!;
            GuestMemory.Write(mainBuffer + (uint)frame * Page, (uint)frame);
            long before = GeometrySnapshot.CopiedBytes;
            GeometrySnapshot second = GeometrySnapshot.Take(main)!; // both in flight
            long copied = GeometrySnapshot.CopiedBytes - before;
            AssertWhole(first, shadow);
            AssertWhole(second, main);
            Release(first, shadow);
            Release(second, main);
            if (frame >= 4)
            {
                late += copied;
            }
        }

        Assert.True(late <= 8 * 4 * Page, $"8 frames with one written page each copied {late / 1024} KB");
    }

    [Fact]
    public void HeldPagesAreOnByDefaultOnThePhoneOnly()
    {
        Assert.True(GpuWorkerDefaults.HeldPages(phone: true));
        Assert.False(GpuWorkerDefaults.HeldPages(phone: false)); // the desktop copies every range whole
    }

    /// <summary>The state at start is the system's: the variable that used to force it has no effect.</summary>
    [Theory]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData(null)]
    public void TheStateAtStartIsTheSystemsWhateverTheOldVariableSays(string? value)
    {
        const string OldVariable = "VITASHARP_" + "GXM_HELD_PAGES";
        string? before = Environment.GetEnvironmentVariable(OldVariable);
        try
        {
            GeometrySnapshot.PageCopies = false;
            Environment.SetEnvironmentVariable(OldVariable, value);
            GeometrySnapshot.InitPageCopies();
            Assert.Equal(GpuWorkerDefaults.Phone, GeometrySnapshot.PageCopies);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OldVariable, before);
        }
    }

    /// <summary>A pool with one large array and two scenes that need it, one run before the other is kicked: neither takes
    /// the other's copy again and again because it is the only one with room.</summary>
    [Fact]
    public void TwoScenesDoNotTakeTheOnlyLargeCopyFromEachOther()
    {
        const int Held = 8; // as many as the pool keeps: none is free below
        var held = new List<(GeometrySnapshot Snapshot, List<DrawCommand> Scene)>();
        for (int i = 0; i < Held + 3; i++)
        {
            List<DrawCommand> small = [Draw(Buffer(1, (uint)i + 40), Page)];
            held.Add((GeometrySnapshot.Take(small)!, small));
        }

        for (int i = Held; i < held.Count; i++)
        {
            Release(held[i].Snapshot, held[i].Scene); // the pool: three small arrays made here
        }

        List<DrawCommand> shadow = [Draw(Buffer(40, 60), 40 * Page)];
        List<DrawCommand> main = [Draw(Buffer(48, 61), 48 * Page)];
        Settle();
        long late = 0;
        for (int frame = 0; frame < 8; frame++)
        {
            long copied = Kick(shadow) + Kick(main);
            if (frame >= 2)
            {
                late += copied;
            }
        }

        for (int i = 0; i < Held; i++)
        {
            Release(held[i].Snapshot, held[i].Scene);
        }

        Assert.True(late == 0, $"two unchanged scenes copied {late / 1024} KB in six frames");
    }

    /// <summary>Ranges that grow, shrink, move and come back, with and without room beside the kept ones.</summary>
    [Fact]
    public void RangesThatGrowShrinkAndMoveAreServedWhole()
    {
        var random = new Random(10);
        uint[] buffers = [Buffer(24, 11), Buffer(24, 12), Buffer(24, 13), Buffer(24, 14)];
        DrawCommand[] draws = [.. buffers.Select(buffer => Draw(buffer, 24 * Page))];
        var alive = new Queue<(GeometrySnapshot Snapshot, int Draws)>();
        for (int kick = 0; kick < 300; kick++)
        {
            if (alive.Count > 2)
            {
                ReleaseDraws(alive.Dequeue());
            }

            var scene = new List<DrawCommand>();
            for (int i = 0; i < draws.Length; i++)
            {
                if (random.Next(5) == 0)
                {
                    continue;
                }

                if (random.Next(3) == 0)
                {
                    draws[i].Streams[0] = buffers[i] + ((uint)random.Next(0, 10 * (int)Page) & ~15u);
                    GuestMemory.Write(draws[i].IndexAddress + 4, (uint)random.Next(1, 13 * (int)Page / Stride));
                }

                if (random.Next(2) == 0)
                {
                    GuestMemory.Write(buffers[i] + ((uint)random.Next(0, 23 * (int)Page) & ~3u), random.NextInt64());
                }

                scene.Add(draws[i]);
            }

            if (random.Next(3) != 0)
            {
                DirtyPages.Sweep();
            }

            if (GeometrySnapshot.Take(scene) is { } snapshot)
            {
                AssertWhole(snapshot, scene);
                alive.Enqueue((snapshot, scene.Count));
            }
        }

        while (alive.Count > 0)
        {
            ReleaseDraws(alive.Dequeue());
        }
    }

    private static void ReleaseDraws((GeometrySnapshot Snapshot, int Draws) done)
    {
        for (int i = 0; i < done.Draws; i++)
        {
            done.Snapshot.Release();
        }
    }

    /// <summary>
    /// Stores running against sweeps and kicks: a word published before a kick is in its copy. The writer stores a count
    /// into every page in turn and publishes it after; the kick reads the published count first. A fast core stores over a
    /// billion counts a second, so the count passes 2^32 during the kicks: the second case does it at once.
    /// </summary>
    [Theory]
    [InlineData(8u)]
    [InlineData(uint.MaxValue - 5_000_000)]
    public void StoresConcurrentWithSweepsAreNotMissed(uint firstCount)
    {
        const uint Pages = 8;
        uint buffer = Buffer(Pages, 15);
        for (uint back = 1; back <= Pages; back++)
        {
            uint count = firstCount - back;
            GuestMemory.Write(buffer + (count % Pages) * Page, count);
        }

        List<DrawCommand> scene = [Draw(buffer, Pages * Page)];
        uint published = firstCount - 1;
        bool stop = false;
        var writer = new Thread(() =>
        {
            for (uint count = firstCount; !Volatile.Read(ref stop); count++)
            {
                GuestMemory.Write(buffer + (count % Pages) * Page, count);
                Volatile.Write(ref published, count);
            }
        });
        var sweeper = new Thread(() =>
        {
            while (!Volatile.Read(ref stop))
            {
                DirtyPages.Sweep();
            }
        });
        writer.Start();
        sweeper.Start();
        string? missed = null;
        try
        {
            for (int kick = 0; kick < 2000 && missed == null; kick++)
            {
                uint seen = Volatile.Read(ref published);
                GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
                for (uint back = 0; back < Pages; back++)
                {
                    uint count = seen - back;
                    uint copy = CopiedWord(snapshot, buffer + (count % Pages) * Page);
                    if ((int)(copy - count) < 0) // older than the count, also across 2^32
                    {
                        missed = $"kick {kick}: count {count} was stored before it, its copy has {copy}";
                    }
                }

                Release(snapshot, scene);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            writer.Join();
            sweeper.Join();
        }

        Assert.Null(missed);
        Settle();
        Kick(scene);
    }

    /// <summary>Two processes with other data at the same address: no copy of one serves the other.</summary>
    [Fact]
    public void ACopyOfAnotherAddressSpaceIsNotKept()
    {
        if (!_fixture.Memory.SeparateSpaces)
        {
            return;
        }

        const uint Size = 16 * Page;
        AddressSpace other = _fixture.Memory.CreateSpace("held scenes")!;
        uint start = _fixture.FreeUserRange(Size);
        try
        {
            Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "first"));
            FillProcess(start, Size, 0x11);
            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = start, IndexCount = 2, Index32 = true };
            draw.Streams[0] = start + Page;
            List<DrawCommand> scene = [draw];
            using (AddressSpace.Use(other))
            {
                Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "second", exclusive: false));
                FillProcess(start, Size, 0x22);
            }

            for (int frame = 0; frame < 4; frame++)
            {
                Settle();
                Kick(scene);
                using (AddressSpace.Use(other))
                {
                    Kick(scene);
                }
            }
        }
        finally
        {
            using (AddressSpace.Use(other))
            {
                _fixture.Memory.Free(start);
            }

            _fixture.Memory.Free(start);
            _fixture.Memory.ReleaseSpace(other);
        }
    }

    /// <summary>Indices 0 and the last vertex in the first page, <paramref name="value"/> in the vertices after it.</summary>
    private static void FillProcess(uint start, uint size, byte value)
    {
        GuestMemory.Fill(start, value, size);
        GuestMemory.Write(start, 0u);
        GuestMemory.Write(start + 4, (size - Page - 32) / Stride);
    }

    /// <summary>Video memory written by another process, or through a mirror address: marked elsewhere, copied here.</summary>
    [Fact]
    public void SharedMemoryWrittenThroughAnotherAddressIsCopied()
    {
        if (!_fixture.Memory.SeparateSpaces)
        {
            return;
        }

        const uint Size = 16 * Page;
        AddressSpace other = _fixture.Memory.CreateSpace("held scenes writer")!;
        uint video = _fixture.Memory.Alloc(Size, "held scene geometry", MemoryRegion.Cdram);
        uint mirror = 0;
        try
        {
            GuestMemory.Fill(video, 0x33, Size);
            List<DrawCommand> scene = [Draw(video, Size)];
            Settle();
            Kick(scene);
            Settle();
            Kick(scene);
            using (AddressSpace.Use(other))
            {
                GuestMemory.Write(video + 7 * Page, 0x4444_4444u);
            }

            Kick(scene);
            mirror = _fixture.Memory.AllocMirror(video, Size, "held scene mirror");
            Assert.NotEqual(0u, mirror);
            Settle();
            Kick(scene);
            Settle();
            Kick(scene);
            GuestMemory.Write(mirror + 9 * Page, 0x5555_5555u);
            Kick(scene);
        }
        finally
        {
            if (mirror != 0)
            {
                _fixture.Memory.Free(mirror);
            }

            _fixture.Memory.Free(video);
            _fixture.Memory.ReleaseSpace(other);
        }
    }

    /// <summary>A memory block freed and allocated again, then filled by a loaded save state.</summary>
    [Fact]
    public void MemoryRemappedOrLoadedFromAStateIsCopied()
    {
        const uint Size = 16 * Page;
        uint start = _fixture.FreeUserRange(Size);
        Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "held scene block"));
        try
        {
            GuestMemory.Fill(start, 0x66, Size);
            List<DrawCommand> scene = [Draw(start, Size)];
            byte[] state = _fixture.Memory.CopyContents(_fixture.Memory.FindBlock(start)!, out bool wordPages);
            Settle();
            Kick(scene);
            Settle();
            Kick(scene);
            _fixture.Memory.Free(start);
            Settle();
            Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "held scene block"));
            Settle();
            Kick(scene); // zeros
            Settle();
            Kick(scene);
            _fixture.Memory.RestoreContents(_fixture.Memory.FindBlock(start)!, state, wordPages);
            Settle();
            GeometrySnapshot snapshot = GeometrySnapshot.Take(scene)!;
            Assert.Equal(0x6666_6666u, CopiedWord(snapshot, start + 3 * Page));
            AssertWhole(snapshot, scene);
            Release(snapshot, scene);
        }
        finally
        {
            _fixture.Memory.Free(start);
        }
    }

    /// <summary>Thousands of held scenes, two in flight at each kick, a part of them at another address each time: no new
    /// snapshot, no new array, nothing allocated (an earlier reuse kept other snapshots alive: 4-6 GB).</summary>
    [Fact]
    public void ThousandsOfScenesAllocateNothingAndKeepThePool()
    {
        uint moving = Buffer(64, 17);
        DrawCommand pool = Draw(moving, 8 * Page);
        List<DrawCommand> scene = [Draw(Buffer(48, 16), 48 * Page), pool];
        var alive = new Queue<GeometrySnapshot>(8);
        long made = 0, arrays = 0, start = 0;
        for (int kick = 0; kick < 3000; kick++)
        {
            if (kick == 50)
            {
                made = GeometrySnapshot.Made;
                arrays = GeometrySnapshot.NewArrays;
                start = ThreadAllocations.Start();
            }

            pool.Streams[0] = moving + (uint)(kick % 7) * 8 * Page;
            GuestMemory.Write(pool.Streams[0] + 64, (uint)kick);
            DirtyPages.Sweep();
            alive.Enqueue(GeometrySnapshot.Take(scene)!);
            if (alive.Count == 3)
            {
                GeometrySnapshot done = alive.Dequeue();
                done.Release();
                done.Release(); // its two draws
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        while (alive.Count > 0)
        {
            Release(alive.Dequeue(), scene);
        }

        Assert.Equal(made, GeometrySnapshot.Made);
        Assert.Equal(arrays, GeometrySnapshot.NewArrays);
        Assert.Equal(0, allocated);
    }

    /// <summary>VITASHARP_TEXDIRTY=verify: a page kept although its memory changed with no write recorded is found,
    /// counted and copied; a recorded write is not reported.</summary>
    [Fact]
    public unsafe void VerifyFindsAnUnrecordedWrite()
    {
        GeometrySnapshot.VerifyPages = true;
        uint buffer = Buffer(8, 18);
        List<DrawCommand> scene = [Draw(buffer, 8 * Page)];
        Settle();
        Kick(scene);
        Settle();
        Kick(scene);
        long missed = GeometrySnapshot.MissedPages;
        GuestMemory.Write(buffer + Page, 1u);
        Kick(scene);
        Assert.Equal(missed, GeometrySnapshot.MissedPages);
        Settle();
        Kick(scene);
        Settle();
        *(uint*)GuestMemory.Ptr(buffer + 5 * Page) = 0xBAD0_BAD0u; // no mark: a writer the tracker does not know
        Kick(scene);
        Assert.Equal(missed + 1, GeometrySnapshot.MissedPages);
        Assert.Contains("verify:", GeometrySnapshot.PageText(1));
    }

    /// <summary>F8 (PERF held scenes): the cost of a held scene, average and worst, and what was kept, copied again and
    /// not found.</summary>
    [Fact]
    public void TheHeldScenesLineTellsWhatWasKept()
    {
        uint buffer = Buffer(16, 19);
        List<DrawCommand> scene = [Draw(buffer, 16 * Page)];
        GeometrySnapshot.PageText(1);
        Settle();
        Kick(scene);
        Settle();
        long kept = GeometrySnapshot.KeptBytes, written = GeometrySnapshot.WrittenBytes, unmatched = GeometrySnapshot.UnmatchedBytes;
        GuestMemory.Write(buffer + 8 * Page, 1u);
        Kick(scene);
        Assert.True(GeometrySnapshot.KeptBytes - kept >= 12 * Page);
        Assert.True(GeometrySnapshot.WrittenBytes - written >= Page);
        Assert.Equal(unmatched, GeometrySnapshot.UnmatchedBytes);
        string text = GeometrySnapshot.PageText(1);
        Assert.Matches(@"^\d+[.,]\d{3} ms per held scene, worst \d+[.,]\d{3} ms \(last 2 scenes\); by page \(\d+ scenes\): \d+ KB/frame kept, \d+ KB/frame copied again \(page written\), \d+ KB/frame copied again \(page handed out to the HLE\), \d+ KB/frame not in the earlier copy", text);
        GeometrySnapshot.PageCopies = false;
        Assert.EndsWith("(last 0 scenes); every range copied whole", GeometrySnapshot.PageText(1));
    }
}
