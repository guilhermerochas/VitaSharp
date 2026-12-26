using Silk.NET.Vulkan;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Result of a runtime diagnostic capture (renderer part).</summary>
public sealed class DiagnosticCaptureResult
{
    public string Dir = "";
    /// <summary>Present number at which the trace was armed (the traced frame is the one after it).</summary>
    public long Present;
    public int Draws, Targets, Textures;
    public bool Screenshot;
    public uint FrameWidth, FrameHeight;
    public string? Error;
    public double Milliseconds;
    /// <summary>Frames written to replay/ (0 = ring off: debug mode was off, -1 = failed).</summary>
    public int ReplayFrames;
    /// <summary>Frames written to drawring/ (0 = ring off: debug mode was off, -1 = failed).</summary>
    public int DrawRingFrames;
}

/// <summary>
/// Runtime diagnostics: the F10 capture (draw trace of one frame, render-target dumps, sampled textures, screenshot),
/// the rolling per-frame summary ring, and the debug-mode checks (anomaly detection on the presented image, first-use
/// logging). Nothing here runs per draw unless a capture is armed or debug mode is on. See docs/notes/debug-mode.md.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    // ================================================================ capture

    private sealed class DiagRequest
    {
        public required string Dir;
        public required Action<DiagnosticCaptureResult> Done;
        public readonly StringBuilder Draws = new();
        public readonly HashSet<(ulong, ulong)> ShadersWritten = new();
        public int DrawCount;
        public long Present;
        public long T0;
        /// <summary>Presents to keep collecting replay frames before the capture is armed (auto captures: about 1 s
        /// after the spike, so both sides of it are saved), the present that triggered it (-1 = when it arrived).</summary>
        public int PostFrames;
        public long TriggerPresent = -1;
        public long ArmAt = -1;
        /// <summary>The replay ring written in the background (VulkanRenderer.Replay.cs); awaited before completion.</summary>
        public Task<int>? Replay;
        /// <summary>The draw ring written in the background (VulkanRenderer.DrawRing.cs); awaited before completion.</summary>
        public Task<int>? DrawRing;

        public bool ReadyToArm(long present)
        {
            if (ArmAt < 0)
            {
                if (TriggerPresent < 0)
                {
                    TriggerPresent = present;
                }

                ArmAt = present + PostFrames;
            }
            return present >= ArmAt;
        }
    }

    private DiagRequest? _diagRequest;
    private DiagRequest? _diagActive;
    /// <summary>Draws issued while <c>_presentCount == _traceFrame</c> are traced; the targets are dumped at the present
    /// that makes <c>_presentCount == _traceDumpFrame</c>. --trace-draws=N sets both to N (historic behaviour: the targets
    /// of the frame before the traced draws); a capture traces one frame and dumps the targets at its end.</summary>
    private long _traceFrame = -1, _traceDumpFrame = -1;
    private string? _traceDir;
    /// <summary>The programs a --trace-draws run already wrote (a capture has its own list).</summary>
    private HashSet<(ulong, ulong)>? _traceShadersWritten;
    /// <summary>A trace begun by <see cref="BeginDrawTrace"/>: every draw is traced until <see cref="EndDrawTrace"/>,
    /// across presents (replay-gpu traces the draws that produce one presented frame, which a game that runs ahead
    /// of its display queue issues one or two presents earlier).</summary>
    private bool _traceManual;
    /// <summary>Draw number within a manual trace (the N of --draw-limit=N@F); <see cref="_drawSerial"/> otherwise.</summary>
    private int _traceDrawId;
    private int NextDrawId => (_traceManual ? _traceDrawId : _drawSerial) + 1;

    private void InitTrace()
    {
        _traceFrame = _traceDumpFrame = _options.TraceDrawsFrame;
        _traceDir = _options.TraceDrawsFrame >= 0 && _options.ShaderCacheDir != null ? Path.Combine(_options.ShaderCacheDir, "trace") : null;
    }

    /// <summary>
    /// Asks for a capture of the next full frame into <paramref name="dir"/> (any thread). <paramref name="done"/> runs on
    /// a thread-pool thread once the files are written. False when a capture is already pending.
    /// </summary>
    /// <param name="postFrames">presents to wait (collecting replay frames) before the trace is armed</param>
    /// <param name="triggerPresent">the present that caused the capture (an anomaly), marked in replay.txt</param>
    public bool RequestDiagnosticCapture(string dir, Action<DiagnosticCaptureResult> done, int postFrames = 0, long triggerPresent = -1) =>
        Interlocked.CompareExchange(ref _diagRequest, new DiagRequest { Dir = dir, Done = done, PostFrames = Math.Max(0, postFrames), TriggerPresent = triggerPresent }, null) == null;

    /// <summary>
    /// Starts tracing every draw from now on into <paramref name="dir"/> (renderer thread; replay-gpu uses it for the
    /// draws that produce one presented frame, wherever they lie between presents). <see cref="EndDrawTrace"/>
    /// dumps the targets and completes it. False when a capture is already pending or active.
    /// </summary>
    /// <param name="title">first line of draws.txt (what the traced range is)</param>
    /// <param name="present">the present the traced draws produce, reported in the result</param>
    public bool BeginDrawTrace(string dir, string title, long present, Action<DiagnosticCaptureResult> done)
    {
        if (_diagActive != null || _diagRequest != null)
        {
            return false;
        }

        var req = new DiagRequest { Dir = dir, Done = done };
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception e) { done(new DiagnosticCaptureResult { Dir = dir, Error = e.Message }); return false; }
        _diagActive = req;
        req.Present = present;
        req.T0 = Stopwatch.GetTimestamp();
        _traceManual = true;
        _traceFrame = _traceDumpFrame = -1;
        _traceDir = dir;
        _traceDrawId = 0;
        _traceTextureFrame = _presentCount;
        _tracedTextures.Clear();
        _traceTextureStats = new StringBuilder();
        req.Draws.AppendLine("# VitaSharp draw trace: " + title);
        req.Draws.AppendLine("# [scene] begin = a GXM scene (render target, MSAA mode, depth); [draw] = one draw: vs/fs = GXP program hashes,");
        req.Draws.AppendLine("# rt = colour surface address:format, tN = textures (address:format:size:type...), msaa = how the scene is rendered");
        Log.Info($"[diag] draw trace begun at present #{_presentCount}: {title} -> {dir}");
        return true;
    }

    /// <summary>Ends a <see cref="BeginDrawTrace"/> trace: the work recorded so far is submitted, the render targets are
    /// dumped (with the last presented frame as the screenshot) and the result is delivered. Call it between scenes.</summary>
    public void EndDrawTrace()
    {
        if (!_traceManual || _diagActive is not { } dc)
        {
            return;
        }

        _traceManual = false;
        EndRendering();
        SubmitFrame(false, 0);
        CompleteCapture(dc, _lastPresented?.Src, _lastPresented?.Frame ?? default);
    }

    /// <summary>Withdraws a request the renderer has not started yet (no frame was presented since): true when withdrawn.</summary>
    public bool CancelDiagnosticCapture() => Interlocked.Exchange(ref _diagRequest, null) != null;

    /// <summary>Debug mode: an anomaly was confirmed on the presented frames (kind, details, present where it was
    /// confirmed). Raised on a thread-pool thread.</summary>
    public event Action<string, string, long>? AnomalyDetected;

    private void TraceLine(string line)
    {
        if (_diagActive is { } capture)
        {
            capture.Draws.AppendLine(line);
        }
        else
        {
            Log.Info(line);
        }
    }

    private void ArmCapture(DiagRequest req)
    {
        // a concurrent CancelDiagnosticCapture may have withdrawn it
        if (Interlocked.CompareExchange(ref _diagRequest, null, req) != req)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(req.Dir);
        }
        catch (Exception e) { req.Done(new DiagnosticCaptureResult { Dir = req.Dir, Error = e.Message }); return; }
        // the replay ring before the traced frame: snapshot now, PNGs written in the background
        req.Replay = SaveReplay(req.Dir, req.TriggerPresent);
        try
        {
            req.DrawRing = SaveDrawRing(req.Dir, req.TriggerPresent);
        }
        catch (Exception e)
        {
            Log.Warn($"[diag] draw ring snapshot failed: {e.Message}");
        }
        _diagActive = req;
        req.Present = _presentCount;
        req.T0 = Stopwatch.GetTimestamp();
        _traceFrame = _presentCount;
        _traceDumpFrame = _presentCount + 1;
        _traceDir = req.Dir;
        _traceTextureFrame = -1;
        req.Draws.AppendLine($"# VitaSharp draw trace: the frame between present #{_presentCount} and #{_presentCount + 1} (guest frame {DebugMode.Frame})");
        req.Draws.AppendLine("# [scene] begin = a GXM scene (render target, MSAA mode, depth); [draw] = one draw: vs/fs = GXP program hashes,");
        req.Draws.AppendLine("# rt = colour surface address:format, tN = textures (address:format:size:type...), msaa = how the scene is rendered");
        Log.Info($"[diag] capture armed at present #{_presentCount}: tracing the next frame into {req.Dir}");
    }

    private void CompleteCapture(DiagRequest diagRequest, RenderTarget? src, DisplayFrame frame)
    {
        var res = new DiagnosticCaptureResult { Dir = diagRequest.Dir, Present = diagRequest.Present, FrameWidth = frame.Width, FrameHeight = frame.Height };
        try
        {
            string shot = Path.Combine(diagRequest.Dir, "screenshot.png");
            res.Targets = DumpAllTargets(Path.Combine(diagRequest.Dir, "targets"), src != null ? (src, frame.Width, frame.Height, shot) : null);
            res.Screenshot = File.Exists(shot);
            File.WriteAllText(Path.Combine(diagRequest.Dir, "draws.txt"), diagRequest.Draws.ToString());
            File.WriteAllText(Path.Combine(diagRequest.Dir, "frames.txt"), RecentFrames(FrameRingSize));
            if (_nanScans > 0 || Core.Gxm.Shader.ShaderGenerator.NanDraws)
            {
                File.WriteAllText(Path.Combine(diagRequest.Dir, "nan.txt"), NanHistory());
            }

            File.WriteAllText(Path.Combine(diagRequest.Dir, "renderer.txt"),
                DescribeForDiagnostics() + "\n\n# state\n" + DebugState() + "\n\n# statistics so far\n" + (((IGpuBackend)this).Report() ?? "") + "\n");
        }
        catch (Exception e)
        {
            res.Error = e.ToString();
            Log.Warn($"[diag] capture failed: {e.Message}");
        }
        finally
        {
            res.Draws = diagRequest.DrawCount;
            res.Textures = _tracedTextures.Count;
            res.Milliseconds = Stopwatch.GetElapsedTime(diagRequest.T0).TotalMilliseconds;
            _diagActive = null;
            _traceManual = false;
            InitTrace(); // back to normal rendering (or to a --trace-draws frame still ahead)
            _tracedTextures.Clear();
            Log.Info($"[diag] frame traced: {res.Draws} draws, {res.Targets} render targets, {res.Textures} textures ({res.Milliseconds:F0} ms)");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (diagRequest.Replay is { } replay)
                    {
                        try
                        {
                            res.ReplayFrames = replay.Wait(TimeSpan.FromSeconds(60)) ? replay.Result : -1;
                        }
                        catch (Exception e)
                        {
                            res.ReplayFrames = -1;
                            Log.Warn($"[diag] replay write failed: {e.GetBaseException().Message}");
                        }
                    }
                    if (diagRequest.DrawRing is { } ring)
                    {
                        try
                        {
                            res.DrawRingFrames = ring.Wait(TimeSpan.FromSeconds(60)) ? ring.Result : -1;
                        }
                        catch (Exception e)
                        {
                            res.DrawRingFrames = -1;
                            Log.Warn($"[diag] draw ring write failed: {e.GetBaseException().Message}");
                        }
                    }
                    diagRequest.Done(res);
                }
                catch (Exception e)
                {
                    Log.Warn($"[diag] completion failed: {e}");
                }
            });
        }
    }

    // ================================================================ rolling per-frame summaries

    private struct FrameSummary
    {
        public long Present, GuestFrame;
        public int Draws, Scenes, NewShaders, NewPipelines, NewTargets, NewTextures, VisTests, VisVisible;
        public float IntervalMs, TopCauseMs;
        public int TopCause;
        public uint Address, Width, Height;
    }

    private const int FrameRingSize = 120;
    private readonly FrameSummary[] _frameRing = new FrameSummary[FrameRingSize];
    private int _frameRingCount;
    private int _fScenes, _fNewShaders, _fNewPipelines, _fNewTargets, _fNewTextures;
    /// <summary>Visibility answers written to guest memory since the last present, and those that said visible.</summary>
    private int _fVisTests, _fVisVisible;
    private long _lastPresentTicks;
    private readonly long[] _ledgerPrev = new long[(int)FrameLedger.Cat.Count];
    private uint _lastFrameW, _lastFrameH;

    // causes that stall the GPU thread or the guest within a frame (background work and idle time excluded)
    private static readonly FrameLedger.Cat[] s_hitchCauses =
    [
        FrameLedger.Cat.ShaderTranslate, FrameLedger.Cat.ShaderPackLoad, FrameLedger.Cat.PipelineCreate,
        FrameLedger.Cat.TextureUpload, FrameLedger.Cat.FenceWait, FrameLedger.Cat.Writeback, FrameLedger.Cat.GuestGpuWait,
        FrameLedger.Cat.FileIo, FrameLedger.Cat.ShaderWait,
    ];

    /// <summary>At each present (always on: a few field writes and ten counter reads per frame).</summary>
    private void RecordFrameSummary(DisplayFrame frame)
    {
        long now = Stopwatch.GetTimestamp();
        int top = -1;
        long topTicks = 0;
        foreach (FrameLedger.Cat c in s_hitchCauses)
        {
            long t = FrameLedger.Total(c), d = t - _ledgerPrev[(int)c];
            _ledgerPrev[(int)c] = t;
            if (d > topTicks)
            {
                topTicks = d;
                top = (int)c;
            }
        }
        ref FrameSummary s = ref _frameRing[_frameRingCount++ % FrameRingSize];
        s = new FrameSummary
        {
            Present = _presentCount + 1,
            GuestFrame = DebugMode.Frame,
            Draws = _drawSerial,
            Scenes = _fScenes,
            NewShaders = _fNewShaders,
            NewPipelines = _fNewPipelines,
            NewTargets = _fNewTargets,
            NewTextures = _fNewTextures,
            VisTests = _fVisTests,
            VisVisible = _fVisVisible,
            IntervalMs = _lastPresentTicks == 0 ? 0 : (float)((now - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency),
            TopCause = top,
            TopCauseMs = (float)(topTicks * 1000.0 / Stopwatch.Frequency),
            Address = frame.Address,
            Width = frame.Width,
            Height = frame.Height,
        };
        _lastPresentTicks = now;
        _lastFrameW = frame.Width;
        _lastFrameH = frame.Height;
        _fScenes = _fNewShaders = _fNewPipelines = _fNewTargets = _fNewTextures = _fVisTests = _fVisVisible = 0;
    }

    /// <summary>The last <paramref name="count"/> frames, oldest first (GPU thread, or any thread for a hang report:
    /// the values may then be torn, which is acceptable for a diagnostic).</summary>
    public string RecentFrames(int count = FrameRingSize)
    {
        var sb = new StringBuilder("# present guestFrame intervalMs draws scenes newShaders newPipelines newTargets newTextures topHitchCause(ms) framebuffer\n");
        int n = Math.Min(Math.Min(count, FrameRingSize), _frameRingCount);
        for (int i = _frameRingCount - n; i < _frameRingCount; i++)
        {
            FrameSummary frameSummary = _frameRing[i % FrameRingSize];
            string cause = frameSummary.TopCause >= 0 && frameSummary.TopCauseMs >= 0.05f ? $"{FrameLedger.Names[frameSummary.TopCause]}({frameSummary.TopCauseMs:F1})" : "-";
            sb.Append($"p{frameSummary.Present} f{frameSummary.GuestFrame} {frameSummary.IntervalMs:F1}ms draws={frameSummary.Draws} scenes={frameSummary.Scenes} newSh={frameSummary.NewShaders} newPipe={frameSummary.NewPipelines} newRT={frameSummary.NewTargets} newTex={frameSummary.NewTextures} hitch={cause} fb=0x{frameSummary.Address:X8} {frameSummary.Width}x{frameSummary.Height}\n");
        }
        return sb.ToString();
    }

    // ================================================================ descriptions

    /// <summary>GPU, driver and renderer settings for info.txt / renderer.txt.</summary>
    public string DescribeForDiagnostics()
    {
        PhysicalDeviceProperties physicalDeviceProperties = _core.Properties;
        var sb = new StringBuilder();
        sb.AppendLine($"GPU: {_core.DeviceName} (vendor 0x{physicalDeviceProperties.VendorID:X4}, device 0x{physicalDeviceProperties.DeviceID:X4}, type {physicalDeviceProperties.DeviceType})");
        // how the device was chosen (automatic, the launcher's option, VITASHARP_GPU_DEVICE) and every device the PC has
        sb.AppendLine(Core.Gpu.GpuDeviceChoice.DescribeChoice(_core.AvailableDevices, _core.DeviceSelection));
        sb.AppendLine(Core.Gpu.GpuDeviceChoice.DescribeDevices(_core.AvailableDevices, _core.DeviceSelection.Index));
        sb.AppendLine($"Vulkan API: {physicalDeviceProperties.ApiVersion >> 22}.{(physicalDeviceProperties.ApiVersion >> 12) & 0x3FF}.{physicalDeviceProperties.ApiVersion & 0xFFF}");
        sb.AppendLine($"Driver: {DriverDescription()}");
        sb.AppendLine($"MSAA: {_msaaSetting} (VITASHARP_MSAA), programmable blending in MSAA scenes: {(_msaaInputFetch ? "input attachment" : "copy")} (VITASHARP_MSAA_FETCH), sample-rate shading {_core.SampleRateShading}");
        sb.AppendLine($"Shaders: built-in level {BuiltinShaders.UsedLevel}, async shaders {_asyncShaders}, async pipelines {_asyncPipelines}, workers setting {_options.ShaderWorkers}, generator v{ShaderGenerator.GeneratorVersion}, debug overrides {ShaderGenerator.DebugOverridesActive}");
        sb.AppendLine($"Shader cache: {_options.ShaderCacheDir ?? "(none)"}, title {_titleId ?? "-"}, pack {(_shaderPack != null ? "in use" : "not used")}"
            + $", missing at boot: {_packCheckSummary ?? "none"}");
        sb.AppendLine($"Pipelines so far: {_statGpuPipelines} compiled on the GPU thread, worst {Ms(_statGpuPipelineMaxTicks):F1} ms, frames stalled by shader/pipeline work >= {HitchMs} ms {_statHitchFrames}, >= {LongHitchMs} ms {_statLongHitchFrames}, >= {SevereHitchMs} ms {_statSevereHitchFrames} (worst {Ms(_statWorstFrameStallTicks):F1} ms), {_statPipelineWaits} waited for, {Volatile.Read(ref _statFailedPipelines)} refused by the driver; shaders {_statShaderPackHits} from cache, {_statShaderMisses} translated+compiled, rebuilt for a Global register: {_packPixelRegisters.Refreshed}, {Volatile.Read(ref _statPromotedJobs)} queued shaders moved ahead by a draw; {_workerPipelineTimes.Describe()}{GpuThreadPredictionReport()}");
        sb.AppendLine($"Pipelines built on the GPU thread, by the workers' prediction: {_gpuThreadPipelineLog.Describe()}");
        sb.AppendLine($"Shader times: {_shaderPath.Describe()}; {BuiltinShaders.Describe()}");
        sb.AppendLine($"Driver pipeline cache: {DriverCacheSummary()}");
        sb.AppendLine($"Graphics pipeline library: {_pipelineLibraryState}");
        sb.AppendLine($"Shader options: {ShaderOptions.DescribeWord(ShaderGenerator.OptionWord(_generatorOptions))} (each shader is cached by the ones its translation read)");
        sb.AppendLine($"VSync {_options.VSync}, validation {_options.Validation}, presented frame {_lastFrameW}x{_lastFrameH}, swapchain {(_swapchain.Handle != 0 ? "yes" : "no (headless)")}");
        sb.AppendLine($"VRAM: {VramSummary()}");
        sb.AppendLine(_core.Caps.Describe());
        sb.AppendLine($"Mobile paths: {MobilePathsSummary()}");
        sb.AppendLine(LoadStoreReport());
        return sb.ToString().TrimEnd();
    }

    private string DriverDescription()
    {
        PhysicalDeviceProperties physicalDeviceProperties = _core.Properties;
        uint v = physicalDeviceProperties.DriverVersion;
        // NVIDIA packs 10.8.8.6 bits; Intel on Windows 18.14; the others follow the Vulkan version encoding
        string ver = physicalDeviceProperties.VendorID switch
        {
            0x10DE => $"{v >> 22}.{(v >> 14) & 0xFF}.{(v >> 6) & 0xFF}.{v & 0x3F}",
            0x8086 when OperatingSystem.IsWindows() => $"{v >> 14}.{v & 0x3FFF}",
            _ => $"{v >> 22}.{(v >> 12) & 0x3FF}.{v & 0xFFF}",
        };
        try
        {
            var drv = new PhysicalDeviceDriverProperties { SType = StructureType.PhysicalDeviceDriverProperties };
            var p2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &drv };
            _vk.GetPhysicalDeviceProperties2(_core.Physical, &p2);
            string name = Marshal.PtrToStringAnsi((nint)drv.DriverName) ?? "";
            string info = Marshal.PtrToStringAnsi((nint)drv.DriverInfo) ?? "";
            return $"{name} {info} ({drv.DriverID}), version {ver} (raw 0x{v:X8})".Trim();
        }
        catch
        {
            return $"version {ver} (raw 0x{v:X8})";
        }
    }

    /// <summary>Renderer state for hang reports (read from any thread without locking: values may be slightly stale).</summary>
    public string DebugState()
    {
        var sb = new StringBuilder();
        sb.Append($"renderer: present #{_presentCount}, GPU frames {FrameCount}, frame slot {_frameIndex}, in scene {_inScene}, rt 0x{_renderTarget?.Address ?? 0:X8}, draws this frame {_drawSerial}, device lost {_deviceLost}, shader jobs in flight {_inflight.Count}");
        if (_mirror.Handle != 0)
        {
            sb.Append($"\n  mapped binding: limit {_mappedRangeLimit >> 20} MB, mirror {MirrorBytes >> 20} MB, largest bound {_mappedRangeBoundMax >> 20} MB, windows {_mappedWindowBinds}, ranges too far apart {_mappedWindowMisses}");
        }
        for (int i = 0; i < _frames.Length; i++)
        {
            Frame f = _frames[i];
            sb.Append($"\n  frame slot {i}: recording {f.Recording}, submitted {f.Submitted} (seq {f.SubmitSeq}), retired {f.Retired}, writebacks {f.Writebacks.Count}, signals {f.Signals.Count}");
        }
        return sb.ToString();
    }

    private bool _deviceLostReported;

    /// <summary>Raised once when the GPU driver reports VK_ERROR_DEVICE_LOST (a driver reset, TDR): the front end tells
    /// the user; the renderer keeps returning instead of crashing, but draws nothing more. Argument: the Vulkan call.</summary>
    public event Action<string>? DeviceLost;

    private void ReportDeviceLost(string where)
    {
        if (_deviceLostReported)
        {
            return;
        }

        _deviceLostReported = true;
        Log.Error($"[gpu] VULKAN DEVICE LOST in {where} at present #{_presentCount} (guest frame {DebugMode.Frame})\n{DebugState()}\nlast frames:\n{RecentFrames(20)}\nprograms in flight:\n{string.Join('\n', ProgramsInFlight())}");
        Log.Flush();
        try
        {
            DeviceLost?.Invoke(where);
        }
        catch (Exception e)
        {
            Log.Warn($"[gpu] device lost notice failed: {e.Message}");
        }
    }

    private bool _deviceLostDropped;

    /// <summary>Commands dropped since the device was lost (nothing recorded, nothing allocated).</summary>
    internal long CommandsDroppedAfterDeviceLost => _commandsDroppedAfterDeviceLost;

    private long _commandsDroppedAfterDeviceLost;

    /// <summary>Tests: the driver reported VK_ERROR_DEVICE_LOST (as vkCreateGraphicsPipelines does from any thread).</summary>
    internal void MarkDeviceLost() => _deviceLost = true;

    /// <summary>Bytes copied into upload memory (rings, overflow buffers, vertex cache) so far.</summary>
    internal long UploadedBytes => _uploadBytes;

    /// <summary>Draws whose uniform blocks were bound in place in the uniform heap so far (tests).</summary>
    internal long UniformDrawsInHeap => _statUniformInHeap;

    /// <summary>Guest-memory textures whose bytes were hashed again (written since their last check) so far (tests).</summary>
    internal long TexturesHashed => _texHashed;
    internal long TexturesInspected => _inspectDone + Interlocked.Read(ref _inspectBackground);
    internal long TexturesInspectionsDeferred => _inspectDeferred;

    /// <summary>
    /// GPU worker, after VK_ERROR_DEVICE_LOST: true when the device is lost, so the caller records nothing. A lost
    /// device never completes a submission again, so no frame retires and nothing recorded is ever reused: every upload
    /// after it took a new buffer (Mali-G57, FIFA 13: the upload rings went from 176 MB to 1.8 GB in 30 s and the
    /// process died out of memory inside the driver). The first time, the sync points waiting on frames that will never
    /// retire are released, so the guest threads waiting for them (display queue, notifications) go on.
    /// </summary>
    private bool DroppedAfterDeviceLost()
    {
        if (!_deviceLost)
        {
            return false;
        }

        if (!_deviceLostDropped)
        {
            _deviceLostDropped = true;
            ReportDeviceLost("an earlier Vulkan call");
            ReleaseSignalsOfLostFrames();
        }

        return true;
    }

    /// <summary>Runs the sync points held by frames that will never retire (the device is lost), in submission order.</summary>
    private void ReleaseSignalsOfLostFrames()
    {
        var pending = new List<(long Seq, Action Signal)>();
        foreach (Frame f in _frames)
        {
            long seq = f.Submitted && !f.Retired ? f.SubmitSeq : long.MaxValue; // the frame being recorded comes last
            foreach (Action signal in f.Signals)
            {
                pending.Add((seq, signal));
            }

            f.Signals.Clear();
        }

        foreach ((long _, Action signal) in pending.OrderBy(p => p.Seq))
        {
            try
            {
                signal();
            }
            catch (Exception e)
            {
                Log.Warn($"[gpu] a sync point released after the device was lost failed: {e.Message}");
            }
        }
    }

    // ================================================================ debug mode: first-use logging

    private readonly HashSet<string> _dbgSeen = new();
    private readonly HashSet<(uint, uint, int)> _dbgOverlapSeen = new();

    private void Dbg(string msg) => Log.Info($"[dbg] f{DebugMode.Frame} p{_presentCount} {msg}");

    private string MsaaPath => _multisampled ? $"native {(int)_msSamples}x" : _supersampled ? "supersampled 2x" : "off";

    private void DbgVertexShader(VsEntry vsEntry, DrawCommand d)
    {
        if (!_dbgSeen.Add($"vs{vsEntry.ProgramHash:X16}{vsEntry.HintKey:X16}"))
        {
            return;
        }

        Dbg($"new vertex shader {vsEntry.ProgramHash:X16} hint {vsEntry.HintKey:X16}: {d.VertexProgram.Attributes.Length} attributes, {d.VertexProgram.Streams.Length} streams, " +
            $"{ShaderOrigins.Word(vsEntry.Failed, vsEntry.Origin)}{(vsEntry.Gen?.AttributeFallback == true ? ", attribute fallback" : "")}");
    }

    private void DbgFragmentShader(FsEntry fsEntry, DrawCommand d, bool fetchInput)
    {
        if (!_dbgSeen.Add($"fs{fsEntry.ProgramHash:X16}{fsEntry.HintKey:X16}"))
        {
            return;
        }

        GxmFragmentProgram gxmFragmentProgram = d.FragmentProgram;
        GxpProgram prog = gxmFragmentProgram.Info.Program;
        Dbg($"new fragment shader {fsEntry.ProgramHash:X16} hint {fsEntry.HintKey:X16}: output fmt 0x{gxmFragmentProgram.OutputFormat:X} param {prog.OutputParamType}x{prog.OutputCompCount} start {prog.FragmentOutputStart}, " +
            $"program msaa mode {gxmFragmentProgram.MultisampleMode}, raw colour bits {fsEntry.Gen?.RawColorBits ?? 0}, framebuffer fetch {fsEntry.Gen?.UsesFragColor ?? false}{(fetchInput ? " (input attachment)" : "")}, " +
            $"writes depth {fsEntry.Gen?.WritesDepth ?? false}, textures 0x{gxmFragmentProgram.Info.TexturesUsed:X} ({DbgTextureFormats(TextureFormats(d.FragmentTextures, gxmFragmentProgram.Info.TexturesUsed), prog)}), rt 0x{_renderTarget?.Address ?? 0:X8} fmt 0x{_renderTarget?.ColorFormat ?? 0:X8} ({_renderTarget?.Format}), scene msaa {MsaaPath}, " +
            $"{ShaderOrigins.Word(fsEntry.Failed, fsEntry.Origin)}");
    }

    private void DbgPipeline(in PipelineKey k, VsEntry vs, FsEntry fs, PrimitiveTopology topology)
    {
        // GXP program hashes (the key's Vs/Fs are shader module handles, meaningless in a log)
        Dbg($"new pipeline vs {vs.ProgramHash:X16} fs {fs.ProgramHash:X16} {topology} colour {(k.HasColor ? k.ColorFormat.ToString() : "none")} samples {k.Samples} " +
            $"blend {(k.Blend ? $"{k.ColorFunc}/{k.ColorSrc}/{k.ColorDst} a {k.AlphaFunc}/{k.AlphaSrc}/{k.AlphaDst}" : "off")} mask 0x{k.Mask:X} polygon {k.Polygon} layout {k.VertexLayout:X16} fetch pass {k.InputPass} tile word {k.TileWord1} reads colour {fs.Gen?.UsesFragColor} fs hints {fs.HintKey:X16}");
    }

    private void DbgRenderTarget(RenderTarget rt, Format format, List<KeyValuePair<(uint, uint, uint, uint), RenderTarget>> replaced)
    {
        var sb = new StringBuilder($"new render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} stride {rt.Stride} fmt 0x{rt.ColorFormat:X8} -> {format} ({SurfaceMemoryPath(rt.ColorFormat, format)})");
        foreach (((uint, uint, uint, uint) _, RenderTarget? old) in replaced)
        {
            sb.Append($"; replaces 0x{old.Address:X8} {old.Width}x{old.Height} fmt 0x{old.ColorFormat:X8} ({old.Format})");
        }

        uint bytes = rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height;
        foreach (RenderTarget renderTarget in _renderTargets.Values)
        {
            if (renderTarget == rt)
            {
                continue;
            }

            uint ob = renderTarget.Stride * (uint)Formats.ColorBytesPerPixel(renderTarget.ColorFormat) * renderTarget.Height;
            if (renderTarget.Address < rt.Address + bytes && rt.Address < renderTarget.Address + ob)
            {
                sb.Append($"; overlaps 0x{renderTarget.Address:X8} {renderTarget.Width}x{renderTarget.Height} fmt 0x{renderTarget.ColorFormat:X8}");
            }
        }
        Dbg(sb.ToString());
    }

    private void DbgScene(BeginSceneCommand beginSceneCommand)
    {
        if (!_dbgSeen.Add($"sc{_renderTarget?.Address ?? 0:X8}{_renderTarget?.ColorFormat ?? 0:X8}{beginSceneCommand.Width}x{beginSceneCommand.Height}{beginSceneCommand.Multisample}{beginSceneCommand.Color?.Downscale}{beginSceneCommand.Depth?.DepthData ?? 0:X8}{MsaaPath}"))
        {
            return;
        }

        Dbg($"new scene setup: rt 0x{_renderTarget?.Address ?? 0:X8} {_renderTarget?.Width}x{_renderTarget?.Height} fmt 0x{_renderTarget?.ColorFormat ?? 0:X8} ({_renderTarget?.Format}) scene {beginSceneCommand.Width}x{beginSceneCommand.Height} gxm msaa {beginSceneCommand.Multisample} downscale {beginSceneCommand.Color?.Downscale} -> {MsaaPath}" +
            $", depth 0x{beginSceneCommand.Depth?.DepthData ?? 0:X8} stencil 0x{beginSceneCommand.Depth?.StencilData ?? 0:X8} fmt 0x{beginSceneCommand.Depth?.Format ?? 0:X8}, gamma {beginSceneCommand.Color?.GammaMode}");
    }

    private void DbgTextureFormat(GxmTextureDesc gxmTextureDesc, uint w, uint h)
    {
        if (!_dbgSeen.Add($"tf{gxmTextureDesc.Format:X8}{gxmTextureDesc.TextureType:X8}"))
        {
            return;
        }

        Dbg($"new texture format 0x{gxmTextureDesc.Format:X8} ({Core.Gxm.GxmFormats.BaseOf(gxmTextureDesc.Format)}, swizzle bits 0x{gxmTextureDesc.Format & 0x7000:X}) type 0x{gxmTextureDesc.TextureType:X8} first seen at 0x{gxmTextureDesc.DataAddress:X8} {w}x{h} mips {gxmTextureDesc.MipCount} gamma {gxmTextureDesc.GammaMode}");
    }

    /// <summary>Several colour targets contain a sampled address: which ones (the first compatible one in this order is used).</summary>
    private void DbgTextureOverlap(GxmTextureDesc gxmTextureDesc)
    {
        uint addr = gxmTextureDesc.DataAddress;
        List<RenderTarget> candidates = TargetsContaining(addr);
        int n = candidates.Count;
        if (n < 2 || !_dbgOverlapSeen.Add((addr, gxmTextureDesc.Format, n)))
        {
            return;
        }

        var sb = new StringBuilder();
        foreach (RenderTarget rt in candidates)
        {
            sb.Append($" [0x{rt.Address:X8} {rt.Width}x{rt.Height} fmt 0x{rt.ColorFormat:X8} lastScene {rt.LastScene}]");
        }

        string set = sb.ToString();
        Dbg($"texture 0x{addr:X8} fmt 0x{gxmTextureDesc.Format:X8} {gxmTextureDesc.Width}x{gxmTextureDesc.Height} lies in {n} render targets, tried in this order:{set}");
    }

    private void DbgDepthOverlap(uint addr, DepthTarget chosen, bool stencil)
    {
        int n = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            StringBuilder? sb = pass == 1 ? new StringBuilder() : null;
            foreach (DepthTarget dt in _depthTargets.Values)
            {
                bool inDepth = dt.Address != 0 && addr >= dt.Address && addr < dt.Address + dt.StrideBytes * dt.Height;
                bool inStencil = dt.StencilAddress != 0 && addr >= dt.StencilAddress && addr < dt.StencilAddress + dt.StencilStrideBytes * dt.Height;
                if (!inDepth && !inStencil)
                {
                    continue;
                }

                if (sb == null)
                {
                    n++;
                }
                else
                {
                    sb.Append($" [0x{dt.Address:X8}/0x{dt.StencilAddress:X8} {dt.Width}x{dt.Height} lastUsed {dt.LastUsedFrame}]");
                }
            }
            // the list is only built for a combination not logged yet
            if (sb == null && (n < 2 || !_dbgOverlapSeen.Add((chosen.Address, stencil ? 1u : 0u, -n))))
            {
                return;
            }

            if (sb != null)
            {
                Dbg($"address 0x{addr:X8} lies in {n} depth/stencil targets:{sb}; picked 0x{chosen.Address:X8} ({(stencil ? "stencil" : "depth")}, most recently used)");
            }
        }
    }
}
