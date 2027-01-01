using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_GXM_HELD_SHARE=1 (<see cref="HeldKickShare"/>): the uniform copies of a held scene's kick are shared with
/// the GPU worker that waits in the queue (here: for the display to release the scene's buffer). On the console the
/// vertex phase reads that memory at the kick and the game writes its next frame there once sceGxmEndScene returns, so
/// whoever copies a chunk, every byte is copied before the kick returns. The order between the threads is forced with
/// events; nothing depends on the host's clock (the long waits are only hang guards).
/// </summary>
[Collection("guest")]
public sealed class GxmHeldKickSharedCopyTests : IDisposable
{
    private const int PaletteBytes = 4096, DefaultBytes = 64, BlockBytes = PaletteBytes + DefaultBytes;
    private const int Draws = 256, VertexBytes = 4096, Stride = 16, IndexRoom = 0x100;
    private const uint Vertices = VertexBytes / Stride - 8; // the copy ends a few bytes past the last vertex

    /// <summary>Only a guard against a hang.</summary>
    private static readonly TimeSpan s_hangGuard = TimeSpan.FromMinutes(2);

    private static readonly GxpProgram s_program = new(new byte[0xC0], 0x81000000u);

    private readonly bool _savedEnabled = HeldKickShare.Enabled, _savedSplit = ShaderGenerator.SplitUniformSlots;
    private readonly HleHarness _h;
    private readonly Gxm _gxm;
    private readonly uint _sync;
    private readonly GxmSyncObject _syncObject;
    private readonly GxmFragmentProgram _fragmentProgram = new() { Handle = 0x5678, Info = Info([], 0) };
    private readonly uint _palettes, _geometry;
    private readonly Action<List<DrawCommand>, int, int, bool>? _savedCopyChunk;
    private GxmVertexProgram _vertexProgram;

    public GxmHeldKickSharedCopyTests(GuestMemoryFixture fixture)
    {
        _h = new HleHarness(fixture, "held-kick-shared-copy");
        HeldKickShare.Enabled = true;
        ShaderGenerator.SplitUniformSlots = false;
        _gxm = _h.Module<Gxm>();
        uint parameters = _h.Alloc(0x14), handleOut = _h.Word(0);
        GuestMemory.W32(parameters + 4, 2);
        Assert.Equal(0, Call(_gxm, "sceGxmInitialize", parameters));
        Assert.Equal(0, Call(_gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(handleOut)));
        _sync = GuestMemory.R32(handleOut);
        _syncObject = _gxm.SyncObjectForTests(_sync)!;
        Queue.DisplayHoldTimeoutMs = int.MaxValue;
        _h.Emu.Running = true; // an ended session releases every scene at once
        _vertexProgram = VertexProgram();
        _savedCopyChunk = HeldKickShare.CopyChunk;
        _palettes = _h.Alloc(Draws * PaletteBytes);
        _geometry = _h.Alloc(Draws * (VertexBytes + IndexRoom));
    }

    public void Dispose()
    {
        HeldKickShare.WorkerTookChunk = null;
        HeldKickShare.BeforeGuestChunks = null;
        HeldKickShare.WorkerCopiedChunk = null;
        HeldKickShare.CopyChunk = _savedCopyChunk;
        Release();
        _h.Emu.Running = false;
        Call(_gxm, "sceGxmTerminate");
        _h.Dispose();
        HeldKickShare.Enabled = _savedEnabled;
        ShaderGenerator.SplitUniformSlots = _savedSplit;
    }

    private GpuQueue Queue => _h.Emu.Gpu;

    private static long WorkerChunks => Interlocked.Read(ref DrawCopyStats.HeldWorkerChunks);

    private static GxmProgramInfo Info(List<UniformBufferSlot> slots, int bytes) => new()
    {
        Address = 0x81000000u,
        Program = s_program,
        UniformSlots = slots,
        UniformBytes = bytes,
        TexturesUsed = 0,
        CubeSamplers = 0,
    };

    /// <summary>A program reading a palette (buffer 0, a split slot when split slots are on) and the default buffer.</summary>
    private static GxmVertexProgram VertexProgram() => new()
    {
        Handle = 0x1234,
        Info = Info([new(0, 0, PaletteBytes, Split: 0) { CompactOffset = -1 }, new(14, PaletteBytes, DefaultBytes) { CompactOffset = 0 }], BlockBytes),
        Attributes = [new GxmVertexAttribute(0, 0, 3, 3, 0)],
        Streams = [new GxmVertexStream(Stride, 0)],
    };

    private uint Palette(int draw) => _palettes + (uint)draw * PaletteBytes;

    private uint Indices(int draw) => _geometry + (uint)draw * (VertexBytes + IndexRoom);

    private static uint PaletteWord(uint frame, int draw, int word) => (frame << 24) + (uint)(draw * PaletteBytes / 4 + word);

    private static uint VertexWord(uint frame, int draw, int word) => (frame << 24) + 0x800000 + (uint)(draw * VertexBytes / 4 + word);

    /// <summary>The game writes a frame: every word of the palettes and vertices says the frame and where it is.</summary>
    private void WriteFrame(uint frame)
    {
        for (int draw = 0; draw < Draws; draw++)
        {
            Span<uint> palette = GuestMemory.Span<uint>(Palette(draw), PaletteBytes / 4);
            for (int i = 0; i < palette.Length; i++)
            {
                palette[i] = PaletteWord(frame, draw, i);
            }

            uint indices = Indices(draw);
            GuestMemory.Write(indices, (ushort)0);
            GuestMemory.Write(indices + 2, (ushort)1);
            GuestMemory.Write(indices + 4, (ushort)(Vertices - 1));
            Span<uint> vertices = GuestMemory.Span<uint>(indices + IndexRoom, VertexBytes / 4);
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i] = VertexWord(frame, draw, i);
            }
        }
    }

    /// <summary>A scene of <see cref="Draws"/> draws queued behind <paramref name="hold"/>, as sceGxmDraw leaves them.</summary>
    private SceneGate Scene(DisplayHold hold)
    {
        var gate = new SceneGate { Hold = hold, HoldGeneration = hold.Generation, HeldDraws = [] };
        for (int i = 0; i < Draws; i++)
        {
            uint indices = Indices(i);
            var draw = new DrawCommand
            {
                VertexProgram = _vertexProgram,
                FragmentProgram = _fragmentProgram,
                UniformsLate = true,
                Scene = gate,
                IndexAddress = indices,
                IndexCount = 3,
            };
            draw.Streams[0] = indices + IndexRoom;
            draw.VertexUniformAddrs[0] = Palette(i);
            using (UniformArena.Access())
            {
                draw.UniformChunk = UniformArena.Rent(BlockBytes, out int offset, clear: false);
                draw.VertexUniformsOffset = offset;
                draw.VertexUniformsLength = BlockBytes;
                draw.VertexUniformSpan.Fill(0xCD); // an earlier slice's bytes
            }

            gate.HeldDraws.Add(draw);
        }

        return gate;
    }

    /// <summary>Every draw holds frame <paramref name="frame"/>'s palette (in its block, or its split slot) and vertices.</summary>
    private static void AssertCopied(DrawCommand[] draws, uint frame)
    {
        using (UniformArena.Access())
        {
            for (int d = 0; d < draws.Length; d++)
            {
                Span<byte> bytes = ShaderGenerator.SplitUniformSlots ? draws[d].SplitSpan(0) : draws[d].VertexUniformSpan[..PaletteBytes];
                Assert.True(bytes.Length >= PaletteBytes, $"draw {d}: no palette copy ({bytes.Length} bytes)");
                ReadOnlySpan<uint> palette = MemoryMarshal.Cast<byte, uint>(bytes[..PaletteBytes]);
                for (int i = 0; i < palette.Length; i++)
                {
                    if (palette[i] != PaletteWord(frame, d, i))
                    {
                        Assert.Fail($"draw {d}: palette word {i} is 0x{palette[i]:X8}, not frame {frame}'s");
                    }
                }
            }
        }

        for (int d = 0; d < draws.Length; d++)
        {
            Assert.NotNull(draws[d].Geometry);
            Assert.True(draws[d].Geometry!.TryGet(draws[d].Streams[0], Vertices * Stride, out ReadOnlySpan<byte> copy));
            ReadOnlySpan<uint> vertices = MemoryMarshal.Cast<byte, uint>(copy);
            for (int i = 0; i < vertices.Length; i++)
            {
                if (vertices[i] != VertexWord(frame, d, i))
                {
                    Assert.Fail($"draw {d}: vertex word {i} is 0x{vertices[i]:X8}, not frame {frame}'s");
                }
            }
        }
    }

    private static void Drop(DrawCommand[] draws)
    {
        foreach (DrawCommand draw in draws)
        {
            draw.Geometry?.Release();
            draw.Geometry = null;
            draw.ReleaseUniforms();
        }
    }

    /// <summary>The worker waits for the display to release the scene's buffer; with <paramref name="waitForIt"/>, it
    /// is in that wait when this returns (a kick can share its copies with it).</summary>
    private DisplayHold HoldTheWorker(bool waitForIt = true)
    {
        lock (_syncObject)
        {
            _syncObject.Queued++;
        }

        DisplayHold hold = _gxm.WaitForDisplayRelease(_sync)!;
        if (waitForIt)
        {
            Until(() => Queue.HeldKickShare.WorkerWaiting, "the worker is not waiting for the display");
        }

        return hold;
    }

    private void Release()
    {
        lock (_syncObject)
        {
            _syncObject.Released = _syncObject.Queued;
            Monitor.PulseAll(_syncObject);
        }

        Queue.DisplayReleased();
    }

    private static void Until(Func<bool> condition, string what)
    {
        Assert.True(SpinWait.SpinUntil(condition, s_hangGuard), what);
    }

    /// <summary>The kick waits, before it takes the chunks left, for the worker to have taken one (it is waiting at
    /// the hold, so it takes one once woken): the serial path takes none.</summary>
    [Fact]
    public void TheWorkerWaitingAtTheHoldCopiesPartOfTheKick()
    {
        DisplayHold hold = HoldTheWorker();
        long before = WorkerChunks;
        int took = 0;
        HeldKickShare.WorkerTookChunk = () => Interlocked.Increment(ref took);
        HeldKickShare.BeforeGuestChunks = () => Until(() => Volatile.Read(ref took) > 0, "the worker took no chunk");
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        _gxm.SnapshotHeldDraws(gate);
        WriteFrame(2);
        long byWorker = WorkerChunks - before;
        Assert.False(hold.Done, "the scene ran before the display released its buffer");
        Assert.True(byWorker > 0, $"the worker waiting at the hold copied {byWorker} of the kick's chunks: the game's thread copied them all");
        AssertCopied(draws, 1);
        Drop(draws);
    }

    /// <summary>The worker is still copying its chunk when the game's thread has done the rest: the kick returns only
    /// after it, so the game's write right after the kick is not in any draw.</summary>
    [Fact]
    public async Task AWriteRightAfterTheKickIsNotSeen()
    {
        DisplayHold hold = HoldTheWorker();
        using var took = new ManualResetEventSlim();
        using var copy = new ManualResetEventSlim();
        int chunks = 0;
        HeldKickShare.WorkerTookChunk = () =>
        {
            if (Interlocked.Increment(ref chunks) == 1)
            {
                took.Set();
                copy.Wait(s_hangGuard);
            }
        };
        HeldKickShare.BeforeGuestChunks = () => took.Wait(s_hangGuard);
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        var kick = Task.Run(() => _gxm.SnapshotHeldDraws(gate));
        Until(() => Queue.HeldKickShare.GuestWaits || kick.IsCompleted, "the game's thread neither waited nor returned");
        bool returnedBeforeTheWorker = kick.IsCompleted && took.IsSet;
        copy.Set();
        await kick.WaitAsync(s_hangGuard);
        WriteFrame(2); // the game goes on once sceGxmEndScene returned
        Assert.False(returnedBeforeTheWorker, "sceGxmEndScene returned while the worker was still copying its chunk");
        AssertCopied(draws, 1);
        Drop(draws);
    }

    /// <summary>The worker is busy in another command, not waiting: the game's thread copies every chunk itself.</summary>
    [Fact]
    public async Task ABusyWorkerLeavesTheWholeCopyToTheKick()
    {
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        Queue.Submit(new CallbackCommand
        {
            Action = () =>
            {
                inside.Set();
                leave.Wait(s_hangGuard);
            },
        });
        Assert.True(inside.Wait(s_hangGuard));
        DisplayHold hold = HoldTheWorker(waitForIt: false);
        long before = WorkerChunks;
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        await Task.Run(() => _gxm.SnapshotHeldDraws(gate)).WaitAsync(s_hangGuard);
        WriteFrame(2);
        Assert.Equal(before, WorkerChunks);
        AssertCopied(draws, 1);
        leave.Set();
        Drop(draws);
    }

    /// <summary>Killzone's large buffers (bone palettes) in split slots of the vertex program: the worker's chunks fill
    /// them too, and no stage is left with an empty split slot.</summary>
    [Fact]
    public void VertexSplitSlotsAreFilledByBothThreads()
    {
        ShaderGenerator.SplitUniformSlots = true;
        _vertexProgram = VertexProgram();
        DisplayHold hold = HoldTheWorker();
        long missing = Interlocked.Read(ref DrawCopyStats.MissingSplits);
        int took = 0;
        HeldKickShare.WorkerTookChunk = () => Interlocked.Increment(ref took);
        HeldKickShare.BeforeGuestChunks = () => Until(() => Volatile.Read(ref took) > 0, "the worker took no chunk");
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        _gxm.SnapshotHeldDraws(gate);
        WriteFrame(2);
        Assert.Equal(missing, Interlocked.Read(ref DrawCopyStats.MissingSplits));
        AssertCopied(draws, 1);
        Drop(draws);
    }

    /// <summary>The switch off: the game's thread copies everything, no chunk is published.</summary>
    [Fact]
    public void TheSwitchOffCopiesAsBefore()
    {
        HeldKickShare.Enabled = false;
        DisplayHold hold = HoldTheWorker();
        long chunks = Interlocked.Read(ref DrawCopyStats.HeldChunks), worker = WorkerChunks;
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        _gxm.SnapshotHeldDraws(gate);
        WriteFrame(2);
        Assert.Equal((chunks, worker), (Interlocked.Read(ref DrawCopyStats.HeldChunks), WorkerChunks));
        AssertCopied(draws, 1);
        Drop(draws);
    }

    /// <summary>The display releases the buffer at any moment of the kicks: a held kick keeps its frame whole.</summary>
    [Fact]
    public async Task KicksAndReleasesInAnyOrderKeepEveryFrame()
    {
        for (uint frame = 1; frame <= 20; frame++)
        {
            DisplayHold hold = HoldTheWorker(waitForIt: false);
            WriteFrame(frame);
            SceneGate gate = Scene(hold);
            DrawCommand[] draws = [.. gate.HeldDraws!];
            int spins = (int)(frame * 997 % 4000);
            var release = Task.Run(() =>
            {
                Thread.SpinWait(spins);
                Release();
            });
            // the worker passes the hold before the kick or after it: then the draws read the guest memory themselves
            _gxm.SnapshotHeldDraws(gate);
            bool held = draws[0].Geometry != null;
            WriteFrame(frame + 1);
            if (held)
            {
                AssertCopied(draws, frame);
            }

            await release.WaitAsync(s_hangGuard);
            Until(() => hold.Done, "the hold did not end");
            Drop(draws);
        }
    }

    /// <summary>The game's thread allocates nothing in a shared kick (after the first ones filled the pools). Its block
    /// cache is made once per thread at its first copy: a kick on the serial path makes it first, as the worker may take
    /// every chunk of the measured kicks' predecessors.</summary>
    [Fact]
    public void ASharedKickAllocatesNothing()
    {
        DisplayHold hold = HoldTheWorker();
        WriteFrame(1);
        HeldKickShare.Enabled = false;
        SceneGate warmUp = Scene(hold);
        DrawCommand[] warmUpDraws = [.. warmUp.HeldDraws!];
        _gxm.SnapshotHeldDraws(warmUp);
        Drop(warmUpDraws);
        HeldKickShare.Enabled = true;
        long allocated = -1;
        for (int round = 0; round < 3; round++)
        {
            SceneGate gate = Scene(hold);
            DrawCommand[] draws = [.. gate.HeldDraws!];
            long before = ThreadAllocations.Start();
            _gxm.SnapshotHeldDraws(gate);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Drop(draws);
        }

        Assert.Equal(0, allocated);
    }

    /// <summary>F8 / last.log: the held kicks' chunks by the worker and the kick's wall time, per frame.</summary>
    [Fact]
    public void TheReportSaysTheWorkersChunksAndTheKickWall()
    {
        long millisecond = System.Diagnostics.Stopwatch.Frequency / 1000;
        long[] last = [millisecond, 10, 3, 1024, 0], now = [21 * millisecond, 90, 43, 1024 + 10 * 512 * 1024, 3 * millisecond];
        string text = DrawCopyStats.HeldKickText(now, last, 10).Replace(',', '.');
        Assert.Equal("; held kick: 40 of 80 chunks by the worker (512 KB a frame). kick wall 2.000 ms. game thread waited for the worker 0.300 ms", text);
    }

    /// <summary>Draws for the share alone (<see cref="HeldKickShare"/> without Gxm): each chunk copy marks its draws.</summary>
    private static List<DrawCommand> MarkedDraws(int count)
    {
        var draws = new List<DrawCommand>(count);
        for (int i = 0; i < count; i++)
        {
            draws.Add(new DrawCommand { UniformsLate = true });
        }

        return draws;
    }

    private static void MarkChunk(List<DrawCommand> draws, int start, int end, bool worker)
    {
        for (int i = start; i < end; i++)
        {
            draws[i].UniformsLate = false;
        }
    }

    /// <summary>The processes of a session (the system's shell over a game) share one GPU queue and so one share, each
    /// with its own Gxm and holds: a second kick while one is inside the share copies serially and leaves the first
    /// one's chunks alone.</summary>
    [Fact]
    public async Task ASecondKickWhileTheShareIsInUseCopiesSerially()
    {
        var share = new HeldKickShare();
        HeldKickShare.CopyChunk = MarkChunk;
        using var inside = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        List<DrawCommand> first = MarkedDraws(64), second = MarkedDraws(64);
        Task<bool> firstKick = Task.Run(() => share.TryRun(first, _ =>
        {
            inside.Set();
            goOn.Wait(s_hangGuard);
        }, out _, out _, out _));
        Assert.True(inside.Wait(s_hangGuard));
        bool secondShared = share.TryRun(second, static _ => { }, out _, out _, out _);
        goOn.Set();
        Assert.True(await firstKick.WaitAsync(s_hangGuard));
        Assert.False(secondShared, "the second kick took the share while the first one was in it");
        Assert.All(first, static draw => Assert.False(draw.UniformsLate, "a draw of the first kick was not copied"));
    }

    /// <summary>A copy that fails on the game's thread leaves the share free and empty: the next kick shares again.</summary>
    [Fact]
    public void AFailedCopyOnTheGameThreadLeavesTheShareFree()
    {
        var share = new HeldKickShare();
        HeldKickShare.CopyChunk = static (_, _, _, _) => throw new InvalidOperationException("copy failed");
        Assert.Throws<InvalidOperationException>(() => share.TryRun(MarkedDraws(96), static _ => { }, out _, out _, out _));
        Assert.False(share.HasWork, "chunks of the failed kick are left for the worker");
        HeldKickShare.CopyChunk = MarkChunk;
        List<DrawCommand> next = MarkedDraws(96);
        Assert.True(share.TryRun(next, static _ => { }, out _, out _, out _), "the share stayed taken after the failure");
        Assert.All(next, static draw => Assert.False(draw.UniformsLate));
    }

    /// <summary>A copy that fails on the worker: the kick returns and the worker still passes the hold when the display
    /// releases the buffer (no hold left forever).</summary>
    [Fact]
    public void AFailedCopyOnTheWorkerStillPassesTheHold()
    {
        Action<List<DrawCommand>, int, int, bool> copy = HeldKickShare.CopyChunk!;
        HeldKickShare.CopyChunk = (draws, start, end, worker) =>
        {
            if (worker)
            {
                throw new InvalidOperationException("worker copy failed");
            }

            copy(draws, start, end, worker);
        };
        DisplayHold hold = HoldTheWorker();
        int took = 0;
        HeldKickShare.WorkerTookChunk = () => Interlocked.Increment(ref took);
        HeldKickShare.BeforeGuestChunks = () => Until(() => Volatile.Read(ref took) > 0, "the worker took no chunk");
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        _gxm.SnapshotHeldDraws(gate);
        WriteFrame(2);
        AssertCopied(draws, 1);
        Assert.False(hold.Done, "the scene ran before the display released its buffer");
        Release();
        Until(() => hold.Done, "the worker never passed the hold after its failed copy");
        Drop(draws);
    }

    /// <summary>VITASHARP_UB_LATE=0: Gxm installs no chunk copy; the kick copies serially.</summary>
    [Fact]
    public void WithoutAChunkCopyTheKickCopiesSerially()
    {
        HeldKickShare.CopyChunk = null;
        DisplayHold hold = HoldTheWorker();
        long chunks = Interlocked.Read(ref DrawCopyStats.HeldChunks);
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        _gxm.SnapshotHeldDraws(gate);
        WriteFrame(2);
        Assert.Equal(chunks, Interlocked.Read(ref DrawCopyStats.HeldChunks));
        AssertCopied(draws, 1);
        Drop(draws);
    }

    /// <summary>The worker copied its chunk but has not counted it yet: the kick still waits for it.</summary>
    [Fact]
    public async Task TheKickWaitsUntilTheWorkersChunkIsCounted()
    {
        DisplayHold hold = HoldTheWorker();
        using var copied = new ManualResetEventSlim();
        using var count = new ManualResetEventSlim();
        int chunks = 0;
        HeldKickShare.WorkerCopiedChunk = () =>
        {
            if (Interlocked.Increment(ref chunks) == 1)
            {
                copied.Set();
                count.Wait(s_hangGuard);
            }
        };
        HeldKickShare.BeforeGuestChunks = () => copied.Wait(s_hangGuard);
        WriteFrame(1);
        SceneGate gate = Scene(hold);
        DrawCommand[] draws = [.. gate.HeldDraws!];
        var kick = Task.Run(() => _gxm.SnapshotHeldDraws(gate));
        Until(() => Queue.HeldKickShare.GuestWaits || kick.IsCompleted, "the game's thread neither waited nor returned");
        bool returnedEarly = kick.IsCompleted && copied.IsSet;
        count.Set();
        await kick.WaitAsync(s_hangGuard);
        Assert.False(returnedEarly, "sceGxmEndScene returned before the worker's chunk counted as done");
        AssertCopied(draws, 1);
        Drop(draws);
    }
}
