using Silk.NET.Vulkan;
using System.Globalization;
using System.Text;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// F8 capture: the z/w range of the vertices of the draws whose vertex program had a fully clipped draw
/// (VulkanRenderer.ClipStats.cs names those draws; this says where their vertices were: behind the near plane, past the
/// far plane, w &lt; 0...). While the clip statistics run on a device with vertex stores, a draw of such a program is
/// followed by a measuring draw of the same vertices: a pipeline of its own with rasterizer discard, no fragment
/// shader and the <see cref="ShaderHints.PositionRange"/> variant of the vertex shader, which folds every clip-space
/// z, w and z/w into the draw's slot (its push-constant draw id) of the frame's position range buffer (set 0 binding
/// <see cref="ShaderGenerator.PositionRangeBinding"/>). The game's draw keeps its shaders and its pipeline: a recording
/// asks for no new pipeline of the scene (the variant used to replace the draw's vertex shader, so every pipeline of a
/// measured program was compiled again on the GPU thread: Killzone Mercenary, 79 of them in the first recorded frame).
/// The measuring pipelines are built by one below-normal thread; until one is ready its draws are counted as waiting.
/// The slot is read when the frame's fence signalled, and every <see cref="ClipLinePresents"/> presents the measured
/// draws become one "[clip-zw]" line of the detailed log, which the capture's report.txt lists under its clipping
/// section, with one more line at the end of the recording: the pipelines the recording itself built, and where. The
/// variants are never stored in the shader pack, recipes or pipeline list. Off (no capture), a draw reads one flag.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Measured draws named per line.</summary>
    private const int ClipZwNamedDraws = 8;
    /// <summary>Vertex programs remembered as having had a fully clipped draw.</summary>
    private const int ClipZwMaxPrograms = 1024;

    /// <summary>One measured draw (its slot is its index).</summary>
    private struct ClipZwDraw
    {
        public long Present;
        public int Id;
        public uint Surface;
        public ulong Vs;
        public bool Recorded;
    }

    /// <summary>A frame's position range buffer (host-visible) and the draws of its slots.</summary>
    private sealed class ClipZwFrame
    {
        public Buffer Buf;
        public DeviceMemory Mem;
        public uint* Words;
        public int Used;
        public readonly ClipZwDraw[] Draws = new ClipZwDraw[ShaderGenerator.PositionRangeSlots];
        /// <summary>Two timestamps per slot around its measuring draw (none when the device has no timestamps).</summary>
        public QueryPool Times;
        public ulong[]? TimeResults;
    }

    private readonly bool _clipZwAll;
    /// <summary>The frame being recorded measures (decided when its command buffer begins).</summary>
    private bool _clipZwOn;
    /// <summary>Slot of the draw being recorded (-1: not measured): its push-constant draw id.</summary>
    private int _clipZwSlot = -1;
    /// <summary>Vertex program of the draw being recorded (ClipNoteDraw keeps it with the draw's counts).</summary>
    private ulong _clipDrawVs;
    private readonly HashSet<ulong> _clipZwPrograms = new();
    private readonly List<string> _clipZwNamed = new();
    private long _clipZwWindowStart = -1, _clipZwWindowDraws;
    /// <summary>Draws of the window not measured: their measuring pipeline was still being built, or their vertex
    /// program stores to memory (running it twice could change what the game reads).</summary>
    private long _clipZwWindowWaiting, _clipZwWindowStores;
    /// <summary>GPU time the window's measuring draws added (ns) and the frames it was read from.</summary>
    private double _clipZwWindowGpuNs;
    private long _clipZwWindowTimedFrames;
    private bool _clipZwNoticeGiven;

    /// <summary>A measuring pipeline: published by the builder with <see cref="Ready"/> (default handle: failed).</summary>
    private sealed class ClipZwPipeline
    {
        public Pipeline Pipeline;
        public bool Ready;
    }

    /// <summary>A measuring pipeline to build: the game pipeline's key without its fragment half.</summary>
    private sealed record ClipZwJob(PipelineKey Key, GxmVertexProgram Program, ShaderHints Hints, PrimitiveTopology Topology, ClipZwPipeline Result);

    /// <summary>GPU thread: the measuring pipelines asked for, by <see cref="ClipZwKey"/>.</summary>
    private readonly Dictionary<PipelineKey, ClipZwPipeline> _clipZwPipelines = new();
    /// <summary>Pending jobs; also the lock of the builder's start and stop.</summary>
    private readonly Queue<ClipZwJob> _clipZwJobs = new();
    /// <summary>The position range variants, by the module they are the variant of (only whoever builds touches it).</summary>
    private readonly Dictionary<(GxmVertexProgram, ulong), VsEntry> _clipZwShaders = new();
    private Thread? _clipZwBuilder;
    private bool _clipZwBuilderRunning, _clipZwBuilderStop;
    private long _clipZwBuilt, _clipZwBuiltOnGpuThread, _clipZwBuildTicks;
    /// <summary>The counters above, and the game's pipelines built on the GPU thread, when the recording started.</summary>
    private (long Built, long OnGpuThread, long Ticks, long GamePipelines) _clipZwAtStart;

    /// <summary>The last "[clip-zw]" line (tests).</summary>
    internal string? LastClipZwLine { get; private set; }

    /// <summary>The line that ended the last recording (tests).</summary>
    internal string? LastClipZwSummary { get; private set; }

    /// <summary>Measuring pipelines built, all threads and on the GPU thread (tests).</summary>
    internal (long All, long GpuThread) ClipZwPipelinesBuilt => (Interlocked.Read(ref _clipZwBuilt), Interlocked.Read(ref _clipZwBuiltOnGpuThread));

    /// <summary>Whether every measuring pipeline asked for was built (tests).</summary>
    internal bool ClipZwBuilderIdle
    {
        get
        {
            lock (_clipZwJobs)
            {
                return !_clipZwBuilderRunning;
            }
        }
    }

    /// <summary>Draws followed by a measuring draw (tests).</summary>
    internal long ClipZwDrawsMeasured { get; private set; }

    /// <summary>Start of a frame's command buffer: whether its draws may be measured.</summary>
    private void ResetClipZw(Frame f)
    {
        _clipZwOn = false;
        _clipZwSlot = -1;
        if (!ClipStatsActive(_clipOption, DebugMode.Enabled))
        {
            if (_clipZwWindowStart >= 0 || _clipZwNoticeGiven)
            {
                FlushClipZw();
                EndClipZwRecording();
                _clipZwNoticeGiven = false;
            }

            return;
        }

        if (!_generatorOptions.VertexStores)
        {
            if (!_clipZwNoticeGiven)
            {
                _clipZwNoticeGiven = true;
                LastClipZwLine = "[clip-zw] not measured: the GPU driver has no vertex stores (vertexPipelineStoresAndAtomics), so the z/w range of the fully clipped draws is not in this capture";
                Log.Info(LastClipZwLine);
            }

            return;
        }

        // without pipeline statistics no draw is known to be fully clipped (tests measure every draw)
        if (!_core.PipelineStatisticsQuery && !_clipZwAll)
        {
            return;
        }

        f.ClipZw ??= new ClipZwFrame();
        if (f.ClipZw.Buf.Handle == 0)
        {
            ulong size = (ulong)ShaderGenerator.PositionRangeSlots * ShaderGenerator.PositionRangeWords * sizeof(uint);
            (Buffer buffer, DeviceMemory memory, nint mapped) = _core.CreateHostBuffer(size, BufferUsageFlags.StorageBufferBit, MemCat.DebugRing);
            f.ClipZw.Buf = buffer;
            f.ClipZw.Mem = memory;
            f.ClipZw.Words = (uint*)mapped;
        }

        if (f.ClipZw.Times.Handle == 0 && TimestampsOk())
        {
            var timesInfo = new QueryPoolCreateInfo
            {
                SType = StructureType.QueryPoolCreateInfo,
                QueryType = QueryType.Timestamp,
                QueryCount = ClipZwTimeQueries,
            };
            if (_vk.CreateQueryPool(_dev, in timesInfo, null, out f.ClipZw.Times) != Result.Success)
            {
                f.ClipZw.Times = default;
            }
            else
            {
                f.ClipZw.TimeResults = new ulong[ClipZwTimeQueries * 2]; // value and availability
            }
        }

        if (f.ClipZw.Times.Handle != 0)
        {
            _vk.CmdResetQueryPool(f.Cmd, f.ClipZw.Times, 0, ClipZwTimeQueries);
        }

        f.ClipZw.Used = 0;
        _clipZwOn = true;
        if (!_clipZwNoticeGiven)
        {
            _clipZwAtStart = (Interlocked.Read(ref _clipZwBuilt), Interlocked.Read(ref _clipZwBuiltOnGpuThread), Interlocked.Read(ref _clipZwBuildTicks), _statGpuPipelines);
        }

        _clipZwNoticeGiven = true;
        if (_clipZwWindowStart < 0)
        {
            _clipZwWindowStart = _presentCount;
        }
    }

    /// <summary>The measuring pipeline of the draw when the draw is measured now (its slot taken and cleared), else
    /// the default handle.</summary>
    private Pipeline ClipZwPipelineOf(DrawCommand d, in PipelineKey drawKey, VsEntry vs, PrimitiveTopology topology)
    {
        ClipZwFrame frame = F.ClipZw!;
        _clipDrawVs = d.VertexProgram.Info.Program.Hash;
        if ((!_clipZwAll && !_clipZwPrograms.Contains(_clipDrawVs)) || frame.Used >= ShaderGenerator.PositionRangeSlots)
        {
            return default;
        }

        if (vs.Gen!.WritesMemory)
        {
            _clipZwWindowStores++;
            return default;
        }

        PipelineKey key = ClipZwKey(in drawKey);
        if (!_clipZwPipelines.TryGetValue(key, out ClipZwPipeline? measuring))
        {
            measuring = new ClipZwPipeline();
            _clipZwPipelines[key] = measuring;
            QueueClipZwPipeline(new ClipZwJob(key, d.VertexProgram, VertexHints(d, VertexVaryingMask(d)) with { PositionRange = true, FragmentClip = FragmentClip(d) }, topology, measuring));
        }

        if (!Volatile.Read(ref measuring.Ready))
        {
            _clipZwWindowWaiting++;
            return default;
        }

        if (measuring.Pipeline.Handle == 0)
        {
            return default; // the builder said why
        }

        _clipZwSlot = frame.Used++;
        PositionRangeBuffer.Clear(new Span<uint>(frame.Words + _clipZwSlot * ShaderGenerator.PositionRangeWords, ShaderGenerator.PositionRangeWords));
        frame.Draws[_clipZwSlot] = default;
        return measuring.Pipeline;
    }

    /// <summary>What a measuring pipeline shares with the draw's: the vertex half and what the render pass must match.
    /// The fragment shader, blend, mask, polygon mode and depth clamp do not matter without rasterization.</summary>
    private static PipelineKey ClipZwKey(in PipelineKey drawKey)
    {
        return drawKey with
        {
            Fs = 0,
            Blend = false,
            ColorFunc = 0,
            AlphaFunc = 0,
            ColorSrc = 1,
            ColorDst = 0,
            AlphaSrc = 1,
            AlphaDst = 0,
            Mask = 0,
            Polygon = PolygonMode.Fill,
            TileWord1 = Math.Min(drawKey.TileWord1, (byte)1),
            DepthClamp = false,
        };
    }

    /// <summary>GPU thread: the pipeline is built by the builder thread (a thread of its own: also when the shader workers
    /// are off), or here in a renderer without background pipelines (<see cref="VulkanRendererOptions.AsyncPipelines"/> off).</summary>
    private void QueueClipZwPipeline(ClipZwJob job)
    {
        if (!_options.AsyncPipelines)
        {
            Interlocked.Increment(ref _clipZwBuiltOnGpuThread);
            BuildClipZwPipeline(job);
            return;
        }

        lock (_clipZwJobs)
        {
            _clipZwJobs.Enqueue(job);
            if (_clipZwBuilderRunning || _clipZwBuilderStop)
            {
                return;
            }

            _clipZwBuilderRunning = true;
            _clipZwBuilder = new Thread(ClipZwBuilderMain)
            {
                IsBackground = true,
                Name = "F8 measuring pipelines",
                Priority = ThreadPriority.BelowNormal
            };
            _clipZwBuilder.Start();
        }
    }

    /// <summary>The builder thread: builds what is queued, then ends (the next job starts another).</summary>
    private void ClipZwBuilderMain()
    {
        HostThreads.LowerCurrent(ThreadPriority.BelowNormal);
        while (true)
        {
            ClipZwJob? job;
            lock (_clipZwJobs)
            {
                if (_clipZwBuilderStop || _deviceLost || !_clipZwJobs.TryDequeue(out job))
                {
                    _clipZwBuilderRunning = false;
                    return;
                }
            }

            BuildClipZwPipeline(job);
        }
    }

    /// <summary>Translates the position range variant (once per vertex shader) and builds the measuring pipeline; what
    /// cannot be measured is published with the default handle.</summary>
    private void BuildClipZwPipeline(ClipZwJob job)
    {
        long start = FrameLedger.Now();
        ulong hash = job.Program.Info.Program.Hash;
        try
        {
            if (!_clipZwShaders.TryGetValue((job.Program, job.Key.Vs), out VsEntry? vs))
            {
                vs = TranslateClipZwVariant(job);
                _clipZwShaders[(job.Program, job.Key.Vs)] = vs;
            }

            // the measuring draw reads the vertex buffers the game's draw bound
            if (!vs.Failed && vs.LayoutHash != job.Key.VertexLayout)
            {
                Log.WarnOnce($"clipzw{hash:X16}", $"[clip-zw] vertex shader {hash:X16}: the position range variant has another vertex layout, not measured");
            }
            else if (!vs.Failed)
            {
                job.Result.Pipeline = CreatePipeline(job.Key with { Vs = vs.Module.Handle }, vs.Module, default, vs.Bindings, vs.Attributes, job.Topology, out _, vertexOnly: true);
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce($"clipzw{hash:X16}", $"[clip-zw] vertex shader {hash:X16}: no measuring pipeline: {e.Message}");
        }

        long ticks = FrameLedger.Now() - start;
        FrameLedger.Add(FrameLedger.Cat.BgPipeline, ticks);
        Interlocked.Add(ref _clipZwBuildTicks, ticks);
        Interlocked.Increment(ref _clipZwBuilt);
        Volatile.Write(ref job.Result.Ready, true);
    }

    private VsEntry TranslateClipZwVariant(ClipZwJob job)
    {
        ulong hash = job.Program.Info.Program.Hash;
        var entry = new VsEntry { Failed = true, ProgramHash = hash, Vp = job.Program };
        GeneratedShader gen = ShaderGenerator.Generate(job.Program.Info.Program, job.Hints, _generatorOptions, spirvDirect: true);
        if (!gen.MeasuresPositionRange)
        {
            return entry;
        }

        if (gen.Spirv is not { } spirv)
        {
            Log.WarnOnce($"clipzw{hash:X16}", $"[clip-zw] vertex shader {hash:X16}: the position range variant was not translated: {gen.NoModuleReason ?? "no reason given"}");
            return entry;
        }

        entry.Module = CreateShaderModule(spirv);
        entry.Gen = gen;
        entry.Origin = ShaderOrigins.Of(gen);
        BuildVertexInput(job.Program, gen, entry);
        entry.Failed = false;
        return entry;
    }

    /// <summary>The measuring draw, right after the game's draw: the same buffers, sets and dynamic state.</summary>
    private void ClipZwRecordDraw(CommandBuffer cmd, Pipeline pipeline, uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset)
    {
        // the GPU time the measuring draw adds: from the end of the work before it (the game's draw) to its own end
        QueryPool times = F.ClipZw!.Times;
        if (times.Handle != 0)
        {
            _vk.CmdWriteTimestamp(cmd, PipelineStageFlags.BottomOfPipeBit, times, (uint)_clipZwSlot * 2);
        }

        _cmd.CmdBindPipeline(cmd, PipelineBindPoint.Graphics, pipeline);
        _boundPipeline = pipeline; // the next draw binds its own
        PushConstants pc = _dyn.Push;
        pc.DrawId = _clipZwSlot;
        _cmd.CmdPushConstants(cmd, _pipelineLayout, ShaderStageFlags.VertexBit | ShaderStageFlags.FragmentBit, 0, (uint)sizeof(PushConstants), &pc);
        _dyn.Push = pc; // the next draw pushes its own
        _cmd.CmdDrawIndexed(cmd, indexCount, instanceCount, firstIndex, vertexOffset, 0);
        if (times.Handle != 0)
        {
            _vk.CmdWriteTimestamp(cmd, PipelineStageFlags.BottomOfPipeBit, times, (uint)_clipZwSlot * 2 + 1);
        }
    }

    /// <summary>Timestamps of a frame's measuring draws: two per slot.</summary>
    private const uint ClipZwTimeQueries = ShaderGenerator.PositionRangeSlots * 2;

    /// <summary>The measuring draws' GPU time of a completed frame (ns; 0 without timestamps or results).</summary>
    private double ClipZwFrameGpuNs(ClipZwFrame frame)
    {
        if (frame.Times.Handle == 0 || frame.Used == 0)
        {
            return 0;
        }

        // with availability: a slot taken by a draw that was not recorded has no timestamps, the others still count
        uint count = (uint)frame.Used * 2;
        fixed (ulong* results = frame.TimeResults)
        {
            Result read = _vk.GetQueryPoolResults(_dev, frame.Times, 0, count, (nuint)(count * 2 * sizeof(ulong)), results, 2 * sizeof(ulong),
                QueryResultFlags.Result64Bit | QueryResultFlags.ResultWithAvailabilityBit);
            if (read != Result.Success && read != Result.NotReady)
            {
                return 0;
            }
        }

        double ns = 0;
        ulong[] times = frame.TimeResults!;
        for (int slot = 0; slot < frame.Used; slot++)
        {
            int at = slot * 4; // two queries, each a value and its availability
            if (!frame.Draws[slot].Recorded || times[at + 1] == 0 || times[at + 3] == 0)
            {
                continue;
            }

            ulong begin = times[at] & _timestampMask, end = times[at + 2] & _timestampMask;
            if (end > begin)
            {
                ns += (end - begin) * _timePeriodNs;
            }
        }

        return ns;
    }

    /// <summary>The recording ended: jobs not started are dropped (the next recording asks again), and one line says
    /// which pipelines the recording itself built.</summary>
    private void EndClipZwRecording()
    {
        int dropped = 0;
        lock (_clipZwJobs)
        {
            while (_clipZwJobs.TryDequeue(out ClipZwJob? job))
            {
                _clipZwPipelines.Remove(job.Key);
                dropped++;
            }
        }

        if (!_generatorOptions.VertexStores)
        {
            return;
        }

        long built = Interlocked.Read(ref _clipZwBuilt) - _clipZwAtStart.Built;
        long onGpuThread = Interlocked.Read(ref _clipZwBuiltOnGpuThread) - _clipZwAtStart.OnGpuThread;
        double ms = (Interlocked.Read(ref _clipZwBuildTicks) - _clipZwAtStart.Ticks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        LastClipZwSummary = string.Create(CultureInfo.InvariantCulture,
            $"[clip-zw] pipelines the recording itself built: {built} measuring pipelines in {ms:F0} ms, {onGpuThread} of them on the GPU thread ({dropped} not started at the stop), key field Vs: the position range variant; pipelines of the game built on the GPU thread meanwhile: {_statGpuPipelines - _clipZwAtStart.GamePipelines}");
        Log.Info(LastClipZwSummary);
    }

    private void StopClipZwBuilder()
    {
        Thread? builder;
        lock (_clipZwJobs)
        {
            _clipZwBuilderStop = true;
            _clipZwJobs.Clear();
            builder = _clipZwBuilder;
        }

        builder?.Join();
    }

    /// <summary>A new set 0 of a measuring frame: binding 9 is the frame's position range buffer.</summary>
    private void ClipZwBindBuffer(DescriptorSet set)
    {
        var bufferInfo = new DescriptorBufferInfo(F.ClipZw!.Buf, 0, Vk.WholeSize);
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = set,
            DstBinding = (uint)ShaderGenerator.PositionRangeBinding,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.StorageBuffer,
            PBufferInfo = &bufferInfo
        };
        _vk.UpdateDescriptorSets(_dev, 1, &write, 0, null);
    }

    /// <summary>After a measured draw was recorded: which draw its slot belongs to.</summary>
    private void ClipZwNoteDraw()
    {
        ref ClipZwDraw draw = ref F.ClipZw!.Draws[_clipZwSlot];
        draw.Present = _presentCount + 1;
        draw.Id = _drawSerial;
        draw.Surface = _renderTarget?.Address ?? _depth?.Address ?? 0;
        draw.Vs = _clipDrawVs;
        draw.Recorded = true;
        ClipZwDrawsMeasured++;
        _clipZwSlot = -1;
    }

    /// <summary>A fully clipped draw (ClipStats): later draws of its vertex program are measured.</summary>
    private void ClipZwNoteFullyClipped(ulong vertexProgram)
    {
        if (_generatorOptions.VertexStores && _clipZwPrograms.Count < ClipZwMaxPrograms)
        {
            _clipZwPrograms.Add(vertexProgram);
        }
    }

    /// <summary>The frame's fence signalled: its measured draws are read (no wait: the buffer is host-coherent).</summary>
    private void CompleteClipZw(Frame f)
    {
        if (f.ClipZw is not { Used: > 0 } frame)
        {
            return;
        }

        if (frame.Times.Handle != 0)
        {
            _clipZwWindowGpuNs += ClipZwFrameGpuNs(frame);
            _clipZwWindowTimedFrames++;
        }

        for (int slot = 0; slot < frame.Used; slot++)
        {
            ref ClipZwDraw draw = ref frame.Draws[slot];
            if (!draw.Recorded)
            {
                continue;
            }

            draw.Recorded = false;
            _clipZwWindowDraws++;
            if (_clipZwNamed.Count < ClipZwNamedDraws)
            {
                var words = new ReadOnlySpan<uint>(frame.Words + slot * ShaderGenerator.PositionRangeWords, ShaderGenerator.PositionRangeWords);
                _clipZwNamed.Add(string.Create(CultureInfo.InvariantCulture, $"p{draw.Present}#{draw.Id}@0x{draw.Surface:X8} vs {draw.Vs:X16} {PositionRangeBuffer.Format(words)}"));
            }
        }

        frame.Used = 0;
        if (_clipZwWindowStart >= 0 && _presentCount - _clipZwWindowStart >= ClipLinePresents)
        {
            FlushClipZw();
        }
    }

    /// <summary>Logs the window's "[clip-zw] presents #A-#B: N draws measured (...): p#present#id@0xSURFACE vs
    /// HASH z [..] w [..] z/w [..]; ..." line (when a draw was measured) and starts a new window.</summary>
    internal void FlushClipZw()
    {
        if (_clipZwWindowStart >= 0 && _clipZwWindowDraws + _clipZwWindowWaiting + _clipZwWindowStores > 0)
        {
            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"[clip-zw] presents #{_clipZwWindowStart + 1}-#{_presentCount}: {_clipZwWindowDraws} draws measured");
            sb.Append(_clipZwAll ? " (every draw)" : " (vertex programs with a fully clipped draw)");
            if (_clipZwWindowWaiting > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $", {_clipZwWindowWaiting} drawn before their measuring pipeline was ready");
            }

            if (_clipZwWindowStores > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $", {_clipZwWindowStores} not measured (vertex programs that store to memory)");
            }

            if (_clipZwWindowTimedFrames > 0)
            {
                // a cost of the capture, on the GPU: what the report's "Capture cost" line adds up
                sb.Append(CultureInfo.InvariantCulture, $", measuring draws {_clipZwWindowGpuNs / 1e6 / _clipZwWindowTimedFrames:F2} ms of GPU per frame");
            }

            for (int i = 0; i < _clipZwNamed.Count; i++)
            {
                sb.Append(i == 0 ? ": " : "; ");
                sb.Append(_clipZwNamed[i]);
            }

            if (_clipZwWindowDraws > _clipZwNamed.Count)
            {
                sb.Append(" ...");
            }

            LastClipZwLine = sb.ToString();
            Log.Info(LastClipZwLine);
        }

        _clipZwNamed.Clear();
        _clipZwWindowDraws = 0;
        _clipZwWindowWaiting = 0;
        _clipZwWindowStores = 0;
        _clipZwWindowGpuNs = 0;
        _clipZwWindowTimedFrames = 0;
        _clipZwWindowStart = _clipZwOn ? _presentCount : -1;
    }

    private void DestroyClipZw(Frame f)
    {
        if (f.ClipZw is { Buf.Handle: not 0 } frame)
        {
            _core.DestroyBuffer(frame.Buf, frame.Mem);
            frame.Buf = default;
        }

        if (f.ClipZw is { Times.Handle: not 0 } timed)
        {
            _vk.DestroyQueryPool(_dev, timed.Times, null);
            timed.Times = default;
        }

        f.ClipZw = null;
    }

    /// <summary>After <see cref="StopClipZwBuilder"/> and the device's idle wait.</summary>
    private void DestroyClipZwShaders()
    {
        foreach (ClipZwPipeline measuring in _clipZwPipelines.Values)
        {
            if (measuring.Pipeline.Handle != 0)
            {
                _vk.DestroyPipeline(_dev, measuring.Pipeline, null);
            }
        }

        _clipZwPipelines.Clear();
        foreach (VsEntry vs in _clipZwShaders.Values)
        {
            if (vs.Module.Handle != 0)
            {
                _vk.DestroyShaderModule(_dev, vs.Module, null);
            }
        }

        _clipZwShaders.Clear();
    }
}
