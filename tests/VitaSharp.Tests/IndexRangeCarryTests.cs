using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_INDEX_RANGE_CARRY=1: the lowest and highest index found at the kick of a held scene go with the draw to the GPU
/// worker, which read the same indices again for each of them (FIFA 13 on a phone: ~740 thousand a frame). Whatever the
/// game writes and whenever, the range a draw brings is the one of the indices its copy holds, or it brings none. The
/// order of the writes is forced (a hook between the search and the copy, sweeps made here), never timed.
/// </summary>
[Collection("guest")]
public sealed class IndexRangeCarryTests : IDisposable
{
    private const ushort Stride = 16;
    private const uint Page = GuestMemory.PageSize;
    private readonly HleHarness _h;
    private readonly bool _pageCopies = GeometrySnapshot.PageCopies;
    private readonly bool _carry = GeometrySnapshot.CarryIndexRanges;

    public IndexRangeCarryTests(GuestMemoryFixture fixture)
    {
        GeometrySnapshot.PageCopies = true; // before the harness writes guest memory, as at the emulator's start
        GeometrySnapshot.CarryIndexRanges = true;
        _h = new HleHarness(fixture, "index-range-carry");
    }

    public void Dispose()
    {
        GeometrySnapshot.Current = null;
        GeometrySnapshot.TestAfterIndexSearch = null;
        GpuDumpRecorder.TapEnabled = false;
        _h.Dispose();
        GeometrySnapshot.CarryIndexRanges = _carry;
        GeometrySnapshot.PageCopies = _pageCopies;
    }

    private static readonly GxmVertexProgram s_program = new()
    {
        Handle = 0x1DE5,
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

    /// <summary>Page-aligned memory with a page of its own on each side.</summary>
    private uint Pages(uint pages) => (_h.Alloc((pages + 3) * Page) + 2 * Page - 1) & ~(Page - 1);

    private static void WriteIndices(uint address, bool index32, params uint[] values)
    {
        for (uint i = 0; i < values.Length; i++)
        {
            if (index32)
            {
                GuestMemory.W32(address + i * 4, values[i]);
            }
            else
            {
                GuestMemory.Write(address + i * 2, (ushort)values[i]);
            }
        }
    }

    private DrawCommand Draw(uint indices, uint count, bool index32 = false, uint vertices = 0)
    {
        var draw = new DrawCommand { VertexProgram = s_program, IndexAddress = indices, IndexCount = count, Index32 = index32 };
        draw.Streams[0] = vertices == 0 ? _h.Alloc(0x4000) : vertices;
        return draw;
    }

    /// <summary>Two sweeps: the writes up to here are older than the grace of any stamp read from now on.</summary>
    private static void Settle()
    {
        DirtyPages.Sweep();
        DirtyPages.Sweep();
    }

    /// <summary>What the GPU worker gets from the draw while it executes it.</summary>
    private static (uint Low, uint High)? Brought(DrawCommand draw)
    {
        GeometrySnapshot.Current = draw.Geometry;
        bool brought = draw.TryGetIndexRange(out uint lowest, out uint highest);
        GeometrySnapshot.Current = null;
        return brought ? (lowest, highest) : null;
    }

    /// <summary>The range of the indices the draw's copy holds: what the worker finds without the switch.</summary>
    private static (uint Low, uint High) InCopy(DrawCommand draw)
    {
        uint size = draw.Index32 ? 4u : 2u;
        Assert.True(draw.Geometry!.TryGet(draw.IndexAddress, draw.IndexCount * size, out ReadOnlySpan<byte> bytes));
        uint low = uint.MaxValue, high = 0;
        for (int i = 0; i < bytes.Length; i += (int)size)
        {
            uint index = draw.Index32 ? BitConverter.ToUInt32(bytes[i..]) : BitConverter.ToUInt16(bytes[i..]);
            low = Math.Min(low, index);
            high = Math.Max(high, index);
        }

        return (low, high);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADrawOfAHeldSceneBringsTheRangeOfItsIndices(bool index32)
    {
        uint indices = Pages(1);
        WriteIndices(indices, index32, 9, 40, 3, 77, 12, 5);
        DrawCommand draw = Draw(indices, 6, index32);
        Settle();
        Assert.NotNull(GeometrySnapshot.Take([draw]));
        Assert.Equal((3u, 77u), Brought(draw));
        Assert.Equal((3u, 77u), InCopy(draw));
        draw.ReleaseUniforms();
    }

    /// <summary>The game reuses the buffer right after the kick, as the console allows: the worker draws the copy, and the
    /// range is the copy's.</summary>
    [Fact]
    public void IndicesRewrittenAfterTheKickDoNotChangeTheRange()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        GeometrySnapshot.Take([draw]);
        WriteIndices(indices, false, 100, 200, 150);
        DirtyPages.Sweep();
        Assert.Equal((2u, 8u), InCopy(draw));
        Assert.Equal((2u, 8u), Brought(draw));
        draw.ReleaseUniforms();
    }

    /// <summary>Another thread writes the indices between the search and the copy: the copy holds the new ones, the range
    /// found is the old ones'. Also when the mark of that write was swept before the kick ended.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndicesRewrittenBetweenTheSearchAndTheCopyLeaveTheRangeToTheWorker(bool swept)
    {
        uint indices = Pages(1), untouched = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        WriteIndices(untouched, false, 1, 6, 5);
        DrawCommand rewritten = Draw(indices, 3), kept = Draw(untouched, 3);
        Settle();
        GeometrySnapshot.TestAfterIndexSearch = () =>
        {
            WriteIndices(indices, false, 100, 200, 150);
            if (swept)
            {
                DirtyPages.Sweep();
            }
        };
        GeometrySnapshot.Take([rewritten, kept]);
        Assert.Equal((100u, 200u), InCopy(rewritten));
        Assert.Null(Brought(rewritten));
        Assert.Equal((1u, 6u), Brought(kept)); // its neighbour in the same kick
        rewritten.ReleaseUniforms();
        kept.ReleaseUniforms();
    }

    /// <summary>Indices written in the same frame, not swept yet: the marks cannot tell that write from one during the kick, so
    /// the worker reads them; once swept and older than the grace, the draw brings the new range.</summary>
    [Fact]
    public void IndicesChangedBetweenTwoDrawsGiveEachSceneItsOwnRange()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        GeometrySnapshot.Take([draw]);
        Assert.Equal((2u, 8u), Brought(draw));
        draw.ReleaseUniforms();

        WriteIndices(indices, false, 30, 20, 25);
        GeometrySnapshot.Take([draw]);
        Assert.Equal((20u, 30u), InCopy(draw));
        Assert.Null(Brought(draw));
        draw.ReleaseUniforms();

        Settle();
        GeometrySnapshot.Take([draw]);
        Assert.Equal((20u, 30u), Brought(draw));
        draw.ReleaseUniforms();
    }

    [Fact]
    public void TwoDrawsSharingAnIndexBufferBringTheRangeOfTheirOwnPart()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 5, 6, 7, 50, 60, 70);
        DrawCommand whole = Draw(indices, 6), first = Draw(indices, 3), second = Draw(indices + 6, 3);
        Settle();
        GeometrySnapshot.Take([whole, first, second]);
        Assert.Equal((5u, 70u), Brought(whole));
        Assert.Equal((5u, 7u), Brought(first));
        Assert.Equal((50u, 70u), Brought(second));
        foreach (DrawCommand draw in new[] { whole, first, second })
        {
            draw.ReleaseUniforms();
        }
    }

    /// <summary>A store into the last bytes of the page before reaches into the first index: that page's mark counts.</summary>
    [Fact]
    public void AWriteCrossingIntoTheIndexPageLeavesTheRangeToTheWorker()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        GeometrySnapshot.TestAfterIndexSearch = () => GuestMemory.W32(indices - 2, 0x00FF0000u);
        GeometrySnapshot.Take([draw]);
        Assert.Null(Brought(draw));
        draw.ReleaseUniforms();
    }

    /// <summary>A command taken from the pool again, behind a snapshot object taken from its own pool again, does not inherit
    /// the range of the draw before.</summary>
    [Fact]
    public void AReusedCommandDoesNotInheritTheRange()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        GeometrySnapshot first = GeometrySnapshot.Take([draw])!;
        Assert.Equal((2u, 8u), Brought(draw));
        draw.ReleaseUniforms();
        Assert.Null(Brought(draw));
        GeometrySnapshot.TestAfterIndexSearch = () => WriteIndices(indices, false, 100, 200, 150);
        GeometrySnapshot second = GeometrySnapshot.Take([draw])!;
        Assert.Same(first, second);
        Assert.Null(Brought(draw));
        draw.ReleaseUniforms();
    }

    /// <summary>Cases the worker reads itself: the switch off (the desktop), the record of handed-out pages off, a draw whose
    /// copy is not the one being read, and a GPU dump recording (it stores the memory the backend reads).</summary>
    [Fact]
    public void OutsideTheCaseTheWorkerReadsTheIndices()
    {
        uint indices = Pages(1);
        WriteIndices(indices, false, 2, 8, 4);
        DrawCommand draw = Draw(indices, 3);
        Settle();
        GeometrySnapshot.Take([draw]);
        Assert.False(draw.TryGetIndexRange(out _, out _), "no copy is being read on this thread");
        GpuDumpRecorder.TapEnabled = true;
        Assert.Null(Brought(draw));
        GpuDumpRecorder.TapEnabled = false;
        Assert.Equal((2u, 8u), Brought(draw));
        draw.ReleaseUniforms();

        GeometrySnapshot.CarryIndexRanges = false;
        GeometrySnapshot.Take([draw]);
        Assert.Null(Brought(draw));
        draw.ReleaseUniforms();

        GeometrySnapshot.CarryIndexRanges = true;
        GeometrySnapshot.PageCopies = false;
        GeometrySnapshot.Take([draw]);
        Assert.Null(Brought(draw));
        draw.ReleaseUniforms();
    }

    [Fact]
    public void AKickKeepingTheRangesAllocatesNothing()
    {
        uint indices = Pages(4);
        var draws = new List<DrawCommand>();
        uint vertices = _h.Alloc(0x4000);
        for (uint i = 0; i < 300; i++)
        {
            WriteIndices(indices + i * 6, false, i % 50, i % 50 + 1, i % 50 + 2);
            draws.Add(Draw(indices + i * 6, 3, vertices: vertices));
        }

        Settle();
        long allocated = 0;
        for (int kick = 0; kick < 8; kick++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            GeometrySnapshot.Take(draws);
            long made = GC.GetAllocatedBytesForCurrentThread() - before;
            allocated += kick < 4 ? 0 : made; // the pools and the scratch arrays are made in the first kicks
            Assert.All(draws, draw => Assert.NotNull(Brought(draw)));
            foreach (DrawCommand draw in draws)
            {
                draw.ReleaseUniforms();
            }
        }

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void TheMeasureLinesSayTheState()
    {
        GeometrySnapshot.CarryIndexRanges = true;
        Assert.Contains($"{EnvVars.IndexRangeCarry} on", MeasureKeys.Line(null));
        Assert.Contains($"{EnvVars.IndexRangeCarry} on", IndexRangeStats.Line(1));
        GeometrySnapshot.CarryIndexRanges = false;
        Assert.Contains($"{EnvVars.IndexRangeCarry} off", MeasureKeys.Line(null));
        Assert.Contains($"{EnvVars.IndexRangeCarry} off", IndexRangeStats.Line(1));
        Assert.Equal(Environment.GetEnvironmentVariable(EnvVars.IndexRangeCarry)?.Trim() == "1", _carry); // off unless asked
    }
}
