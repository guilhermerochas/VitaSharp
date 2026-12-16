using Silk.NET.Vulkan;
using System.Collections.Concurrent;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Shader prefetch: the guest submits a whole frame of draws while the GPU thread is still executing earlier ones,
/// so when a scene brings new shaders, the submitting thread can see them first. <see cref="Prefetch"/> computes the
/// module keys of each submitted draw exactly as <see cref="GetVertexShader"/>/<see cref="GetFragmentShader"/> will
/// (the fragment key needs the colour format of the scene, taken from the last submitted BeginScene) and queues the
/// unknown ones to a small pool of workers. The GPU thread then finds the module ready, or waits for the job (or runs
/// it itself when no worker started it yet), so a burst of N new shaders costs about N / workers instead of N.
/// Nothing is skipped or approximated: a wrong guess only compiles a module nobody uses.
/// Configured by <see cref="VulkanRendererOptions.AsyncShaders"/> / <see cref="VulkanRendererOptions.AsyncPipelines"/> /
/// <see cref="VulkanRendererOptions.ShaderWorkers"/> (launcher "Compilar shaders e pipelines em segundo plano",
/// --async-shaders=, --shader-workers=); VITASHARP_ASYNC_SHADERS=0|1, VITASHARP_ASYNC_PIPELINES=0|1 and
/// VITASHARP_SHADER_WORKERS=N override them. The number of workers that run at once follows the CPU budget
/// (<see cref="ShaderWorkerBudget"/>): the steady share while the GPU thread works, the whole pool while it waits.
/// <para>Threading: workers only create shader modules and pipelines (vkCreateShaderModule / vkCreateGraphicsPipelines
/// need no external synchronisation; <see cref="_vkPipelineCache"/> is created without
/// VK_PIPELINE_CACHE_CREATE_EXTERNALLY_SYNCHRONIZED_BIT, so the driver synchronises concurrent pipeline creation and
/// vkGetPipelineCacheData itself; the only externally synchronised cache calls, vkMergePipelineCaches in BeginTitle and
/// vkDestroyPipelineCache in Dispose, run before the guest submits anything / after the workers stopped). Results are
/// published through the concurrent module/pipeline tables; a loser of a creation race destroys its own copy, which no
/// one else has seen.</para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private bool _asyncShaders, _asyncPipelines;
    private int _shaderWorkerCount;

    /// <summary>VITASHARP_SHADER_WORKER_PRIO=normal|below: below-normal keeps a compile burst from taking cores from the guest
    /// threads (the GPU thread runs a job itself when no worker started it yet).</summary>
    private static readonly ThreadPriority s_workerPriority = Environment.GetEnvironmentVariable(EnvVars.ShaderWorkerPrio) == "below" ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

    /// <summary>Environment overrides win over the options (launcher / command line).</summary>
    private void ConfigureAsyncShaders(VulkanRendererOptions vulkanRendererOptions)
    {
        static bool? Flag(string name) => Environment.GetEnvironmentVariable(name)?.Trim().ToLowerInvariant() switch
        {
            "0" or "off" or "false" or "no" => false,
            "1" or "on" or "true" or "yes" => true,
            _ => null,
        };
        _asyncShaders = Flag(EnvVars.AsyncShaders) ?? vulkanRendererOptions.AsyncShaders;
        _asyncPipelines = _asyncShaders && (Flag(EnvVars.AsyncPipelines) ?? vulkanRendererOptions.AsyncPipelines);
        int workers = int.TryParse(Environment.GetEnvironmentVariable(EnvVars.ShaderWorkers), out int n) && n > 0 ? n : vulkanRendererOptions.ShaderWorkers;
        _workerBudget = workers > 0 ? ShaderWorkerBudget.Fixed(workers) : vulkanRendererOptions.WorkerBudget ?? ShaderWorkerBudget.ForHost();
        // A/B: the spare (below-normal) workers above the steady share, instead of the budget's
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.ShaderSpareWorkers), out int spareWorkers) && spareWorkers >= 0)
        {
            _workerBudget = _workerBudget.WithSpare(spareWorkers);
        }

        _shaderWorkerCount = _workerBudget.Stall;
        Log.Info($"[gpu] shaders: built-in level {BuiltinShaders.UsedLevel}, background compilation "
            + (_asyncShaders
                ? $"on ({_workerBudget.Steady} workers, {_workerBudget.Stall} while the GPU thread waits for them, the {_workerBudget.Spare} above {_workerBudget.Steady} at below-normal priority; {Environment.ProcessorCount} logical processors; pipelines {(_asyncPipelines ? "on" : "off")})"
                : "off"));
    }

    /// <summary>How many workers may run now (<see cref="ShaderWorkerBudget"/>); the pool has <see cref="ShaderWorkerBudget.Stall"/>.</summary>
    private ShaderWorkerBudget _workerBudget = new(1, 1);

    /// <summary>Workers running a job (or looking for one), and workers held back by the budget.</summary>
    private int _workersRunning, _workersParked;

    /// <summary>Threads outside the pool (the GPU thread, the shader cache load) waiting for the workers' work: while
    /// any waits, the whole pool may run.</summary>
    private int _workWaiters;

    /// <summary>Set while <see cref="_workWaiters"/> is not 0: wakes the workers held back by the budget.</summary>
    private readonly ManualResetEventSlim _stallBoost = new(false);

    /// <summary>Jobs that ran beyond the steady share, while a thread waited for the workers.</summary>
    private int _statJobsInStall;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static bool t_shaderWorker;

    /// <summary>A thread outside the pool starts waiting for the workers: the rest of the pool may run (the frame
    /// cannot go on, so the GPU thread's core and the guest's go to the compiles).</summary>
    private void BeginWaitForWorkers()
    {
        if (t_shaderWorker)
        {
            return;
        }

        if (Interlocked.Increment(ref _workWaiters) == 1)
        {
            _stallBoost.Set();
        }
    }

    private void EndWaitForWorkers()
    {
        if (t_shaderWorker)
        {
            return;
        }

        if (Interlocked.Decrement(ref _workWaiters) == 0)
        {
            _stallBoost.Reset();
            // another wait may have begun between the decrement and the reset
            if (Volatile.Read(ref _workWaiters) != 0)
            {
                _stallBoost.Set();
            }
        }
    }

    /// <summary>1 while the frame the GPU thread is executing has waited for the workers.</summary>
    private int _frameStallHeld;

    /// <summary>The GPU thread waits for a worker's shader or pipeline: the frame is late already, so the whole pool runs
    /// until it is presented (<see cref="ReleaseFrameStall"/>), not only during each wait. A frame of new draws waits
    /// many times with short draws in between, and a pool shrinking to the steady share in each gap left the extra
    /// workers idle (cold replay of a dump: first frame 2,250 ms against 1,632 ms with the same pool fixed).</summary>
    private void HoldStallForFrame()
    {
        if (!t_shaderWorker && Interlocked.Exchange(ref _frameStallHeld, 1) == 0)
        {
            BeginWaitForWorkers();
        }
    }

    /// <summary>GPU thread, at each present: a frame that waited for the workers gives the extra workers back.</summary>
    private void ReleaseFrameStall()
    {
        if (Interlocked.Exchange(ref _frameStallHeld, 0) == 1)
        {
            EndWaitForWorkers();
        }
    }

    /// <summary>Worker: whether it may run a job now (the CPU budget): one of the <see cref="ShaderWorkerBudget.Steady"/>
    /// workers always; a spare one (above the steady share, at below-normal priority) only while a thread waits for the
    /// workers.</summary>
    private bool TryEnterWorkerSlot(bool spare)
    {
        if (spare && Volatile.Read(ref _workWaiters) == 0)
        {
            return false;
        }

        Interlocked.Increment(ref _workersRunning);
        return true;
    }

    /// <param name="rebuild">queued by the boot rebuild (<see cref="RebuildFromRecipes"/>) rather than by a draw</param>
    /// <param name="speculative">queued when the game created the program (<see cref="_speculativeShaderJobs"/>)</param>
    private sealed class ShaderJob(GxpProgram program, ulong hintKey, ShaderHints hints, bool rebuild = false, bool speculative = false)
    {
        private int _state; // 0 queued, 1 running/cancelled, 2 done
        private int _promoted;
        private readonly ManualResetEventSlim _done = new();
        private ModuleEntry? _result;

        /// <summary>Runs the job if nobody started it yet, else waits for it; returns the published module (an empty
        /// one if the job was cancelled at shutdown).</summary>
        public ModuleEntry RunOrWait(VulkanRenderer r, bool byGame = true)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            {
                if (rebuild && byGame)
                {
                    Interlocked.Increment(ref r._statRebuildTakenByGame); // the game got there before the rebuild
                }

                Run(r);
            }
            else if (!byGame || Volatile.Read(ref _state) == 2)
            {
                _done.Wait(); // the boot rebuild's own thread waits within the steady share
            }
            else
            {
                r.HoldStallForFrame();
                _done.Wait();
            }

            return _result!;
        }

        /// <summary>Worker side: runs the job unless the GPU thread took it (true when this call ran it).</summary>
        public bool TryRun(VulkanRenderer r)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return false;
            }

            r.TestJobStarted?.Invoke();
            Run(r);
            return true;
        }

        /// <summary>A rebuild or program-load job a draw needs now: true once, if it has not started (the caller moves
        /// it to the draw-driven queue, ahead of the rest of the rebuild or the predictions; whichever queue reaches it
        /// first runs it).</summary>
        public bool TryPromote() => (rebuild || speculative) && Volatile.Read(ref _state) == 0 && Interlocked.Exchange(ref _promoted, 1) == 0;

        /// <summary>Shutdown: completes a job nobody started without compiling it (nothing is published, so a later
        /// renderer state never sees it; a waiter gets an empty module).</summary>
        public void Cancel(VulkanRenderer r)
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0)
            {
                return;
            }

            _result = new ModuleEntry(default, null);
            Finish(r);
        }

        private void Run(VulkanRenderer r)
        {
            (ulong Hash, ulong hintKey) key = (program.Hash, hintKey);
            try
            {
                ModuleEntry? moduleEntry = r.LoadPackedShader(program.Hash, hintKey, program.IsVertex, program, () => hints);
                if (moduleEntry == null)
                {
                    moduleEntry = r.TranslateAndCompile(program, hintKey, hints, background: true);
                    if (rebuild)
                    {
                        Interlocked.Increment(ref r._statRebuiltShaders);
                    }
                }
                _result = r.PublishModule(key, moduleEntry);
            }
            catch (Exception ex)
            {
                Log.Error($"[shader worker] {program.Hash:X16}: {ex.Message}");
                _result = r.PublishModule(key, new ModuleEntry(default, null));
            }
            finally
            {
                Finish(r);
            }
        }

        private void Finish(VulkanRenderer r)
        {
            // published (or cancelled) before leaving the in-flight table: a lookup sees the job or the module
            r._inflight.TryRemove(new KeyValuePair<(ulong, ulong), ShaderJob>((program.Hash, hintKey), this));
            Volatile.Write(ref _state, 2);
            _done.Set();
        }
    }

    private readonly ConcurrentDictionary<(ulong, ulong), ShaderJob> _inflight = new();
    private readonly ConcurrentQueue<ShaderJob> _shaderJobs = new();
    /// <summary>The shaders predicted when the game creates a program (VulkanRenderer.ProgramLoad.cs): after the shaders
    /// and pipelines of submitted draws, the newest program first (<see cref="RecentFirstQueue{T}"/>); a draw that
    /// needs one before a worker reached it moves it to <see cref="_shaderJobs"/> (<see cref="PromoteQueuedJob"/>).</summary>
    private readonly RecentFirstQueue<ShaderJob> _speculativeShaderJobs = new();
    private Thread[]? _shaderWorkers;
    private uint _prefetchColorFormat; // submitting thread(s): a stale value only mispredicts
    /// <summary>The same for the commands the GPU worker prefetches (on the phone): it is at an earlier
    /// scene than the submitting thread.</summary>
    private uint _workerPrefetchColorFormat;
    private int _statAsyncQueued, _statAsyncWaited;

    /// <summary>Prefetch calls in progress (<see cref="StopShaderWorkers"/> waits for them before tearing down).</summary>
    private int _prefetchActive;
    private volatile bool _stopShaderJobs;
    /// <summary>Set when the device reported VK_ERROR_DEVICE_LOST: no more background work on it.</summary>
    private volatile bool _deviceLost;

    /// <summary>Called for every command before it runs, in submission order: on the submitting (guest) thread before it
    /// is queued, or a repeated draw on the GPU worker ahead of execution (on the phone,
    /// GpuQueue.Prefetch.cs), which also gets the BeginScenes: each side predicts from its own.</summary>
    public void Prefetch(GpuCommand command)
    {
        if (!_asyncShaders || _stopShaderJobs || _deviceLost)
        {
            return;
        }

        Interlocked.Increment(ref _prefetchActive);
        try
        {
            if (_stopShaderJobs)
            {
                return; // re-checked after announcing ourselves (see StopShaderWorkers)
            }

            bool onWorker = _queue?.OnWorkerThread == true;
            switch (command)
            {
                case BeginSceneCommand b:
                    (onWorker ? ref _workerPrefetchColorFormat : ref _prefetchColorFormat) = b.Color?.ColorFormat ?? 0;
                    if (b.Color is { } surface)
                    {
                        // its combinations with the programs created so far are built before its draws (VulkanRenderer.ProgramLoad.cs)
                        ColorSurfaceKnown(surface.ColorFormat, surface.GammaMode, b.Multisample, surface.Downscale);
                    }

                    if (_asyncPipelines)
                    {
                        (onWorker ? ref _workerPrefetchScene : ref _prefetchScene) = PredictScene(b);
                    }

                    break;
                case DrawCommand d:
                    if (d.IndexCount == 0 || d.FragmentProgram.IsMaskUpdate || d.FragmentProgram.Info == null || d.VertexProgram?.Info == null)
                    {
                        return;
                    }

                    GxmVertexProgram gxmVertexProgram = d.VertexProgram;
                    uint vmask = VertexVaryingMask(d);
                    uint fragmentClip = FragmentClip(d);
                    ulong vk = HintKey(d.VertexTextures, gxmVertexProgram.Info.TexturesUsed, gxmVertexProgram.Attributes, gxmVertexProgram.Streams, 0, varyingMask: vmask, scaledPointSize: gxmVertexProgram.Info.Program.WritesPointSize,
                        texcoordRemap: d.FragmentProgram.TexcoordRemap, fragmentClip: fragmentClip);
                    if (NeedsJob(gxmVertexProgram.Info.Program, vk))
                    {
                        Queue(gxmVertexProgram.Info.Program, vk, VertexHints(d, vmask) with { FragmentClip = fragmentClip });
                    }
                    else
                    {
                        PromoteQueuedJob(gxmVertexProgram.Info.Program.Hash, vk);
                    }

                    GxmFragmentProgram gxmFragmentProgram = d.FragmentProgram;
                    uint cf = onWorker ? _workerPrefetchColorFormat : _prefetchColorFormat;
                    ulong fk = HintKey(d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed, null, null, cf, outputFormat: NativeOutputFormat(gxmFragmentProgram),
                        fragmentClip: fragmentClip);
                    if (NeedsJob(gxmFragmentProgram.Info.Program, fk))
                    {
                        Queue(gxmFragmentProgram.Info.Program, fk, FragmentHints(d, cf) with { FragmentClip = fragmentClip });
                    }
                    else
                    {
                        PromoteQueuedJob(gxmFragmentProgram.Info.Program.Hash, fk);
                    }

                    if (_asyncPipelines)
                    {
                        PrefetchPipeline(d, vk, fk, cf, onWorker ? _workerPrefetchScene : _prefetchScene);
                    }

                    break;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _prefetchActive);
        }
    }

    /// <summary>A shader job is queued or running. A repeated prefetch promotes a queued one (<see cref="PromoteQueuedJob"/>)
    /// and publishes the module of one that ended under the draw's own key (<see cref="TryProgramLoadModule"/>); with no job
    /// left, it finds both modules in the table and the pipeline asked (<see cref="_seenDrawSignatures"/>).</summary>
    public bool PrefetchPending => !_inflight.IsEmpty;

    // =================================================================== pipeline prefetch

    /// <summary>Scene state the pipeline key depends on, predicted from the last submitted BeginScene with the same
    /// rules as BeginScene/ChooseMsaaPath (a wrong prediction only builds a pipeline nobody uses). Immutable and swapped
    /// as one reference: several guest threads may submit, and a torn tuple could pair a format with a sample count it
    /// does not support.</summary>
    private sealed record PredictedScene(bool HasColor, Format RtFormat, Format Attach, SampleCountFlags Samples, uint ColorFormat = 0);

    private static readonly PredictedScene s_noColorScene = new(false, Format.Undefined, Format.Undefined, SampleCountFlags.Count1Bit);
    private PredictedScene _prefetchScene = s_noColorScene, _workerPrefetchScene = s_noColorScene;
    private readonly ConcurrentDictionary<(ulong, ulong), bool> _msOkPrefetch = new();
    private readonly ConcurrentDictionary<ulong, byte> _seenDrawSignatures = new(); // several guest threads may submit
    private readonly ConcurrentDictionary<PipelineKey, ManualResetEventSlim> _pipelineInflight = new();
    private int _statPipelinesPrefetched, _statPipelineWaits;

    /// <summary>Pipelines the driver refused (vkCreateGraphicsPipelines with an error other than device lost).</summary>
    private int _statFailedPipelines;

    private PredictedScene PredictScene(BeginSceneCommand beginSceneCommand)
    {
        if (beginSceneCommand.Color is not { } c)
        {
            return s_noColorScene;
        }
        Format f = SurfaceFormat(c.ColorFormat);
        f = RenderableFormat(f);
        Format srgb = Formats.Srgb(f);
        Format attach = c.GammaMode != 0 && srgb != f && _core.SupportsColorAttachment(srgb) ? srgb : f;
        SampleCountFlags samples = SampleCountFlags.Count1Bit;
        if (beginSceneCommand.Multisample != 0 && c.Downscale && _msaaSetting == MsaaEmulation.Native)
        {
            SampleCountFlags sampleCountFlags = GxmSamples(beginSceneCommand.Multisample);
            bool ok = _msOkPrefetch.GetOrAdd(((ulong)f, (ulong)sampleCountFlags), _ =>
                (_core.ImageSampleCounts(f, MsaaImageUsage) & sampleCountFlags) != 0 && (_core.Properties.Limits.FramebufferColorSampleCounts & sampleCountFlags) != 0);
            if (ok)
            {
                samples = sampleCountFlags;
            }
        }
        var scene = new PredictedScene(true, f, attach, samples, c.ColorFormat);
        PrebuildMsaaLoad(scene);
        return scene;
    }

    private void PrefetchPipeline(DrawCommand d, ulong vk, ulong fk, uint colorFormat, PredictedScene scene)
    {
        DrawState drawState = d.State;
        GxmBlendInfo? blend = d.FragmentProgram.Blend;
        GxmVertexProgram gxmVertexProgram = d.VertexProgram;
        // one job per distinct draw signature (everything the pipeline key is derived from)
        ulong sig = ShaderHints.Fnv.Mix(ShaderHints.Fnv.Mix(vk, (uint)fk), (uint)(fk >> 32));
        sig = ShaderHints.Fnv.Mix(sig, (uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(gxmVertexProgram));
        sig = ShaderHints.Fnv.Mix(sig, (uint)scene.Attach | (uint)scene.Samples << 24 | (scene.HasColor ? 1u << 31 : 0));
        sig = ShaderHints.Fnv.Mix(sig, blend is { } bl ? (uint)(bl.ColorMask | bl.ColorFunc << 4 | bl.AlphaFunc << 8 | bl.ColorSrc << 12 | bl.ColorDst << 16 | bl.AlphaSrc << 20 | bl.AlphaDst << 24) | 1u << 31 : 0);
        sig = ShaderHints.Fnv.Mix(sig, (uint)(d.PrimitiveType | drawState.Front.PolygonMode << 8 | (drawState.Front.FragmentEnabled ? 1 << 16 : 0)));
        sig = ShaderHints.Fnv.Mix(sig, (uint)(gxmVertexProgram.Info.Program.Hash ^ d.FragmentProgram.Info.Program.Hash));
        // static-state pipelines (driver quirk) also depend on the draw's depth/stencil/cull state
        ulong staticKey = StaticStateKey(in drawState, Formats.Topology(d.PrimitiveType, _core.TriangleFansAsLists));
        if (staticKey != 0)
        {
            sig = ShaderHints.Fnv.Mix(ShaderHints.Fnv.Mix(sig, (uint)staticKey), (uint)(staticKey >> 32));
        }
        // every draw lands here on the guest thread: the lock-free read first (TryAdd locks even when the key exists)
        if (_seenDrawSignatures.ContainsKey(sig) || !_seenDrawSignatures.TryAdd(sig, 0))
        {
            return;
        }

        bool ms = scene.Samples != SampleCountFlags.Count1Bit;
        // the variant the draw may take besides its plain pipeline: the input-attachment shader of a multisampled scene,
        // or, for a programmable-blending program in a one-sample scene, the fetch pass (VulkanRenderer.SingleFetch.cs)
        // with the draw's own textures and colour mask; program load predicts that pass only with textures of the
        // four-unsigned-byte class and the colour written (the replay of a dump left its 8 fetch-pass pipelines, F16x4,
        // S8x4 and compressed textures, two of them with the mask 0, to the GPU thread)
        bool fetchPass = !ms && scene.HasColor && d.FragmentProgram.Info.Program.IsFragColorUsed;
        // (or, with pixel interlock, the interlock variant: VulkanRenderer.Interlock.cs)
        byte drawMask = !drawState.Front.FragmentEnabled || d.FragmentProgram.Info.Program.IsOutputUndefined ? (byte)0 : (byte)(blend?.ColorMask ?? 0xF);
        bool interlockPass = fetchPass && InterlockPredicted(scene.Attach, drawMask);
        uint fragmentClip = FragmentClip(d);
        ulong fetchKey = interlockPass
            ? HintKey(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed, null, null, colorFormat, false, NativeOutputFormat(d.FragmentProgram), interlock: true, fragmentClip: fragmentClip)
            : ms || fetchPass
            ? HintKey(d.FragmentTextures, d.FragmentProgram.Info.TexturesUsed, null, null, colorFormat, true, NativeOutputFormat(d.FragmentProgram), fetchSingle: fetchPass,
                fragmentClip: fragmentClip)
            : 0;
        ShaderHints? fetchHints = ms ? FragmentHintsInputFetch(d, colorFormat) : interlockPass ? FragmentHintsInterlock(d, colorFormat)
            : fetchPass ? FragmentHintsInputFetchSingle(d, colorFormat) : null;
        if (fragmentClip != 0 && fetchHints != null)
        {
            fetchHints = fetchHints with { FragmentClip = fragmentClip };
        }

        var job = new PipelineJob(gxmVertexProgram, vk, d.FragmentProgram.Info.Program, fk, fetchKey, fetchHints,
            scene, blend, drawState.Front.FragmentEnabled, d.PrimitiveType, drawState.Front.PolygonMode, staticKey);
        if (!EnsureShaderWorkers())
        {
            return;
        }

        _pipelineJobs.Enqueue(job);
        _workAvailable.Release();
    }

    private readonly ConcurrentQueue<PipelineJob> _pipelineJobs = new();
    /// <summary>
    /// The pipelines predicted when the game creates a program (VulkanRenderer.ProgramLoad.cs): speculative, so they run
    /// after the ones of draws already submitted (<see cref="_pipelineJobs"/>) and not at all while the GPU thread
    /// builds a pipeline itself. In one queue, a new Killzone area's program loads (up to 256 predictions each) put
    /// the pipelines of the draws just submitted behind them: the GPU thread built those itself, 300-557 ms each
    /// against 75-139 ms with the workers idle (the phone's compiler shares the cores), 3.6 s in one frame.
    /// </summary>
    private readonly RecentFirstQueue<PipelineJob> _speculativePipelineJobs = new();
    private int _pipelineJobsRunning;
    /// <summary>The GPU thread is building a pipeline itself (speculative jobs wait).</summary>
    private int _gpuThreadBuildingPipeline;
    private int _statSpeculativeHeld;

    /// <summary>
    /// The next pipeline job for a worker: the jobs of submitted draws first, then the speculative ones (the newest
    /// program first), which also wait while <paramref name="gpuThreadBuilding"/> (unit-tested: <c>AsyncShaderQueueTests</c>).
    /// </summary>
    internal static bool TryNextPipelineJob<T>(ConcurrentQueue<T> needed, RecentFirstQueue<T> speculative, bool gpuThreadBuilding, out T? job)
        where T : class
    {
        if (needed.TryDequeue(out job))
        {
            return true;
        }

        if (!gpuThreadBuilding && speculative.TryDequeue(out job))
        {
            return true;
        }

        job = null;
        return false;
    }

    private sealed record PipelineJob(GxmVertexProgram Vp, ulong Vk, GxpProgram Fs, ulong Fk, ulong FetchKey, ShaderHints? FetchHints,
        PredictedScene Scene, GxmBlendInfo? Blend, bool FragEnabled, byte PrimitiveType, byte PolygonMode, ulong Static, bool ProgramLoad = false);

    /// <summary>Module of a prefetched key: ready, in flight (wait / run it), or null when the shader job is gone.</summary>
    private ModuleEntry? ModuleFor(GxpProgram gxpProgram, ulong hk, ShaderHints? hints)
    {
        (ulong Hash, ulong hk) key = (gxpProgram.Hash, hk);
        if (_modules.TryGetValue(key, out ModuleEntry? moduleEntry))
        {
            return moduleEntry;
        }

        if (_inflight.TryGetValue(key, out ShaderJob? job))
        {
            return job.RunOrWait(this);
        }

        if (_modules.TryGetValue(key, out moduleEntry))
        {
            return moduleEntry;
        }

        if (hints == null || _stopShaderJobs)
        {
            return null;
        }

        var j = new ShaderJob(gxpProgram, hk, hints);
        return _inflight.TryAdd(key, j) ? j.RunOrWait(this) : ModuleFor(gxpProgram, hk, null);
    }

    private void RunPipelineJob(PipelineJob j)
    {
        ModuleEntry? vsM = ModuleFor(j.Vp.Info.Program, j.Vk, null);
        ModuleEntry? fsM = ModuleFor(j.Fs, j.Fk, null);
        if (vsM?.Gen == null || fsM?.Gen == null || vsM.Module.Handle == 0 || fsM.Module.Handle == 0)
        {
            return;
        }

        PredictedScene predictedScene = j.Scene;
        bool ms = predictedScene.Samples != SampleCountFlags.Count1Bit;
        ulong fsKey = j.Fk;
        if (fsM.Gen.UsesFragColor && ms && _msaaInputFetch && fsM.Gen.RawColorBits == 0)
        {
            fsM = ModuleFor(j.Fs, j.FetchKey, j.FetchHints);
            fsKey = j.FetchKey;
            if (fsM?.Gen == null || fsM.Module.Handle == 0)
            {
                return;
            }
        }
        Format attach = predictedScene.Attach;
        if (fsM.Gen.RawColorBits != 0 && predictedScene.HasColor)
        {
            // integer views: as the draw does (Draw: RawAttachmentFormat, from the surface format the prediction shares
            // with GetRenderTarget), for program load and the draw prefetch alike; the draw prefetch, which sees the
            // draw's exact textures, used to leave them to the GPU thread (a cold replay of a dump with raw G-buffer
            // outputs on an F32F32 surface: 37 built there without program load, 1 with it, its textures of another
            // class than the program-load prediction)
            attach = RawAttachmentFormat(predictedScene.RtFormat, fsM.Gen.RawColorBits);
            if (attach == Format.Undefined || !_core.SupportsUnblendedColorAttachment(attach)
                || ms && (_core.ImageSampleCounts(attach, ImageUsageFlags.ColorAttachmentBit) & predictedScene.Samples) == 0)
            {
                return;
            }
        }

        var vs = new VsEntry { Module = vsM.Module, Gen = vsM.Gen, Origin = vsM.Origin, ProgramHash = j.Vp.Info.Program.Hash, HintKey = j.Vk };
        BuildVertexInput(j.Vp, vsM.Gen, vs);
        var fs = new FsEntry { Module = fsM.Module, Gen = fsM.Gen, Origin = fsM.Origin, ProgramHash = j.Fs.Hash, HintKey = fsKey };
        PrimitiveTopology topology = Formats.Topology(j.PrimitiveType, _core.TriangleFansAsLists);
        byte mask = !j.FragEnabled || j.Fs.IsOutputUndefined ? (byte)0 : j.Blend?.ColorMask ?? 0xF; // see Draw
        bool blendOn = j.Blend is { } bi && !fsM.Gen.UsesFragColor && fsM.Gen.RawColorBits == 0 && !(bi.ColorFunc == 0 && bi.AlphaFunc == 0)
            && !(bi.ColorSrc == 1 && bi.ColorDst == 0 && bi.AlphaSrc == 1 && bi.AlphaDst == 0);
        GxmBlendInfo? blend = j.Blend;
        // as Draw: a one-component surface storing green or alpha blends and masks the host image's red channel
        if (predictedScene.HasColor && GxmColorSurface.StoredComponent(predictedScene.ColorFormat) is var stored && stored != GxmColorSurface.Red)
        {
            (mask, blend) = GxmColorSurface.HostBlend(stored, mask, blend);
        }
        // a programmable-blending program of a one-sample scene draws small pieces in a fetch pass (VulkanRenderer.SingleFetch.cs)
        if (fsM.Gen.UsesFragColor && fsM.Gen.RawColorBits == 0 && !ms && predictedScene.HasColor && j.FetchHints != null)
        {
            BuildFetchPassPipeline(j, vs, topology, mask, attach, j.FetchKey, j.FetchHints);
            if (HalfTilePredicted(j, fsM.Gen, mask, attach))
            {
                // its draws render into the half-float image of a run; the surface's own pipeline stays for the scenes
                // a prediction cannot tell apart (MSAA emulated with one sample: VulkanRenderer.HalfTile.cs)
                ShaderHints halfHints = HalfTileFetchHints(j.FetchHints, mask);
                BuildFetchPassPipeline(j, vs, topology, mask, HalfTileFormat, halfHints.Key(), halfHints);
            }
        }

        var key = new PipelineKey(vs.Module.Handle, fs.Module.Handle, vs.LayoutHash, attach, predictedScene.HasColor,
            blendOn, blend?.ColorFunc ?? 0, blend?.AlphaFunc ?? 0, blend?.ColorSrc ?? 1, blend?.ColorDst ?? 0, blend?.AlphaSrc ?? 1, blend?.AlphaDst ?? 0,
            mask, TopologyClass(topology), Formats.Polygon(j.PolygonMode), predictedScene.Samples, j.Static, DepthClamp: FragmentDepthClamp(fsM.Gen));
        DbgPredictedPipeline(j.Fs.Hash, fsKey, key, j.ProgramLoad);

        // (recorded in pipelines.list when the GPU thread first uses it, not here: a misprediction is never recorded)
        if (_pipelineLibrary && key.Static == 0)
        {
            LinkSharedPipeline(key, vs, fs.Module, topology);
            return;
        }

        if (BuildSharedPipeline(key, vs, fs.Module, topology) == SharedBuild.Built)
        {
            Interlocked.Increment(ref j.ProgramLoad ? ref _statLoadPipelinesBuilt : ref _statPipelinesPrefetched);
        }
    }

    private enum SharedBuild
    {
        Exists, Built, Failed
    }

    /// <summary>Background thread (worker or prewarm): builds a pipeline into the shared table unless it exists or
    /// someone else is building it. The key is claimed first (the GPU thread claims it too when it builds one
    /// itself), so nobody builds the same pipeline twice.</summary>
    private SharedBuild BuildSharedPipeline(in PipelineKey key, VsEntry vs, ShaderModule fsModule, PrimitiveTopology topology)
    {
        if (_sharedPipelines.ContainsKey(key))
        {
            return SharedBuild.Exists;
        }

        var done = new ManualResetEventSlim();
        if (!_pipelineInflight.TryAdd(key, done))
        {
            return SharedBuild.Exists;
        }

        try
        {
            if (_sharedPipelines.ContainsKey(key))
            {
                return SharedBuild.Exists;
            }

            long t0 = FrameLedger.Now();
            Pipeline p = CreatePipeline(key, vs.Module, fsModule, vs.Bindings, vs.Attributes, topology, out DriverCacheAnswer cacheAnswer);
            long buildTicks = FrameLedger.Now() - t0;
            FrameLedger.Add(FrameLedger.Cat.BgPipeline, buildTicks);
            if (p.Handle != 0)
            {
                _workerPipelineTimes.Record(buildTicks);
            }

            if (p.Handle == 0)
            {
                return SharedBuild.Failed;
            }

            if (_sharedPipelines.TryAdd(key, p))
            {
                NotePipelineCreated(cacheAnswer);
                return SharedBuild.Built;
            }
            _vk.DestroyPipeline(_dev, p, null); // another thread got there first
            return SharedBuild.Exists;
        }
        finally
        {
            // published before the claim is released: a lookup sees the claim or the pipeline
            _pipelineInflight.TryRemove(key, out _);
            done.Set();
        }
    }

    /// <summary>Prefetch worker with pipeline libraries: links the pipeline unless it
    /// exists or someone is building it (the key is claimed as in <see cref="BuildSharedPipeline"/>).</summary>
    private SharedBuild LinkSharedPipeline(in PipelineKey key, VsEntry vs, ShaderModule fsModule, PrimitiveTopology topology)
    {
        if (_sharedPipelines.ContainsKey(key))
        {
            return SharedBuild.Exists;
        }

        var done = new ManualResetEventSlim();
        if (!_pipelineInflight.TryAdd(key, done))
        {
            return SharedBuild.Exists;
        }

        try
        {
            if (_sharedPipelines.ContainsKey(key))
            {
                return SharedBuild.Exists;
            }

            long t0 = FrameLedger.Now();
            Pipeline linked = LinkPipeline(key, vs, fsModule, topology, gpuThread: false);
            FrameLedger.AddSince(FrameLedger.Cat.BgPipeline, t0);
            return linked.Handle != 0 ? SharedBuild.Built : SharedBuild.Failed;
        }
        finally
        {
            _pipelineInflight.TryRemove(key, out _);
            done.Set();
        }
    }

    /// <summary>GPU thread: a pipeline a worker is building right now is waited for instead of being built twice.</summary>
    private bool WaitPrefetchedPipeline(in PipelineKey key, out Pipeline p)
    {
        p = default;
        if (!_pipelineInflight.TryGetValue(key, out ManualResetEventSlim? manualResetEventSlim))
        {
            return false;
        }

        long t0 = FrameLedger.Now();
        HoldStallForFrame();
        manualResetEventSlim.Wait();
        long dt = FrameLedger.Now() - t0;
        FrameLedger.Add(FrameLedger.Cat.ShaderWait, dt);
        _statPipelineWaits++;
        _statPipelineWaitTicks += dt;
        _frameStallTicks += dt; // a frame waiting for a worker's pipeline stalls like one compiling it
        _shaderPath.WaitedForDriver(dt);
        NoteStallWhat(PipelineName(in key) + " (waited for a worker building it)", dt);
        return _sharedPipelines.TryGetValue(key, out p);
    }

    private bool NeedsJob(GxpProgram gxpProgram, ulong hk) => !_modules.ContainsKey((gxpProgram.Hash, hk)) && !_inflight.ContainsKey((gxpProgram.Hash, hk));

    /// <param name="speculativeBatch">non-zero: a program-load prediction of that batch (<see cref="_speculativeShaderJobs"/>)</param>
    private void Queue(GxpProgram gxpProgram, ulong hk, ShaderHints hints, long speculativeBatch = 0)
    {
        // the same shader was queued when the game created the program (VulkanRenderer.ProgramLoad.cs)
        if (TryProgramLoadModule(gxpProgram, hk, hints, wait: false, out _, promote: speculativeBatch == 0))
        {
            return;
        }

        var job = new ShaderJob(gxpProgram, hk, hints, speculative: speculativeBatch != 0);
        if (!_inflight.TryAdd((gxpProgram.Hash, hk), job))
        {
            return;
        }

        if (!EnsureShaderWorkers())
        {
            job.Cancel(this);
            return;
        } // renderer shutting down: drop it
        Interlocked.Increment(ref _statAsyncQueued);
        if (speculativeBatch != 0)
        {
            _speculativeShaderJobs.Enqueue(job, speculativeBatch);
        }
        else
        {
            _shaderJobs.Enqueue(job);
        }

        _workAvailable.Release();
    }

    /// <summary>A draw needs a shader the boot rebuild or a program load queued and no worker started yet: it moves
    /// ahead of the rest of them, into the queue of the draws (DXVK: requestCompileShader raises a registered shader's
    /// priority when a draw needs it).</summary>
    private void PromoteQueuedJob(ulong programHash, ulong hintKey)
    {
        if (!_inflight.TryGetValue((programHash, hintKey), out ShaderJob? job) || !job.TryPromote())
        {
            return;
        }

        Interlocked.Increment(ref _statPromotedJobs);
        _shaderJobs.Enqueue(job);
        _workAvailable.Release();
    }

    private int _statPromotedJobs;

    /// <summary>Driver time of each pipeline the workers built (program load, draw prefetch, prewarm): cold or warm
    /// driver cache, in the session line and the F8 renderer description.</summary>
    private readonly PipelineBuildTimes _workerPipelineTimes = new();

    /// <summary>The workers' pipeline build times so far (tests, diagnostics).</summary>
    internal PipelineBuildTimes WorkerPipelineTimes => _workerPipelineTimes;

    /// <summary>Starts the worker pool on first use; false once the renderer is shutting down.</summary>
    private bool EnsureShaderWorkers()
    {
        if (_shaderWorkers != null)
        {
            return !_stopShaderJobs;
        }

        lock (_inflight)
        {
            if (_stopShaderJobs)
            {
                return false;
            }

            if (_shaderWorkers != null)
            {
                return true;
            }

            var workers = new Thread[_shaderWorkerCount];
            for (int i = 0; i < workers.Length; i++)
            {
                // the workers above the steady share are the spare ones, at below-normal priority: they only take the
                // cores the guest threads, the GPU thread and the steady workers leave idle
                bool spare = i >= _workerBudget.Steady;
                // the "Shader worker" prefix is how the Android thread placement recognises them (ThreadPlacement.Classify)
                workers[i] = new Thread(() =>
                {
                    NativeThread.Register("Shader worker");
                    t_shaderWorker = true;
                    // the managed priority alone does nothing on Linux/Android: there the spare workers get a nice value
                    if (spare || s_workerPriority != ThreadPriority.Normal)
                    {
                        HostThreads.LowerCurrent(spare ? ThreadPriority.BelowNormal : s_workerPriority);
                    }

                    WorkerLoop(spare);
                })
                {
                    IsBackground = true,
                    Name = spare ? $"Shader worker {i} (spare)" : $"Shader worker {i}",
                    Priority = spare ? ThreadPriority.BelowNormal : s_workerPriority
                };
                workers[i].Start();
            }
            _shaderWorkers = workers;
            return true;
        }
    }

    /// <summary>Pipeline jobs a worker ran while shader jobs queued after them were still waiting.</summary>
    private int _statPipelinesAheadOfShaders;

    /// <summary>Tests: when set, the workers wait for it before taking each job (null otherwise).</summary>
    private ManualResetEventSlim? TestWorkerGate { get; set; }

    /// <summary>Tests: called on a worker when it starts a shader job, before the job runs (null otherwise).</summary>
    private Action? TestJobStarted { get; set; }

    /// <param name="spare">a worker above the steady share (<see cref="ShaderWorkerBudget.Spare"/>)</param>
    private void WorkerLoop(bool spare)
    {
        while (true)
        {
            TestWorkerGate?.Wait();
            // the CPU budget: a spare worker runs only while a thread waits for the workers
            if (!TryEnterWorkerSlot(spare))
            {
                if (_stopShaderJobs)
                {
                    return;
                }

                Interlocked.Increment(ref _workersParked);
                _stallBoost.Wait(50);
                Interlocked.Decrement(ref _workersParked);
                continue;
            }

            bool ran;
            try
            {
                ran = RunNextJob();
            }
            finally
            {
                Interlocked.Decrement(ref _workersRunning);
            }

            if (ran)
            {
                if (spare)
                {
                    Interlocked.Increment(ref _statJobsInStall);
                }

                continue;
            }

            if (_stopShaderJobs)
            {
                return;
            }

            _workAvailable.Wait(50);
        }
    }

    /// <summary>Worker: runs the next job, in priority order (false when there is none).</summary>
    private bool RunNextJob()
    {
        // the scene-start load of a predicted multisampled scene first: one small pipeline per surface format, needed
        // before the scene's first draw (VulkanRenderer.MsaaNative.cs, PrebuildMsaaLoad)
        if (RunMsaaLoadJob())
        {
            return true;
        }

        // shader jobs first: pipeline jobs need their modules; but a pipeline whose shaders are no longer pending goes
        // ahead of the shader jobs queued after it, so the work finishes in the order it was submitted, as the GPU
        // thread needs it (a cold replay of a dump: a first frame with 127 new shaders and 40 pipelines left every
        // pipeline queued behind all the shaders, and the GPU thread built the 8-13 it reached first itself)
        if (PipelineJobReadyFirst())
        {
            bool shadersQueued = !_shaderJobs.IsEmpty;
            if (TryRunPipelineJob())
            {
                if (shadersQueued)
                {
                    Interlocked.Increment(ref _statPipelinesAheadOfShaders);
                }

                return true;
            }
        }

        if (_shaderJobs.TryDequeue(out ShaderJob? shaderJob))
        {
            if (_stopShaderJobs || _deviceLost)
            {
                shaderJob.Cancel(this);
            }
            else
            {
                shaderJob.TryRun(this);
            }

            return true;
        }

        if (TryRunPipelineJob())
        {
            return true;
        }

        // the shaders predicted at program load without a pipeline of their own (a vertex program, a combination
        // without a vertex program object), the newest program first
        if (_speculativeShaderJobs.TryDequeue(out ShaderJob? speculativeJob) && speculativeJob != null)
        {
            if (_stopShaderJobs || _deviceLost)
            {
                speculativeJob.Cancel(this);
            }
            else
            {
                speculativeJob.TryRun(this);
            }

            return true;
        }

        // the boot rebuild comes last: whatever the running game asks for goes first
        if (_rebuildJobs.TryDequeue(out object? rebuildItem))
        {
            RunRebuildItem(rebuildItem);
            return true;
        }

        // then the recorded pipelines of the prewarm (VulkanRenderer.Cache.cs, Prewarm)
        if (RunPrewarmItem())
        {
            return true;
        }

        // last, the optimised pipelines that replace linked ones (VulkanRenderer.PipelineLibrary.cs)
        try
        {
            return RunOptimizeJob();
        }
        catch (Exception e)
        {
            Log.WarnOnce("pipeline-optimize", $"[shader worker] optimised pipeline failed: {e.Message}");
            return true;
        }
    }

    /// <summary>Worker: the oldest pipeline job can run now (no shader job of its vertex or fragment module is queued or
    /// running), so it goes ahead of the shader jobs queued after it.</summary>
    private bool PipelineJobReadyFirst()
    {
        if (!_pipelineJobs.TryPeek(out PipelineJob? head))
        {
            return false;
        }

        return !_inflight.ContainsKey((head.Vp.Info.Program.Hash, head.Vk)) && !_inflight.ContainsKey((head.Fs.Hash, head.Fk));
    }

    /// <summary>Worker: runs the oldest pipeline job (false when there is none).</summary>
    private bool TryRunPipelineJob()
    {
        bool gpuThreadBuilding = Volatile.Read(ref _gpuThreadBuildingPipeline) != 0;
        if (!TryNextPipelineJob(_pipelineJobs, _speculativePipelineJobs, gpuThreadBuilding, out PipelineJob? pipelineJob) || pipelineJob == null)
        {
            if (gpuThreadBuilding && !_speculativePipelineJobs.IsEmpty)
            {
                Interlocked.Increment(ref _statSpeculativeHeld);
            }

            return false;
        }

        Interlocked.Increment(ref _pipelineJobsRunning);
        if (!_stopShaderJobs && !_deviceLost)
        {
            try
            {
                RunPipelineJob(pipelineJob);
            }
            catch (Exception e)
            {
                Log.WarnOnce("pipeline-prefetch", $"[shader worker] pipeline prefetch failed: {e.Message}");
            }
        }

        Interlocked.Decrement(ref _pipelineJobsRunning);
        return true;
    }

    private readonly SemaphoreSlim _workAvailable = new(0);

    /// <summary>
    /// Renderer teardown, before any Vulkan object is destroyed: stops new prefetches (and waits for the ones running on
    /// guest threads), cancels queued jobs, waits for the jobs a worker is executing (they create objects on this
    /// device) and joins the workers. Anything published by then is owned by the module/pipeline tables and destroyed
    /// with them.
    /// </summary>
    private void StopShaderWorkers()
    {
        lock (_inflight)
        {
            _stopShaderJobs = true;
        }

        // Dekker with Prefetch (announce in _prefetchActive, then re-read the flag): the flag store must be visible
        // before the count is read. Leaving the lock is only a release (ARM64: the store may pass the later load), so
        // a Prefetch could miss the flag while this reads a count of 0 and the device is destroyed under it.
        Interlocked.MemoryBarrier();
        var spin = new SpinWait();
        while (Volatile.Read(ref _prefetchActive) != 0)
        {
            spin.SpinOnce();
        }

        if (_shaderWorkers != null)
        {
            _stallBoost.Set(); // the workers held back by the budget see the stop too
            _workAvailable.Release(_shaderWorkers.Length);
            foreach (Thread t in _shaderWorkers)
            {
                t.Join();
            }
        }
        while (_shaderJobs.TryDequeue(out ShaderJob? shaderJob))
        {
            shaderJob.Cancel(this);
        }

        while (_speculativeShaderJobs.TryDequeue(out ShaderJob? speculativeJob))
        {
            speculativeJob?.Cancel(this);
        }

        _pipelineJobs.Clear();
        _speculativePipelineJobs.Clear();
        DrainRebuildQueue();
        foreach (ShaderJob job in _inflight.Values)
        {
            job.Cancel(this);
        }
    }
}
