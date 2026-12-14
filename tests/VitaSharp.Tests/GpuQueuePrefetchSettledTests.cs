using System.Collections.Concurrent;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// VITASHARP_PREFETCH_SETTLED=1 (with VITASHARP_GPU_PREFETCH=worker): the repeats of a draw stop being prefetched on the GPU
/// worker once a repeat ran with no shader pending before or after it (FIFA 13 on a phone: 544 prefetches a frame that
/// start nothing). While a shader is pending every repeat still goes to the worker, which can pull it forward. The GPU
/// thread is held inside a command while the draws are submitted, so the order is the same on any machine.
/// </summary>
public sealed class GpuQueuePrefetchSettledTests
{
    private const int Repeats = 30;

    /// <summary>Counts the prefetches of each side; each <see cref="FinishCommand"/> waits for its turn.</summary>
    private sealed class PendingBackend : IGpuBackend
    {
        private readonly int _gameThread = Environment.CurrentManagedThreadId;
        private int _gameDraws, _workerDraws, _scenes;
        public volatile bool Pending;

        /// <summary>The next draw prefetched on the worker asks for new work.</summary>
        public volatile bool NextStartsWork;
        public volatile bool Throw;
        public readonly SemaphoreSlim Held = new(0), Release = new(0);
        public readonly ConcurrentQueue<GpuCommand> Executed = new();

        public int GameDraws => Volatile.Read(ref _gameDraws);
        public int WorkerDraws => Volatile.Read(ref _workerDraws);
        public int WorkerScenes => Volatile.Read(ref _scenes);

        public bool PrefetchPending => Pending;

        public void Prefetch(GpuCommand command)
        {
            bool game = Environment.CurrentManagedThreadId == _gameThread;
            if (command is BeginSceneCommand && !game)
            {
                Interlocked.Increment(ref _scenes);
            }

            if (command is not DrawCommand)
            {
                return;
            }

            Interlocked.Increment(ref game ? ref _gameDraws : ref _workerDraws);
            if (!game && NextStartsWork)
            {
                NextStartsWork = false;
                Pending = true;
            }

            if (Throw)
            {
                throw new InvalidOperationException("prefetch failed (test)");
            }
        }

        public void Execute(GpuCommand command)
        {
            Executed.Enqueue(command);
            if (command is FinishCommand)
            {
                Held.Release();
                Release.Wait();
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
        return new GxmProgramInfo { Address = 0x81000000u + seed, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = fragment ? 1u : 0 };
    }

    private static readonly GxmProgramInfo s_vertexInfo = Info(false, 3), s_fragmentInfo = Info(true, 4);

    private static BeginSceneCommand Scene() => new()
    {
        Width = 64,
        Height = 64,
        Color = new ColorSurfaceInfo(0x81400000, 64, 64, 64, 0x10, 0, false, 0),
    };

    private sealed class Session : IDisposable
    {
        private readonly GxmVertexProgram _vertex = new() { Handle = 0x1111, Info = s_vertexInfo, Attributes = [], Streams = [] };
        private GxmFragmentProgram _fragment = new() { Handle = 0x2222, Info = s_fragmentInfo };
        public readonly GpuQueue Queue;
        public PendingBackend Backend = new();

        public Session(bool skip = true, bool onWorker = true)
        {
            Queue = new GpuQueue { PrefetchOnWorker = onWorker, SkipSettledPrefetches = skip };
            Queue.Backend = Backend;
            Queue.Submit(Scene());
        }

        public void NewFragmentProgram() => _fragment = new GxmFragmentProgram { Handle = 0x2222, Info = s_fragmentInfo };

        private DrawCommand Draw(byte primitive)
        {
            var draw = new DrawCommand { VertexProgram = _vertex, FragmentProgram = _fragment, IndexCount = 3, PrimitiveType = primitive };
            draw.State.Front = SideState.Default;
            draw.State.Back = SideState.Default;
            draw.FragmentTextures[0] = new GxmTextureDesc(0, 0x0C000000, 0x81200000, 0);
            return draw;
        }

        /// <summary>A frame of <paramref name="draws"/> equal draws, all submitted while the GPU thread is held, then run.
        /// Returns how many of them the worker prefetched.</summary>
        public int Frame(int draws, byte primitive = 0)
        {
            int before = Backend.WorkerDraws;
            Queue.Submit(new FinishCommand());
            Assert.True(Backend.Held.Wait(120_000), "the GPU thread never reached the command that holds it");
            for (int i = 0; i < draws; i++)
            {
                Queue.Submit(Draw(primitive));
            }

            Backend.Release.Release();
            Queue.WaitIdle();
            return Backend.WorkerDraws - before;
        }

        public void Dispose()
        {
            Backend.Release.Release(1000);
            Queue.WaitIdle();
            Queue.Backend = null;
            Queue.Dispose();
        }
    }

    [Fact]
    public void OnceSettledTheRepeatsAreNotPrefetchedOnEitherSide()
    {
        using var session = new Session();
        Assert.Equal(Repeats - 1, session.Frame(Repeats)); // the first on the game's thread; its repeats were already queued
        long skipped = GpuQueue.SettledSkips;
        Assert.Equal(0, session.Frame(Repeats));
        Assert.Equal(0, session.Frame(Repeats));
        Assert.Equal(1, session.Backend.GameDraws);
        Assert.True(GpuQueue.SettledSkips - skipped >= 2 * Repeats);
        Assert.Equal(3 * Repeats, session.Backend.Executed.Count(c => c is DrawCommand)); // every draw still runs
    }

    /// <summary>A shader still compiling: every repeat reaches the worker, which moves it forward (the renderer's
    /// PromoteQueuedJob), until one ran with nothing pending.</summary>
    [Fact]
    public void WhileAShaderIsPendingEveryRepeatStillGoesToTheWorker()
    {
        using var session = new Session();
        session.Backend.Pending = true;
        Assert.Equal(Repeats - 1, session.Frame(Repeats));
        Assert.Equal(Repeats, session.Frame(Repeats));
        Assert.Equal(Repeats, session.Frame(Repeats));
        session.Backend.Pending = false;
        Assert.Equal(Repeats, session.Frame(Repeats)); // the repeat after the shader ended still runs (it publishes it)
        Assert.Equal(0, session.Frame(Repeats));
    }

    /// <summary>A repeat that itself starts work does not settle its combination.</summary>
    [Fact]
    public void ARepeatThatStartsWorkDoesNotSettle()
    {
        using var session = new Session();
        session.Backend.NextStartsWork = true;
        Assert.Equal(1, session.Frame(2));
        Assert.Equal(1, session.Frame(1));
        session.Backend.Pending = false;
        Assert.Equal(1, session.Frame(1));
        Assert.Equal(0, session.Frame(1));
    }

    /// <summary>A failed prefetch settles nothing.</summary>
    [Fact]
    public void AFailedPrefetchDoesNotSettle()
    {
        using var session = new Session();
        session.Backend.Throw = true;
        Assert.Equal(1, session.Frame(2));
        Assert.Equal(2, session.Frame(2));
        session.Backend.Throw = false;
        Assert.Equal(2, session.Frame(2));
        Assert.Equal(0, session.Frame(2));
    }

    /// <summary>Another state, a program created again (also by a save state load) and another backend are new requests, asked
    /// at once on the game's thread and settled on their own.</summary>
    [Fact]
    public void ANewCombinationIsAskedAlsoAfterAnotherSettled()
    {
        using var session = new Session();
        session.Frame(3);
        Assert.Equal(0, session.Frame(3));
        Assert.Equal(2, session.Frame(3, primitive: 1));
        Assert.Equal(2, session.Backend.GameDraws);
        session.NewFragmentProgram();
        Assert.Equal(2, session.Frame(3));
        Assert.Equal(3, session.Backend.GameDraws);
        Assert.Equal(0, session.Frame(3));

        PendingBackend next = new();
        session.Queue.ReplaceBackend(() => next);
        session.Backend = next;
        Assert.Equal(2, session.Frame(3));
        Assert.Equal(1, next.GameDraws);
        Assert.Equal(0, session.Frame(3));
    }

    /// <summary>The scenes go to the worker whatever the marks: its prediction of the render target follows them.</summary>
    [Fact]
    public void EveryBeginSceneStillReachesTheWorker()
    {
        using var session = new Session();
        session.Frame(3);
        int before = session.Backend.WorkerScenes;
        for (int i = 0; i < 4; i++)
        {
            session.Queue.Submit(Scene());
            Assert.Equal(0, session.Frame(3));
        }

        Assert.Equal(4, session.Backend.WorkerScenes - before);
    }

    /// <summary>The switch off, and the desktop's side of VITASHARP_GPU_PREFETCH, are as before.</summary>
    [Fact]
    public void WithoutTheSwitchNothingIsSkipped()
    {
        using (var session = new Session(skip: false))
        {
            Assert.Equal(Repeats - 1, session.Frame(Repeats));
            Assert.Equal(Repeats, session.Frame(Repeats));
            Assert.Equal(Repeats, session.Frame(Repeats));
        }

        using var desktop = new Session(skip: true, onWorker: false);
        Assert.Equal(0, desktop.Frame(Repeats));
        Assert.Equal(0, desktop.Frame(Repeats));
        Assert.Equal(2 * Repeats, desktop.Backend.GameDraws);
    }

    /// <summary>A backend that does not say whether work is pending keeps every repeat.</summary>
    [Fact]
    public void ABackendSaysPendingUnlessItKnowsBetter()
    {
        using IGpuBackend backend = new SilentBackend();
        Assert.True(backend.PrefetchPending);
        Assert.Contains($"{EnvVars.PrefetchSettled} {(GpuQueue.s_skipSettledKey ? "on" : "off")}", MeasureKeys.Line(null));
        Assert.Contains(EnvVars.PrefetchSettled, GpuQueue.PrefetchText(1));
        Assert.Equal(Environment.GetEnvironmentVariable(EnvVars.PrefetchSettled)?.Trim() == "1", GpuQueue.s_skipSettledKey); // off unless asked
    }

    private sealed class SilentBackend : IGpuBackend
    {
        public void Execute(GpuCommand command)
        {
        }

        public void Dispose()
        {
        }
    }
}
