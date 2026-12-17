using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_INDEX_RANGE_MEMO=1: the kick of a held scene reads an index buffer once, and again only when its pages may have
/// been written. What is counted is the index bytes read, never the time. Whatever the game does to the memory, the vertices
/// copied are the ones the indices name at the kick. The order of writes and sweeps is forced here.
/// </summary>
[Collection("guest")]
public sealed class IndexRangeMemoTests : IDisposable
{
    private const ushort Stride = 16;
    private const uint Page = GuestMemory.PageSize;
    private const uint VertexBytes = 0x4000;
    private readonly GuestMemoryFixture _fixture;
    private readonly HleHarness _h;
    private readonly bool _pageCopies = GeometrySnapshot.PageCopies;
    private readonly bool _remember = GeometrySnapshot.RememberIndexRanges;
    private readonly bool _carry = GeometrySnapshot.CarryIndexRanges;

    public IndexRangeMemoTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        GeometrySnapshot.PageCopies = true; // before the harness writes guest memory, as at the emulator's start
        GeometrySnapshot.RememberIndexRanges = true;
        _h = new HleHarness(fixture, "index-range-memo");
    }

    public void Dispose()
    {
        GpuDumpRecorder.TapEnabled = false;
        GeometrySnapshot.Current = null;
        GeometrySnapshot.TestAfterIndexSearch = null;
        _h.Dispose();
        GeometrySnapshot.CarryIndexRanges = _carry;
        GeometrySnapshot.RememberIndexRanges = _remember;
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x1DE6,
        Info = Info(),
        Attributes = [new GxmVertexAttribute(0, 0, 3, 3, 0)],
        Streams = [new GxmVertexStream(Stride, 0)],
    };

    private static GxmProgramInfo Info()
    {
        var program = new GxpProgram(new byte[0xC0], 0x81000000u);
        (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(program);
        return new GxmProgramInfo { Address = 0x81000000u, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = 0, CubeSamplers = 0 };
    }

    /// <summary>Page-aligned memory with a page of its own on each side.</summary>
    private uint Pages(uint pages) => (_h.Alloc((pages + 3) * Page) + 2 * Page - 1) & ~(Page - 1);

    private static void WriteIndices(uint address, params ushort[] values)
    {
        for (uint i = 0; i < values.Length; i++)
        {
            GuestMemory.Write(address + i * 2, values[i]);
        }
    }

    private DrawCommand Draw(uint indices, uint count, bool index32 = false)
    {
        var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = count, Index32 = index32 };
        draw.Streams[0] = _h.Alloc(VertexBytes);
        return draw;
    }

    /// <summary>Two sweeps: the writes up to here are older than the grace of any stamp read from now on.</summary>
    private static void Settle()
    {
        DirtyPages.Sweep();
        DirtyPages.Sweep();
    }

    /// <summary>Kicks the draws; the index bytes the kick read.</summary>
    private static long Kick(params List<DrawCommand> draws)
    {
        long before = IndexRangeStats.KickReadBytes;
        Assert.NotNull(GeometrySnapshot.Take(draws));
        return IndexRangeStats.KickReadBytes - before;
    }

    private static bool HasVertex(DrawCommand draw, uint vertex) => draw.Geometry!.TryGet(draw.Streams[0] + vertex * Stride, Stride, out _);

    private static void Release(params DrawCommand[] draws)
    {
        foreach (DrawCommand draw in draws)
        {
            draw.ReleaseUniforms();
        }
    }

    /// <summary>Fails without the change: 6 bytes read per draw, 36 in all.</summary>
    [Fact]
    public void AnIndexBufferIsReadOnce()
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand first = Draw(indices, 3), second = Draw(indices, 3);
        Settle();
        long read = 0;
        for (int scene = 0; scene < 3; scene++)
        {
            read += Kick(first, second);
            Assert.True(HasVertex(first, 8) && HasVertex(second, 8));
            Release(first, second);
            DirtyPages.Sweep();
        }

        Assert.Equal(6, read);
    }

    /// <summary>The game rewrites the buffer between two scenes, with the mark swept or not: the new vertices are copied, then
    /// the buffer is known again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARewrittenBufferIsReadAgain(bool swept)
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Kick(draw);
        Release(draw);
        WriteIndices(indices, 2, 900, 4);
        if (swept)
        {
            DirtyPages.Sweep();
        }

        Assert.Equal(6, Kick(draw));
        Assert.True(HasVertex(draw, 900));
        Release(draw);
        Settle();
        Kick(draw);
        Release(draw);
        Assert.Equal(0, Kick(draw));
        Assert.True(HasVertex(draw, 900));
        Release(draw);
    }

    /// <summary>Another thread of the game rewrites the buffer between two kicks, its mark swept or not.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABufferRewrittenByAnotherThreadIsReadAgain(bool swept)
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Kick(draw);
        Release(draw);
        Assert.Equal(0, Kick(draw));
        Release(draw);
        var writer = new Thread(() => WriteIndices(indices, 2, 900, 4));
        writer.Start();
        writer.Join();
        if (swept)
        {
            DirtyPages.Sweep();
        }

        Assert.Equal(6, Kick(draw));
        Assert.True(HasVertex(draw, 900));
        Release(draw);
    }

    /// <summary>The write comes after a known range was taken and before the copy: the range does not go with the draw to the
    /// GPU worker (it is not the one of the copied indices), and the next kick reads the buffer.</summary>
    [Fact]
    public void AKnownRangeRewrittenBeforeTheCopyIsNotCarried()
    {
        GeometrySnapshot.CarryIndexRanges = true;
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Kick(draw);
        Release(draw);
        Assert.Equal(0, Kick(draw));
        Assert.Equal((2u, 8u), Carried(draw));
        Release(draw);

        GeometrySnapshot.TestAfterIndexSearch = () => WriteIndices(indices, 2, 900, 4);
        Assert.Equal(0, Kick(draw));
        Assert.Null(Carried(draw));
        Release(draw);
        GeometrySnapshot.TestAfterIndexSearch = null;
        Assert.Equal(6, Kick(draw));
        Assert.True(HasVertex(draw, 900));
        Release(draw);
    }

    private static (uint Lowest, uint Highest)? Carried(DrawCommand draw)
    {
        GeometrySnapshot.Current = draw.Geometry;
        bool carried = draw.TryGetIndexRange(out uint lowest, out uint highest);
        GeometrySnapshot.Current = null;
        return carried ? (lowest, highest) : null;
    }

    /// <summary>Two processes with other indices at the same address, kicked in turns by one thread: each has its own range,
    /// and a write in one of them is seen there.</summary>
    [Fact]
    public void EachAddressSpaceHasItsOwnRange()
    {
        if (!_fixture.Memory.SeparateSpaces)
        {
            return; // this host has one space for all
        }

        const uint Size = 8 * Page;
        AddressSpace other = _fixture.Memory.CreateSpace("index ranges");
        uint start = _fixture.FreeUserRange(Size);
        try
        {
            Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "first"));
            WriteIndices(start, 1, 5, 3);
            using (AddressSpace.Use(other))
            {
                Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "second", exclusive: false));
                WriteIndices(start, 1, 700, 3);
            }

            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = start, IndexCount = 3 };
            draw.Streams[0] = start + Page;
            Settle();
            for (int scene = 0; scene < 3; scene++)
            {
                long expected = scene == 0 ? 6 : 0;
                Assert.Equal(expected, Kick(draw));
                Assert.True(HasVertex(draw, 5));
                Assert.False(HasVertex(draw, 700));
                Release(draw);
                using (AddressSpace.Use(other))
                {
                    Assert.Equal(expected, Kick(draw));
                    Assert.True(HasVertex(draw, 700));
                    Release(draw);
                }
            }

            using (AddressSpace.Use(other))
            {
                WriteIndices(start, 1, 900, 3);
                Assert.Equal(6, Kick(draw));
                Assert.True(HasVertex(draw, 900));
                Release(draw);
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

    /// <summary>A save state load puts other indices in the memory (<see cref="GuestMemory.RestoreContents"/>), and so does memory
    /// freed and allocated again: the range known before is not used, also when the marks were swept since.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoadedStateOrNewMemoryIsReadAgain(bool swept)
    {
        const uint Size = 8 * Page;
        uint start = _fixture.FreeUserRange(Size);
        Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "index buffer"));
        try
        {
            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = start, IndexCount = 3 };
            draw.Streams[0] = start + Page;
            WriteIndices(start, 1, 900, 3);
            byte[] state = _fixture.Memory.CopyContents(_fixture.Memory.FindBlock(start)!, out bool wordPages);
            WriteIndices(start, 1, 5, 3);
            Known(draw);

            _fixture.Memory.RestoreContents(_fixture.Memory.FindBlock(start)!, state, wordPages);
            SettleIf(swept);
            Assert.Equal(6, Kick(draw));
            Assert.True(HasVertex(draw, 900));
            Release(draw);
            Known(draw);

            _fixture.Memory.Free(start);
            Assert.Equal(start, _fixture.Memory.TryAllocAt(start, Size, "index buffer"));
            SettleIf(swept);
            Assert.Equal(6, Kick(draw)); // zeros
            Assert.False(HasVertex(draw, 900));
            Release(draw);
        }
        finally
        {
            _fixture.Memory.Free(start);
        }
    }

    /// <summary>Kicks until the draw's range is known.</summary>
    private static void Known(DrawCommand draw)
    {
        Settle();
        Kick(draw);
        Release(draw);
        Assert.Equal(0, Kick(draw));
        Release(draw);
    }

    private static void SettleIf(bool swept)
    {
        if (swept)
        {
            Settle();
        }
    }

    /// <summary>A store into the last bytes of the page before reaches into the first index.</summary>
    [Fact]
    public void AStoreAcrossThePageStartCounts()
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Kick(draw);
        Release(draw);
        GuestMemory.W32(indices - 2, 900u << 16);
        Assert.Equal(6, Kick(draw));
        Assert.True(HasVertex(draw, 900));
        Release(draw);
    }

    /// <summary>A page handed out to the HLE may be written at any time without a mark: its indices are always read.</summary>
    [Fact]
    public void AHandedOutPageIsAlwaysRead()
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DirtyPages.MarkHandedOut(indices, 6);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Assert.Equal(6, Kick(draw));
        Release(draw);
        Assert.Equal(6, Kick(draw));
        Release(draw);
    }

    /// <summary>Parts of one buffer, and the same bytes as 16 and as 32 bit indices, are different buffers.</summary>
    [Fact]
    public void EachPartAndFormatHasItsOwnRange()
    {
        uint indices = Pages(1);
        WriteIndices(indices, 5, 0, 7, 0, 600, 0);
        DrawCommand whole = Draw(indices, 6), part = Draw(indices, 3), wide = Draw(indices, 3, index32: true);
        Settle();
        Assert.Equal(12 + 6 + 12, Kick(whole, part, wide));
        Release(whole, part, wide);
        Assert.Equal(0, Kick(whole, part, wide));
        Assert.True(HasVertex(whole, 600) && HasVertex(wide, 600));
        Release(whole, part, wide);
    }

    /// <summary>A new record of handed-out pages (an emulator started again in the process) forgets all; without one, and while
    /// a GPU dump records the memory read, every buffer is read.</summary>
    [Fact]
    public void WithoutTheRecordOrWithADumpEveryBufferIsRead()
    {
        uint indices = Pages(1);
        WriteIndices(indices, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        Kick(draw);
        Release(draw);
        DirtyPages.TrackHandedOut = true;
        Assert.Equal(6, Kick(draw));
        Release(draw);
        GpuDumpRecorder.TapEnabled = true;
        Assert.Equal(6, Kick(draw));
        GpuDumpRecorder.TapEnabled = false;
        Release(draw);
        GeometrySnapshot.PageCopies = false;
        Assert.Equal(6, Kick(draw));
        Release(draw);
        Assert.Equal(6, Kick(draw));
        Release(draw);
    }

    /// <summary>More buffers than the memo keeps: each scene still has the vertices of its own indices, and the kicks allocate
    /// nothing once the pools are warm.</summary>
    [Fact]
    public void ManyBuffersStayRight()
    {
        const int Buffers = 5000;
        uint indices = Pages(4);
        uint vertices = _h.Alloc(VertexBytes);
        var draws = new List<DrawCommand>();
        for (uint i = 0; i < Buffers; i++)
        {
            WriteIndices(indices + i * 2, (ushort)(i % 900));
            var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices + i * 2, IndexCount = 1 };
            draw.Streams[0] = vertices;
            draws.Add(draw);
        }

        Settle();
        for (int scene = 0; scene < 2; scene++)
        {
            GeometrySnapshot.Take(draws);
            Assert.All(draws, static draw => Assert.True(HasVertex(draw, GuestMemory.Read<ushort>(draw.IndexAddress))));
            Release([.. draws]);
        }

        DrawCommand one = draws[0];
        List<DrawCommand> few = [one];
        GeometrySnapshot.Take(few);
        Release(one);
        long before = GC.GetAllocatedBytesForCurrentThread();
        GeometrySnapshot.Take(few);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Release(one);
    }

    [Fact]
    public void TheLogSaysWhetherItIsOn()
    {
        Assert.Contains($"{EnvVars.IndexRangeMemo} on", MeasureKeys.Line(null));
        Assert.Contains($"{EnvVars.IndexRangeMemo} on", IndexRangeStats.Line(1));
        GeometrySnapshot.RememberIndexRanges = false;
        Assert.Contains($"{EnvVars.IndexRangeMemo} off", MeasureKeys.Line(null));
        Assert.Equal(Environment.GetEnvironmentVariable(EnvVars.IndexRangeMemo)?.Trim() == "1", _remember); // off unless asked
    }
}
