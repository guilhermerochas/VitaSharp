using Silk.NET.Vulkan;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

public sealed class VulkanRendererOptions
{
    public IPresentationSurface? Surface;
    public bool Validation;
    public string? ShaderCacheDir;
    /// <summary>The game's, a replay's or a test's folder for the NVIDIA driver's own disk cache (<see cref="DriverDiskCache"/>); null:
    /// the driver's.</summary>
    public string? DriverDiskCacheDir;
    /// <summary>Headless debugging: write every Nth presented frame as PNG into this folder.</summary>
    public string? DumpFramesDir;
    public int DumpEvery = 60;
    /// <summary>Frames before this one are not dumped (--dump-from).</summary>
    public long DumpFrom;
    public bool VSync = true;
    /// <summary>Debug: log every draw of this presented frame number (-1 = off).</summary>
    public long TraceDrawsFrame = -1;
    /// <summary>When set, every dumped frame also adds a 240x136 thumbnail here (contact sheets for tests).</summary>
    public List<(long Frame, byte[] Rgba)>? Thumbnails;
    /// <summary>Automated tests: decode every uploaded texture on the CPU and warn when it looks like garbage.</summary>
    public bool InspectTextures;
    /// <summary>Translate/compile new shaders and build their pipelines on worker threads as soon as the guest submits
    /// the draws (VITASHARP_ASYNC_SHADERS=0|1 overrides it).</summary>
    public bool AsyncShaders = true;
    /// <summary>Also build predicted pipelines in the background (needs <see cref="AsyncShaders"/>;
    /// VITASHARP_ASYNC_PIPELINES=0|1 overrides it).</summary>
    public bool AsyncPipelines = true;
    /// <summary>Link first-use pipelines from VK_EXT_graphics_pipeline_library shader libraries where the driver
    /// supports fast linking (VulkanRenderer.PipelineLibrary.cs); false (the default: with cold caches on the GTX 1650
    /// it stalled more than whole pipelines, docs/notes/pipeline-skip.md) compiles every pipeline whole.
    /// VITASHARP_PIPELINE_LIBRARY=0|1 overrides it.</summary>
    public bool PipelineLibrary;
    /// <summary>"Compilar shaders ao carregar o programa": when the game creates a vertex or fragment program
    /// (sceGxmShaderPatcherCreate*, usually behind a loading screen), its shaders are translated and compiled on the
    /// shader workers with the hints predicted from the program and the last scene, and the pipeline of the vertex
    /// program it is created for is built too, so the first draw finds them ready (VulkanRenderer.ProgramLoad.cs). On by
    /// default; VITASHARP_COMPILE_ON_PROGRAM_LOAD=0|1 overrides it.</summary>
    public bool CompileOnProgramLoad = true;
    /// <summary>With <see cref="CompileOnProgramLoad"/>: the surfaces a newly created surface-dependent program is built
    /// for, the most recently used ones (each BeginScene refreshes its surface; VulkanRenderer.ProgramLoad.cs).</summary>
    public int ProgramLoadSurfaces = 8;
    /// <summary>With <see cref="CompileOnProgramLoad"/>: the pipelines queued per load for the combinations of a program
    /// with a surface other than its primary prediction (a load ends after presents without a program created).</summary>
    public int ProgramLoadBudget = 256;
    /// <summary>Shader worker threads, a fixed number in every state; 0 = automatic, from the CPU budget
    /// (<see cref="ShaderWorkerBudget.ForHost"/>). VITASHARP_SHADER_WORKERS overrides it.</summary>
    public int ShaderWorkers;
    /// <summary>With <see cref="ShaderWorkers"/> 0: the budget to use instead of this machine's (tests; null = the host's).</summary>
    public ShaderWorkerBudget? WorkerBudget;
    /// <summary>Presents counted before this renderer's first one (GPU dump replay: frames keep the recorded numbers).</summary>
    public long FirstPresent;
    /// <summary>adreno|mali|desktop: behave as that device class (missing features, limits, driver quirks) to test
    /// the mobile paths on a desktop GPU (--gpu-profile; null = VITASHARP_GPU_PROFILE, else the real device).</summary>
    public string? GpuProfile;
    /// <summary>Quirks forced on (+Name) or off (-Name), comma-separated, as VITASHARP_GPU_QUIRKS (null = that variable):
    /// tests run one path, such as the tile-based renderings (+TileBased), on the software device.</summary>
    public string? GpuQuirks;
    /// <summary>The launcher's "GPU" choice (--gpu=): a Vulkan device name or index; null or empty = the automatic
    /// order. VITASHARP_GPU_DEVICE wins over it; a device no longer there falls back to automatic (GpuDeviceChoice).</summary>
    public string? GpuDevice;
    /// <summary>Changes the shader generator options the renderer picked for its device (null = as picked): tests run
    /// one option on the software device without touching the process defaults.</summary>
    public Func<Core.Gxm.Shader.ShaderGenerator.DeviceOptions, Core.Gxm.Shader.ShaderGenerator.DeviceOptions>? AdjustGeneratorOptions;
    /// <summary>Tests: the SPIR-V to draw a translated shader with instead of the renderer's own (a null answer keeps the
    /// renderer's). Called on the thread that translates it, also a shader worker. Null outside the tests.</summary>
    internal Func<Core.Gxm.Shader.GxpProgram, Core.Gxm.Shader.ShaderHints, Core.Gxm.Shader.GeneratedShader, byte[]?>? ReferenceSpirv { get; set; }
    /// <summary>GPU time per rendering (VulkanRenderer.PassTime.cs; null = VITASHARP_GPU_PASS_TIME, else the build's
    /// default: on in developer builds).</summary>
    public bool? PassTime;
    /// <summary>Primitives before/after clipping and fragments per draw and scene (VulkanRenderer.ClipStats.cs): null =
    /// while the detailed log is on (an F8 capture records or keeps its pre-roll, or --debug-mode).</summary>
    public bool? ClipStats;
    /// <summary>While the clip statistics run on a device with vertex stores, measure the z/w range of every draw instead
    /// of only the draws of vertex programs that had a fully clipped draw (VulkanRenderer.ClipZw.cs): tests on devices
    /// without pipeline statistics.</summary>
    public bool ClipZwAllDraws;
    /// <summary>Tooling (replay-gpu --mali-cost): receives every executed draw with its occlusion sample count once its
    /// frame completed (VulkanRenderer.DrawCost.cs). Null = off.</summary>
    public Action<IReadOnlyList<DrawCostRecord>>? DrawCostSink;
    /// <summary>Every presented frame as a small RGBA picture (present number, pixels, <see cref="SinkWidth"/> x
    /// <see cref="SinkHeight"/>), read back when its frame retires: the flicker check of test scenarios
    /// (<c>--flicker-check</c>) and of the developer GPU bench. Null (the default): nothing is read back.</summary>
    public Action<long, byte[], int, int>? FrameSink;
    public const int SinkWidth = 96, SinkHeight = 54;
    /// <summary>Session capture ("Gravar tudo", Core/Capture/SessionCapture.cs): every presented frame, downscaled to
    /// fit 480x272 on the GPU (the debug-mode replay ring's copy), with its present/flip timing, once its frame
    /// retired. Read at every present, so it can be set and cleared while the game runs. Null (the default): off.</summary>
    public volatile VitaSharp.Core.Capture.IPresentTap? PresentTap;
    /// <summary>Every presented frame at the guest's size times the internal resolution, read back when it retires, for a host that shows the pictures
    /// itself (VulkanRenderer.FrameOutput.cs; the libretro core). Null (the default): nothing is read back.</summary>
    public PresentedPictureHandler? PictureOutput;
    /// <summary>Tooling (--nav shot): the next presented frame is also written full size to this PNG path; the
    /// renderer clears it when it takes the request.</summary>
    public string? ShotPath;
    /// <summary>Internal resolution scale of render targets (0.5, 0.75; per game on Android): 0 = VITASHARP_RES_SCALE, else native (VulkanRenderer.ResScale.cs).</summary>
    public float ResScale;
    /// <summary>Megabytes: the storage-buffer range the CDRAM mirror may be bound with when it is below the device's
    /// maxStorageBufferRange (tests: a device that declares the Vulkan minimum of 128 MB); 0 = the device's limit.
    /// <see cref="EnvVars.GpuMaxStorageRange"/> lowers it further (VulkanRenderer.Mapped.cs, MappedWindow.cs).</summary>
    public ulong MaxStorageRangeMb;
    /// <summary>MSAA scenes: "native" (real multisampling), "ss" (2x supersampling) or "off"; null = VITASHARP_MSAA, else
    /// native (VulkanRenderer.MsaaNative.cs). The F3 hotkey sets it and replaces the renderer.</summary>
    public string? Msaa;
    /// <summary>Programmable blending in MSAA scenes: "copy" reads copies of the samples, anything else the colour
    /// attachment as an input attachment; null = VITASHARP_MSAA_FETCH (VulkanRenderer.MsaaNative.cs).</summary>
    public string? MsaaFetch;
    /// <summary>CPU transfers over a writeback in flight run when its frame retires instead of the worker waiting for it
    /// (VulkanRenderer.TransferDefer.cs): null = VITASHARP_TRANSFER_DEFER, else on on Android only.</summary>
    public bool? TransferDefer;
    /// <summary>Texture descriptor sets kept across submits (VulkanRenderer.TexSetPersist.cs): null = VITASHARP_TEXSET_PERSIST,
    /// else on on the phone (Android or the desktop's phone profile) unless the GPU is Qualcomm's
    /// (Core/Gpu/GpuWorkerDefaults.TexSetPersist).</summary>
    public bool? TexSetPersist;
    /// <summary>Whether the defaults that differ on the phone apply to this renderer: null = Android or the desktop's phone
    /// profile (<see cref="GpuWorkerDefaults.Phone"/>); tests set it.</summary>
    public bool? Phone;
    /// <summary>With <see cref="TexSetPersist"/>: sets in their pool; 0 = the default (tests of a full pool).</summary>
    public int KeptTexSets;
    /// <summary>
    /// A renderer disposed to be replaced on the same surface (state load, LoadExec, a graphics option) hands its Vulkan
    /// instance, device, surface and swapchain to the next one instead of destroying them; the next one recreates the
    /// swapchain from it like a resize. On by default, for every front-end: the device belongs to the window for as long
    /// as it lives, as in other emulators (a state load never recreates it). Destroying and recreating all of it for the
    /// window crashed the process on the NVIDIA driver (native heap corruption, then a TDR, 06/11/2026) and lost the
    /// device on Mali at the second recreation (Killzone loading a state twice, Uncharted loading one after its LoadExec:
    /// VK_ERROR_DEVICE_LOST in the first frame's fence, 0 fps, 13/11/2026). Without a surface (headless) only a renderer
    /// replaced through the GPU queue hands its device on (<see cref="VulkanRenderer.DisposeForReplacement"/>).
    /// <see cref="ReleaseKeptDevice"/> destroys what the last renderer kept.
    /// </summary>
    public bool KeepDevice = true;
    internal DeviceHandoff? _handoff;
    /// <summary>Tests: changes what the driver says of the window's surface, at every place the renderer asks (a turned
    /// phone display on the software driver). Here and not in the renderer: its constructor asks already, and the renderer
    /// that replaces it gets the same options. Null (the default): what the driver says.</summary>
    internal Func<Silk.NET.Vulkan.SurfaceCapabilitiesKHR, Silk.NET.Vulkan.SurfaceCapabilitiesKHR>? SurfaceCapabilitiesForTests { get; set; }
    /// <summary>Tests: changes the result of every acquire and present (VK_SUBOPTIMAL_KHR, which the software driver never
    /// returns). Null (the default): the driver's.</summary>
    internal Func<Silk.NET.Vulkan.Result, Silk.NET.Vulkan.Result>? SwapchainResultForTests { get; set; }

    /// <summary>Destroys the device, surface and swapchain the last disposed renderer kept for a next one (the session
    /// ends): call it once no renderer of these options will be made again.</summary>
    public unsafe void ReleaseKeptDevice()
    {
        if (_handoff is not { } h)
        {
            return;
        }

        _handoff = null;
        if (h.Swapchain.Handle != 0)
        {
            h.Core.SwapchainExt?.DestroySwapchain(h.Core.Device, h.Swapchain, null);
        }

        h.Core.Dispose();
    }

    internal sealed record DeviceHandoff(VkCore Core, Silk.NET.Vulkan.SwapchainKHR Swapchain, IPresentationSurface? Surface);
}

/// <summary>GXM command executor on Vulkan 1.3 (dynamic rendering + extended dynamic state).</summary>
public sealed unsafe partial class VulkanRenderer : IGpuBackend
{
    /// <summary>
    /// Command buffers in flight. Sync points submit early (see DeferSignal), so a frame is often split into 2-3
    /// submissions; with only two slots, recording the next one regularly waited for the GPU (Slot fence waits).
    /// Small submissions (a sync point's early submit) still take a slot, so the slots can hold far less than a frame of
    /// GPU work: Dolphin's Vulkan backend keeps 8 command buffers for the same reason.
    /// </summary>
    private static readonly int s_framesInFlight = int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FramesInFlight), out int fif) ? Math.Clamp(fif, 2, 8) : DefaultFramesInFlight;
    /// <summary>Android: 8 slots of 16 MB (Killzone on a Mali phone: median 12-15 -> 20 fps, 5 of 5 runs; the slots
    /// with an early sync-point submission each held less than a frame of GPU work). Desktop: 3 of 64 MB.</summary>
    private static int DefaultFramesInFlight => OperatingSystem.IsAndroid() ? 8 : 3;
    /// <summary>Host upload ring per slot (<see cref="EnvVars.UploadRingMb"/>, 8-64 MB, default 64, 32 on Android: with 16, FIFA
    /// 13's GPU worker went 1.3-2.1 MB a frame past it and made a new 16 MB overflow chunk 0.16-0.47 times a frame); past it
    /// uploads use overflow chunks, so more slots can use smaller rings.</summary>
    private static readonly ulong s_ringSize = (ulong)GpuWorkerDefaults.UploadRingMb(Environment.GetEnvironmentVariable(EnvVars.UploadRingMb), OperatingSystem.IsAndroid()) << 20;
    /// <summary>Uploads past a full ring are carved from chunks of this size: a buffer per upload (Jak 1's title screen,
    /// ~27 MB of uniform blocks a frame past the uniform heap, thousands of draws) cost a vkAllocateMemory each.</summary>
    private const ulong OverflowChunkSize = 16ul << 20;

    /// <summary>The size of an overflow chunk (tests).</summary>
    internal const ulong OverflowChunkBytes = OverflowChunkSize;

    /// <summary>Where <see cref="PlaceUpload"/> put an upload.</summary>
    internal enum UploadPlace
    {
        Ring,
        Chunk,
        NewChunk,
        OwnBuffer,
    }

    /// <summary>Where an upload of <paramref name="size"/> bytes goes: the frame slot's ring while it fits, then the current
    /// overflow chunk, a new chunk when that one is full, or a buffer of its own above a quarter chunk. Advances the
    /// ring or chunk offset; <paramref name="offset"/> is the upload's offset in the ring or chunk.</summary>
    internal static UploadPlace PlaceUpload(ref ulong ringOffset, ref ulong overflowOffset, ulong size, ulong align, ulong ringSize, out ulong offset)
    {
        offset = (ringOffset + align - 1) & ~(align - 1);
        if (offset + size <= ringSize)
        {
            ringOffset = offset + size;
            return UploadPlace.Ring;
        }

        if (size > OverflowChunkSize / 4)
        {
            offset = 0;
            return UploadPlace.OwnBuffer;
        }

        offset = (overflowOffset + align - 1) & ~(align - 1);
        UploadPlace place = UploadPlace.Chunk;
        if (offset + size > OverflowChunkSize)
        {
            offset = 0;
            place = UploadPlace.NewChunk;
        }

        overflowOffset = offset + size;
        return place;
    }

    private readonly VkCore _core;
    private readonly Vk _vk;
    private readonly Device _dev;
    /// <summary>The draw path's command recording (VITASHARP_VK_DIRECT, VkCmd.cs).</summary>
    private readonly VkCmd _cmd;
    private readonly VulkanRendererOptions _options;
    private readonly ImageMemoryPool _imagePool;

    private sealed class Frame
    {
        public CommandPool Pool;
        public CommandBuffer Cmd;
        public Fence Fence;
        public Silk.NET.Vulkan.Semaphore Acquire;
        public readonly List<DescriptorPool> DescPools = new();
        public int DescPoolIndex;
        public Buffer Ring;
        public DeviceMemory RingMem;
        public byte* RingPtr;
        public ulong RingOffset;
        public readonly List<(Buffer, DeviceMemory)> Overflow = new();
        /// <summary>The overflow chunk uploads are carved from once the ring is full (freed with <see cref="Overflow"/>).</summary>
        public Buffer OverflowChunk;
        public nint OverflowPtr;
        public ulong OverflowOffset = OverflowChunkSize;
        public readonly List<Action> Deferred = new();
        public bool Recording;
        public bool Submitted;
        public (Buffer Buf, DeviceMemory Mem, nint Ptr, uint W, uint H)? Readback;
        public int DumpIndex;
        /// <summary>Readback holds a frame to dump (the buffer itself stays allocated and is reused by later dumps).</summary>
        public bool DumpPending, DumpPng;
        /// <summary>Also write this frame to this PNG (<see cref="VulkanRendererOptions.ShotPath"/>).</summary>
        public string? ShotPath;
        /// <summary>Readback holds a frame presented under the boot picture: checked for content (VulkanRenderer.BootSplash.cs).</summary>
        public bool SplashCheck;
        /// <summary>Debug mode: replay ring slot this frame copies the presented image into, -1 = none (VulkanRenderer.Replay.cs).</summary>
        public int ReplaySlot = -1;
        /// <summary>The presented picture this frame copies out (VulkanRenderer.FrameOutput.cs).</summary>
        public PictureCopy? Picture;
        /// <summary>Debug mode / VITASHARP_DEBUG_NAN: NaN/Inf scan results and draw hits of this frame (VulkanRenderer.NanCheck.cs).</summary>
        public NanFrame? Nan;
        /// <summary>Render targets copied out this frame, written into guest memory once the frame completes.</summary>
        public readonly List<RtWriteback> Writebacks = new();
        /// <summary>Memory programs stored to, copied out of the mirror this frame (VulkanRenderer.StoreWriteback.cs).</summary>
        public readonly List<RtWriteback> StoreWritebacks = new();
        /// <summary>Notifications and other sync points (in submission order) signalled once this frame completed and its results are published.</summary>
        public readonly List<Action> Signals = new();
        /// <summary>The programs this frame drew with (VulkanRenderer.LostDraws.cs): what a lost device was running.</summary>
        public readonly ProgramUse[] Programs = new ProgramUse[MaxProgramUses];
        public int ProgramCount, ProgramsDropped;
        public bool Retired;
        /// <summary>Submission order (frames retire oldest first so results are published in GPU order).</summary>
        public long SubmitSeq;
        /// <summary>Occlusion queries of this frame's visibility tests.</summary>
        public VisibilityFrame? Visibility;
        /// <summary>replay-gpu --mali-cost: per-draw occlusion queries of this submission.</summary>
        public CostFrame? Cost;
        /// <summary>F8 capture: per-draw pipeline statistics queries (VulkanRenderer.ClipStats.cs), null while off.</summary>
        public ClipFrame? Clip;
        /// <summary>F8 capture: the position range buffer of the measured draws (VulkanRenderer.ClipZw.cs), null while off.</summary>
        public ClipZwFrame? ClipZw;
        /// <summary>Secondary command buffers of multisampled renderings (reused every time the frame slot is recorded).</summary>
        public readonly List<CommandBuffer> Secondaries = new();
        public int SecondaryIndex;
        /// <summary>First of this frame's two timestamp queries (-1 = none), and whether they were written.</summary>
        public int TimeQuery = -1;
        public bool TimePending;
        /// <summary>Timestamps of this command buffer's renderings (VulkanRenderer.PassTime.cs), null while off.</summary>
        public PassTimeFrame? PassTimes;
    }

    private readonly Frame[] _frames = new Frame[s_framesInFlight];
    private int _frameIndex;
    private Frame F => _frames[_frameIndex];
    /// <summary>Where commands go: the open rendering's secondary command buffer (multisampled renderings, and
    /// single-sampled ones unless VITASHARP_SCENE_BREAKS=strict on a desktop GPU), else the frame's; work hoisted out
    /// of the open rendering goes to the frame's (VulkanRenderer.SceneBreaks.cs).</summary>
    private CommandBuffer Cmd
    {
        get
        {
            // an open one-sample fetch pass (VulkanRenderer.SingleFetch.cs) ends before anything else is recorded
            if (_fetchPassOpen)
            {
                EndSingleFetchPass();
            }

            return _hoisting ? F.Cmd : _msCmd.Handle != 0 ? _msCmd : _tileCmd.Handle != 0 ? _tileCmd : PrimaryTouched();
        }
    }
    public long FrameCount { get; private set; }

    /// <summary>This renderer took the Vulkan device of the one it replaced (<see cref="VulkanRendererOptions.KeepDevice"/>).</summary>
    public bool DeviceKept { get; }

    public VulkanRenderer(VulkanRendererOptions options)
    {
        _options = options;
        // the PERF managed heap line counts the managed arrays of the renderer's caches
        ManagedHeapGrowth.RendererArrays = static () => (BcSoftware.CachedBytes, AstcTranscoder.CachedBytes);
        _keptTexSetLimit = options.KeptTexSets > 0 ? options.KeptTexSets : KeptTexSetLimit;
        InitPassTime(options.PassTime, options.FirstPresent);
        _clipOption = options.ClipStats;
        _clipZwAll = options.ClipZwAllDraws;
        _resScale = options.ResScale > 0 ? ParseResScale(options.ResScale.ToString(System.Globalization.CultureInfo.InvariantCulture)) : s_envResScale;
        Log.Info(InternalResolutionLine(_resScale)); // the resolution the session runs at (launcher/Ajustes, --res-scale=, env)
        _msaaSetting = ParseMsaa(options.Msaa ?? Environment.GetEnvironmentVariable(EnvVars.Msaa));
        _msaaInputFetch = !string.Equals((options.MsaaFetch ?? Environment.GetEnvironmentVariable(EnvVars.MsaaFetch))?.Trim(), "copy", StringComparison.OrdinalIgnoreCase);
        _presentCount = Math.Max(0, options.FirstPresent);
        if (options._handoff is { } h && ReferenceEquals(h.Surface, options.Surface))
        {
            _core = h.Core;
            _swapchain = h.Swapchain; // the old swapchain of CreateSwapchain
            DeviceKept = true;
            Log.Info("Vulkan device kept from the previous renderer");
        }
        else
        {
            if (options._handoff is { } unused)
            {
                GeVulkanRasterizerDevice.Withdraw(unused.Core);
                unused.Core.Dispose();
            }

            DriverDiskCache.Use(options.DriverDiskCacheDir);
            _core = new VkCore(options.Surface, options.Validation || Environment.GetEnvironmentVariable(EnvVars.VkValidation) is "1" or "sync", options.GpuProfile, options.GpuQuirks, options.GpuDevice);
        }
        options._handoff = null;
        _vk = _core.Vk;
        // the phone's default needs the device's vendor (Core/Gpu/GpuWorkerDefaults.TexSetPersist)
        _texSetPersist = options.TexSetPersist
            ?? GpuWorkerDefaults.TexSetPersist(Environment.GetEnvironmentVariable(EnvVars.TexSetPersist), options.Phone ?? GpuWorkerDefaults.Phone, _core.Properties.VendorID);
        Log.Info(KeptTexSetModeLine(_texSetPersist, options.TexSetPersist.HasValue || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVars.TexSetPersist))));
        // the PSP compat core's GE draws on this device's second queue (or a device of its own when there is none),
        // made at its first batch (GeVulkanRasterizerDevice)
        GeVulkanRasterizerDevice.Offer(_core);
        VitaSharp.Core.Compat.Ge.GeEngine.DefaultRasterizerFactory ??= GeVulkanRasterizerDevice.Create;
        _dev = _core.Device;
        _cmd = new VkCmd(_vk, _dev);
        _imagePool = new ImageMemoryPool(_core);
        // the shader generator options of this device, before any worker can translate a shader
        _generatorOptions = PickGeneratorOptions(_core);
        if (options.AdjustGeneratorOptions is { } adjust)
        {
            _generatorOptions = adjust(_generatorOptions);
        }

        _referenceSpirv = options.ReferenceSpirv;
        foreach (string note in RetiredShaderSwitches.Notes(Environment.GetEnvironmentVariable))
        {
            Log.Warn($"[shadercache] {note}");
        }

        // the GXM HLE packs the uniform data in the layout this renderer binds: publish it, put back by Dispose
        _savedSplitUniformSlots = Core.Gxm.Shader.ShaderGenerator.SplitUniformSlots;
        Core.Gxm.Shader.ShaderGenerator.SplitUniformSlots = _generatorOptions.SplitUniformSlots;
        ConfigureAsyncShaders(options);
        ConfigureProgramLoad(options);
        InitPipelineLibrary(options.PipelineLibrary);
        InitTrace();
        for (int i = 0; i < s_framesInFlight; i++)
        {
            _frames[i] = CreateFrame();
        }

        CreateLayouts();
        CreateDummies();
        CreateUniformHeap();
        if (options.Surface != null)
        {
            CreateSwapchain();
        }

        InitMemory();
    }

    public string DeviceName => _core.DeviceName;

    private Frame CreateFrame()
    {
        var f = new Frame();
        var pci = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = _core.QueueFamily, Flags = CommandPoolCreateFlags.TransientBit };
        _vk.CreateCommandPool(_dev, in pci, null, out f.Pool).Ok("vkCreateCommandPool");
        var ai = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = f.Pool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
        _vk.AllocateCommandBuffers(_dev, in ai, out f.Cmd).Ok("vkAllocateCommandBuffers");
        var fci = new FenceCreateInfo { SType = StructureType.FenceCreateInfo, Flags = FenceCreateFlags.SignaledBit };
        _vk.CreateFence(_dev, in fci, null, out f.Fence).Ok("vkCreateFence");
        var sci = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        _vk.CreateSemaphore(_dev, in sci, null, out f.Acquire);
        (Buffer buf, DeviceMemory mem, nint ptr) = _core.CreateHostBuffer(s_ringSize, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit
            | BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit | BufferUsageFlags.TransferDstBit, MemCat.UploadRing);
        f.Ring = buf;
        f.RingMem = mem;
        f.RingPtr = (byte*)ptr;
        return f;
    }

    // =================================================================== frame lifecycle

    private void BeginFrameIfNeeded()
    {
        Frame f = F;
        if (f.Recording)
        {
            return;
        }

        RetireFrame(f, RetireCause.Slot);
        f.Submitted = false;
        f.Retired = false;
        _vk.ResetFences(_dev, 1, in f.Fence);
        foreach (Action action in f.Deferred)
        {
            action();
        }

        f.Deferred.Clear();
        foreach ((Buffer b, DeviceMemory m) in f.Overflow)
        {
            _core.DestroyBuffer(b, m);
        }

        f.Overflow.Clear();
        f.RingOffset = 0;
        (f.OverflowChunk, f.OverflowPtr, f.OverflowOffset) = (default, 0, OverflowChunkSize);
        foreach (DescriptorPool descriptorPool in f.DescPools)
        {
            _vk.ResetDescriptorPool(_dev, descriptorPool, 0);
        }

        f.DescPoolIndex = 0;
        f.SecondaryIndex = 0;
        _frameSerial++; // the frame's descriptor pools were reset: per-frame cached sets are gone
        _vk.ResetCommandPool(_dev, f.Pool, 0);
        var bi = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
        _vk.BeginCommandBuffer(f.Cmd, in bi);
        f.Recording = true;
        ResetVisibility(f);
        f.ProgramCount = 0;
        f.ProgramsDropped = 0;
        ResetCost(f);
        ResetClipStats(f);
        ResetClipZw(f);
        BeginGpuTime(f);
        _boundPipeline = default;
    }

    // the queue is the GPU thread's; the lock only keeps DetachSurface/AttachSurface (UI thread) out of a submit
    private void SubmitFrame(bool present, uint swapIndex)
    {
        lock (_presentLock)
        {
            SubmitFrameCore(present, swapIndex);
        }
    }

    private void SubmitFrameCore(bool present, uint swapIndex)
    {
        Frame f = F;
        if (!f.Recording)
        {
            return;
        }

        if (_fetchPassOpen)
        {
            EndSingleFetchPass();
        }

        // (a run of half-float draws goes on in the next submit: when the GPU gets the work changes no pixel)
        EndRendering(resolve: !HalfTileOpen);
        FlushChain(false);
        if (f.Nan is { Used: true })
        {
            NanBeforeSubmit(f);
        }

        EndGpuTime(f);
        _vk.EndCommandBuffer(f.Cmd);
        CommandBuffer cmd = f.Cmd;
        PipelineStageFlags waitStage = PipelineStageFlags.TransferBit;
        Silk.NET.Vulkan.Semaphore acquire = f.Acquire;
        // one per swapchain image (VulkanRenderer.Swapchain.cs)
        Silk.NET.Vulkan.Semaphore done = present ? _swapDone[(int)swapIndex] : default;
        var si = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cmd,
            WaitSemaphoreCount = present ? 1u : 0u,
            PWaitSemaphores = &acquire,
            PWaitDstStageMask = &waitStage,
            SignalSemaphoreCount = present ? 1u : 0u,
            PSignalSemaphores = &done,
        };
#if VITASHARP_DEVELOPER
        Core.Util.Developer.DevTrace.Begin("vkQueueSubmit");
        long qs0 = s_workerProf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        Result submitResult;
        lock (_queueLock)
        {
            submitResult = _vk.QueueSubmit(_core.Queue, 1, in si, f.Fence);
        }

        if (s_workerProf)
        {
            _profQueueSubmitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - qs0;
        }

        Core.Util.Developer.DevTrace.End();
#else
        Result submitResult;
        lock (_queueLock)
        {
            submitResult = _vk.QueueSubmit(_core.Queue, 1, in si, f.Fence); // the present thread shares the queue
        }
#endif

        if (submitResult == Result.ErrorDeviceLost)
        {
            _deviceLost = true;
            ReportDeviceLost("vkQueueSubmit");
        } // stops background shader/pipeline work
        submitResult.Ok("vkQueueSubmit");
        f.Recording = false;
        f.Submitted = true;
        f.SubmitSeq = ++_submitSeq;
        if (RetireWatchOn)
        {
            lock (_queueLock)
            {
                WatchSubmission(f.SubmitSeq);
            }
        }

#if VITASHARP_DEVELOPER
        long qp0 = s_workerProf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        if (present)
        {
            PresentSwapchain(swapIndex, done);
        }

        if (s_workerProf && present)
        {
            _profQueuePresentTicks += System.Diagnostics.Stopwatch.GetTimestamp() - qp0;
        }
#else
        if (present)
        {
            PresentSwapchain(swapIndex, done);
        }
#endif
        _frameIndex = (_frameIndex + 1) % s_framesInFlight;
        FrameCount++;
    }

    /// <summary>
    /// Waits for a submitted frame and publishes its results: dumps, render-target writebacks into guest memory,
    /// visibility results and the scene notifications that were deferred until the GPU really finished.
    /// </summary>
    /// <summary><see cref="EnvVars.RetireDeferred"/>=0: a frame's deferred actions run when its slot is reused (the old
    /// behaviour, A/B).</summary>
    private static readonly bool s_retireDeferred = Environment.GetEnvironmentVariable(EnvVars.RetireDeferred) != "0";

    private void RetireFrame(Frame f, RetireCause cause)
    {
        if (!f.Submitted || f.Retired)
        {
            return;
        }
        // the GPU completes work in submission order: publish older frames' results first
        foreach (Frame o in _frames)
        {
            if (o != f && o.Submitted && !o.Retired && o.SubmitSeq < f.SubmitSeq)
            {
                RetireFrame(o, RetireCause.Older);
            }
        }

        WaitFrameFence(f, cause);
        f.Retired = true;
        RunAfterGpu(f.SubmitSeq);
        // what waited for this frame's GPU work (deferred destruction, the uniform arena chunks its draws read) goes now,
        // not when the slot is recorded again FramesInFlight submits later: the uniform heap's chunks were held that long,
        // so the heap ran out and later draws' uniforms were copied into the upload ring instead (Killzone: ~0.8 ms of
        // copies per frame on the PC, more with the phone's 8 slots)
        if (s_retireDeferred && f.Deferred.Count > 0)
        {
            foreach (Action a in f.Deferred)
            {
                a();
            }

            f.Deferred.Clear();
        }
        CompleteGpuTime(f);
        if (_longWait is { } lw)
        {
            Log.Info($"[sync] waited {lw.Ms:F1} ms ({lw.Cause}) for a frame with {_lastGpuMs:F1} ms of GPU work, present {_presentCount}");
            _longWait = null;
        }
        if (f.Readback is { } rb)
        {
            WriteDump(f, rb);
        }

        if (f.Picture is { Pending: true } picture)
        {
            CompletePictureOutput(picture);
        }

        if (f.ReplaySlot >= 0)
        {
            CompleteReplayFrame(f);
        }

        if (f.Nan is { Used: true })
        {
            CompleteNanFrame(f);
        }

        using (FrameLedger.Time(FrameLedger.Cat.Writeback))
        {
            CompleteWritebacks(f);
            CompleteStoreWritebacks(f);
        }

        CompleteVisibility(f);
        CompleteCost(f);
        CompleteClipStats(f);
        CompleteClipZw(f);
        foreach (Action s in f.Signals)
        {
            s();
        }

        f.Signals.Clear();
        NoteRetired(f);
    }

    private bool HasPendingResults(Frame f) => f.Writebacks.Count > 0 || f.Signals.Count > 0 || f.Visibility is { Used: > 0 };

    private long _submitSeq;

    /// <summary>
    /// True when GPU results recorded so far (render-target writebacks, visibility test results, deferred
    /// notifications) are not yet in guest memory. A notification means that all earlier GPU work completed, so a
    /// scene ending now must not signal before those results are published.
    /// </summary>
    private bool ResultsPending()
    {
        foreach (Frame f in _frames)
        {
            if ((f.Recording || (f.Submitted && !f.Retired)) && (s_relaxedGpuSync ? f.Signals.Count > 0 : s_lazyWritebackSync ? HasPendingSyncResults(f) : HasPendingResults(f)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><see cref="EnvVars.LazyWritebackSync"/>: sync points wait for visibility results and earlier deferred
    /// signals only; render-target writebacks are published when their frame retires (polls, the next flip).</summary>
    private static readonly bool s_lazyWritebackSync = Environment.GetEnvironmentVariable(EnvVars.LazyWritebackSync) == "1";

    /// <summary><see cref="EnvVars.RelaxedGpuSync"/>: sync points fire once the worker recorded the work before them
    /// (in GPU order with earlier deferred ones); writebacks and visibility results reach guest memory when their frame
    /// retires, so the guest may read them a frame or two late (RPCS3's relaxed ZCULL sync, Dolphin's dual core).</summary>
    private static readonly bool s_relaxedGpuSync = Environment.GetEnvironmentVariable(EnvVars.RelaxedGpuSync) == "1";

    /// <summary><see cref="EnvVars.GpuSubmitAtNotification"/>: a scene with deferred notifications ends the batch, so the
    /// GPU starts it (and its fence tells when it finished) at once instead of when the worker next runs out of work or
    /// presents. Real hardware signals each scene's notification when that scene is done. On by default on Android (Killzone
    /// Mercenary in gameplay on a Helio G99: 21 -> 27 fps); the desktop keeps batching. Read per renderer (not static):
    /// tests switch it between renderers in one process.</summary>
    private readonly bool _submitAtNotification = SubmitAtNotificationEnabled(Environment.GetEnvironmentVariable(EnvVars.GpuSubmitAtNotification), OperatingSystem.IsAndroid());

    /// <summary>Whether <see cref="EnvVars.GpuSubmitAtNotification"/> is on: "1" on, "0" off, unset the platform's default.</summary>
    public static bool SubmitAtNotificationEnabled(string? setting, bool android) => setting?.Trim() is { Length: > 0 } value ? value == "1" : android;

    /// <summary>Command buffers submitted to the GPU so far (tests, reports).</summary>
    public long SubmitCount => _submitSeq;

    private bool HasPendingSyncResults(Frame f) => f.Signals.Count > 0 || f.Visibility is { Used: > 0 };

    /// <summary>Sync points (notifications, display queue entries) wait for every result recorded before them.</summary>
    public bool DeferSignal(Action signal)
    {
        // a lost device retires nothing: the caller signals now
        if (DroppedAfterDeviceLost() || !ResultsPending())
        {
            return false;
        }

        Frame? target = F.Recording ? F : null;
        if (target == null)
        {
            foreach (Frame f in _frames)
            {
                if (f.Submitted && !f.Retired && (target == null || f.SubmitSeq > target.SubmitSeq))
                {
                    target = f;
                }
            }
        }

        if (target == null)
        {
            return false;
        }

        target.Signals.Add(signal);
        // the guest will wait on this sync point (display queue entry, notification): start the GPU on everything
        // recorded so far now, instead of once the guest has run out of work and the queue drained
        if (target == F && !_inScene)
        {
            try
            {
                SubmitFrame(false, 0);
            }
            catch
            {
                // the caller signals it when this throws (GpuQueue): it must not run again with the frame's others
                target.Signals.Remove(signal);
                throw;
            }

            _drawsSinceSubmit = 0;
        }
        return true;
    }

    /// <summary>sceGxmFinish: submit what is recorded and retire every frame in flight.</summary>
    private void Finish()
    {
        if (F.Recording)
        {
            SubmitFrame(false, 0);
            _drawsSinceSubmit = 0;
        }
        foreach (Frame f in _frames)
        {
            RetireFrame(f, RetireCause.Finish);
        }
    }

    private int _drawsSinceSubmit;

    // =================================================================== upload ring

    private (Buffer Buffer, ulong Offset, nint Ptr) Upload(ulong size, ulong align = 16)
    {
        _uploadBytes += (long)size;
        Frame f = F;
        UploadPlace place = PlaceUpload(ref f.RingOffset, ref f.OverflowOffset, size, align, s_ringSize, out ulong off);
        if (place == UploadPlace.Ring)
        {
            return (f.Ring, off, (nint)(f.RingPtr + off));
        }

        _statOverflowBytes += (long)size;
        if (place != UploadPlace.OwnBuffer)
        {
            if (place == UploadPlace.NewChunk)
            {
                (Buffer cb, DeviceMemory cm, nint cp) = _core.CreateHostBuffer(OverflowChunkSize, BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit
                    | BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit, MemCat.UploadRing);
                f.Overflow.Add((cb, cm));
                (f.OverflowChunk, f.OverflowPtr) = (cb, cp);
                _statOverflowChunks++;
            }

            return (f.OverflowChunk, off, f.OverflowPtr + (nint)off);
        }

        (Buffer b, DeviceMemory m, nint p) = _core.CreateHostBuffer(Math.Max(size, 1), BufferUsageFlags.VertexBufferBit | BufferUsageFlags.IndexBufferBit
            | BufferUsageFlags.StorageBufferBit | BufferUsageFlags.TransferSrcBit, MemCat.UploadRing);
        f.Overflow.Add((b, m));
        _statOverflowChunks++;
        return (b, 0, p);
    }

    private (Buffer Buffer, ulong Offset) UploadSpan(ReadOnlySpan<byte> data, ulong align = 16)
    {
        (Buffer b, ulong off, nint p) = Upload((ulong)data.Length, align);
        FastCopy.Copy(data, new Span<byte>((void*)p, data.Length));
        return (b, off);
    }

    // =================================================================== command dispatch

    /// <summary>Allocation counters per GPU command type (GPU worker only).</summary>
    private readonly Dictionary<Type, System.Runtime.CompilerServices.StrongBox<long>> _allocSites = new();

    private System.Runtime.CompilerServices.StrongBox<long> AllocSite(GpuCommand command)
    {
        Type type = command.GetType();
        if (!_allocSites.TryGetValue(type, out System.Runtime.CompilerServices.StrongBox<long>? site))
        {
            site = Core.Util.AllocLedger.Site("GPU worker " + type.Name);
            _allocSites[type] = site;
        }

        return site;
    }

    public void Execute(GpuCommand command)
    {
        if (DroppedAfterDeviceLost())
        {
            _commandsDroppedAfterDeviceLost++;
            return;
        }

        // out of GPU memory even after eviction (VulkanRenderer.Memory.cs): the command is skipped, not the renderer
        try
        {
            if (s_workerProf)
            {
                ExecuteProfiled(command);
            }
            else
            {
                long alloc0 = GC.GetAllocatedBytesForCurrentThread();
                ExecuteCommand(command);
                Core.Util.AllocLedger.Add(AllocSite(command), GC.GetAllocatedBytesForCurrentThread() - alloc0);
            }
        }
        catch (VkOutOfMemoryException e)
        {
            OnOutOfMemory(command, e);
        }
    }

    private void ExecuteCommand(GpuCommand command)
    {
        if (_xferInvalidations.Count > 0)
        {
            DrainTransferInvalidations();
        }

        // a process that ended without a scene open has no scene context to make current
        if (GpuQueue.InterleaveScenes && command.Pid != 0 && command is not ProcessEndedCommand { HadOpenScene: false })
        {
            SwitchSceneProcess(command);
        }

        switch (command)
        {
            case ProcessEndedCommand pe:
                RunDeferredPresents(); // in queue order: before what the process leaves goes
                EndProcessScene(pe);
                DropEndedProcess(pe);
                break;
            case BeginSceneCommand b:
                DropFreedMemory(b); // VulkanRenderer.ReleasedMemory.cs
                BeginScene(b);
                break;
            case DrawCommand d:
                // one draw in 17 timed by step for PERF worker draw body (VulkanRenderer.WorkerProf.cs)
                bool timed = BeginSampledDraw(out long drawStart, out long fence0);
                DropFreedMemory(d);
                Draw(d);
                if (timed)
                {
                    EndSampledDraw(drawStart, fence0);
                }

                break;
            case EndSceneCommand e:
                EndScene(e);
                break;
            case FinishCommand:
                RunDeferredPresents(); // everything submitted before sceGxmFinish completes with it
                Finish();
                break;
            case MidSceneFlushCommand:
                // libgxm (FW 3.74) kicks only the vertex work here: nothing of the scene is stored to memory or loaded
                // back, so the scene goes on in the same render pass and its own surface still samples the content
                // from before the scene. libgxm stores and reloads mid-scene only on its own, when a fragment ring
                // of the context fills (a partial scene); the HLE rings never fill, so that split does not happen here.
                if (TracingScenes)
                {
                    TraceLine($"[scene] mid-scene flush rt=0x{_renderTarget?.Address ?? 0:X8} (next draw id={NextDrawId})");
                }

                break;
            case PresentCommand p:
                ExecutePresent(p); // VulkanRenderer.DeferredPresent.cs: held while it would split the open scene
                break;
            case CallbackCommand cb:
                if (cb.WriteSize > 0 && !cb.Deferred)
                {
                    if (_stencilPlanes.Count > 0)
                    {
                        NoteStencilTransfer(cb.WriteAddress, cb.WriteSize, cb.WriteRows); // VulkanRenderer.StencilMemory.cs
                    }

                    InvalidateTextures(cb.WriteAddress, cb.WriteSize);
                }

                break;
        }

        RunDeferredPresentsAfter(command);
    }

    // =================================================================== render targets

    private sealed class RenderTarget
    {
        /// <summary>The process of the last scene that rendered into it (<see cref="GpuCommand.Pid"/>; 0 = host work):
        /// its surfaces go with it when it ends (<see cref="DropEndedProcess"/>).</summary>
        public int LastPid;
        public uint Address, Width, Height, ColorFormat, Stride;
        public Format Format;
        public Image Image;
        public ImageView View;
        public ImageView SampledView;
        public ComponentMapping SampledSwizzle;
        public bool SampledGamma;
        public ImageView SrgbView;    // attachment view for scenes with surface gamma
        public ImageView RawView;     // integer attachment view for raw-bit fragment outputs (see RawAttachmentView)
        /// <summary>The image has STORAGE usage (RGBA8 surfaces with pixel interlock, VulkanRenderer.Interlock.cs):
        /// views in formats without storage support are created with the usage restricted (<see cref="RtViewUsage"/>).</summary>
        public bool Storage;
        public ImageMemoryPool.Allocation Mem;
        /// <summary>The formats the image can be viewed with (VITASHARP_RT_FORMAT_LIST); null = any of its size class.</summary>
        public Format[]? ViewFormats;
        public bool CanView(Format f) => f == Format || ViewFormats == null || Array.IndexOf(ViewFormats, f) >= 0;
        public bool Dirty;            // written since the last read barrier
        public long Version;          // bumped whenever the contents change
        /// <summary>The latest draws into the surface as (<see cref="Version"/> after the draw, guest pixel rectangle it
        /// can write), a ring: a region copy that none of the draws since it touched is still current
        /// (<see cref="RegionUntouchedSince"/>).</summary>
        public readonly (long V, int X0, int Y0, int X1, int Y1)[] DrawLog = new (long, int, int, int, int)[32];
        public int DrawLogNext;
        public long LastScene;        // serial of the last scene that rendered into it
        /// <summary>Its memory was freed since (<see cref="DropFreedSurfaces"/>): programs read guest memory there.</summary>
        public bool Freed;
        /// <summary>Present count when a scene last began on the surface, the draws recorded into it in all and the
        /// fragment program of the last one: the GPU dump's target summary (<see cref="TargetContentSummary"/>) says who
        /// rendered a surface that holds a single value, without the frames that rendered it.</summary>
        public long LastScenePresent = -1;
        public long Draws;
        public ulong LastFragmentProgram;
        public long LastUsedFrame;
        /// <summary>Dirty-page stamp from which on a write into the surface's memory is newer than its last scene
        /// (see <see cref="OverwrittenSinceRendered"/>); 0 = never rendered.</summary>
        public uint MemStamp;
        /// <summary>Dirty-page epoch of the sweep made right after the latest writeback into the surface's memory landed
        /// (its own or an overlapping surface's): those writebacks' page marks are not newer (VulkanRenderer.CpuWrittenSurface.cs).</summary>
        public uint WritebackEpoch;
        /// <summary>Scenes that began on the surface after the CPU wrote its memory: reloaded from memory, and kept
        /// (part of the memory written while the surface's pixels were only on the GPU). F8 targets.txt.</summary>
        public int CpuReloads, CpuWritesKept;
        /// <summary>The log already says that a texture over the surface reads what the CPU wrote there.</summary>
        public bool CpuTextureNoted;
        /// <summary>Programmable-blending draws into the surface per colour-read path (indexed by
        /// <see cref="ColourReadPath"/>; null until the first): F8 targets.txt (VulkanRenderer.ColourReadPath.cs).</summary>
        public int[]? ColourReads;
        /// <summary>The GPU has written (part of) the surface back into guest memory: its pages are dirtied by the
        /// renderer itself, so they cannot tell CPU writes apart.</summary>
        public bool WrittenBack;
        /// <summary><see cref="Version"/> whose pixels are (or, once the frame retires, will be) in guest memory in any form the CPU reads
        /// (converted writebacks too, unlike <see cref="InMemoryVersion"/>): transfers that read the surface need no writeback</summary>
        public long MemVersion;
        /// <summary>GPU frame that last recorded work using the image (eviction never takes it while recording).</summary>
        public long LastTouchedFrame;
        /// <summary>The <see cref="Version"/> whose content is also in guest memory (loaded from it, or written back
        /// losslessly): such a target can be evicted and recreated from memory.</summary>
        public long InMemoryVersion = -1;
        /// <summary>Internal resolution scale of the image (VulkanRenderer.ResScale.cs): the image is
        /// <see cref="ImgW"/> x <see cref="ImgH"/>, guest coordinates stay in <see cref="Width"/> x <see cref="Height"/>.</summary>
        public float Scale = 1f;
        public uint ImgW => Scale == 1f ? Width : ScaleDim(Width, Scale);
        public uint ImgH => Scale == 1f ? Height : ScaleDim(Height, Scale);
        /// <summary>Native-size copy of a scaled image for transfers in guest pixels (writeback, mirror, dumps).</summary>
        public Image NativeImage;
        public ImageView NativeView;
        public ImageMemoryPool.Allocation NativeMem;
        public long NativeVersion = -1;
        /// <summary>Above native: the image in packed scaled rows for reinterpreted reads (its scaled layout does not
        /// fit in the guest surface's memory, so it has a buffer of its own; VulkanRenderer.ResScale.cs).</summary>
        public Silk.NET.Vulkan.Buffer ScaledRows;
        public DeviceMemory ScaledRowsMem;
        public long ScaledRowsVersion = -1;
    }

    private sealed class DepthTarget
    {
        /// <summary>The process of the last scene that used it (see <see cref="RenderTarget.LastPid"/>).</summary>
        public int LastPid;
        public uint Address, Width, Height;
        public uint StrideBytes;
        public uint StencilAddress, StencilStrideBytes; // separate S8 stencil plane (formats S8, DF32_S8, DF32M_S8)
        /// <summary>The plane's memory was freed since the last scene that used it (<see cref="DropFreedSurfaces"/>).</summary>
        public bool DepthFreed, StencilFreed;
        public long LastScene;
        /// <summary>The last scene with a colour surface that used it (0: none): its scale is the one scenes without a
        /// colour surface take (<see cref="ColorlessSceneScale"/>).</summary>
        public long LastColorScene;
        public long Version;          // bumped whenever depth may have been written
        public Image Image;
        public ImageView View;
        public ImageMemoryPool.Allocation Mem;
        public long LastUsedFrame;
        /// <summary>GPU frame that last recorded work using the image.</summary>
        public long LastTouchedFrame;
        /// <summary>Multisampled depth of a scene rendered with real MSAA (one sample per GXM sample).</summary>
        public SampleCountFlags Samples = SampleCountFlags.Count1Bit;
        /// <summary>A scene stored it with SCE_GXM_DEPTH_STENCIL_FORCE_STORE.</summary>
        public bool ForceStored;
        /// <summary>Read after rendering (depth/stencil texture or mapped read): tile-based scenes keep storing it even
        /// without SCE_GXM_DEPTH_STENCIL_FORCE_STORE (VulkanRenderer.Tiler.cs).</summary>
        public bool EverRead;
        /// <summary>A GXM 2X scene rendered it with 4 samples (<see cref="GpuQuirk.Msaa2xAs4x"/>): not unpackable as 4X depth.</summary>
        public bool TwoXAsFour;
        /// <summary>Depth-aspect view of a multisampled depth image, for unpacking its samples.</summary>
        public ImageView SampledView;
        /// <summary>Created with the sampled usage (VITASHARP_DEPTH_FEEDBACK): it can be read in place.</summary>
        public bool Sampleable;
        /// <summary>Depth-aspect view (depth in every channel) for draws that read it in place (VulkanRenderer.SingleFetch.cs).</summary>
        public ImageView FeedbackView;
        /// <summary>Internal resolution scale (VulkanRenderer.ResScale.cs): <see cref="Width"/>/<see cref="Height"/>
        /// are the image's size, guest size times this.</summary>
        public float Scale = 1f;
        /// <summary>Image texels per sample of the guest's depth surface, horizontally and vertically, of a one-sample
        /// image as its last scene used it (<see cref="DepthTexelsPerSample"/>; <see cref="SeedLoadedDepth"/> copies
        /// only between images of the same layout and resamples between the others).</summary>
        public float TexelsPerSampleX = 1f, TexelsPerSampleY = 1f;
    }

    private readonly Dictionary<(uint, uint, uint, uint), RenderTarget> _renderTargets = new();
    private readonly List<RenderTarget> _traceReplaced = new();
    private readonly Dictionary<(uint, uint, uint, SampleCountFlags), DepthTarget> _depthTargets = new();

    private (Image, ImageView, ImageMemoryPool.Allocation) CreateImage(MemCat category, uint w, uint h, Format format, ImageUsageFlags usage, ImageAspectFlags aspect,
        uint mips = 1, uint layers = 1, bool mutable = false, bool cube = false, ComponentMapping? swizzle = null, SampleCountFlags samples = SampleCountFlags.Count1Bit,
        Format[]? viewFormats = null, bool renderToSingleSampled = false)
    {
        Format[] vf = viewFormats ?? Array.Empty<Format>();
        fixed (Format* pvf = vf)
        {
            var list = new ImageFormatListCreateInfo { SType = StructureType.ImageFormatListCreateInfo, ViewFormatCount = (uint)vf.Length, PViewFormats = pvf };
            var ici = new ImageCreateInfo
            {
                SType = StructureType.ImageCreateInfo,
                PNext = vf.Length > 0 ? &list : null,
                ImageType = ImageType.Type2D,
                Format = format,
                Extent = new Extent3D(Math.Max(w, 1), Math.Max(h, 1), 1),
                MipLevels = mips,
                ArrayLayers = layers,
                Samples = samples,
                Tiling = ImageTiling.Optimal,
                Usage = usage,
                SharingMode = SharingMode.Exclusive,
                InitialLayout = ImageLayout.Undefined,
                Flags = (mutable ? ImageCreateFlags.CreateMutableFormatBit : 0) | (cube ? ImageCreateFlags.CreateCubeCompatibleBit : 0)
                    | (renderToSingleSampled ? ImageCreateFlags.CreateMultisampledRenderToSingleSampledBitExt : 0),
            };
            _vk.CreateImage(_dev, in ici, null, out Image image).Ok("vkCreateImage");
            _vk.GetImageMemoryRequirements(_dev, image, out MemoryRequirements req);
            ImageMemoryPool.Allocation alloc;
            try
            {
                alloc = _imagePool.Allocate(req, category);
            }
            catch
            {
                _vk.DestroyImage(_dev, image, null);
                throw;
            }
            _vk.BindImageMemory(_dev, image, alloc.Memory, alloc.Offset).Ok("vkBindImageMemory");
            ImageView view = CreateView(image, format, aspect, mips, layers, cube, swizzle ?? default);
            if (_core.CompressionQuery)
            {
                LogCompression(category, image, format, aspect, usage, mutable, vf.Length, samples);
            }

            return (image, view, alloc);
        }
    }

    private readonly HashSet<(MemCat, Format, ImageUsageFlags, bool, int, SampleCountFlags)> _compressionLogged = new();

    /// <summary>VITASHARP_AFBC_LOG=1: the compression the driver gave the first image of each kind.</summary>
    private void LogCompression(MemCat category, Image image, Format format, ImageAspectFlags aspect, ImageUsageFlags usage, bool mutable, int listed, SampleCountFlags samples)
    {
        if (!_compressionLogged.Add((category, format, usage, mutable, listed, samples)))
        {
            return;
        }

        ImageAspectFlags imageAspectFlags = (aspect & ImageAspectFlags.ColorBit) != 0 ? ImageAspectFlags.ColorBit : ImageAspectFlags.DepthBit;
        Log.Info($"[afbc] {category} {format} {samples} usage {usage} mutable {mutable} listed formats {listed}: {_core.ImageCompression(image, imageAspectFlags)}");
    }

    /// <summary><see cref="EnvVars.RtFormatList"/>: the formats a render target of <paramref name="format"/> is viewed
    /// with (its own, the RGBA view of BGRA surfaces, the sRGB views of gamma scenes, the integer view of raw outputs).</summary>
    /// <summary>Modes (A/B): 1 = every format the renderer may view the target with; srgb = the format and its sRGB
    /// twin only; immutable = none (no MUTABLE_FORMAT). With srgb/immutable, views outside the list fall back to the
    /// surface's own format (RGBA reads of BGRA through a swizzle; sRGB writes/reads and raw integer outputs inexact:
    /// measurement only, compare the picture).</summary>
    private static readonly string s_rtFormatList = Environment.GetEnvironmentVariable(EnvVars.RtFormatList)?.Trim() ?? "";

    private static Format[]? RenderTargetViewFormats(Format format)
    {
        if (s_rtFormatList == "immutable")
        {
            return [format];
        }

        if (s_rtFormatList == "srgb")
        {
            return Formats.Srgb(format) is var s && s != format ? [format, s] : [format];
        }

        if (s_rtFormatList != "1")
        {
            return null;
        }

        var list = new List<Format> { format };
        void Add(Format f)
        {
            if (f != Format.Undefined && !list.Contains(f))
            {
                list.Add(f);
            }
        }
        Format sampled = format is Format.B8G8R8A8Unorm ? Format.R8G8B8A8Unorm : format;
        Add(sampled);
        Add(Formats.Srgb(format));
        Add(Formats.Srgb(sampled));
        foreach (int bits in new[] { 8, 16, 32 })
        {
            Add(RawAttachmentFormat(format, bits));
        }

        return list.ToArray();
    }

    /// <param name="usage">nonzero: the view's usage (VkImageViewUsageCreateInfo), a subset of the image's</param>
    private ImageView CreateView(Image image, Format format, ImageAspectFlags aspect, uint mips, uint layers, bool cube, ComponentMapping swizzle,
        ImageUsageFlags usage = 0)
    {
        var viewUsage = new ImageViewUsageCreateInfo { SType = StructureType.ImageViewUsageCreateInfo, Usage = usage };
        var vci = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            PNext = usage != 0 ? &viewUsage : null,
            Image = image,
            ViewType = cube ? ImageViewType.TypeCube : ImageViewType.Type2D,
            Format = format,
            Components = swizzle,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, mips, 0, layers),
        };
        _vk.CreateImageView(_dev, in vci, null, out ImageView view).Ok("vkCreateImageView");
        return view;
    }

    private static Format SurfaceFormat(uint colorFormat)
    {
        Format f = Formats.ColorFormat(colorFormat);
        if (f == Format.R8G8B8A8Unorm && (colorFormat & 0xF1800000) == 0 && ((colorFormat >> 20) & 3) == 1)
        {
            f = Format.B8G8R8A8Unorm;
        }

        return f;
    }

    /// <summary>
    /// The host format a colour surface renders in: its own whenever the GPU can render to it, blendable or not, else
    /// RGBA8. Mali cannot blend 32-bit float formats: requiring blending turned Uncharted's R32G32_SFLOAT surface
    /// (guest 0x11000000, 8 bytes per pixel) into RGBA8, which skipped its raw 32-bit outputs and could not be written
    /// back to memory (the title screen's background stayed black). Draws with blending into a target that cannot blend
    /// render unblended (<see cref="BlendSupported"/>).
    /// </summary>
    private Format RenderableFormat(Format f) =>
        // A4R4G4B4 and A4B4G4R4 are core formats from Vulkan 1.3 on
        (f is not (Format.A4R4G4B4UnormPack16 or Format.A4B4G4R4UnormPack16) || _core.Properties.ApiVersion >= Vk.Version13)
        && (BlendSupported(f) || _core.SupportsUnblendedColorAttachment(f)) ? f : f switch
        {
            // U5U6U5_BGR, U5U5U5U1_RGBA and U5U5U5U1_BGRA on a GPU without their format: the same fields in the order
            // every GPU has, reordered in memory (Formats.HoldsFiveBitReordered)
            Format.B5G6R5UnormPack16 => RenderableFormat(Format.R5G6B5UnormPack16),
            Format.R5G5B5A1UnormPack16 or Format.B5G5R5A1UnormPack16 => RenderableFormat(Format.A1R5G5B5UnormPack16),
            _ => Format.R8G8B8A8Unorm,
        };

    private readonly Dictionary<Format, bool> _blendOk = new();

    /// <summary>The format supports blending as a colour attachment (cached).</summary>
    private bool BlendSupported(Format f)
    {
        lock (_blendOk)
        {
            if (!_blendOk.TryGetValue(f, out bool ok))
            {
                _blendOk[f] = ok = _core.SupportsColorAttachment(f);
            }

            return ok;
        }
    }

    private RenderTarget GetRenderTarget(ColorSurfaceInfo colorSurfaceInfo)
    {
        (uint Data, uint Width, uint Height, uint ColorFormat) key = (colorSurfaceInfo.Data, colorSurfaceInfo.Width, colorSurfaceInfo.Height, colorSurfaceInfo.ColorFormat);
        bool keptNative = KeptNative(colorSurfaceInfo.Data, colorSurfaceInfo.Width, colorSurfaceInfo.Height, colorSurfaceInfo.ColorFormat);
        if (_renderTargets.TryGetValue(key, out RenderTarget? rt) && (!keptNative || rt.Scale >= 1f || InSuspendedScene(rt)))
        {
            rt.LastTouchedFrame = FrameCount;
            return rt;
        }
        // a different surface at the same address replaces the old one (or the same one, now kept at native size)
        // (no lambda over c: its closure was allocated on every call, including cache hits)
        var replaced = new List<KeyValuePair<(uint, uint, uint, uint), RenderTarget>>();
        foreach (KeyValuePair<(uint, uint, uint, uint), RenderTarget> kv in _renderTargets)
        {
            if (kv.Key.Item1 == colorSurfaceInfo.Data)
            {
                replaced.Add(kv);
            }
        }

        foreach (((uint, uint, uint, uint) k, RenderTarget? old) in replaced)
        {
            _renderTargets.Remove(k);
            _rtRangesValid = false;
            _targetGen++;
            if (s_traceVis)
            {
                Log.Info($"[vis] render target 0x{colorSurfaceInfo.Data:X8} {old.Width}x{old.Height} fmt {old.ColorFormat:X8} replaced by {colorSurfaceInfo.Width}x{colorSurfaceInfo.Height} fmt {colorSurfaceInfo.ColorFormat:X8} present={_presentCount}");
            }

            _mirroredRt.Remove(old);
        }
        Format format = SurfaceFormat(colorSurfaceInfo.ColorFormat);
        format = RenderableFormat(format);
        float scale = keptNative ? 1f : TargetScale(colorSurfaceInfo.Width, colorSurfaceInfo.Height, format); // internal resolution (VulkanRenderer.ResScale.cs)
        // input attachment: programmable-blending draws of one-sample scenes read it in a render pass (VulkanRenderer.SingleFetch.cs)
        Format[]? views = RenderTargetViewFormats(format);
        // storage: programmable-blending draws read and write it in a pixel-interlock critical section (VulkanRenderer.Interlock.cs)
        bool storage = InterlockSurfaceFormat(format);
        (Image img, ImageView view, ImageMemoryPool.Allocation mem) = CreateImage(MemCat.RenderTarget, ScaleDim(colorSurfaceInfo.Width, scale), ScaleDim(colorSurfaceInfo.Height, scale), format,
            RtUsage | (storage ? ImageUsageFlags.StorageBit : 0),
            ImageAspectFlags.ColorBit, mutable: views is not { Length: 1 }, viewFormats: views is { Length: > 1 } ? views : null,
            renderToSingleSampled: _core.MultisampledRenderToSingleSampled);
        rt = new RenderTarget { ViewFormats = views, Address = colorSurfaceInfo.Data, Width = colorSurfaceInfo.Width, Height = colorSurfaceInfo.Height, ColorFormat = colorSurfaceInfo.ColorFormat, Stride = colorSurfaceInfo.StrideInPixels, Format = format, Image = img, View = view, Mem = mem, LastTouchedFrame = FrameCount, Scale = scale, Storage = storage };
        // start from the guest memory content (games often fill the surface with the CPU first)
        UploadSurfaceFromGuest(rt);
        // the replaced surfaces are released after the copy of their pixels is recorded: released first, an upload that
        // submits the frame in between (a full upload ring) let them be destroyed before the copy ran
        foreach ((_, RenderTarget old) in replaced)
        {
            SeedFromReplaced(rt, old);
            if ((_traceManual || _traceDumpFrame == _presentCount + 1) && _traceDir != null)
            {
                _traceReplaced.Add(old); // keep it for the target dump (taken when present #TraceDrawsFrame is reached)
            }
            else
            {
                DestroyLater(old);
            }
        }

        _renderTargets[key] = rt;
        _targetGen++;
        _rtRangesValid = false;
        _fNewTargets++;
        if (DebugMode.Enabled)
        {
            DbgRenderTarget(rt, format, replaced);
        }

        return rt;
    }

    /// <summary>Destroys a render target and what was derived from it once the GPU is done with them.</summary>
    private void DestroyLater(RenderTarget rt) => ReleaseRenderTarget(rt, now: false);

    /// <param name="w">image size (guest size times <paramref name="scale"/>)</param>
    private DepthTarget GetDepthTarget(DepthSurfaceInfo? depthSurfaceInfo, uint w, uint h, SampleCountFlags samples = SampleCountFlags.Count1Bit, float scale = 1f)
    {
        uint addr = depthSurfaceInfo?.DepthData ?? 0;
        uint keyAddr = addr != 0 ? addr : depthSurfaceInfo?.StencilData ?? 0;
        // a scene without depth/stencil surfaces keeps them in tile memory: interleaved processes' scenes of one size
        // must not share that image (VulkanRenderer.SceneContexts.cs)
        if (keyAddr == 0 && GpuQueue.InterleaveScenes)
        {
            keyAddr = (uint)_scenePid;
        }

        (uint keyAddr, uint w, uint h, SampleCountFlags samples) key = (keyAddr, w, h, samples);
        if (_depthTargets.TryGetValue(key, out DepthTarget? dt))
        {
            dt.LastTouchedFrame = FrameCount;
            return dt;
        }
        // multisampled depth is sampled when a forced-stored 4X depth surface is read as a texture (UnpackedDepthTexture)
        ImageUsageFlags usage = ImageUsageFlags.DepthStencilAttachmentBit | ImageUsageFlags.TransferDstBit | ImageUsageFlags.TransferSrcBit
            | (samples != SampleCountFlags.Count1Bit || DepthFeedback ? ImageUsageFlags.SampledBit : 0);
        (Image img, ImageView view, ImageMemoryPool.Allocation mem) = CreateImage(MemCat.Depth, w, h, _core.DepthFormat, usage,
            ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit, samples: samples);
        dt = new DepthTarget
        {
            Samples = samples,
            Address = addr,
            Width = w,
            Height = h,
            StrideBytes = (depthSurfaceInfo?.StrideInSamples ?? w) * 4,
            StencilAddress = depthSurfaceInfo?.StencilData ?? 0,
            StencilStrideBytes = depthSurfaceInfo?.StrideInSamples ?? w,
            Image = img,
            View = view,
            Mem = mem,
            LastTouchedFrame = FrameCount,
            Sampleable = (usage & ImageUsageFlags.SampledBit) != 0,
            Scale = scale,
        };
        BeginFrameIfNeeded();
        Barrier(img, ImageLayout.Undefined, ImageLayout.DepthStencilAttachmentOptimal, ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit,
            0, AccessFlags.DepthStencilAttachmentWriteBit | AccessFlags.DepthStencilAttachmentReadBit);
        if (s_poison)
        {
            PoisonDepth(Cmd, img); // VITASHARP_GPU_POISON: what a new image holds is undefined (VulkanRenderer.Tiler.cs)
        }

        _depthTargets[key] = dt;
        _targetGen++;
        return dt;
    }

    /// <summary>
    /// Whether a new colour surface takes the pixels of the surface it replaces at the same address: same pixel layout
    /// (row stride, format, internal scale) and that one was rendered. On the Vita both are views of the same memory,
    /// which holds what the older scene stored; here that content may exist only on the GPU (its writeback reaches guest
    /// memory when the frame retires), so a copy of guest memory alone is stale.
    /// </summary>
    public static bool SeedsFromReplaced(uint newStride, uint newColorFormat, float newScale, uint oldStride, uint oldColorFormat, float oldScale, bool oldRendered) =>
        oldRendered && newStride == oldStride && newColorFormat == oldColorFormat && newScale == oldScale;

    /// <summary>
    /// A surface created over the memory of one it replaces (same address, another size) starts with that one's
    /// rendered pixels where they overlap (<see cref="SeedsFromReplaced"/>), unless the CPU wrote that memory after
    /// the older surface was rendered. Metal Gear Solid 3 HD composites its 360x224 scene into a surface at 0x60E0CA00
    /// and then renders the 1024x512 bloom atlas at the same address, sampling the 360x224 result from it: the atlas
    /// started from guest memory, a frame or more old, and the final composite showed old frames' effects over the new
    /// one (the plane's monitor screen ghosting over the crew, effects lagging the picture).
    /// </summary>
    private void SeedFromReplaced(RenderTarget rt, RenderTarget old)
    {
        // the same surface, from now on at native size (KeepTargetNative): its pixels come from the native copy
        bool fromNativeCopy = old.Scale != 1f && rt.Scale == 1f && KeptNative(rt.Address, rt.Width, rt.Height, rt.ColorFormat);
        if (!SeedsFromReplaced(rt.Stride, rt.ColorFormat, rt.Scale, old.Stride, old.ColorFormat, fromNativeCopy ? rt.Scale : old.Scale, old.LastScene != 0) || rt.Format != old.Format)
        {
            return;
        }

        uint width = Math.Min(rt.Width, old.Width);
        uint height = Math.Min(rt.Height, old.Height);
        if (width == 0 || height == 0 || OverwrittenSinceRendered(old, old.Address, (ulong)old.Stride * (uint)Formats.ColorBytesPerPixel(old.ColorFormat) * height))
        {
            return;
        }

        // the CPU rewrote the memory after the older surface's writeback (OverwrittenSinceRendered cannot tell them apart):
        // the new surface keeps what it loaded from memory (VulkanRenderer.CpuWrittenSurface.cs)
        if (CpuWriteReplacesPixels(old, countKept: false))
        {
            rt.CpuReloads++;
            return;
        }

        EndRendering();
        old.Dirty = true; // its colour writes must be visible to the copy
        SyncRenderTargetForRead(old);
        Image source = fromNativeCopy ? NativeImageOf(old) : old.Image;
        uint sourceWidth = fromNativeCopy ? old.Width : old.ImgW;
        uint sourceHeight = fromNativeCopy ? old.Height : old.ImgH;
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
        ImageCopy copy = new()
        {
            SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            Extent = new Extent3D(Math.Min(rt.ImgW, sourceWidth), Math.Min(rt.ImgH, sourceHeight), 1),
        };
        DevStampOp();
        CostCopy(copy.Extent, rt.Format);
        _vk.CmdCopyImage(Cmd, source, ImageLayout.General, rt.Image, ImageLayout.General, 1, in copy);
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
        rt.Version++;
        rt.InMemoryVersion = -1; // holds rendered pixels guest memory may not
    }

    /// <summary>How a colour surface's image starts from guest memory (<see cref="UploadSurfaceFromGuest"/>).</summary>
    internal enum SurfaceLoad : byte
    {
        /// <summary>Not loaded: the image starts cleared (no known layout conversion).</summary>
        Cleared,
        /// <summary>The guest bytes copied as they are (the host format is the memory layout).</summary>
        Raw,
        /// <summary>U8U8U8U8 RGBA/BGRA: guest bytes reordered to logical R,G,B,A (<see cref="Formats.LogicalOrderSwizzle"/>).</summary>
        LogicalOrder,
        /// <summary>U4U4U4U4 in an RGBA8 image (a GPU that cannot render its field order).</summary>
        FourBitWidened,
        /// <summary>A <see cref="Formats.IsReorderedFiveBitSurface"/> surface in an RGBA8 image.</summary>
        FiveBitWidened,
        /// <summary>A <see cref="Formats.IsReorderedFiveBitSurface"/> surface in an R5G6B5 or A1R5G5B5 image.</summary>
        FiveBitReordered,
        /// <summary>U2F10F10F10 in an RGBA16F image.</summary>
        TenBitFloat,
    }

    /// <summary>
    /// The load of a colour surface of guest format <paramref name="colorFormat"/> rendered in <paramref name="hostFormat"/>.
    /// 32-bit surfaces, and the others whose host format holds the guest bytes as they are (F16x4, 16-bit formats: the
    /// same raw layout the writeback copies out): a surface the CPU filled starts with that content, as the tiles load it
    /// on the Vita. Before, only 32-bit surfaces were loaded and the rest started black.
    /// </summary>
    internal static SurfaceLoad SurfaceLoadOf(uint colorFormat, Format hostFormat)
    {
        int bpp = Formats.ColorBytesPerPixel(colorFormat);
        int hostBpp = HostBytesPerPixel(hostFormat);
        if (hostFormat == Format.R8G8B8A8Unorm && Formats.LogicalOrderSwizzle(colorFormat) != 0)
        {
            return SurfaceLoad.LogicalOrder;
        }

        // U4U4U4U4 on a GPU that cannot render the surface's field order: the image is RGBA8 (as the writeback converts)
        if (hostFormat == Format.R8G8B8A8Unorm && Formats.IsFourBitSurface(colorFormat))
        {
            return SurfaceLoad.FourBitWidened;
        }

        if (hostFormat == Format.R8G8B8A8Unorm && Formats.IsReorderedFiveBitSurface(colorFormat))
        {
            return SurfaceLoad.FiveBitWidened;
        }

        if (Formats.HoldsFiveBitReordered(colorFormat, hostFormat))
        {
            return SurfaceLoad.FiveBitReordered;
        }

        // U2F10F10F10 is rendered in an RGBA16F image, twice the bytes: copied as they are, the copy read past the upload
        // (past the end of its buffer when the bytes were the last ones there, which lost the device)
        if (WritebackConversion(colorFormat, hostFormat, hostBpp, bpp) == WritebackConvert.Half4ToU2F10F10F10)
        {
            return SurfaceLoad.TenBitFloat;
        }

        bool sameSize = bpp == 4 && hostBpp == 4;
        bool raw = bpp != 4 && bpp > 0 && hostBpp == bpp && WritebackConversion(colorFormat, hostFormat, bpp, bpp) == WritebackConvert.None;
        return sameSize || raw ? SurfaceLoad.Raw : SurfaceLoad.Cleared;
    }

    /// <summary>
    /// The F8 targets.txt words of a colour surface's memory path: how it loads from guest memory and how it is stored
    /// back ("none" = not written back), e.g. <c>load Raw store None</c>. A swizzle bug shows as a store that is not
    /// the inverse of the load (U8U8U8U8_ARGB loaded raw and stored with a B/R swap until fix/argbswap).
    /// </summary>
    internal static string SurfaceMemoryPath(uint colorFormat, Format hostFormat)
    {
        WritebackConvert? store = WritebackConversion(colorFormat, hostFormat, HostBytesPerPixel(hostFormat), Formats.ColorBytesPerPixel(colorFormat));
        return $"load {SurfaceLoadOf(colorFormat, hostFormat)} store {(store is { } conversion ? conversion.ToString() : "none")}";
    }

    private void UploadSurfaceFromGuest(RenderTarget rt)
    {
        rt.Version++;
        // the content now is what guest memory holds (or a clear the same path would repeat): recreatable
        rt.InMemoryVersion = rt.Version;
        rt.MemVersion = rt.Version;
        BeginFrameIfNeeded();
        rt.LastTouchedFrame = FrameCount;
        EndRendering();
        int bpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
        Barrier(rt.Image, ImageLayout.Undefined, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit, 0, AccessFlags.TransferWriteBit);
        SurfaceLoad load = SurfaceLoadOf(rt.ColorFormat, rt.Format);
        if (load != SurfaceLoad.Cleared && rt.Address != 0)
        {
            uint rowBytes = rt.Stride * (uint)bpp;
            ReadOnlySpan<byte> mem = GuestMemory.ReadSpan(rt.Address, (int)(rowBytes * rt.Height));
            uint logical = Formats.LogicalOrderSwizzle(rt.ColorFormat);
            byte[]? reordered = null;
            if (load == SurfaceLoad.LogicalOrder)
            {
                // RGBA/BGRA surfaces hold logical components (Formats.LogicalOrderSwizzle): guest bytes are reordered
                reordered = System.Buffers.ArrayPool<byte>.Shared.Rent(mem.Length);
                MemoryToLogicalOrder(mem, reordered.AsSpan(0, mem.Length), logical == 2);
                mem = reordered.AsSpan(0, mem.Length);
            }
            else if (load == SurfaceLoad.FourBitWidened)
            {
                reordered = System.Buffers.ArrayPool<byte>.Shared.Rent(mem.Length * 2);
                Span<byte> rgba8 = reordered.AsSpan(0, mem.Length * 2);
                U4ToRgba8(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(mem), rgba8, (rt.ColorFormat >> 20) & 3);
                mem = rgba8;
            }
            else if (load == SurfaceLoad.FiveBitWidened)
            {
                reordered = System.Buffers.ArrayPool<byte>.Shared.Rent(mem.Length * 2);
                Span<byte> rgba8 = reordered.AsSpan(0, mem.Length * 2);
                FiveBitToRgba8(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(mem), rgba8, Formats.FiveBitFieldsOf(rt.ColorFormat));
                mem = rgba8;
            }
            else if (load == SurfaceLoad.FiveBitReordered)
            {
                reordered = System.Buffers.ArrayPool<byte>.Shared.Rent(mem.Length);
                Span<byte> hostOrder = reordered.AsSpan(0, mem.Length);
                ReorderFiveBit(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(mem), System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(hostOrder),
                    Formats.FiveBitFieldsOf(rt.ColorFormat), Formats.HostFiveBitFields(rt.ColorFormat));
                mem = hostOrder;
            }
            else if (load == SurfaceLoad.TenBitFloat)
            {
                reordered = System.Buffers.ArrayPool<byte>.Shared.Rent(mem.Length * 2);
                Span<byte> half4 = reordered.AsSpan(0, mem.Length * 2);
                TextureDecoder.U2F10F10F10ToHalf4(mem, half4, (uint)mem.Length / 4);
                mem = half4;
            }
            (Buffer buf, ulong off) = UploadSpan(mem, 16);
            if (reordered != null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(reordered);
            }

            var region = new BufferImageCopy
            {
                BufferOffset = off,
                BufferRowLength = rt.Stride,
                BufferImageHeight = rt.Height,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageExtent = new Extent3D(rt.Width, rt.Height, 1),
            };
            DevStampOp();
            // a scaled target: uploaded at guest size, then blitted down (VulkanRenderer.ResScale.cs)
            CostCopy(region.ImageExtent, rt.Format);
            _vk.CmdCopyBufferToImage(Cmd, buf, UploadImageOf(rt), ImageLayout.General, 1, in region);
            NativeToScaled(rt);
        }
        else
        {
            // VITASHARP_GPU_POISON=1: a new surface the guest never wrote starts magenta (shows reads of undefined content)
            ClearColorValue clear = s_poison ? new ClearColorValue(1, 0, 1, 1) : new ClearColorValue(0, 0, 0, 1);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            DevStampOp();
            _vk.CmdClearColorImage(Cmd, rt.Image, ImageLayout.General, in clear, 1, in range);
        }
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit,
            AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderReadBit);
    }

    private void Barrier(Image image, ImageLayout from, ImageLayout imageLayout, ImageAspectFlags aspect, PipelineStageFlags srcStage, PipelineStageFlags dstStage,
        AccessFlags srcAccess, AccessFlags dstAccess, uint mips = Vk.RemainingMipLevels, uint layers = Vk.RemainingArrayLayers)
    {
        var b = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            OldLayout = from,
            NewLayout = imageLayout,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange(aspect, 0, mips, 0, layers),
        };
        _vk.CmdPipelineBarrier(Cmd, srcStage, dstStage, 0, 0, null, 0, null, 1, in b);
    }

    // =================================================================== scenes

    private bool _inScene, _rendering, _depthNeedsClear;
    /// <summary>What the scene's depth/stencil starts with when <see cref="_depthNeedsClear"/> clears it in its first
    /// rendering: the surface's background, or depth 0 / stencil 0 for a force-loaded surface nothing rendered before
    /// (<see cref="SeedLoadedDepth"/>).</summary>
    private ClearDepthStencilValue _depthClearValue;
    /// <summary>The scene's depth seed is its first rendering's clear (<see cref="SeedLoadedDepth"/>); a scene that ends
    /// without a rendering clears the image then.</summary>
    private bool _depthSeedPending;
    private long _sceneSerial;
    private BeginSceneCommand? _scene;
    /// <summary>The colour space converters' profiles of the open scene (sceGxmBeginScene latches them): the matrices
    /// its YUV textures are converted with.</summary>
    private GxmYuvProfiles SceneYuvProfiles => _scene?.YuvProfiles ?? GxmYuvProfiles.Default;
    private RenderTarget? _renderTarget;
    private Format _rtAttachFormat;   // format the scene renders with (the sRGB view when the surface has gamma)
    private bool _rtGamma;
    private DepthTarget? _depth;
    private uint _sceneW, _sceneH;

    private void BeginScene(BeginSceneCommand beginSceneCommand)
    {
        ProfStart();
        PollRetire(); // publish finished frames' results without waiting (cheap fence status checks)
        ProfMark(ProfPhase.BsPoll);
        BeginFrameIfNeeded();
        ProfMark(ProfPhase.BsFrame);
        EndRendering();
        EndTileWord1();
        SeparateSceneStamps(); // VulkanRenderer.SceneBreaks.cs
        _halfTileStores = 0;
        ProfMark(ProfPhase.BsEnd);
#if VITASHARP_DEVELOPER
        DevSceneBegin(beginSceneCommand);
#endif
        _scene = beginSceneCommand;
        _inScene = true;
        _renderTarget = beginSceneCommand.Color != null ? GetRenderTarget(beginSceneCommand.Color) : null;
        if (_renderTarget != null)
        {
            ReloadIfCpuWritten(_renderTarget); // the tiles load what memory holds (VulkanRenderer.CpuWrittenSurface.cs)
        }

        _renderTarget?.LastPid = beginSceneCommand.Pid;
        _colorlessSceneScale = _renderTarget == null ? ColorlessSceneScale(beginSceneCommand.Depth, beginSceneCommand.Width, beginSceneCommand.Height) : 1f;
        ProfMark(ProfPhase.BsTarget);
        if (TracingScenes || s_traceVis)
        {
            TraceLine($"[scene] begin present={_presentCount} rt=0x{_renderTarget?.Address ?? 0:X8} {beginSceneCommand.Width}x{beginSceneCommand.Height} msaa={beginSceneCommand.Multisample} downscale={beginSceneCommand.Color?.Downscale} ds=0x{beginSceneCommand.Depth?.DepthData ?? 0:X8} loadDs=0x{beginSceneCommand.Depth?.LoadDepthData ?? 0:X8} load={beginSceneCommand.Depth?.ForceLoad} store={beginSceneCommand.Depth?.ForceStore} bgDepth={beginSceneCommand.Depth?.BackgroundDepth} scale={RtScale.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} (next draw id={NextDrawId}){SurfaceRegisterText(beginSceneCommand.Color)}");
        }
        // MSAA: real multisampling (VulkanRenderer.MsaaNative.cs), else 2x supersampling (VulkanRenderer.Msaa.cs);
        // MSAA without downscale renders at 2x into the sample-sized surface
        ChooseMsaaPath(beginSceneCommand);
        _fScenes++;
        _statScenes++;
        if (DebugMode.Enabled)
        {
            DbgScene(beginSceneCommand);
        }

        if (_drawRing != null)
        {
            DrawRingScene(beginSceneCommand);
        }

        if (_renderTarget != null)
        {
            CaptureSceneStart(_renderTarget);
        }

        if (_supersampled)
        {
            LoadSupersample(_renderTarget!);
        }
        // surface gamma: shader output is linear and gets sRGB-encoded on write
        Format srgb = _renderTarget != null ? Formats.Srgb(_renderTarget.Format) : Format.Undefined;
        _rtGamma = _renderTarget != null && beginSceneCommand.Color!.GammaMode != 0 && srgb != _renderTarget.Format && _core.SupportsColorAttachment(srgb);
        _rtAttachFormat = _renderTarget == null ? Format.Undefined : _rtGamma ? srgb : _renderTarget.Format;
        if (_rtGamma && !_renderTarget!.CanView(srgb))
        {
            _rtGamma = false;
            _rtAttachFormat = _renderTarget.Format;
            Log.WarnOnce("rt-immutable-srgb", "[afbc] immutable render target: sRGB scene rendered without gamma (measurement only)");
        }
        if (_rtGamma && _renderTarget!.SrgbView.Handle == 0)
        {
            _renderTarget.SrgbView = CreateView(_renderTarget.Image, srgb, ImageAspectFlags.ColorBit, 1, 1, false, default, RtViewUsage(_renderTarget, srgb));
        }

        if (beginSceneCommand.Color is { } cs)
        {
            Log.DebugOnce($"scene{cs.Data:X}{cs.Width}{cs.ColorFormat:X}", $"[gpu] scene target 0x{cs.Data:X8} {cs.Width}x{cs.Height} stride {cs.StrideInPixels} fmt 0x{cs.ColorFormat:X8} type 0x{cs.SurfaceType:X} gamma {cs.GammaMode}");
        }

        if (beginSceneCommand.Depth is { } ds)
        {
            Log.DebugOnce($"scened{ds.DepthData:X}", $"[gpu] scene depth 0x{ds.DepthData:X8} stencil 0x{ds.StencilData:X8} stride {ds.StrideInSamples} fmt 0x{ds.Format:X8} type 0x{ds.Type:X8} ({beginSceneCommand.Width}x{beginSceneCommand.Height})");
        }
        else
        {
            Log.WarnOnce("scene-nocolor", "[gpu] scene without colour surface");
        }
        // the scene's size in render-target pixels; the render area is SceneScale times that
        uint surfW = _renderTarget?.Width ?? beginSceneCommand.Width, surfH = _renderTarget?.Height ?? beginSceneCommand.Height;
        if (_msaaNoDownscale)
        {
            surfW = Math.Max(surfW / 2, 1);
            surfH = Math.Max(surfH / 2, 1);
        }
        _sceneW = Math.Min(beginSceneCommand.Width, surfW);
        _sceneH = Math.Min(beginSceneCommand.Height, surfH);
        if (_resScale < 1f && _renderTarget != null)
        {
            CountNativeScene(_renderTarget); // VulkanRenderer.ResScale.cs
        }

        // a scaled colour target has a depth image of the same scale (VulkanRenderer.ResScale.cs)
        float rs = RtScale;
        _depth = _msaaNoDownscale
            ? GetDepthTarget(beginSceneCommand.Depth, ScaleDim(Math.Max(beginSceneCommand.Width * 2, _renderTarget!.Width), rs), ScaleDim(Math.Max(beginSceneCommand.Height * 2, _renderTarget.Height), rs), scale: rs)
            : GetDepthTarget(beginSceneCommand.Depth, ScaleDim(Math.Max(beginSceneCommand.Width, _renderTarget?.Width ?? 0), rs) * SsScale, ScaleDim(Math.Max(beginSceneCommand.Height, _renderTarget?.Height ?? 0), rs) * SsScale, SceneSamples, rs);
        _depth.LastPid = beginSceneCommand.Pid;
        ProfMark(ProfPhase.BsDepth);
        _sceneSerial = ++_sceneSerialNext;
        _sceneRegions.Clear();
        _sceneFloatCells.Clear();
        if (_renderTarget != null)
        {
            _renderTarget.LastScene = _sceneSerial;
            _renderTarget.Freed = false;
            _renderTarget.LastScenePresent = _presentCount;
            // writes found by the sweeps after the next one: the sweep window this scene falls into may still hold
            // stores made before it (a CPU fill of the surface before rendering into it)
            _renderTarget.MemStamp = DirtyPages.Epoch + 2;
        }
        // Msaa2xAs4x (no 2-sample framebuffers): a 2X scene's 4-sample depth does not have the 4X sample layout
        if (_multisampled && beginSceneCommand.Multisample == 1 && _msSamples == SampleCountFlags.Count4Bit)
        {
            _depth.TwoXAsFour = true;
        }

        (float texelsPerSampleX, float texelsPerSampleY) = DepthTexelsPerSample(beginSceneCommand.Multisample, _multisampled, _supersampled, _msaaNoDownscale);
        DepthSurfaceInfo? sceneDepth = beginSceneCommand.Depth;
        _depthClearValue = new ClearDepthStencilValue(Math.Clamp(sceneDepth?.BackgroundDepth ?? 1f, 0f, 1f), sceneDepth?.BackgroundStencil ?? 0);
        bool seedClearedInPass = false;
        uint rowsInSamples = beginSceneCommand.Multisample != 0 ? beginSceneCommand.Height * 2 : beginSceneCommand.Height;
        if (sceneDepth != null)
        {
            NoteDepthSurface(sceneDepth, rowsInSamples);
            if (sceneDepth.StencilData != 0)
            {
                NoteStencilPlane(sceneDepth, rowsInSamples);
            }

            // the F8 log's depth/stencil surface kinds (one line each): whether a scene starts from the background or
            // from memory is what a lost-stencil or lost-depth report turns on
            Log.InfoOnce($"scenedepth{sceneDepth.Format:X}-{sceneDepth.ForceLoad}-{sceneDepth.ForceStore}", $"[gpu] depth/stencil surface format 0x{sceneDepth.Format:X8} (depth 0x{sceneDepth.DepthData:X8}, stencil 0x{sceneDepth.StencilData:X8}): force load {sceneDepth.ForceLoad} (off: each scene starts from background depth {sceneDepth.BackgroundDepth} and stencil {sceneDepth.BackgroundStencil}), force store {sceneDepth.ForceStore}");
        }
        // memory a transfer wrote after the last store is what the load reads (VulkanRenderer.DepthMemory.cs)
        bool loadedFromMemory = sceneDepth is { ForceLoad: true } fromMemory && DepthMemoryNewer(fromMemory.LoadDepthData)
            && LoadDepthFromGuestMemory(_depth, fromMemory, beginSceneCommand.Multisample == 2 ? beginSceneCommand.Width * 2 : beginSceneCommand.Width, rowsInSamples);
        if (sceneDepth is { ForceStore: true } stored)
        {
            // the scene's store overwrites what the transfer left there
            _depthMemoryWritten.Remove(stored.DepthData);
        }

        if (!loadedFromMemory && sceneDepth is { ForceLoad: true } loaded && (s_seedDepth || loaded.LoadsFromOtherSurface))
        {
            seedClearedInPass = SeedLoadedDepth(_depth, loaded.LoadDepthData, loaded.LoadStencilData, texelsPerSampleX, texelsPerSampleY);
        }

        StencilSource stencilSource = StencilSource.Image;
        if (sceneDepth == null)
        {
            stencilSource = StencilSource.None;
        }
        else if (!sceneDepth.ForceLoad)
        {
            stencilSource = StencilSource.Background;
        }
        else if (loadedFromMemory)
        {
            stencilSource = StencilSource.Transfer;
        }
        else if (seedClearedInPass)
        {
            stencilSource = StencilSource.Zero;
        }

        // stencil a program stored into the surface's memory is what the load reads (VulkanRenderer.StencilMemory.cs)
        if (_stencilPlanesNewer > 0 && sceneDepth != null)
        {
            stencilSource = TakeStencilStores(beginSceneCommand, sceneDepth, _depth, texelsPerSampleX, texelsPerSampleY, ref seedClearedInPass, stencilSource);
        }

        NoteStencilSource(sceneDepth, stencilSource);
        _depth.TexelsPerSampleX = texelsPerSampleX;
        _depth.TexelsPerSampleY = texelsPerSampleY;
        _depth.LastScene = _sceneSerial;
        _depth.DepthFreed = false;
        _depth.StencilFreed = false;
        if (_renderTarget != null)
        {
            _depth.LastColorScene = _sceneSerial;
        }

        _depth.LastUsedFrame = _depth.LastTouchedFrame = FrameCount;
        if (beginSceneCommand.Depth is { ForceStore: true })
        {
            _depth.ForceStored = true;
        }

        _depthNeedsClear = sceneDepth == null || !sceneDepth.ForceLoad || seedClearedInPass;
        _depthSeedPending = seedClearedInPass;
        if (seedClearedInPass)
        {
            // what the load reads: zeroed memory (see SeedLoadedDepth), cleared by the scene's first rendering
            _depthClearValue = new ClearDepthStencilValue(0f, 0);
        }
    }

    /// <summary>
    /// A scene that loads its depth/stencil surface (SCE_GXM_DEPTH_STENCIL_FORCE_LOAD) into a depth image created just
    /// now, because no earlier scene used this surface at this size: the image starts with the content the earlier
    /// scenes left on the surface. Same-size scenes share one image and see it already; a different size (Injustice
    /// renders its 3D at 720x408 and loads the same depth/stencil surface for the 960x544 HUD scene) got a new image
    /// whose content Vulkan leaves undefined. The driver handed over recycled memory with stray stencil bits, and the
    /// HUD's stencil masks (EQUAL 0 over all 8 bits after clearing only the low 7) failed: the health bars, names and
    /// timer were never drawn in a live session, though a GPU dump replayed them (fresh, zeroed memory). The overlap
    /// with the surface's most recent image of the same layout (samples, scale, stride) is copied; the rest reads as zeroed memory
    /// (depth 0, stencil 0). VITASHARP_DEPTH_SEED=0 leaves it undefined (A/B).
    /// An image of an earlier scene loads the same way when another image of the surface (same layout) rendered after
    /// it: the surface's memory holds what that one stored, not what this image kept. Only the overlap is copied, the
    /// rest keeps this image's content. In a live session the 960x544 image of Injustice's depth/stencil surface
    /// already existed from the menus, so the HUD scene of every fight loaded the menus' stale stencil instead of the
    /// 720x408 scene's, and the bars were missing until a change of the internal resolution recreated the images.
    /// A multisampled image whose surface was last rendered by a one-sample scene gets that scene's texels packed into
    /// its samples (<see cref="PackDepthSamples"/>): an image copy cannot change the sample count. A one-sample image
    /// whose texels map to the surface's samples another way than the newest image's (<see cref="DepthTexelsPerSample"/>:
    /// a 4X scene emulated with one sample or supersampled, or a forced-stored multisampled scene) is resampled from it
    /// (<see cref="ResampleDepth"/>).
    /// A scene begun with sceGxmBeginSceneEx loads from another surface than the one it stores to: its image (of the
    /// store surface) starts with the load surface's newest content, never its own, also with VITASHARP_DEPTH_SEED=0.
    /// </summary>
    private static readonly bool s_seedDepth = Environment.GetEnvironmentVariable(Core.Util.EnvVars.DepthSeed) != "0";

    /// <summary>VITASHARP_DEPTH_SEED_CLEAR=transfer: a seed that only zeroes the image clears it with a transfer before
    /// the scene and the scene loads it (the earlier behaviour, A/B); default: the scene's first rendering clears it.</summary>
    private static readonly bool s_seedClearInPass = SeedClearInPassSwitch(Environment.GetEnvironmentVariable(Core.Util.EnvVars.DepthSeedClear));

    /// <summary>Depth seeds (<see cref="SeedLoadedDepth"/>) by what they did: cleared in the scene's render pass, cleared by
    /// a transfer, copied from an image of the same layout, packed from a one-sample image, resampled (PERF gpu line).</summary>
    private long _statSeedInPass, _statSeedTransferClears, _statSeedCopied, _statSeedPacked, _statSeedResampled;

    /// <summary>VITASHARP_DEPTH_SEED_CLEAR: "transfer" clears zero-only seeds with a transfer, anything else in the pass.</summary>
    internal static bool SeedClearInPassSwitch(string? value) =>
        !string.Equals(value?.Trim(), "transfer", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether a depth seed is the scene's first rendering clearing to depth 0 / stencil 0 instead of a transfer clear
    /// before a load: the image is new to the load surface (<paramref name="fresh"/>), nothing is copied, packed or
    /// resampled into it, and the render area covers the whole image (a clear in the render pass leaves the rest of
    /// the image as it was, a transfer clears all of it).
    /// </summary>
    internal static bool SeedClearsInPass(bool fresh, bool hasSource, Extent2D renderArea, uint imageWidth, uint imageHeight, bool enabled) =>
        enabled && fresh && !hasSource && renderArea.Width >= imageWidth && renderArea.Height >= imageHeight;

    /// <summary>Clears a depth/stencil image to depth 0 / stencil 0 with a transfer, outside any rendering.</summary>
    private void ClearDepthToZero(DepthTarget dt)
    {
        BeginFrameIfNeeded();
        EndRendering();
        const ImageAspectFlags DepthStencilAspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
        PipelineStageFlags tests = PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit;
        AccessFlags attRw = AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;
        Barrier(dt.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferDstOptimal, DepthStencilAspect, tests, PipelineStageFlags.TransferBit, attRw, AccessFlags.TransferWriteBit);
        var clear = new ClearDepthStencilValue(0f, 0);
        var range = new ImageSubresourceRange(DepthStencilAspect, 0, 1, 0, 1);
        _vk.CmdClearDepthStencilImage(Cmd, dt.Image, ImageLayout.TransferDstOptimal, in clear, 1, in range);
        Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
            AccessFlags.TransferWriteBit, attRw);
        _statSeedTransferClears++;
        dt.Version++;
    }

    /// <summary>"depth seeds: ..." for the PERF gpu line.</summary>
    private string DepthSeedReport() =>
        $"depth seeds {_statSeedInPass} cleared in the pass, {_statSeedTransferClears} cleared by a transfer, {_statSeedCopied} copied, {_statSeedPacked} packed, {_statSeedResampled} resampled; {DepthMemoryReport()}; {StencilStoreReport()}; {FreedMemoryReport()}";

    /// <summary>
    /// Image texels per sample of the guest's depth surface for a one-sample depth image of a scene. The depth surface
    /// of an MSAA scene is sample-sized (2x2 samples per pixel for 4X, 1x2 for 2X), so the image of a one-sample scene,
    /// of an MSAA scene without downscale (rendered at 2x into the samples) and of a supersampled 4X scene has one
    /// texel per sample; a supersampled 2X scene (2x2 texels per pixel) has two per sample horizontally; an MSAA scene
    /// emulated with one sample (MSAA off, or no supersampling for its format) has one texel per pixel, half a texel
    /// per sample. Real multisampled images hold the samples themselves (<see cref="DepthPackable"/>).
    /// </summary>
    public static (float X, float Y) DepthTexelsPerSample(uint gxmMultisample, bool multisampled, bool supersampled, bool noDownscale)
    {
        if (gxmMultisample == 0 || multisampled || noDownscale)
        {
            return (1f, 1f);
        }

        bool fourX = gxmMultisample != 1;
        if (supersampled)
        {
            return fourX ? (1f, 1f) : (2f, 1f);
        }

        return fourX ? (0.5f, 0.5f) : (1f, 0.5f);
    }

    /// <summary>
    /// Whether a one-sample depth image whose texels map to the surface as (<paramref name="dstTexelsX"/>,
    /// <paramref name="dstTexelsY"/>) per sample (<see cref="DepthTexelsPerSample"/>) takes the newer content of another
    /// image of the same surface by resampling: a one-sample image of another mapping, or a multisampled image that
    /// stored its samples (SCE_GXM_DEPTH_STENCIL_FORCE_STORE; its samples unpacked are one texel per sample).
    /// </summary>
    public static bool DepthResamplable(float dstTexelsX, float dstTexelsY, SampleCountFlags src, bool srcForceStored, float srcTexelsX, float srcTexelsY) =>
        src == SampleCountFlags.Count1Bit ? srcTexelsX != dstTexelsX || srcTexelsY != dstTexelsY : srcForceStored;

    private bool SeedLoadedDepth(DepthTarget dt, uint loadAddress, uint loadStencilAddress, float texelsPerSampleX, float texelsPerSampleY)
    {
        DepthTarget? src = null;
        DepthTarget? single = null;
        DepthTarget? resample = null;
        bool multisampled = dt.Samples != SampleCountFlags.Count1Bit;
        // loading another surface (sceGxmBeginSceneEx): what this image holds is the store surface's, not what is loaded
        bool otherSurface = loadAddress != dt.Address || loadStencilAddress != dt.StencilAddress;
        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            if (depthTarget == dt || depthTarget.LastScene == 0 || depthTarget.Address != loadAddress || depthTarget.StencilAddress != loadStencilAddress
                || depthTarget.Scale != dt.Scale || depthTarget.StrideBytes != dt.StrideBytes)
            {
                continue;
            }

            bool sameLayout = depthTarget.Samples == dt.Samples
                && (multisampled || (depthTarget.TexelsPerSampleX == texelsPerSampleX && depthTarget.TexelsPerSampleY == texelsPerSampleY));
            if (sameLayout)
            {
                if (src == null || depthTarget.LastScene > src.LastScene)
                {
                    src = depthTarget;
                }
            }
            else if (multisampled)
            {
                bool packable = DepthPackable(dt.Samples, false, depthTarget.Samples, false)
                    && depthTarget.TexelsPerSampleX == 1f && depthTarget.TexelsPerSampleY == 1f;
                if (packable && (single == null || depthTarget.LastScene > single.LastScene))
                {
                    single = depthTarget;
                }
            }
            else if (DepthResamplable(texelsPerSampleX, texelsPerSampleY, depthTarget.Samples, depthTarget.ForceStored, depthTarget.TexelsPerSampleX, depthTarget.TexelsPerSampleY)
                && (resample == null || depthTarget.LastScene > resample.LastScene))
            {
                resample = depthTarget;
            }
        }

        bool fresh = dt.LastScene == 0 || otherSurface;
        long newestOwn = otherSurface ? src?.LastScene ?? 0 : Math.Max(src?.LastScene ?? 0, dt.LastScene);
        // a multisampled scene loading what a one-sample scene stored last: its samples are packed from that depth
        DepthTarget? pack = single != null && single.LastScene > newestOwn ? single : null;
        // a one-sample image of another sample mapping loading what another image stored last: resampled from it
        DepthTarget? convert = resample != null && resample.LastScene > newestOwn ? resample : null;
        if (!fresh && pack == null && convert == null && (src == null || src.LastScene < dt.LastScene))
        {
            return false; // this image holds the surface's newest content
        }

        if (SeedClearsInPass(fresh, src != null || pack != null || convert != null, SceneArea, dt.Width, dt.Height, s_seedClearInPass))
        {
            // nothing to copy, pack or resample: the image only has to read as zeroed memory, and the scene's first
            // rendering clears it in its render pass (on a tiler the clear stays on chip, where a transfer clear writes
            // the whole image to memory and the load reads it back: Killzone Mercenary's 4X depth, 8 MB each way, every
            // frame)
            _statSeedInPass++;
            return true;
        }

        BeginFrameIfNeeded();
        EndRendering();
        const ImageAspectFlags DepthStencilAspect = ImageAspectFlags.DepthBit | ImageAspectFlags.StencilBit;
        PipelineStageFlags tests = PipelineStageFlags.EarlyFragmentTestsBit | PipelineStageFlags.LateFragmentTestsBit;
        AccessFlags attRw = AccessFlags.DepthStencilAttachmentReadBit | AccessFlags.DepthStencilAttachmentWriteBit;
        Barrier(dt.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferDstOptimal, DepthStencilAspect, tests, PipelineStageFlags.TransferBit, attRw, AccessFlags.TransferWriteBit);
        // what a load reads where no earlier image covers it: zeroed memory (depth 0, stencil 0), as a surface the GPU never
        // stored holds on the hardware once allocated
        var clear = new ClearDepthStencilValue(0f, 0);
        var range = new ImageSubresourceRange(DepthStencilAspect, 0, 1, 0, 1);
        if (fresh)
        {
            _vk.CmdClearDepthStencilImage(Cmd, dt.Image, ImageLayout.TransferDstOptimal, in clear, 1, in range);
            _statSeedTransferClears++;
        }

        if (pack != null)
        {
            Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
                AccessFlags.TransferWriteBit, attRw);
            PackDepthSamples(dt, pack);
            dt.Version++;
            _statSeedPacked++;
            return false;
        }

        if (convert != null)
        {
            Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
                AccessFlags.TransferWriteBit, attRw);
            ResampleDepth(dt, texelsPerSampleX, texelsPerSampleY, convert);
            dt.Version++;
            _statSeedResampled++;
            return false;
        }

        if (src != null)
        {
            Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.TransferDstOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
                AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
            Barrier(src.Image, ImageLayout.DepthStencilAttachmentOptimal, ImageLayout.TransferSrcOptimal, DepthStencilAspect, tests, PipelineStageFlags.TransferBit,
                AccessFlags.DepthStencilAttachmentWriteBit, AccessFlags.TransferReadBit);
            var copy = new ImageCopy
            {
                SrcSubresource = new ImageSubresourceLayers(DepthStencilAspect, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(DepthStencilAspect, 0, 0, 1),
                Extent = new Extent3D(Math.Min(src.Width, dt.Width), Math.Min(src.Height, dt.Height), 1),
            };
            CostCopy(copy.Extent, Format.D24UnormS8Uint);
            _vk.CmdCopyImage(Cmd, src.Image, ImageLayout.TransferSrcOptimal, dt.Image, ImageLayout.TransferDstOptimal, 1, in copy);
            Barrier(src.Image, ImageLayout.TransferSrcOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
                AccessFlags.TransferReadBit, attRw);
            src.LastTouchedFrame = FrameCount;
            _statSeedCopied++;
        }
        Barrier(dt.Image, ImageLayout.TransferDstOptimal, ImageLayout.DepthStencilAttachmentOptimal, DepthStencilAspect, PipelineStageFlags.TransferBit, tests,
            AccessFlags.TransferWriteBit, attRw);
        dt.Version++;
        return false;
    }

    private void EndScene(EndSceneCommand endSceneCommand)
    {
        if (_stencilPlaneToStamp != null)
        {
            StampStencilPlane(); // a scene without draws: the next scene's first draw must not stamp its plane
        }

        if (_depthSeedPending && _depthNeedsClear && _depth != null)
        {
            // a seeded scene without renderings: its image still has to read as zeroed memory
            ClearDepthToZero(_depth);
            _depthNeedsClear = false;
        }

        _depthSeedPending = false;
        EndRendering(final: true);
        EndHalfTile();
        FlushChain(true); // renderings ended earlier and waiting to be merged: the scene ends with them
        EndTileWord1();
#if VITASHARP_DEVELOPER
        DevSceneEnd();
#endif
        if (DebugMode.Enabled && _renderTarget != null)
        {
            NanScanScene(_renderTarget);
        }

        bool writeback = _renderTarget != null && ScheduleWriteback(_renderTarget);
        _sceneRegions.Clear();
        ScheduleStoreWritebacks();
        // a scene whose pixels the CPU can read back signals its notifications only once they are in memory; the
        // same holds for every result of earlier work (visibility tests of this or a previous scene, writebacks):
        // games read occlusion results once the frame's last notification arrived
        if (endSceneCommand.Notifications.Length > 0 && ((writeback && !s_lazyWritebackSync && !s_relaxedGpuSync) || ResultsPending()))
        {
            AddressSpace? space = endSceneCommand.Space;
            foreach ((uint addr, uint value) in endSceneCommand.Notifications)
            {
                F.Signals.Add(() => GpuQueue.SignalNotification(space, addr, value));
            }

            endSceneCommand.NotificationsDeferred = true;
        }
        if (s_traceVis)
        {
            Log.Info($"[vis] endscene rt=0x{_renderTarget?.Address ?? 0:X8} present={_presentCount} drawsSoFar={_drawSerial} gpuframe={FrameCount} queries={F.Visibility?.Used ?? 0} notif={string.Join(",", endSceneCommand.Notifications.Select(n => $"{n.Address:X}={n.Value:X}"))} deferred={endSceneCommand.NotificationsDeferred}");
        }

        _inScene = false;
        _scene = null;
        _supersampled = false;
        _multisampled = false;
        _msaaNoDownscale = false;
        if (_submitAtNotification && endSceneCommand.NotificationsDeferred)
        {
            SubmitFrame(false, 0);
            _drawsSinceSubmit = 0;
        }
    }

    /// <summary>The current rendering writes through the surface's integer view (raw-bit fragment outputs).</summary>
    private bool _renderRaw;

    /// <summary>
    /// Integer format with the same texel layout as a colour surface's host format, used to write raw register bits
    /// (<see cref="GeneratedShader.RawColorBits"/>) exactly: through a float attachment the host GPU converts the
    /// values, canonicalising NaNs and flushing denormals, which corrupts packed data. Undefined when there is none
    /// for raw components of <paramref name="bits"/> bits.
    /// </summary>
    private static Format RawAttachmentFormat(Format f, int bits) => (f, bits) switch
    {
        (Format.R16G16B16A16Sfloat, 16) => Format.R16G16B16A16Uint,
        (Format.R16G16Sfloat, 16) => Format.R16G16Uint,
        (Format.R32G32Sfloat, 32) => Format.R32G32Uint,
        (Format.R32Sfloat, 32) => Format.R32Uint,
        (Format.R8G8B8A8Unorm, 8) => Format.R8G8B8A8Uint,
        _ => Format.Undefined,
    };

    /// <summary>Whether <paramref name="raw"/> is one of the integer views (<see cref="RawAttachmentFormat"/>) of a
    /// surface stored as <paramref name="surface"/>: a view of the same texel size, as a mutable-format image requires.</summary>
    internal static bool IsRawFormatOf(Format surface, Format raw) =>
        raw != Format.Undefined && (raw == RawAttachmentFormat(surface, 8) || raw == RawAttachmentFormat(surface, 16) || raw == RawAttachmentFormat(surface, 32));

    /// <summary>Raw renderings begun with the integer format of another surface (a view the surface's image cannot
    /// have: MoltenVK aborts on an R32_UINT view of an R32G32_SFLOAT image). Always 0; a test checks it.</summary>
    internal int ForeignRawFormatRenderings { get; private set; }

    /// <summary>Counts (and logs once) a raw rendering whose integer format is not a view of <paramref name="rt"/>.</summary>
    private void CheckRawFormat(RenderTarget rt, Format format)
    {
        if (IsRawFormatOf(rt.Format, format))
        {
            return;
        }

        ForeignRawFormatRenderings++;
        Log.WarnOnce($"raw-foreign-{rt.Format}-{format}", $"[gpu] render target 0x{rt.Address:X8} ({rt.Format}): raw rendering through a {format} view of another surface's format");
    }

    /// <summary>Integer view of the render target (or of its supersampled image) for raw-bit outputs.</summary>
    private ImageView RawAttachmentView(RenderTarget rt) => RawAttachmentView(rt, _rawFormat);

    /// <summary>Integer view in <paramref name="format"/> of the render target (or of its supersampled image).</summary>
    private ImageView RawAttachmentView(RenderTarget rt, Format format)
    {
        CheckRawFormat(rt, format);
        if (_supersampled)
        {
            SupersampleImage supersampleImage = GetSupersampleImage(rt);
            if (supersampleImage.RawView.Handle == 0)
            {
                supersampleImage.RawView = CreateView(supersampleImage.Image, format, ImageAspectFlags.ColorBit, 1, 1, false, default);
            }

            return supersampleImage.RawView;
        }
        if (!rt.CanView(format))
        {
            Log.WarnOnce("rt-immutable-raw", "[afbc] immutable render target: raw outputs through the surface's own view (measurement only)");
            return rt.View;
        }
        if (rt.RawView.Handle == 0)
        {
            rt.RawView = CreateView(rt.Image, format, ImageAspectFlags.ColorBit, 1, 1, false, default, RtViewUsage(rt, format));
        }

        return rt.RawView;
    }

    private Format _rawFormat;

    private void BeginRendering()
    {
        if (_fetchPassOpen)
        {
            EndSingleFetchPass();
        }

        if (_rendering || !_inScene)
        {
            return;
        }
        // the raw mode the previous scene's draws left (a scene whose rendering begins before its first draw: the
        // sample load of an MSAA scene that starts with a programmable-blending draw) belongs to another surface when
        // its integer format is not a view of this one: the surface's own view, and the draw switches to its raw view
        // as usual (fix/ci-fetchrt: an R32_UINT view of an R32G32_SFLOAT MSAA image aborted MoltenVK)
        if (_renderRaw && _renderTarget != null && !IsRawFormatOf(_renderTarget.Format, _rawFormat))
        {
            _renderRaw = false;
        }

        if (_multisampled)
        {
            _renderingSerial++;
            _statRenderings++;
            BeginMsaaRendering();
            return;
        }
        // attachment 1: the scene's tile-word attachment (VulkanRenderer.TileWord1.cs)
        RenderingAttachmentInfo* colors = stackalloc RenderingAttachmentInfo[2];
        colors[0] = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = _renderTarget == null ? default : _renderRaw ? RawAttachmentView(_renderTarget) : _supersampled ? SupersampleView(_renderTarget) : HalfTileOpen ? _halfTileImage!.View : _rtGamma ? _renderTarget.SrgbView : _renderTarget.View,
            ImageLayout = ImageLayout.General,
            LoadOp = AttachmentLoadOp.Load,
            StoreOp = AttachmentStoreOp.Store,
        };
        ref RenderingAttachmentInfo color = ref colors[0];
        bool word = _tw1Active && _renderTarget != null;
        if (word)
        {
            // the previous rendering's writes of the word come before this one's (renderings are not ordered)
            Barrier(_tileWord1!.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit | AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        }
        if (word)
        {
            colors[1] = new RenderingAttachmentInfo
            {
                SType = StructureType.RenderingAttachmentInfo,
                ImageView = _tileWord1!.View,
                ImageLayout = ImageLayout.General,
                LoadOp = AttachmentLoadOp.Load,
                StoreOp = AttachmentStoreOp.Store,
            };
        }

        var depth = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = _depth!.View,
            ImageLayout = ImageLayout.DepthStencilAttachmentOptimal,
            LoadOp = _depthNeedsClear ? AttachmentLoadOp.Clear : AttachmentLoadOp.Load,
            StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue(depthStencil: _depthClearValue),
        };
        _depthNeedsClear = false;
        _renderingSerial++;
        _statRenderings++;
        if (DeferredRenderings)
        {
            // begun in the primary when it ends: the store ops are chosen then, and work outside the rendering can be
            // recorded before it meanwhile (VulkanRenderer.Tiler.cs, VulkanRenderer.SceneBreaks.cs)
            BeginTiledRendering(color.ImageView, word ? _tileWord1!.View : default, _renderRaw ? _rawFormat : _rtAttachFormat, depth.LoadOp, depth.ClearValue);
        }
        else
        {
            var ri = new RenderingInfo
            {
                SType = StructureType.RenderingInfo,
                RenderArea = new Rect2D(new Offset2D(0, 0), SceneArea),
                LayerCount = 1,
                ColorAttachmentCount = _renderTarget != null ? word ? 2u : 1u : 0u,
                PColorAttachments = colors,
                PDepthAttachment = &depth,
                PStencilAttachment = &depth,
            };
            CountOps(_renderTarget != null, color.LoadOp, color.StoreOp, true, depth.LoadOp, depth.StoreOp, SceneArea, _renderRaw ? _rawFormat : _rtAttachFormat);
            CommandBuffer cmd = Cmd;
            Image colorImage = _renderTarget != null ? SingleFetchImage() : default, wordImage = word ? _tileWord1!.Image : default;
            SyncAttachmentsBeforeRendering(cmd, colorImage, _depth.Image, wordImage);
            NoteAttachmentsWritten(colorImage, _depth.Image, wordImage);
            PassTimeBegin(cmd, _renderTarget?.Address ?? 0, _renderTarget?.Width ?? _depth.Width, _renderTarget?.Height ?? _depth.Height, 1, PassKind.Scene);
            _vk.CmdBeginRendering(cmd, in ri);
        }
        _rendering = true;
        if (_renderTarget != null)
        {
            _renderTarget.Dirty = true;
            _renderTarget.Version++;
            _renderTarget.LastTouchedFrame = FrameCount;
            LogUnchanged(_renderTarget);
        }
        if (_depth != null)
        {
            _depth.Version++;
        }
    }

    /// <param name="resolve">false keeps a supersampled scene's samples unfiltered (the next pause filters them)</param>
    /// <param name="final">the scene ends: a multisampled rendering discards its samples instead of storing them</param>
    private void EndRendering(bool resolve = true, bool final = false, [CallerMemberName] string caller = "")
    {
        // work hoisted before the open rendering never ends it (it does not read what the rendering writes)
        if (_hoisting)
        {
            return;
        }

        if (!final)
        {
            NoteBreak(caller);
        }

        if (_rendering && _msCmd.Handle != 0)
        {
            _rendering = false;
            EndMsaaRendering(final, resolve);
        }
        else if (_multisampled && _msUnresolved && (resolve || final))
        {
            ResolveMsaa(final);
        }

        if (_rendering && _tileCmd.Handle != 0)
        {
            _rendering = false;
            EndTiledRendering(final);
            if (_supersampled && _renderTarget != null)
            {
                _ssUnresolved = true;
            }
        }
        if (_rendering)
        {
            _vk.CmdEndRendering(Cmd);
            PassTimeEnd(Cmd, !final);
            _rendering = false;
            if (_supersampled && _renderTarget != null)
            {
                _ssUnresolved = true;
            }
        }
        if (resolve && _halfTileUnstored)
        {
            StoreHalfTile(); // VulkanRenderer.HalfTile.cs (also when its last draws are in a fetch pass still open)
        }

        if (resolve && _ssUnresolved)
        {
            _ssUnresolved = false;
            if (_supersampled && _renderTarget != null)
            {
                ResolveSupersample(_renderTarget);
            }
        }
    }

    /// <summary>Makes colour writes to <paramref name="rt"/> visible to shader reads / transfers.</summary>
    /// <summary>
    /// Ends the rendering for work outside it that reads <paramref name="reads"/> (or no surface): a multisampled
    /// scene resolves its samples only when the work reads its own surface; otherwise the resolve waits for the next
    /// rendering (texture uploads and reads of other surfaces break multisampled scenes often).
    /// </summary>
    private void PauseRendering(RenderTarget? reads = null, [CallerMemberName] string caller = "") => EndRendering(resolve: (!_multisampled && !HalfTileOpen) || (reads != null && reads == _renderTarget), caller: caller);

    private void SyncRenderTargetForRead(RenderTarget rt, [CallerMemberName] string caller = "")
    {
        rt.LastTouchedFrame = FrameCount;
        if (!rt.Dirty)
        {
            return;
        }
        // another surface's barrier goes before the open rendering; reading the scene's own surface ends it
        using OutsideScope outside = BeginOutside(reads: rt, caller: caller);
        Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.VertexShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit, AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
        rt.Dirty = false;
        if (rt == _renderTarget)
        {
            rt.Dirty = true; // will be written again when rendering resumes
        }
    }

    // =================================================================== present

    private RenderTarget? FindRenderTargetByAddress(uint address)
    {
        RenderTarget? best = null;
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            if (rt.Address == address && (best == null || rt.LastUsedFrame > best.LastUsedFrame))
            {
                best = rt;
            }
        }

        return best;
    }

    /// <summary>
    /// Copies the rendered rows of colour surfaces that lie inside the presented framebuffer's memory but do not start
    /// at its address into <paramref name="renderTarget"/> (just loaded from guest memory). The GPU renders them without writing
    /// guest memory, so the memory read alone shows black there. Knightin'+ renders a 960x540 surface two rows into
    /// each 960x544 display buffer (data = buffer + 2 * pitch); Vita3K's presentation lookup likewise sources a surface
    /// at a whole-row offset, here it also covers a surface that starts after the buffer. Same pitch and 32-bit pixels
    /// only; surfaces whose memory the CPU wrote after their last scene are left to the memory content; where several
    /// overlap, the most recently rendered one wins.
    /// </summary>
    private void CompositeRenderTargetsInFramebuffer(RenderTarget renderTarget, DisplayFrame frame)
    {
        long rowBytes = (long)frame.Pitch * 4;
        long fbStart = frame.Address, fbEnd = fbStart + rowBytes * frame.Height;
        List<(RenderTarget Rt, long Row)>? hits = null;
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            if (rt == renderTarget || rt.LastScene == 0 || rt.Stride != frame.Pitch || rt.Format != renderTarget.Format)
            {
                continue;
            }

            if (Formats.ColorBytesPerPixel(rt.ColorFormat) != 4)
            {
                continue;
            }

            long delta = (long)rt.Address - fbStart;
            if (delta == 0 || delta % rowBytes != 0)
            {
                continue;
            }

            long rtEnd = rt.Address + rowBytes * rt.Height;
            if (rt.Address >= fbEnd || rtEnd <= fbStart)
            {
                continue;
            }

            long start = Math.Max(fbStart, rt.Address), end = Math.Min(fbEnd, rtEnd);
            if (OverwrittenSinceRendered(rt, (uint)start, (ulong)(end - start)))
            {
                continue;
            }

            (hits ??= []).Add((rt, delta / rowBytes));
        }
        if (hits == null)
        {
            return;
        }

        foreach ((RenderTarget? rt, long row) in hits.OrderBy(h => h.Rt.LastScene))
        {
            uint srcY = (uint)Math.Max(0, -row), dstY = (uint)Math.Max(0, row);
            uint rows = Math.Min(rt.Height - srcY, frame.Height - dstY), width = Math.Min(rt.Width, frame.Width);
            if (rows == 0 || width == 0)
            {
                continue;
            }

            Log.WarnOnce($"presentpart{frame.Address:X}:{rt.Address:X}", $"[gpu] present 0x{frame.Address:X8} {frame.Width}x{frame.Height}: rendered surface 0x{rt.Address:X8} {rt.Width}x{rt.Height} composited at row {row}");
            rt.Dirty = true; // make its colour writes visible to the transfer even when no barrier is pending
            SyncRenderTargetForRead(rt);
            rt.LastUsedFrame = FrameCount;
            Barrier(renderTarget.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
                PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
                AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferWriteBit);
            var copy = new ImageCopy
            {
                SrcSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                DstSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                SrcOffset = new Offset3D(0, (int)srcY, 0),
                DstOffset = new Offset3D(0, (int)dstY, 0),
                Extent = new Extent3D(width, rows, 1),
            };
            DevStampOp();
            CostCopy(copy.Extent, rt.Format);
            _vk.CmdCopyImage(Cmd, NativeImageOf(rt), ImageLayout.General, renderTarget.Image, ImageLayout.General, 1, in copy);
            // the copy must finish before the target is rendered again
            Barrier(rt.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit, PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit,
                AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit);
        }
        renderTarget.Version++;
        renderTarget.InMemoryVersion = -1; // holds rendered pixels guest memory does not
        Barrier(renderTarget.Image, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferWriteBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.ShaderReadBit | AccessFlags.TransferReadBit);
    }

    private RenderTarget? _cpuFramebuffer;
    private long _presentCount;
    /// <summary>The presents received, the ones held until their scene ends included (VulkanRenderer.DeferredPresent.cs):
    /// a GPU dump numbers a present when the worker took it.</summary>
    public long PresentCount => _presentCount + _deferredPresents.Count;

    private void Present(DisplayFrame frame)
    {
        ProfStart();
        BeginFrameIfNeeded();
        EndRendering();
        ProfMark(ProfPhase.PresBegin);
        RenderTarget? src = frame.Address == 0 ? BlankScreen() : FindRenderTargetByAddress(frame.Address);
        if (frame.Address == 0)
        {
            // plane 0 without a framebuffer: a black screen (VulkanRenderer.CompatPlane.cs)
            frame = ScreenFrame(frame);
        }

        Log.WarnOnce($"present{frame.Address:X}", $"[gpu] present 0x{frame.Address:X8} {frame.Width}x{frame.Height} pitch {frame.Pitch} fmt {frame.Format}: {(src != null ? "rendered surface" : "CPU framebuffer")}");
        if (src == null && frame.Format == DisplayPixelFormat.A1B5G5R5)
        {
            // the compat plane's 16-bit format, drawn with the CPU (VulkanRenderer.CompatPlane.cs)
            src = UploadCpuFramebuffer16(frame);
            NoteScanoutSource(frame, cpu: true);
        }
        else if (src == null)
        {
            // the guest drew the framebuffer with the CPU
            var c = new ColorSurfaceInfo(frame.Address, frame.Width, frame.Height, frame.Pitch, 0, 0, false, 0);
            if (_cpuFramebuffer == null || _cpuFramebuffer.Width != frame.Width || _cpuFramebuffer.Height != frame.Height)
            {
                if (_cpuFramebuffer != null)
                {
                    DestroyLater(_cpuFramebuffer);
                }

                (Image img, ImageView view, ImageMemoryPool.Allocation mem) = CreateImage(MemCat.RenderTarget, frame.Width, frame.Height, Format.R8G8B8A8Unorm,
                    ImageUsageFlags.SampledBit | ImageUsageFlags.TransferSrcBit | ImageUsageFlags.TransferDstBit, ImageAspectFlags.ColorBit);
                _cpuFramebuffer = new RenderTarget { Address = frame.Address, Width = frame.Width, Height = frame.Height, Stride = frame.Pitch, Image = img, View = view, Mem = mem, Format = Format.R8G8B8A8Unorm };
            }
            _cpuFramebuffer.Address = frame.Address;
            _cpuFramebuffer.Stride = frame.Pitch;
            UploadSurfaceFromGuest(_cpuFramebuffer);
            CompositeRenderTargetsInFramebuffer(_cpuFramebuffer, frame);
            src = _cpuFramebuffer;
            NoteScanoutSource(frame, cpu: true); // VulkanRenderer.Scanout.cs: the display's scanout watches its memory
        }
        else
        {
            NoteScanoutSource(frame, cpu: false);
        }
        SyncRenderTargetForRead(src);
        src.LastUsedFrame = src.LastTouchedFrame = FrameCount;
        src = PresentSource(src); // RGBA/BGRA surfaces: shown in guest memory byte order, as the display reads them
        if (_presentCmd?.Placement is { } placement)
        {
            // plane 0 placed in a rectangle of the screen (VulkanRenderer.CompatPlane.cs), under the shell's overlay
            src = ComposeCompatPlacement(src, placement);
            frame = ScreenFrame(frame);
        }

        if (_presentCmd?.Overlay is { } overlay)
        {
            src = ComposeShellOverlay(src, overlay); // VulkanRenderer.ShellOverlay.cs
        }

        _lastPresented = (src, frame); // shown again while the emulation is paused (VulkanRenderer.Pause.cs)

        RecordFrameSummary(frame);
        _presentedAddresses.Add(frame.Address);
        _sampledIn.Clear(); // no rendering is open and no draw pending (VulkanRenderer.SceneBreaks.cs)
        DrawRingPresent(frame);
        _presentCount++;
        _workFrames++;
        _drawSerial = 0;
        EndFrameStallStats();
        ReleaseFrameStall();
        TrimAtFrameBoundary();
        bool png = _options.DumpFramesDir != null && _presentCount % Math.Max(1, _options.DumpEvery) == 0 && _presentCount >= _options.DumpFrom;
        string? shot = _options.ShotPath != null ? Interlocked.Exchange(ref _options.ShotPath, null) : null;
        bool dump = png || shot != null || _options.FrameSink != null;
        if (dump)
        {
            RecordReadback(src, frame.Width, frame.Height, internalRes: png || shot != null);
            F.DumpPng = png;
            F.ShotPath = shot;
        }
        else
        {
            F.DumpPending = false;
        }

        F.SplashCheck = false;
        if (SplashWaiting) // the boot picture stays until a frame with content: this one is read back and checked
        {
            if (!dump)
            {
                RecordReadback(src, frame.Width, frame.Height);
                F.DumpPng = false;
                F.ShotPath = null;
            }
            F.SplashCheck = true;
        }
        if (_options.PictureOutput != null)
        {
            RecordPictureOutput(src, frame);
        }

        if (DebugMode.Enabled || _options.PresentTap != null || VitaSharp.Core.Input.InputWaitMonitor.Active)
        {
            DebugPresent(src, frame);
        }
        else
        {
            if (_replay != null)
            {
                ReleaseReplay();
            }

            _replayFailed = false; // a ring that could not be allocated (out of memory) is tried again when debug mode is turned on again
        }

        // diagnostic capture (F10 / debug-mode anomaly): the frame that ends here is presented normally, then its
        // targets are dumped; a pending request arms the trace for the frame that starts now
        if (_diagActive is { } capture && _traceDumpFrame == _presentCount)
        {
            PresentOut(src, frame);
            CompleteCapture(capture, src, frame);
            return;
        }
        if (_diagRequest is { } pending && _diagActive == null && pending.ReadyToArm(_presentCount))
        {
            ArmCapture(pending);
        }

        ProfMark(ProfPhase.PresPrep);

        if (_traceDumpFrame == _presentCount && _traceDir != null)
        {
            SubmitFrame(false, 0);
            DumpAllTargets(Path.Combine(_traceDir, "targets"));
            return;
        }
        if (_traceSnaps.Count > 0 && _options.ShaderCacheDir != null)
        {
            SubmitFrame(false, 0);
            DrainPresent();
            _core.WaitIdle();
            WriteTraceSnapshots(Path.Combine(_options.ShaderCacheDir, "trace", "targets"));
            return;
        }
        if (SplashWaiting && SplashImage() is { } splash)
        {
            PresentOut(splash.Rt, splash.Frame); // VulkanRenderer.BootSplash.cs
        }
        else
        {
            PresentOut(src, frame);
        }
    }

    /// <summary>Shows <paramref name="src"/> on the swapchain (or just submits the frame when there is none).</summary>
    private void PresentOut(RenderTarget src, DisplayFrame frame)
    {
        lock (_presentLock)
        {
            PresentOutCore(src, frame);
        }
    }

    private void PresentOutCore(RenderTarget src, DisplayFrame frame)
    {
        NoteShown(); // the overlays this frame goes out with (VulkanRenderer.Scanout.cs)
        if (_swapchain.Handle != 0)
        {
            if (AcquireSwapchain(out uint index))
            {
                ProfMark(ProfPhase.PresAcquire);
                BlitToSwapchain(src, frame.Width, frame.Height, index);
                ProfMark(ProfPhase.PresBlit);
                SubmitFrame(true, index);
                ProfMark(ProfPhase.PresSubmit);
                RetireFlippedFrame();
                ProfMark(ProfPhase.PresRetire);
                return;
            }
        }
        SubmitFrame(false, 0);
        ProfMark(ProfPhase.PresSubmit);
        RetireFlippedFrame();
        ProfMark(ProfPhase.PresRetire);
    }

    /// <param name="internalRes">Frame dumps and screenshots of a target above native resolution are read at the
    /// internal resolution (as PCSX2's screenshots); the rest (frame sink, splash check) at guest size.</param>
    private void RecordReadback(RenderTarget src, uint w, uint h, bool internalRes = false)
    {
        if (HostBytesPerPixel(src.Format) > 4)
        {
            // the buffer and its readers take 4 bytes a pixel: the copy of a half-float surface wrote past its end
            src = EightBitCopy(src);
        }

        w = Math.Min(w, src.Width);
        h = Math.Min(h, src.Height);
        bool scaled = internalRes && src.Scale > 1f;
        if (scaled)
        {
            w = Math.Min(ScaleDim(w, src.Scale), src.ImgW);
            h = Math.Min(ScaleDim(h, src.Scale), src.ImgH);
        }
        Frame f = F;
        if (f.Readback is not { } rb || rb.W != w || rb.H != h)
        {
            if (f.Readback is { } old)
            {
                f.Deferred.Add(() => _core.DestroyBuffer(old.Buf, old.Mem));
            }

            (Buffer b, DeviceMemory m, nint p) = _core.CreateHostBuffer(w * h * 4, BufferUsageFlags.TransferDstBit, MemCat.Readback);
            f.Readback = (b, m, p, w, h);
        }
        (Buffer Buf, DeviceMemory Mem, nint Ptr, uint W, uint H) r = f.Readback!.Value;
        var region = new BufferImageCopy
        {
            BufferOffset = 0,
            ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
            ImageExtent = new Extent3D(w, h, 1),
        };
        // guest size unless scaled (VulkanRenderer.ResScale.cs)
        Image copied = scaled ? src.Image : NativeImageOf(src);
        Barrier(copied, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit, PipelineStageFlags.TransferBit,
            AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit, AccessFlags.TransferReadBit);
        _statReadbackBarriers++;
        _vk.CmdCopyImageToBuffer(Cmd, copied, ImageLayout.General, r.Buf, 1, in region);
        // the next frame's renderings into the surface wait for the copy (write after read): without a swapchain blit
        // (headless runs, replay-gpu) nothing else ordered them, and the frame read back could hold pixels of the next
        // frame's first draws
        Barrier(copied, ImageLayout.General, ImageLayout.General, ImageAspectFlags.ColorBit,
            PipelineStageFlags.TransferBit, PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.FragmentShaderBit | PipelineStageFlags.TransferBit,
            AccessFlags.TransferReadBit, AccessFlags.ColorAttachmentReadBit | AccessFlags.ColorAttachmentWriteBit | AccessFlags.TransferWriteBit);
        _statReadbackBarriers++;

        f.DumpIndex = (int)_presentCount;
        f.DumpPending = true;
        _readbackIsBgra = src.Format == Format.B8G8R8A8Unorm;
    }

    private bool _readbackIsBgra;
    private byte[]? _dumpPixels;
    private long _statReadbackBarriers;

    /// <summary>Barriers recorded around the copies that read presented frames back (tests): one before each copy and
    /// one after it, scaled or not (the next frame's renderings into the surface wait for the copy).</summary>
    public long ReadbackBarriers => _statReadbackBarriers;

    /// <summary>Box-filtered downscale of an RGBA image.</summary>
    private static byte[] Thumbnail(byte[] src, int w, int h, int tw, int th)
    {
        byte[] dst = new byte[tw * th * 4];
        for (int y = 0; y < th; y++)
        {
            for (int x = 0; x < tw; x++)
            {
                int x0 = x * w / tw, x1 = Math.Max(x0 + 1, (x + 1) * w / tw), y0 = y * h / th, y1 = Math.Max(y0 + 1, (y + 1) * h / th);
                int r = 0, g = 0, b = 0, n = 0;
                for (int sy = y0; sy < y1; sy++)
                {
                    for (int sx = x0; sx < x1; sx++)
                    {
                        int o = (sy * w + sx) * 4;
                        r += src[o];
                        g += src[o + 1];
                        b += src[o + 2];
                        n++;
                    }
                }

                int d = (y * tw + x) * 4;
                dst[d] = (byte)(r / n);
                dst[d + 1] = (byte)(g / n);
                dst[d + 2] = (byte)(b / n);
                dst[d + 3] = 255;
            }
        }

        return dst;
    }

    /// <summary><see cref="VulkanRendererOptions.FrameSink"/>'s picture of a presented frame: 2x2 averages at a SinkWidth x SinkHeight grid of points, read
    /// straight from the readback buffer (no full-size copy on the GPU worker).</summary>
    private void SinkFrame(Frame f, (Silk.NET.Vulkan.Buffer Buf, DeviceMemory Mem, nint Ptr, uint W, uint H) rb, Action<long, byte[], int, int> sink)
    {
        int tw = VulkanRendererOptions.SinkWidth, th = VulkanRendererOptions.SinkHeight, w = (int)rb.W, h = (int)rb.H;
        byte[] dst = new byte[tw * th * 4];
        byte* src = (byte*)rb.Ptr;
        int ri = _readbackIsBgra ? 2 : 0, bi = _readbackIsBgra ? 0 : 2;
        for (int y = 0; y < th; y++)
        {
            for (int x = 0; x < tw; x++)
            {
                int sx = Math.Min(w - 2, (x * w + w / 2) / tw), sy = Math.Min(h - 2, (y * h + h / 2) / th);
                int r = 0, g = 0, b = 0;
                for (int dy = 0; dy < 2; dy++)
                {
                    for (int dx = 0; dx < 2; dx++)
                    {
                        byte* p = src + ((sy + dy) * w + sx + dx) * 4;
                        r += p[ri];
                        g += p[1];
                        b += p[bi];
                    }
                }

                int d = (y * tw + x) * 4;
                dst[d] = (byte)(r / 4);
                dst[d + 1] = (byte)(g / 4);
                dst[d + 2] = (byte)(b / 4);
                dst[d + 3] = 255;
            }
        }

        sink(f.DumpIndex, dst, tw, th);
    }

    private void WriteDump(Frame f, (Buffer Buf, DeviceMemory Mem, nint Ptr, uint W, uint H) rb)
    {
        if (!f.DumpPending)
        {
            return;
        }

        if (f.SplashCheck)
        {
            f.SplashCheck = false;
            CheckSplashFrame(f.DumpIndex, rb.Ptr, rb.W, rb.H);
        }
        if (_options.FrameSink is { } sink)
        {
            SinkFrame(f, rb, sink);
        }

        if (!f.DumpPng && f.ShotPath == null)
        {
            f.DumpPending = false;
            return;
        }
        try
        {

            // one reused CPU copy (dumps run on the GPU worker only): a fresh 2 MB array per dump went to the large object heap
            int bytes = (int)(rb.W * rb.H * 4);
            if (_dumpPixels?.Length != bytes)
            {
                _dumpPixels = new byte[bytes];
            }

            byte[] pixels = _dumpPixels;
            new ReadOnlySpan<byte>((void*)rb.Ptr, bytes).CopyTo(pixels);
            if (_readbackIsBgra)
            {
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
                }
            }

            for (int i = 3; i < pixels.Length; i += 4)
            {
                pixels[i] = 255; // the display ignores alpha
            }

            if (f.ShotPath is { } shotPath)
            {
                f.ShotPath = null;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(shotPath))!);
                Png.Write(shotPath, pixels, (int)rb.W, (int)rb.H);
            }
            if (!f.DumpPng)
            {
                f.DumpPending = false;
                return;
            }
            Directory.CreateDirectory(_options.DumpFramesDir!);
            Png.Write(Path.Combine(_options.DumpFramesDir!, $"frame_{f.DumpIndex:D6}.png"), pixels, (int)rb.W, (int)rb.H);
            if (_options.Thumbnails is { } thumbs)
            {
                lock (thumbs)
                {
                    thumbs.Add((f.DumpIndex, Thumbnail(pixels, (int)rb.W, (int)rb.H, 240, 136)));
                }
            }
        }
        catch (Exception e)
        {
            Log.WarnOnce("dumpframe", $"frame dump failed: {e.Message}");
        }
        f.DumpPending = false;
    }

    /// <summary>Debug: synchronously reads back every render target into PNGs. <paramref name="shot"/>: also writes the
    /// presented region of that target (which may be the CPU framebuffer, not a render target) as a screenshot.</summary>
    private int DumpAllTargets(string dir, (RenderTarget Src, uint W, uint H, string Path)? shot = null)
    {
        DrainPresent();
        _core.WaitIdle();
        Directory.CreateDirectory(dir);
        var stats = new System.Text.StringBuilder();
        var pci = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = _core.QueueFamily };
        _vk.CreateCommandPool(_dev, in pci, null, out CommandPool pool);
        var replaced = _traceReplaced.ToList();
        _traceReplaced.Clear();
        var all = _renderTargets.Values.Concat(replaced).ToList();
        if (shot is { } s0 && !all.Contains(s0.Src))
        {
            all.Add(s0.Src);
        }

        foreach (RenderTarget? rt in all)
        {
            // two-component, signed, half-float and 4/5-bit targets are decoded to F16x4 below and shown as such
            bool decoded = DecodedToHalf(rt.Format);
            bool half = rt.Format == Format.R16G16B16A16Sfloat || decoded;
            bool raw64 = rt.Format == Format.R32G32Sfloat; // dumped as its first 32-bit word per pixel (packed data)
            (Buffer buf, DeviceMemory mem, nint ptr) = _core.CreateHostBuffer(rt.ImgW * rt.ImgH * (half || raw64 ? 8u : 4u), BufferUsageFlags.TransferDstBit, MemCat.Readback);
            var ai = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = pool, Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
            _vk.AllocateCommandBuffers(_dev, in ai, out CommandBuffer cmd);
            var bi = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = CommandBufferUsageFlags.OneTimeSubmitBit };
            _vk.BeginCommandBuffer(cmd, in bi);
            var region = new BufferImageCopy { ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1), ImageExtent = new Extent3D(rt.ImgW, rt.ImgH, 1) };
            // single-channel 16-bit targets (shadow maps, depth packed into U16 colour) are dumped as grey, 8 bits of 16
            bool r16 = rt.Format == Format.R16Unorm;
            // one-channel 8-bit targets (U8_R light maps, U8_A masks: the stored component is in r) as grey and RGB565
            // targets as RGB, expanded to RGBA8 below; before, both were dumped black with garbage means
            bool r8 = rt.Format == Format.R8Unorm;
            bool rgb565 = rt.Format == Format.R5G6B5UnormPack16;
            if (half || raw64 || Formats.ColorBytesPerPixel(rt.ColorFormat) == 4 || rt.Format is Format.R8G8B8A8Unorm or Format.B8G8R8A8Unorm || r16 || r8 || rgb565)
            {
                _vk.CmdCopyImageToBuffer(cmd, rt.Image, ImageLayout.General, buf, 1, in region);
            }

            _vk.EndCommandBuffer(cmd);
            var si = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &cmd };
            _vk.QueueSubmit(_core.Queue, 1, in si, default);
            _vk.QueueWaitIdle(_core.Queue);
            if (r16)
            {
                ushort[] grey = new ReadOnlySpan<ushort>((void*)ptr, (int)(rt.ImgW * rt.ImgH)).ToArray();
                var dst = new Span<byte>((void*)ptr, grey.Length * 4);
                for (int i = 0; i < grey.Length; i++)
                {
                    byte g = (byte)(grey[i] >> 8);
                    dst[i * 4] = dst[i * 4 + 1] = dst[i * 4 + 2] = g;
                    dst[i * 4 + 3] = 255;
                }
            }
            else if (r8 || rgb565)
            {
                ExpandToRgba8(new Span<byte>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 4)), (int)(rt.ImgW * rt.ImgH), rgb565);
            }
            else if (decoded)
            {
                DecodeToHalf(new Span<byte>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 8)), (int)(rt.ImgW * rt.ImgH), rt.Format);
            }
            else if (!(half || raw64 || Formats.ColorBytesPerPixel(rt.ColorFormat) == 4 || rt.Format is Format.R8G8B8A8Unorm or Format.B8G8R8A8Unorm))
            {
                new Span<byte>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 4)).Clear(); // not read back: dumped black, not as stale memory
            }

            stats.AppendLine(TargetStats(rt, ptr, half));
            byte[] px;
            if (half)
            {
                // HDR target: clamp to 0..1 for viewing
                var h = new ReadOnlySpan<Half>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 4));
                px = new byte[h.Length];
                for (int i = 0; i < h.Length; i++)
                {
                    px[i] = (byte)Math.Clamp((int)((float)h[i] * 255f + 0.5f), 0, 255);
                }
            }
            else if (raw64)
            {
                var wds = new ReadOnlySpan<uint>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 2));
                px = new byte[rt.ImgW * rt.ImgH * 4];
                for (int i = 0; i < px.Length / 4; i++)
                {
                    BitConverter.TryWriteBytes(px.AsSpan(i * 4), wds[i * 2]);
                }
            }
            else if (rt.Format == Format.B10G11R11UfloatPack32)
            {
                // packed unsigned floats (R 11 bits, G 11 bits, B 10 bits): decode for viewing, clamped to 0..1
                var w = new ReadOnlySpan<uint>((void*)ptr, (int)(rt.ImgW * rt.ImgH));
                px = new byte[w.Length * 4];
                for (int i = 0; i < w.Length; i++)
                {
                    uint v = w[i];
                    px[i * 4] = ToByte(UFloat(v & 0x7FF, 6));
                    px[i * 4 + 1] = ToByte(UFloat((v >> 11) & 0x7FF, 6));
                    px[i * 4 + 2] = ToByte(UFloat((v >> 22) & 0x3FF, 5));
                    px[i * 4 + 3] = 255;
                }
            }
            else
            {
                px = new ReadOnlySpan<byte>((void*)ptr, (int)(rt.ImgW * rt.ImgH * 4)).ToArray();
            }

            if (rt.Format == Format.B8G8R8A8Unorm)
            {
                for (int i = 0; i < px.Length; i += 4)
                {
                    (px[i], px[i + 2]) = (px[i + 2], px[i]);
                }
            }

            byte[] opaque = (byte[])px.Clone();
            for (int i = 3; i < opaque.Length; i += 4)
            {
                opaque[i] = 255;
            }

            if (shot is { } s && s.Src == rt)
            {
                WriteScreenshot(s.Path, opaque, rt.ImgW, Math.Min(ScaleDim(s.W, rt.Scale), rt.ImgW), Math.Min(ScaleDim(s.H, rt.Scale), rt.ImgH));
            }

            Png.Write(Path.Combine(dir, replaced.Contains(rt) ? $"rt_{rt.Address:X8}_{rt.Width}x{rt.Height}_{rt.ColorFormat:X8}.png" : $"rt_{rt.Address:X8}_{rt.Width}x{rt.Height}.png"), opaque, (int)rt.ImgW, (int)rt.ImgH);
            _core.DestroyBuffer(buf, mem);
        }
        DumpStencilPlanes(dir, pool, stats);
        File.WriteAllText(Path.Combine(dir, "targets.txt"), stats.ToString());
        foreach (RenderTarget? old in replaced)
        {
            DestroyLater(old);
        }

        // unsigned small float (5-bit exponent, 6- or 5-bit mantissa), as in B10G11R11_UFLOAT
        static float UFloat(uint bits, int mantissaBits)
        {
            uint e = bits >> mantissaBits, m = bits & ((1u << mantissaBits) - 1);
            if (e == 0)
            {
                return m / (float)(1 << mantissaBits) * MathF.Pow(2, -14);
            }

            if (e == 31)
            {
                return m == 0 ? float.PositiveInfinity : float.NaN;
            }

            return (1 + m / (float)(1 << mantissaBits)) * MathF.Pow(2, (int)e - 15);
        }
        _vk.DestroyCommandPool(_dev, pool, null);
        Log.Info($"[gpu] dumped {all.Count} render targets to {dir}");
        return all.Count;
    }

    private static void WriteScreenshot(string path, byte[] rgba, uint stride, uint w, uint h)
    {
        byte[] px = new byte[w * h * 4];
        for (uint y = 0; y < h; y++)
        {
            System.Buffer.BlockCopy(rgba, (int)(y * stride * 4), px, (int)(y * w * 4), (int)(w * 4));
        }

        Png.Write(path, px, (int)w, (int)h);
    }

    /// <summary>Numeric summary of a target (per-channel min/max/mean, NaN/Inf count) and, for surfaces the CPU reads
    /// back, the mean of the guest copy so the writeback can be verified against the GPU image.</summary>
    /// <summary>
    /// Expands <paramref name="count"/> packed R8 (grey) or R5G6B5 pixels at the start of <paramref name="buffer"/> to
    /// RGBA8 in place, from the last pixel back so no source pixel is overwritten before it is read.
    /// </summary>
    internal static void ExpandToRgba8(Span<byte> buffer, int count, bool rgb565)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            byte red;
            byte green;
            byte blue;
            if (rgb565)
            {
                int packed = buffer[i * 2] | buffer[i * 2 + 1] << 8;
                red = (byte)((packed >> 11) * 255 / 31);
                green = (byte)(((packed >> 5) & 63) * 255 / 63);
                blue = (byte)((packed & 31) * 255 / 31);
            }
            else
            {
                red = buffer[i];
                green = red;
                blue = red;
            }

            buffer[i * 4] = red;
            buffer[i * 4 + 1] = green;
            buffer[i * 4 + 2] = blue;
            buffer[i * 4 + 3] = 255;
        }
    }

    /// <summary>Host target formats whose value <see cref="DecodeToHalf"/> reads for the F8 targets.txt and PNGs: before,
    /// they were not read back and showed black (R16F, R8G8, RGBA4, A1R5G5B5) or were read as RGBA8 bytes (R16G16).</summary>
    internal static bool DecodedToHalf(Format format) => format is Format.R8SNorm or Format.R16SNorm or Format.R16Sfloat
        or Format.R8G8Unorm or Format.R8G8SNorm or Format.R16G16Unorm or Format.R16G16SNorm or Format.R16G16Sfloat
        or Format.R4G4B4A4UnormPack16 or Format.B4G4R4A4UnormPack16 or Format.A4R4G4B4UnormPack16 or Format.A4B4G4R4UnormPack16
        or Format.A1R5G5B5UnormPack16 or Format.B5G6R5UnormPack16 or Format.R5G5B5A1UnormPack16 or Format.B5G5R5A1UnormPack16;

    /// <summary>
    /// Decodes <paramref name="count"/> pixels of a <see cref="DecodedToHalf"/> <paramref name="format"/>, packed at the
    /// start of <paramref name="buffer"/>, to F16x4 in place (from the last pixel back: a source pixel is never
    /// overwritten before it is read). One-channel images show grey (the value in r, g and b), two-channel ones
    /// (r, g, 0, 1), as a texture view of them reads; signed values keep their sign.
    /// </summary>
    internal static void DecodeToHalf(Span<byte> buffer, int count, Format format)
    {
        Span<float> value = stackalloc float[4];
        for (int i = count - 1; i >= 0; i--)
        {
            value.Clear();
            value[3] = 1f;
            switch (format)
            {
                case Format.R8SNorm:
                    value[0] = Snorm8(buffer[i]);
                    value[1] = value[0];
                    value[2] = value[0];
                    break;
                case Format.R16SNorm:
                    value[0] = Snorm16(BitConverter.ToInt16(buffer[(i * 2)..]));
                    value[1] = value[0];
                    value[2] = value[0];
                    break;
                case Format.R16Sfloat:
                    value[0] = (float)BitConverter.ToHalf(buffer[(i * 2)..]);
                    value[1] = value[0];
                    value[2] = value[0];
                    break;
                case Format.R8G8Unorm:
                    value[0] = buffer[i * 2] / 255f;
                    value[1] = buffer[i * 2 + 1] / 255f;
                    break;
                case Format.R8G8SNorm:
                    value[0] = Snorm8(buffer[i * 2]);
                    value[1] = Snorm8(buffer[i * 2 + 1]);
                    break;
                case Format.R16G16Unorm:
                    value[0] = BitConverter.ToUInt16(buffer[(i * 4)..]) / 65535f;
                    value[1] = BitConverter.ToUInt16(buffer[(i * 4 + 2)..]) / 65535f;
                    break;
                case Format.R16G16SNorm:
                    value[0] = Snorm16(BitConverter.ToInt16(buffer[(i * 4)..]));
                    value[1] = Snorm16(BitConverter.ToInt16(buffer[(i * 4 + 2)..]));
                    break;
                case Format.R16G16Sfloat:
                    value[0] = (float)BitConverter.ToHalf(buffer[(i * 4)..]);
                    value[1] = (float)BitConverter.ToHalf(buffer[(i * 4 + 2)..]);
                    break;
                case Format.R4G4B4A4UnormPack16 or Format.B4G4R4A4UnormPack16 or Format.A4R4G4B4UnormPack16 or Format.A4B4G4R4UnormPack16:
                {
                    int packed = BitConverter.ToUInt16(buffer[(i * 2)..]);
                    (int red, int green, int blue, int alpha) = Formats.FourBitShifts(Formats.FourBitOrder(format)!.Value);
                    value[0] = ((packed >> red) & 15) / 15f;
                    value[1] = ((packed >> green) & 15) / 15f;
                    value[2] = ((packed >> blue) & 15) / 15f;
                    value[3] = ((packed >> alpha) & 15) / 15f;
                    break;
                }
                case Format.A1R5G5B5UnormPack16:
                {
                    // A in bit 15, then 5-bit R, G and B
                    int packed = BitConverter.ToUInt16(buffer[(i * 2)..]);
                    value[0] = ((packed >> 10) & 31) / 31f;
                    value[1] = ((packed >> 5) & 31) / 31f;
                    value[2] = (packed & 31) / 31f;
                    value[3] = packed >> 15;
                    break;
                }
                case Format.B5G6R5UnormPack16 or Format.R5G5B5A1UnormPack16 or Format.B5G5R5A1UnormPack16:
                {
                    // the surface order each of them holds: U5U6U5_BGR, U5U5U5U1_RGBA, U5U5U5U1_BGRA
                    int packed = BitConverter.ToUInt16(buffer[(i * 2)..]);
                    Formats.FiveBitFields fields = Formats.FiveBitFieldsOf(format == Format.B5G6R5UnormPack16 ? 0x30000000u : format == Format.R5G5B5A1UnormPack16 ? 0x40200000u : 0x40300000u);
                    int greenMax = (1 << fields.GreenBits) - 1;
                    value[0] = ((packed >> fields.Red) & 31) / 31f;
                    value[1] = ((packed >> fields.Green) & greenMax) / (float)greenMax;
                    value[2] = ((packed >> fields.Blue) & 31) / 31f;
                    value[3] = fields.AlphaBits == 0 ? 1f : (packed >> fields.Alpha) & 1;
                    break;
                }
            }

            for (int c = 0; c < 4; c++)
            {
                BitConverter.TryWriteBytes(buffer[((i * 4 + c) * 2)..], (Half)value[c]);
            }
        }

        static float Snorm8(byte raw) => Math.Max(-1f, (sbyte)raw / 127f);

        static float Snorm16(short raw) => Math.Max(-1f, raw / 32767f);
    }

    private string TargetStats(RenderTarget rt, nint ptr, bool half)
    {
        int n = (int)(rt.ImgW * rt.ImgH);
        Span<float> min = stackalloc float[4], max = stackalloc float[4];
        Span<double> sum = stackalloc double[4];
        sum.Clear(); // stackalloc is not zeroed under SkipLocalsInit: the means were garbage (1.9E-316)
        min.Fill(float.MaxValue);
        max.Fill(float.MinValue);
        int bad = 0;
        for (int i = 0; i < n; i++)
        {
            for (int c = 0; c < 4; c++)
            {
                float v = half ? (float)((Half*)ptr)[i * 4 + c] : ((byte*)ptr)[i * 4 + c] / 255f;
                if (float.IsNaN(v) || float.IsInfinity(v))
                {
                    bad++;
                    continue;
                }
                if (v < min[c])
                {
                    min[c] = v;
                }

                if (v > max[c])
                {
                    max[c] = v;
                }

                sum[c] += v;
            }
        }

        var sb = new System.Text.StringBuilder();
        sb.Append($"rt 0x{rt.Address:X8} {rt.Width}x{rt.Height} fmt 0x{rt.ColorFormat:X8} {rt.Format} {SurfaceMemoryPath(rt.ColorFormat, rt.Format)} scene {rt.LastScene}:");
        if (GxmColorSurface.StoredComponent(rt.ColorFormat) is var stored && stored != GxmColorSurface.Red)
        {
            sb.Append($" (stores the fragment {(stored == GxmColorSurface.Alpha ? "alpha" : "green")} in r)");
        }

        sb.Append(CpuWriteNote(rt.CpuReloads, rt.CpuWritesKept));
        sb.Append(ColourReadNote(rt.ColourReads));
        for (int c = 0; c < 4; c++)
        {
            sb.Append($" {"rgba"[c]}[{min[c]:G4}..{max[c]:G4} mean {sum[c] / n:G4}]");
        }

        if (bad > 0)
        {
            sb.Append($" NaN/Inf {bad}");
        }

        if ((rt.ColorFormat & 0xF1800000) == 0x41000000 && rt.Address != 0)
        {
            double gs = 0;
            int gn = 0;
            for (uint y = 0; y < rt.Height; y++)
            {
                for (uint x = 0; x < rt.Width; x++)
                {
                    uint v = GuestMemory.R32(rt.Address + (y * rt.Stride + x) * 4);
                    gs += (float)BitConverter.UInt16BitsToHalf((ushort)(((v & 0x3FF) << 5)));
                    gn++;
                }
            }

            sb.Append($" guest r mean {gs / Math.Max(1, gn):G4}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Disposed for the renderer the GPU queue makes right after (state load, LoadExec, a graphics option): the Vulkan
    /// instance and device go to it (<see cref="VulkanRendererOptions.KeepDevice"/>) with or without a window. Headless
    /// runs destroyed and created the instance on the state load's transient thread, and the Intel driver's per-thread
    /// data (igc64, loaded with every installed driver) then corrupted the native heap when that thread ended (0xC0000374
    /// in RtlFreeHeap from its fiber-local storage callback in LdrShutdownThread; 25/11/2026).
    /// </summary>
    public void DisposeForReplacement()
    {
        _disposingForReplacement = true;
        Dispose();
    }

    private bool _disposingForReplacement;

    /// <summary>The shader generator options of this renderer's device and switches: every shader it generates is
    /// translated with them and its cache keys use their option word; nothing process-wide is set from them except
    /// the uniform layout (<see cref="_savedSplitUniformSlots"/>).</summary>
    private readonly Core.Gxm.Shader.ShaderGenerator.DeviceOptions _generatorOptions;

    /// <summary><see cref="VulkanRendererOptions.ReferenceSpirv"/>: null outside the tests.</summary>
    private readonly Func<Core.Gxm.Shader.GxpProgram, Core.Gxm.Shader.ShaderHints, Core.Gxm.Shader.GeneratedShader, byte[]?>? _referenceSpirv;

    /// <summary>The GXM HLE's uniform layout before this renderer published its own: put back by Dispose.</summary>
    private readonly bool _savedSplitUniformSlots;

    /// <summary>The generator options of this renderer (tests compare them with the process defaults).</summary>
    public Core.Gxm.Shader.ShaderGenerator.DeviceOptions GeneratorOptions => _generatorOptions;

    /// <summary>The generator options for a device: per-sample framebuffer fetch only with sample-rate shading,
    /// switch-lowered dynamic indexing on Qualcomm's driver, the far-plane clip the device can do, memory stores
    /// where the device allows them, and the A/B switches of the environment.</summary>
    internal static Core.Gxm.Shader.ShaderGenerator.DeviceOptions PickGeneratorOptions(VkCore core)
    {
        Core.Gxm.Shader.ShaderGenerator.FarPlaneClip farPlane = core.Caps.Has(GpuQuirk.FarPlaneDiscard) ? Core.Gxm.Shader.ShaderGenerator.FarPlaneClip.Discard
            : core.Caps.Has(GpuFeature.ShaderClipDistance) ? Core.Gxm.Shader.ShaderGenerator.FarPlaneClip.ClipDistance
            : Core.Gxm.Shader.ShaderGenerator.FarPlaneClip.Hardware;
        bool uncheckedUniformLoads = Environment.GetEnvironmentVariable(EnvVars.UniformUnchecked)?.Trim() switch
        {
            "1" => true,
            "0" => false,
            _ => core.Caps.Has(GpuQuirk.TileBased)
        };
        // split uniform slots need six dynamic storage buffers in set 0 (two more per stage)
        bool splitUniformSlots = Environment.GetEnvironmentVariable(EnvVars.UbShare)?.Trim() != "0"
            && core.Properties.Limits.MaxDescriptorSetStorageBuffersDynamic >= 6
            && !core.Caps.Has(GpuQuirk.AvoidSplitUniformSlots);
        return new Core.Gxm.Shader.ShaderGenerator.DeviceOptions(
            PerSampleFramebufferFetch: core.SampleRateShading,
            LowerDynamicIndexing: core.Caps.Has(GpuQuirk.DynamicIndexLowering),
            FarPlane: farPlane,
            VertexStores: core.VertexStores,
            FragmentStores: core.FragmentStores,
            RelaxHalfPrecision: false,
            UncheckedUniformLoads: uncheckedUniformLoads,
            VectorLoads: Environment.GetEnvironmentVariable(EnvVars.ShaderVec4Loads)?.Trim() == "1",
            SplitUniformSlots: splitUniformSlots);
    }


    public void Dispose()
    {
        StopShaderWorkers();
        StopClipZwBuilder();
        // no shader of this renderer is generated from here on
        Core.Gxm.Shader.ShaderGenerator.SplitUniformSlots = _savedSplitUniformSlots;
        CloseTitleCaches();
        StopPresentThread();
        _core.WaitIdle();
        _retireWatcher?.Dispose();
        DestroyMirror();
        DestroyTransferImages();
        foreach (Frame fr in _frames)
        {
            RetireFrame(fr, RetireCause.Dispose);
        }

        foreach (Frame fr in _frames)
        {
            DestroyVisibility(fr);
            DestroyCost(fr);
            DestroyClipStats(fr);
            DestroyClipZw(fr);
        }
        DestroyWritebacks();
        DestroyReplay();
        DestroyPictureOutput();
        DestroyNan();
        DestroyStencilMemory();
        DestroyClipZwShaders();
        foreach (Frame f in _frames)
        {
            if (f.Submitted && f.Readback is { } rb)
            {
                WriteDump(f, rb);
            }

            if (f.Readback is { } rbuf)
            {
                _core.DestroyBuffer(rbuf.Buf, rbuf.Mem);
            }

            _vk.DestroyCommandPool(_dev, f.Pool, null);
            _vk.DestroyFence(_dev, f.Fence, null);
            _vk.DestroySemaphore(_dev, f.Acquire, null);
            foreach (Silk.NET.Vulkan.Semaphore s in _swapDone)
            {
                _vk.DestroySemaphore(_dev, s, null);
            }

            _swapDone.Clear();
            foreach (DescriptorPool descriptorPool in f.DescPools)
            {
                _vk.DestroyDescriptorPool(_dev, descriptorPool, null);
            }

            _core.DestroyBuffer(f.Ring, f.RingMem);
            foreach ((Buffer b, DeviceMemory m) in f.Overflow)
            {
                _core.DestroyBuffer(b, m);
            }

            foreach (Action action in f.Deferred)
            {
                action();
            }
        }
        RunAfterGpu(long.MaxValue);
        DestroyUniformHeap();
        DestroyRangeCache();
        DestroyPersistentSets();
        DestroySinglePasses();
        DestroyKeptTexSets();
        DestroyMsaa();
        DestroySceneStartCopies();
        DestroyTileWord1();
        DestroyHalfTile();
        DestroyGpuTime();
#if VITASHARP_DEVELOPER
        DevDestroy();
#endif

        DestroyPipelines();
        DestroyTextures();
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            _vk.DestroyImageView(_dev, rt.View, null);
            if (rt.SampledView.Handle != 0)
            {
                _vk.DestroyImageView(_dev, rt.SampledView, null);
            }

            if (rt.SrgbView.Handle != 0)
            {
                _vk.DestroyImageView(_dev, rt.SrgbView, null);
            }

            if (rt.RawView.Handle != 0)
            {
                _vk.DestroyImageView(_dev, rt.RawView, null);
            }

            _vk.DestroyImage(_dev, rt.Image, null);
        }
        foreach (DepthTarget depthTarget in _depthTargets.Values)
        {
            _vk.DestroyImageView(_dev, depthTarget.View, null);
            if (depthTarget.SampledView.Handle != 0)
            {
                _vk.DestroyImageView(_dev, depthTarget.SampledView, null);
            }

            _vk.DestroyImage(_dev, depthTarget.Image, null);
        }
        DestroyOverlay();
        DestroyRotatedFramebuffers();
        DestroyRotatedPipeline();
        if (_splashRt is { } splash)
        {
            _vk.DestroyImageView(_dev, splash.View, null);
            _vk.DestroyImage(_dev, splash.Image, null);
        }
        _imagePool.Dispose();
        // without a window (headless) the device is kept only for the renderer that replaces this one
        // (DisposeForReplacement): a plain Dispose there ends the session and destroys it
        if (_options.KeepDevice && (_options.Surface != null || _disposingForReplacement) && !_deviceLost)
        {
            // the next renderer takes the device (VulkanRendererOptions.KeepDevice); a lost one is made again
            _core.Reclaim = null;
            _core.DescribeMemory = null;
            _core.WaitIdle();
            _options._handoff = new VulkanRendererOptions.DeviceHandoff(_core, _swapchain, _options.Surface);
            _swapchain = default;
            return;
        }
        DestroySwapchain();
        GeVulkanRasterizerDevice.Withdraw(_core);
        _core.Dispose(); // destroyed now, or when a GE still drawing on it is done (VkCore.AddUser)
    }
}
