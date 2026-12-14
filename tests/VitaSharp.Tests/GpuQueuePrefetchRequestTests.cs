using System.Collections.Concurrent;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// With the prefetch on the GPU worker, which thread prefetches a draw (<see cref="PrefetchRequests"/>). FIFA 13 (Android,
/// 12/12): 1.2-1.3 ms a frame on the render thread for ~580 prefetches that nearly all repeat an earlier request. The
/// first draw of a combination is prefetched on the game's thread at its submission, even while the GPU thread is stuck
/// inside a command (a present, a shader wait); the repeated ones are not, the GPU worker prefetches them before they run.
/// </summary>
public sealed class GpuQueuePrefetchRequestTests
{
    private const int Repeats = 30;

    private readonly record struct Asked(GpuCommand Command, bool OnGameThread);

    /// <summary>Records who asked for each command; its first present holds the GPU thread until it is released.</summary>
    private sealed class HeldBackend : IGpuBackend
    {
        private readonly int _gameThread = Environment.CurrentManagedThreadId;
        public readonly ConcurrentQueue<Asked> Prefetched = new();
        public readonly ConcurrentQueue<string> Errors = new();
        public readonly ManualResetEventSlim Held = new(), Release = new();

        public int GameDraws => Prefetched.Count(a => a.OnGameThread && a.Command is DrawCommand);
        public int WorkerDraws => Prefetched.Count(a => !a.OnGameThread && a.Command is DrawCommand);

        public void Prefetch(GpuCommand command) => Prefetched.Enqueue(new Asked(command, Environment.CurrentManagedThreadId == _gameThread));

        public void Execute(GpuCommand command)
        {
            if (command is FinishCommand)
            {
                Held.Set();
                Release.Wait();
            }
            else if (command is DrawCommand && !Prefetched.Any(a => ReferenceEquals(a.Command, command)))
            {
                Errors.Enqueue("a draw ran before its prefetch");
            }
        }

        public void Idle()
        {
        }

        public void Dispose()
        {
        }
    }

    private static GxmProgramInfo Info(bool fragment, byte seed)
    {
        byte[] data = new byte[0xC0];
        data[0x14] = fragment ? (byte)1 : (byte)0;
        data[0xBF] = seed;
        var program = new GxpProgram(data, 0x81000000u + seed);
        (List<UniformBufferSlot>? slots, int bytes) = ShaderGenerator.UniformLayout(program);
        return new GxmProgramInfo { Address = 0x81000000u + seed, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = fragment ? 0b1001u : 0 };
    }

    private static readonly GxmProgramInfo s_vertexInfo = Info(false, 1), s_fragmentInfo = Info(true, 2);

    private static GxmVertexProgram Vertex() => new() { Handle = 0x1234, Info = s_vertexInfo, Attributes = [], Streams = [] };

    private static GxmFragmentProgram Fragment() => new() { Handle = 0x5678, Info = s_fragmentInfo };

    private static readonly GxmVertexProgram s_vertex = Vertex();
    private static readonly GxmFragmentProgram s_fragment = Fragment();

    private static DrawCommand Draw(Action<DrawCommand>? change = null)
    {
        var draw = new DrawCommand { VertexProgram = s_vertex, FragmentProgram = s_fragment, IndexCount = 3 };
        draw.State.Front = SideState.Default;
        draw.State.Back = SideState.Default;
        draw.FragmentTextures[0] = new GxmTextureDesc(0, 0x0C000000, 0x81200000, 0);
        draw.FragmentTextures[3] = new GxmTextureDesc(0, 0x0C000000, 0x81300000, 0);
        change?.Invoke(draw);
        return draw;
    }

    private static BeginSceneCommand Scene(uint colorFormat) => new()
    {
        Width = 64,
        Height = 64,
        Color = new ColorSurfaceInfo(0x81400000, 64, 64, 64, colorFormat, 0, false, 0),
    };

    /// <summary>A queue in the worker mode with its GPU thread held inside a command, the scene begun and one draw
    /// submitted.</summary>
    private static (GpuQueue Queue, HeldBackend Backend) HeldQueue()
    {
        var queue = new GpuQueue { PrefetchOnWorker = true };
        var backend = new HeldBackend();
        queue.Backend = backend;
        queue.Submit(new FinishCommand());
        Assert.True(backend.Held.Wait(120_000), "the GPU thread never reached the command that holds it");
        queue.Submit(Scene(0x10));
        queue.Submit(Draw());
        Assert.Equal(1, backend.GameDraws);
        return (queue, backend);
    }

    private static void End(GpuQueue queue, HeldBackend backend)
    {
        backend.Release.Set();
        queue.WaitIdle();
        Assert.Empty(backend.Errors);
        queue.Backend = null;
        queue.Dispose();
    }

    /// <summary>The repeated draws cost the game's thread no prefetch, whatever does not enter the request (texture address,
    /// vertices, stencil reference); the worker asks for each of them once, before it runs.</summary>
    [Fact]
    public void ARepeatedDrawIsNotPrefetchedOnTheGameThread()
    {
        (GpuQueue queue, HeldBackend backend) = HeldQueue();
        for (uint i = 1; i <= Repeats; i++)
        {
            uint n = i;
            queue.Submit(Draw(d =>
            {
                d.FragmentTextures[0] = new GxmTextureDesc(0, 0x0C000000, 0x82000000 + n * 0x100, 0);
                d.FragmentTextures[7] = new GxmTextureDesc(0, n << 24, 0, 0); // a unit the program does not read
                d.IndexAddress = n;
                d.State.Front.Stencil.Ref = (byte)n;
            }));
        }

        Assert.Equal(1, backend.GameDraws);
        Assert.Equal(0, backend.WorkerDraws);
        End(queue, backend);
        Assert.Equal(1, backend.GameDraws);
        Assert.Equal(Repeats, backend.WorkerDraws);
        Assert.Equal(Repeats + 1, backend.Prefetched.Where(a => a.Command is DrawCommand).Select(a => a.Command).Distinct().Count());
    }

    /// <summary>Each draw that asks for something new is prefetched at once on the game's thread, with the GPU thread held:
    /// another texture format, state, primitive, program; its repetition is not.</summary>
    [Fact]
    public void ANewRequestIsPrefetchedAtOnceWhileTheGpuThreadIsHeld()
    {
        (GpuQueue queue, HeldBackend backend) = HeldQueue();
        GxmFragmentProgram otherFragment = Fragment();
        GxmVertexProgram otherVertex = Vertex();
        Action<DrawCommand>[] changes =
        [
            d => d.FragmentTextures[0] = new GxmTextureDesc(0, 0x1B000000, 0x81200000, 0),
            d => d.FragmentTextures[3] = new GxmTextureDesc(0, 0x1B000000, 0x81300000, 0),
            d => d.PrimitiveType = 1,
            d => d.State.Front.PolygonMode = 1,
            d => d.State.Front.FragmentEnabled = false,
            d => d.State.CullMode = 1,
            d => d.State.Front.DepthFunc = 5,
            d => d.State.Front.DepthWrite = false,
            d => d.State.Front.Stencil.DepthPass = 2,
            d => d.FragmentProgram = otherFragment,
            d => d.VertexProgram = otherVertex,
        ];
        for (int i = 0; i < changes.Length; i++)
        {
            queue.Submit(Draw(changes[i]));
            Assert.True(backend.GameDraws == i + 2, $"change {i}: {backend.GameDraws - 1} new requests");
            queue.Submit(Draw(changes[i]));
            Assert.Equal(i + 2, backend.GameDraws);
        }

        Assert.Equal(0, backend.WorkerDraws);
        End(queue, backend);
    }

    /// <summary>The same draw in a scene of another colour format is new, back in the first format it is not; both sides get
    /// every BeginScene, each in its own order.</summary>
    [Fact]
    public void TheSceneIsPartOfTheRequestAndBothSidesSeeIt()
    {
        (GpuQueue queue, HeldBackend backend) = HeldQueue();
        queue.Submit(Scene(0x20));
        queue.Submit(Draw());
        Assert.Equal(2, backend.GameDraws);
        queue.Submit(Scene(0x10));
        queue.Submit(Draw());
        Assert.Equal(2, backend.GameDraws);
        End(queue, backend);
        uint[] wanted = [0x10, 0x20, 0x10];
        foreach (bool gameThread in (bool[])[true, false])
        {
            Assert.Equal(wanted, backend.Prefetched.Where(a => a.OnGameThread == gameThread).Select(a => a.Command).OfType<BeginSceneCommand>().Select(b => b.Color!.ColorFormat));
        }

        // the repeated draw reached the worker after the third scene
        Assert.IsType<DrawCommand>(backend.Prefetched.Last(a => a.Command is DrawCommand or BeginSceneCommand).Command);
        Assert.Equal(1, backend.WorkerDraws);
    }

    /// <summary>Programs destroyed and created again get the same handle, address and code (also a save state load, which
    /// makes every program object anew): the draws with the new objects are new requests.</summary>
    [Fact]
    public void AProgramCreatedAgainWithTheSameHandleIsANewRequest()
    {
        (GpuQueue queue, HeldBackend backend) = HeldQueue();
        GxmVertexProgram vertex = Vertex();
        GxmFragmentProgram fragment = Fragment();
        Assert.Equal((s_vertex.Handle, s_fragment.Handle), (vertex.Handle, fragment.Handle));
        queue.Submit(Draw(d => (d.VertexProgram, d.FragmentProgram) = (vertex, fragment)));
        Assert.Equal(2, backend.GameDraws);
        queue.Submit(Draw(d => (d.VertexProgram, d.FragmentProgram) = (vertex, fragment)));
        queue.Submit(Draw());
        Assert.Equal(2, backend.GameDraws);
        End(queue, backend);
    }

    /// <summary>A new renderer (graphics option, state load, lost device) was asked nothing yet: the draws the previous one
    /// knew are new for it.</summary>
    [Fact]
    public void ANewBackendIsAskedForEverythingAgain()
    {
        (GpuQueue queue, HeldBackend first) = HeldQueue();
        queue.Submit(Draw());
        Assert.Equal(1, first.GameDraws);
        first.Release.Set();
        queue.WaitIdle();
        var second = new HeldBackend();
        second.Release.Set();
        queue.ReplaceBackend(() => second);
        queue.Submit(Draw());
        queue.Submit(Draw());
        Assert.Equal(1, second.GameDraws);
        End(queue, second);
        Assert.Equal(1, second.WorkerDraws);
        Assert.Equal(1, first.GameDraws);
    }

    /// <summary>The old path (key off): every draw is prefetched on the submitting thread, repeated or not, the BeginScene
    /// once, nothing on the worker.</summary>
    [Fact]
    public void WithTheKeyOffEveryDrawIsPrefetchedOnTheGameThread()
    {
        using var queue = new GpuQueue { PrefetchOnWorker = false };
        var backend = new HeldBackend();
        queue.Backend = backend;
        queue.Submit(Scene(0x10));
        for (int i = 0; i < Repeats; i++)
        {
            queue.Submit(Draw());
        }

        queue.WaitIdle();
        Assert.Equal((Repeats, 0), (backend.GameDraws, backend.WorkerDraws));
        Assert.Equal(Repeats + 1, backend.Prefetched.Count);
        queue.Backend = null;
    }

    /// <summary>The marks cost no allocation, a draw the prefetch ignores has no key, and more combinations than marks only
    /// ask again (the set's oldest marks are replaced, none is taken for another).</summary>
    [Fact]
    public void TheMarksDoNotAllocateAndForgettingOnlyAsksAgain()
    {
        var requests = new PrefetchRequests();
        DrawCommand draw = Draw();
        ulong scene = PrefetchRequests.SceneKey(Scene(0x10));
        Assert.True(PrefetchRequests.TryKey(draw, scene, out ulong key) && requests.FirstTime(key));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int first = 0;
        for (int i = 0; i < 1000; i++)
        {
            first += PrefetchRequests.TryKey(draw, scene, out ulong same) && requests.FirstTime(same) ? 1 : 0;
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(0, first);
        Assert.False(PrefetchRequests.TryKey(Draw(d => d.IndexCount = 0), scene, out _));
        Assert.False(PrefetchRequests.TryKey(Draw(d => d.FragmentProgram = new GxmFragmentProgram { Handle = 1, Info = null!, IsMaskUpdate = true }), scene, out _));

        for (uint i = 0; i < 20_000; i++)
        {
            Assert.True(PrefetchRequests.TryKey(draw, PrefetchRequests.SceneKey(Scene(0x1000 + i)), out ulong other));
            Assert.True(requests.FirstTime(other), $"scene format {i} was taken for an earlier one");
        }
    }
}
