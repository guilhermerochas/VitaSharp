using Silk.NET.Core;
using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.EXT;
using Silk.NET.Vulkan.Extensions.KHR;
using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using Buffer = Silk.NET.Vulkan.Buffer;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Window surface provided by the front-end (the desktop window, the Android SurfaceView).</summary>
public interface IPresentationSurface
{
    string[] RequiredInstanceExtensions { get; }
    SurfaceKHR CreateSurface(Instance instance);
    (int Width, int Height) FramebufferSize { get; }

    /// <summary>Creates the surface with the renderer's own Vulkan entry points (the Android front-end needs them for
    /// vkCreateAndroidSurfaceKHR, which may come from a custom driver); the desktop window uses its windowing library's.</summary>
    SurfaceKHR CreateSurface(Vk vk, Instance instance) => CreateSurface(instance);
}

public static class VkCheck
{
    public static void Ok(this Result r, string what)
    {
        if (r == Result.Success)
        {
            return;
        }

        if (IsOutOfMemory(r))
        {
            throw new VkOutOfMemoryException(r, what, 0, MemCat.Other, "");
        }

        throw new InvalidOperationException($"Vulkan {what} failed: {r}");
    }

    public static bool IsOutOfMemory(Result r) => r is Result.ErrorOutOfDeviceMemory or Result.ErrorOutOfHostMemory;
}

/// <summary>
/// What the renderer's Vulkan memory is used for (VRAM accounting: logs, PERF vram line, renderer.txt and every
/// allocation-failure message). Image memory is sub-allocated from <see cref="ImageMemoryPool"/> pages and counted by
/// what each image is for; buffers are counted at allocation (<see cref="VkCore.AllocateMemory"/>).
/// </summary>
public enum MemCat
{
    /// <summary>Colour render targets (single-sampled surfaces, the CPU framebuffer).</summary>
    RenderTarget,
    /// <summary>Multisampled images of render targets (native MSAA samples, 2x supersampled images).</summary>
    Msaa,
    /// <summary>Depth/stencil targets (including multisampled ones).</summary>
    Depth,
    /// <summary>Textures uploaded from guest memory (the texture cache).</summary>
    Texture,
    /// <summary>Views of render targets with their own image: regions, reinterpreted (alias) and mip-chained
    /// textures, depth/stencil textures, scene-start copies, framebuffer-fetch copies.</summary>
    Region,
    /// <summary>Buffers the pipelines read: the CDRAM mirror (mapped uniform/memory reads), dummy buffers.</summary>
    PipelineBuffer,
    /// <summary>Per-frame upload rings and their overflow buffers.</summary>
    UploadRing,
    /// <summary>Readback buffers: render-target writebacks, frame dumps, trace snapshots.</summary>
    Readback,
    /// <summary>Debug mode: replay ring, NaN scan buffers.</summary>
    DebugRing,
    /// <summary>GPU dump export buffers.</summary>
    GpuDump,
    Other,
}

/// <summary>A Vulkan allocation failed with ErrorOutOfDeviceMemory / ErrorOutOfHostMemory even after the renderer
/// evicted what it could. The message carries the heap budgets and what the renderer holds.</summary>
public sealed class VkOutOfMemoryException(Result result, string what, ulong size, MemCat category, string budget)
    : InvalidOperationException($"Vulkan {what} failed: {result}" + (size > 0 ? $" ({size / 1048576.0:F1} MB for {category})" : "") + (budget.Length > 0 ? $"; {budget}" : ""))
{
    public MemCat Category { get; } = category;
}

/// <summary>Instance, device, queue and memory management.</summary>
public sealed unsafe class VkCore : IDisposable
{
    public readonly Vk Vk = VulkanLoader.Load();
    public Instance Instance;
    public PhysicalDevice Physical;
    public Device Device;
    public Queue Queue;
    public uint QueueFamily;

    /// <summary>The family's second queue (default when the family has one queue): the GE of the PSP compat core's.</summary>
    public Queue SecondaryQueue;

    /// <summary>Held around every submit on <see cref="SecondaryQueue"/> (the GE).</summary>
    public readonly object SecondaryQueueLock = new();

    /// <summary>The queue the present thread presents on, so that a present that blocks keeps no submit of the renderer
    /// waiting: the family's third queue, or its second one while nobody else submits there. False: there is none now,
    /// and presents go to <see cref="Queue"/>.</summary>
    public bool TryGetPresentQueue(out Queue queue, out object queueLock)
    {
        if (_thirdQueue.Handle != 0)
        {
            (queue, queueLock) = (_thirdQueue, _thirdQueueLock);
            return true;
        }

        (queue, queueLock) = (SecondaryQueue, SecondaryQueueLock);
        return HasSecondaryQueue && Volatile.Read(ref _users) == 1;
    }

    /// <summary>How many queues of the renderer's family the device is made with, of the <paramref name="available"/>
    /// ones: the renderer's, the GE's, and one for the presents only when they are made on a queue of their own.</summary>
    internal static uint QueuesToCreate(uint available, bool presentsOnOwnQueue) => Math.Min(presentsOnOwnQueue ? 3u : 2u, available);

    /// <summary>Tests: the software drivers have one queue.</summary>
    internal void SetPresentQueueForTests(Queue queue) => _thirdQueue = queue;

    private Queue _thirdQueue;
    private readonly object _thirdQueueLock = new();

    /// <summary>The users of the device past its creator (<see cref="AddUser"/>): <see cref="Dispose"/> destroys it
    /// once the last one is done.</summary>
    private int _users = 1;

    /// <summary>Tests: the last user disposed the device (it is destroyed).</summary>
    internal bool Destroyed => Volatile.Read(ref _users) <= 0;

    /// <summary>The device has a second queue (<see cref="SecondaryQueue"/>).</summary>
    public bool HasSecondaryQueue => SecondaryQueue.Handle != 0;

    /// <summary>One more user of the device (the GE sharing the renderer's): each user calls <see cref="Dispose"/>
    /// once, and the device is destroyed at the last one.</summary>
    public VkCore AddUser()
    {
        Interlocked.Increment(ref _users);
        return this;
    }

    /// <summary>vkDeviceWaitIdle, which needs every queue of the device externally synchronized: holds the second
    /// queue's lock (the GE may submit there from the compat core's thread meanwhile; the renderer's callers keep
    /// their own queue quiet, as before).</summary>
    public void WaitIdle()
    {
        lock (SecondaryQueueLock)
        {
            lock (_thirdQueueLock)
            {
                Vk.DeviceWaitIdle(Device);
            }
        }
    }

    public KhrSurface? SurfaceExt;
    public KhrSwapchain? SwapchainExt;
    public SurfaceKHR Surface;
    public PhysicalDeviceProperties Properties;
    public PhysicalDeviceMemoryProperties MemoryProperties;
    public Format DepthFormat;
    public string DeviceName = "";
    private ExtDebugUtils? _debugUtils;
    private DebugUtilsMessengerEXT _messenger;

    /// <summary>Effective capabilities and driver quirks (built in <see cref="CreateDevice"/>; see Core/Gpu/GpuQuirks.cs).</summary>
    public GpuCapabilities Caps = null!;

    /// <param name="gpuProfile">adreno|mali|desktop: behave as that device class (--gpu-profile); null = VITASHARP_GPU_PROFILE</param>
    /// <param name="gpuQuirks">quirks forced on (+Name) or off (-Name), as VITASHARP_GPU_QUIRKS; null = that variable</param>
    /// <param name="gpuDevice">the launcher's "GPU" choice (--gpu=: a device name or index); null or empty = automatic.
    /// VITASHARP_GPU_DEVICE wins over it (GpuDeviceChoice)</param>
    public VkCore(IPresentationSurface? surface, bool validation, string? gpuProfile = null, string? gpuQuirks = null, string? gpuDevice = null)
    {
        CreateInstance(surface, validation);
        if (surface != null)
        {
            Vk.TryGetInstanceExtension(Instance, out KhrSurface khrSurface);
            SurfaceExt = khrSurface;
            Surface = surface.CreateSurface(Vk, Instance);
        }
        PickDevice(gpuDevice);
        CreateDevice(surface != null, GpuQuirkTable.ParseProfile(gpuProfile ?? Environment.GetEnvironmentVariable(EnvVars.GpuProfile)), gpuQuirks ?? Environment.GetEnvironmentVariable(EnvVars.GpuQuirks));
        DepthFormat = PickDepthFormat();
    }

    private void CreateInstance(IPresentationSurface? surface, bool validation)
    {
        var exts = new List<string>(surface?.RequiredInstanceExtensions ?? []);
        var layers = new List<string>();
        if (validation)
        {
            uint lc = 0;
            Vk.EnumerateInstanceLayerProperties(ref lc, null);
            var props = new LayerProperties[lc];
            fixed (LayerProperties* p = props)
            {
                Vk.EnumerateInstanceLayerProperties(ref lc, p);
            }

            foreach (LayerProperties layerProperties in props)
            {
                if (Marshal.PtrToStringAnsi((nint)layerProperties.LayerName) == "VK_LAYER_KHRONOS_validation")
                {
                    layers.Add("VK_LAYER_KHRONOS_validation");
                }
            }

            if (layers.Count > 0)
            {
                exts.Add(ExtDebugUtils.ExtensionName);
            }
            else
            {
                // asked for, not installed: say so loudly instead of silently running without it
                string msg = "Vulkan validation was requested (--validation / VITASHARP_VK_VALIDATION) but the VK_LAYER_KHRONOS_validation layer is not installed: running WITHOUT validation. " + ValidationInstallHint();
                Log.Warn(msg);
                Console.Error.WriteLine("warning: " + msg);
            }
        }
        // MoltenVK (macOS) and other non-conformant implementations are only enumerated by loaders >= 1.3.216 when
        // the application opts in with VK_KHR_portability_enumeration
        HashSet<string> available = InstanceExtensions();
        InstanceCreateFlags flags = InstanceCreateFlags.None;
        if (available.Contains(PortabilityEnumeration))
        {
            exts.Add(PortabilityEnumeration);
            flags |= InstanceCreateFlags.EnumeratePortabilityBitKhr;
        }
        foreach (string? e in exts.Where(e => !available.Contains(e)).ToList())
        {
            Log.Warn($"Vulkan instance extension {e} is not available ({VulkanLoader.InstallHint()})");
        }

        byte* appName = (byte*)SilkMarshal.StringToPtr("VitaSharp");
        var app = new ApplicationInfo
        {
            SType = StructureType.ApplicationInfo,
            PApplicationName = appName,
            ApplicationVersion = new Version32(0, 1, 0),
            PEngineName = appName,
            EngineVersion = new Version32(0, 1, 0),
            ApiVersion = Vk.Version13,
        };
        byte** extPtrs = (byte**)SilkMarshal.StringArrayToPtr(exts);
        byte** layerPtrs = (byte**)SilkMarshal.StringArrayToPtr(layers);
        var ci = new InstanceCreateInfo
        {
            SType = StructureType.InstanceCreateInfo,
            Flags = flags,
            PApplicationInfo = &app,
            EnabledExtensionCount = (uint)exts.Count,
            PpEnabledExtensionNames = extPtrs,
            EnabledLayerCount = (uint)layers.Count,
            PpEnabledLayerNames = layerPtrs,
        };
        // VITASHARP_VK_VALIDATION=sync: synchronization validation too (VK_EXT_layer_settings, implemented by the layer;
        // Android has no vk_layer_settings.txt or environment for it)
        byte* layerName = (byte*)SilkMarshal.StringToPtr("VK_LAYER_KHRONOS_validation");
        byte* syncName = (byte*)SilkMarshal.StringToPtr("validate_sync");
        // no per-VUID limit: every hazard of one VUID (SYNC-HAZARD-WRITE-AFTER-READ) is reported, the log keeps one per kind
        byte* limitName = (byte*)SilkMarshal.StringToPtr("enable_message_limit");
        uint on = 1, off = 0;
        LayerSettingEXT* setting = stackalloc LayerSettingEXT[2]
        {
            new() { PLayerName = layerName, PSettingName = syncName, Type = LayerSettingTypeEXT.Bool32Ext, ValueCount = 1, PValues = &on },
            new() { PLayerName = layerName, PSettingName = limitName, Type = LayerSettingTypeEXT.Bool32Ext, ValueCount = 1, PValues = &off },
        };
        var settings = new LayerSettingsCreateInfoEXT { SType = StructureType.LayerSettingsCreateInfoExt, SettingCount = 2, PSettings = setting };
        if (layers.Count > 0 && Environment.GetEnvironmentVariable(EnvVars.VkValidation) == "sync")
        {
            ci.PNext = &settings;
        }

        // the driver (ICD) and layers this loads stay mapped until the process ends: a driver thread still running
        // after the last vkDestroyInstance unloads them would fault in unmapped code (NativeModulePin)
        HashSet<nint> modulesBefore = NativeModulePin.Snapshot();
        Vk.CreateInstance(in ci, null, out Instance).Ok("vkCreateInstance");
        NativeModulePin.PinLoadedSince(modulesBefore);
        SilkMarshal.Free((nint)layerName);
        SilkMarshal.Free((nint)syncName);
        SilkMarshal.Free((nint)limitName);
        SilkMarshal.Free((nint)appName);
        SilkMarshal.Free((nint)extPtrs);
        SilkMarshal.Free((nint)layerPtrs);

        if (layers.Count > 0 && Vk.TryGetInstanceExtension(Instance, out ExtDebugUtils extDebugUtils))
        {
            _debugUtils = extDebugUtils;
            var mci = new DebugUtilsMessengerCreateInfoEXT
            {
                SType = StructureType.DebugUtilsMessengerCreateInfoExt,
                MessageSeverity = DebugUtilsMessageSeverityFlagsEXT.WarningBitExt | DebugUtilsMessageSeverityFlagsEXT.ErrorBitExt,
                MessageType = DebugUtilsMessageTypeFlagsEXT.GeneralBitExt | DebugUtilsMessageTypeFlagsEXT.ValidationBitExt | DebugUtilsMessageTypeFlagsEXT.PerformanceBitExt,
                PfnUserCallback = (DebugUtilsMessengerCallbackFunctionEXT)DebugCallback,
            };
            extDebugUtils.CreateDebugUtilsMessenger(Instance, in mci, null, out _messenger);
        }
    }

    /// <summary>How to get VK_LAYER_KHRONOS_validation on this platform (the loader finds it through the registry / the
    /// standard layer folders, or VK_LAYER_PATH / VK_ADD_LAYER_PATH pointing at the folder with its .json manifest).</summary>
    public static string ValidationInstallHint() =>
        OperatingSystem.IsAndroid() ? "The layer must be packaged with the app (libVkLayer_khronos_validation.so in the APK) or installed system-wide."
        : OperatingSystem.IsMacOS() ? "Install the LunarG Vulkan SDK (https://vulkan.lunarg.com/sdk/home); it registers the layer for the loader."
        : OperatingSystem.IsLinux() ? "Install the validation layers package (e.g. `sudo apt install vulkan-validationlayers`) or the LunarG Vulkan SDK."
        : "Install the LunarG Vulkan SDK (https://vulkan.lunarg.com/sdk/home), or unpack a Vulkan-ValidationLayers release (https://github.com/KhronosGroup/Vulkan-ValidationLayers/releases) and set VK_ADD_LAYER_PATH to the folder with VkLayer_khronos_validation.json.";

    private const string PortabilityEnumeration = "VK_KHR_portability_enumeration";
    private const string PortabilitySubset = "VK_KHR_portability_subset";

    private HashSet<string> InstanceExtensions()
    {
        uint n = 0;
        Vk.EnumerateInstanceExtensionProperties((byte*)null, ref n, null);
        var props = new ExtensionProperties[n];
        fixed (ExtensionProperties* p = props)
        {
            Vk.EnumerateInstanceExtensionProperties((byte*)null, ref n, p);
        }

        var set = new HashSet<string>();
        foreach (ExtensionProperties extensionProperties in props)
        {
            set.Add(Marshal.PtrToStringAnsi((nint)extensionProperties.ExtensionName) ?? "");
        }

        return set;
    }

    private HashSet<string> DeviceExtensions(PhysicalDevice physicalDevice)
    {
        uint n = 0;
        Vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, ref n, null);
        var props = new ExtensionProperties[n];
        fixed (ExtensionProperties* p = props)
        {
            Vk.EnumerateDeviceExtensionProperties(physicalDevice, (byte*)null, ref n, p);
        }

        var set = new HashSet<string>();
        foreach (ExtensionProperties extensionProperties in props)
        {
            set.Add(Marshal.PtrToStringAnsi((nint)extensionProperties.ExtensionName) ?? "");
        }

        return set;
    }

    private static uint DebugCallback(DebugUtilsMessageSeverityFlagsEXT severity, DebugUtilsMessageTypeFlagsEXT type, DebugUtilsMessengerCallbackDataEXT* data, void* user)
    {
        string msg = Marshal.PtrToStringAnsi((nint)data->PMessage) ?? "";
        // once per kind of message: handles stripped (they differ per frame and command buffer), the rest kept
        // (a synchronization hazard names the conflicting command after the first 120 characters)
        string kind = System.Text.RegularExpressions.Regex.Replace(msg, "0x[0-9a-fA-F]+", "#");
        Log.WarnOnce($"vk:{kind.AsSpan(0, Math.Min(kind.Length, 400))}", $"[Vulkan] {msg}");
        return Vk.False;
    }

    /// <summary>Every physical device the instance enumerates (name, kind, Vulkan version), in enumeration order.</summary>
    public IReadOnlyList<GpuDeviceSummary> AvailableDevices { get; private set; } = [];

    /// <summary>How <see cref="Physical"/> was chosen (GpuDeviceChoice: VITASHARP_GPU_DEVICE, --gpu=, automatic).</summary>
    public GpuDeviceSelection DeviceSelection { get; private set; } = new(-1, GpuDeviceSource.Automatic, []);

    /// <summary>The device kind of a VkPhysicalDeviceType.</summary>
    internal static GpuDeviceKind KindOf(PhysicalDeviceType type) => type switch
    {
        PhysicalDeviceType.DiscreteGpu => GpuDeviceKind.Discrete,
        PhysicalDeviceType.IntegratedGpu => GpuDeviceKind.Integrated,
        PhysicalDeviceType.VirtualGpu => GpuDeviceKind.Virtual,
        PhysicalDeviceType.Cpu => GpuDeviceKind.Cpu,
        _ => GpuDeviceKind.Other,
    };

    private PhysicalDevice[] EnumerateDevices()
    {
        uint count = 0;
        Vk.EnumeratePhysicalDevices(Instance, ref count, null);
        var devices = new PhysicalDevice[count];
        if (count == 0)
        {
            return devices;
        }

        fixed (PhysicalDevice* p = devices)
        {
            Vk.EnumeratePhysicalDevices(Instance, ref count, p);
        }

        return devices;
    }

    private GpuDeviceSummary Describe(PhysicalDevice physicalDevice)
    {
        Vk.GetPhysicalDeviceProperties(physicalDevice, out PhysicalDeviceProperties props);
        return new GpuDeviceSummary(Marshal.PtrToStringAnsi((nint)props.DeviceName) ?? "", KindOf(props.DeviceType), props.ApiVersion);
    }

    /// <summary>The Vulkan devices of this PC (the launcher's "GPU" list, the gpus command), from an instance of its
    /// own with no surface; empty when there is no Vulkan loader or driver.</summary>
    public static IReadOnlyList<GpuDeviceSummary> ListDevices()
    {
        try
        {
            using var core = new VkCore();
            return core.AvailableDevices;
        }
        catch (Exception e) when (e is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
        {
            Log.Warn($"Vulkan devices could not be listed: {e.Message}");
            return [];
        }
    }

    /// <summary>An instance only, for <see cref="ListDevices"/>: the devices are enumerated, none is opened.</summary>
    private VkCore()
    {
        CreateInstance(null, false);
        AvailableDevices = EnumerateDevices().Select(Describe).ToArray();
    }

    private void PickDevice(string? gpuDevice)
    {
        PhysicalDevice[] devices = EnumerateDevices();
        if (devices.Length == 0)
        {
            throw new InvalidOperationException("No Vulkan device found");
        }

        GpuDeviceSummary[] infos = devices.Select(Describe).ToArray();
        AvailableDevices = infos;
        // VITASHARP_GPU_DEVICE wins over the launcher's "GPU" option (--gpu=); either may be a device index or a name
        // (an integrated GPU with ASTC, say); a request that matches nothing falls back to the next (GpuDeviceChoice).
        // Vulkan 1.1 is the minimum: older devices render with render passes and static pipeline state
        // (GpuQuirk.RenderPasses); 1.3 devices are preferred within a device type
        GpuDeviceSelection selection = GpuDeviceChoice.Select(infos, s_deviceFilter, gpuDevice);
        DeviceSelection = selection;
        foreach (string request in selection.NotFound)
        {
            Log.Warn($"GPU {request} matches no usable Vulkan device: the next choice decides ({GpuDeviceChoice.DescribeDevices(infos, -1)})");
        }

        if (selection.Index < 0)
        {
            string[] rejected = infos.Select(d => $"{d.Name} (Vulkan {d.ApiText})").ToArray();
            throw new InvalidOperationException($"No Vulkan 1.1 capable device found (found: {string.Join(", ", rejected)}). " +
                                                (OperatingSystem.IsMacOS() ? "MoltenVK 1.3 or newer is required. " : "") + VulkanLoader.InstallHint());
        }

        Physical = devices[selection.Index];
        Vk.GetPhysicalDeviceProperties(Physical, out Properties);
        Vk.GetPhysicalDeviceMemoryProperties(Physical, out MemoryProperties);
        fixed (byte* n = Properties.DeviceName)
        {
            DeviceName = Marshal.PtrToStringAnsi((nint)n) ?? "";
        }

        Log.Info($"Vulkan device: {DeviceName} (API {Properties.ApiVersion >> 22}.{(Properties.ApiVersion >> 12) & 0x3FF})");
        Log.Info(GpuDeviceChoice.DescribeChoice(infos, selection));
        Log.Info(GpuDeviceChoice.DescribeDevices(infos, selection.Index));
    }

    private const string RoaaExt = "VK_EXT_rasterization_order_attachment_access", RoaaArm = "VK_ARM_rasterization_order_attachment_access";
    private const string InterlockExt = "VK_EXT_fragment_shader_interlock";
    private const string PushDescriptorExt = "VK_KHR_push_descriptor", CustomBorderColorExt = "VK_EXT_custom_border_color";

    /// <summary>VK_EXT/ARM_rasterization_order_attachment_access is enabled: framebuffer-fetch reads of the colour
    /// attachment are ordered against earlier fragments without per-draw barriers (Adreno, Mali).</summary>
    public bool RasterizationOrderColor;

    /// <summary>VK_EXT_fragment_shader_interlock with fragmentShaderPixelInterlock is enabled (no rasterization-order
    /// access, fragment stores available): one-sample programmable-blending draws read and write the colour as a
    /// storage image inside a pixel-interlock critical section (VulkanRenderer.Interlock.cs).</summary>
    public bool PixelInterlock;

    /// <summary><see cref="PixelInterlock"/> with fragmentShaderSampleInterlock enabled: programmable-blending draws of
    /// multisampled scenes run per sample in a sample-interlock critical section (VulkanRenderer.Interlock.cs), with
    /// <see cref="StorageImageMultisample"/>.</summary>
    public bool SampleInterlock;

    /// <summary>shaderStorageImageMultisample is enabled (with <see cref="SampleInterlock"/>): the multisampled image is
    /// the storage image of those draws.</summary>
    public bool StorageImageMultisample;

    /// <summary>VK_EXT_fragment_shader_interlock pixel/sample interlock (for the startup log, F8 and
    /// <see cref="PixelInterlock"/>; see GpuCapabilities.ColourReadPathLine).</summary>
    private (bool Pixel, bool Sample) QueryInterlock(HashSet<string> devExts)
    {
        if (!devExts.Contains(InterlockExt))
        {
            return (false, false);
        }

        var interlockFeatures = new PhysicalDeviceFragmentShaderInterlockFeaturesEXT { SType = StructureType.PhysicalDeviceFragmentShaderInterlockFeaturesExt };
        var features2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &interlockFeatures };
        Vk.GetPhysicalDeviceFeatures2(Physical, &features2);
        return (interlockFeatures.FragmentShaderPixelInterlock, interlockFeatures.FragmentShaderSampleInterlock);
    }

    /// <summary>The driver's identity and what it supports, for <see cref="GpuQuirkTable.Select"/>.</summary>
    private GpuDeviceInfo DescribeDevice(in PhysicalDeviceFeatures physicalDeviceFeatures, in PhysicalDeviceVulkan11Features physicalDeviceVulkan11Features, in PhysicalDeviceVulkan12Features physicalDeviceVulkan12Features,
        HashSet<string> exts, bool roaa, uint timestampBits, bool bcPatched, bool dynamicRendering, bool pipelineLibrary, (bool Pixel, bool Sample) interlock)
    {
        uint driverId = 0;
        string driverName = "", driverInfo = "";
        if (Properties.ApiVersion >= Vk.Version12)
        {
            var drv = new PhysicalDeviceDriverProperties { SType = StructureType.PhysicalDeviceDriverProperties };
            var p2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &drv };
            Vk.GetPhysicalDeviceProperties2(Physical, &p2);
            driverId = (uint)drv.DriverID;
            driverName = Marshal.PtrToStringAnsi((nint)drv.DriverName) ?? "";
            driverInfo = Marshal.PtrToStringAnsi((nint)drv.DriverInfo) ?? "";
        }
        GpuFeature feats = GpuFeature.None;
        void Set(bool on, GpuFeature gpuFeature)
        {
            if (on)
            {
                feats |= gpuFeature;
            }
        }
        Set(physicalDeviceFeatures.TextureCompressionBC || bcPatched, GpuFeature.TextureCompressionBC);
        Set(physicalDeviceFeatures.TextureCompressionAstcLdr, GpuFeature.TextureCompressionAstc);
        Set(physicalDeviceFeatures.TextureCompressionEtc2, GpuFeature.TextureCompressionEtc2);
        Set(physicalDeviceFeatures.ShaderStorageImageWriteWithoutFormat, GpuFeature.ShaderStorageImageWriteWithoutFormat);
        Set(physicalDeviceFeatures.SampleRateShading, GpuFeature.SampleRateShading);
        Set(physicalDeviceFeatures.DepthClamp, GpuFeature.DepthClamp);
        Set(physicalDeviceFeatures.FillModeNonSolid, GpuFeature.FillModeNonSolid);
        Set(physicalDeviceFeatures.GeometryShader, GpuFeature.GeometryShader);
        Set(physicalDeviceFeatures.LogicOp, GpuFeature.LogicOp);
        Set(physicalDeviceVulkan11Features.StorageBuffer16BitAccess, GpuFeature.Storage16Bit);
        Set(physicalDeviceFeatures.ShaderInt16, GpuFeature.ShaderInt16);
        Set(physicalDeviceFeatures.WideLines, GpuFeature.WideLines);
        Set(physicalDeviceFeatures.OcclusionQueryPrecise, GpuFeature.OcclusionQueryPrecise);
        Set(physicalDeviceFeatures.IndependentBlend, GpuFeature.IndependentBlend);
        Set(physicalDeviceFeatures.DepthBiasClamp, GpuFeature.DepthBiasClamp);
        Set(physicalDeviceFeatures.SamplerAnisotropy, GpuFeature.SamplerAnisotropy);
        Set(physicalDeviceVulkan12Features.SamplerMirrorClampToEdge, GpuFeature.SamplerMirrorClampToEdge);
        Set(exts.Contains(MemoryBudgetExtension), GpuFeature.MemoryBudget);
        Set(exts.Contains(PushDescriptorExt), GpuFeature.PushDescriptor);
        Set(exts.Contains(CustomBorderColorExt), GpuFeature.CustomBorderColor);
        Set(roaa, GpuFeature.RasterizationOrderColor);
        Set(timestampBits > 0 && Properties.Limits.TimestampPeriod > 0, GpuFeature.Timestamps);
        Set(dynamicRendering, GpuFeature.DynamicRendering);
        Set(Properties.ApiVersion >= Vk.Version13, GpuFeature.ExtendedDynamicState);
        Set(physicalDeviceFeatures.ShaderClipDistance, GpuFeature.ShaderClipDistance);
        Set(pipelineLibrary, GpuFeature.GraphicsPipelineLibrary);
        Set(interlock.Pixel, GpuFeature.FragmentShaderPixelInterlock);
        Set(interlock.Sample, GpuFeature.FragmentShaderSampleInterlock);
        Set(physicalDeviceFeatures.ShaderStorageImageMultisample, GpuFeature.ShaderStorageImageMultisample);
        Set(physicalDeviceFeatures.FragmentStoresAndAtomics, GpuFeature.FragmentStoresAndAtomics);
        PhysicalDeviceLimits physicalDeviceLimits = Properties.Limits;
        bool unified = true;
        for (int i = 0; i < MemoryProperties.MemoryTypeCount; i++)
        {
            MemoryPropertyFlags memoryPropertyFlags = MemoryProperties.MemoryTypes[i].PropertyFlags;
            if ((memoryPropertyFlags & MemoryPropertyFlags.DeviceLocalBit) != 0 && (memoryPropertyFlags & MemoryPropertyFlags.HostVisibleBit) == 0)
            {
                unified = false;
            }
        }
        return new GpuDeviceInfo
        {
            VendorId = Properties.VendorID,
            DeviceId = Properties.DeviceID,
            DriverId = driverId,
            DriverVersion = Properties.DriverVersion,
            ApiVersion = Properties.ApiVersion,
            DeviceName = DeviceName,
            DriverName = driverName,
            DriverInfo = driverInfo,
            Features = feats,
            UnifiedMemory = unified || MemoryProperties.MemoryHeapCount == 1,
            Limits = new GpuLimits
            {
                MaxPushConstantsSize = physicalDeviceLimits.MaxPushConstantsSize,
                MaxBoundDescriptorSets = physicalDeviceLimits.MaxBoundDescriptorSets,
                MaxPerStageDescriptorSamplers = physicalDeviceLimits.MaxPerStageDescriptorSamplers,
                MaxPerStageDescriptorSampledImages = physicalDeviceLimits.MaxPerStageDescriptorSampledImages,
                MaxPerStageDescriptorStorageBuffers = physicalDeviceLimits.MaxPerStageDescriptorStorageBuffers,
                MaxPerStageDescriptorInputAttachments = physicalDeviceLimits.MaxPerStageDescriptorInputAttachments,
                MaxPerStageResources = physicalDeviceLimits.MaxPerStageResources,
                MaxDescriptorSetSamplers = physicalDeviceLimits.MaxDescriptorSetSamplers,
                FramebufferSampleCounts = (uint)(physicalDeviceLimits.FramebufferColorSampleCounts & physicalDeviceLimits.FramebufferDepthSampleCounts & physicalDeviceLimits.FramebufferStencilSampleCounts),
                MaxImageDimension2D = physicalDeviceLimits.MaxImageDimension2D,
            },
        };
    }

    /// <summary>Driver identity strings (name, info, version) for <see cref="GpuQuirk.PipelineCachePerDriverBuild"/>.</summary>
    public string DriverBuildId => $"{Caps.Device.DriverId}:{Caps.Device.DriverName}:{Caps.Device.DriverInfo}:{Caps.Device.DriverVersion:X8}";

    private void CreateDevice(bool present, GpuProfile profile, string? quirkOverrides)
    {
        uint qc = 0;
        Vk.GetPhysicalDeviceQueueFamilyProperties(Physical, ref qc, null);
        var families = new QueueFamilyProperties[qc];
        fixed (QueueFamilyProperties* p = families)
        {
            Vk.GetPhysicalDeviceQueueFamilyProperties(Physical, ref qc, p);
        }

        QueueFamily = uint.MaxValue;
        for (uint i = 0; i < qc; i++)
        {
            if ((families[i].QueueFlags & QueueFlags.GraphicsBit) == 0)
            {
                continue;
            }

            if (present)
            {
                SurfaceExt!.GetPhysicalDeviceSurfaceSupport(Physical, i, Surface, out Bool32 supported);
                if (!supported)
                {
                    continue;
                }
            }
            QueueFamily = i;
            break;
        }
        if (QueueFamily == uint.MaxValue)
        {
            throw new InvalidOperationException("No graphics queue");
        }

        // a second queue of the family when it has one: the GE of the PSP compat core submits there, never on the
        // queue of the GXM renderer and its present thread (GeVulkanRasterizerDevice); a third one for the presents
        // (TryGetPresentQueue)
        bool presentsOnOwnQueue = VulkanRenderer.PresentModeAsked() == VulkanRenderer.PresentMode.Queue;
        uint queueCount = QueuesToCreate(families[QueueFamily].QueueCount, presentsOnOwnQueue);
        Log.Info($"Vulkan queues: family {QueueFamily} has {families[QueueFamily].QueueCount}, {queueCount} created");
        float* prio = stackalloc float[] { 1.0f, 1.0f, 1.0f };
        var qci = new DeviceQueueCreateInfo { SType = StructureType.DeviceQueueCreateInfo, QueueFamilyIndex = QueueFamily, QueueCount = queueCount, PQueuePriorities = prio };

        HashSet<string> devExts = DeviceExtensions(Physical);
        bool portability = devExts.Contains(PortabilitySubset);

        // what the device supports (1.1/1.2/1.3 feature structs, rasterization-order attachment access, plus the
        // portability subset on MoltenVK)
        string? roaaName = devExts.Contains(RoaaExt) ? RoaaExt : devExts.Contains(RoaaArm) ? RoaaArm : null;
        var hasRoaa = new PhysicalDeviceRasterizationOrderAttachmentAccessFeaturesEXT { SType = StructureType.PhysicalDeviceRasterizationOrderAttachmentAccessFeaturesExt };
        // the 1.2/1.3 feature structs are only valid on devices of that version (1.1 devices: render passes, static
        // pipeline state, VK_KHR_sampler_mirror_clamp_to_edge)
        uint api = Properties.ApiVersion;
        var has13 = new PhysicalDeviceVulkan13Features { SType = StructureType.PhysicalDeviceVulkan13Features, PNext = roaaName != null ? &hasRoaa : null };
        var has12 = new PhysicalDeviceVulkan12Features { SType = StructureType.PhysicalDeviceVulkan12Features, PNext = api >= Vk.Version13 ? &has13 : roaaName != null ? &hasRoaa : null };
        var has11 = new PhysicalDeviceVulkan11Features { SType = StructureType.PhysicalDeviceVulkan11Features, PNext = &has12 };
        if (api < Vk.Version12)
        {
            // VkPhysicalDeviceVulkan11Features is 1.2 too: query the 1.1 16-bit storage struct instead
            has11.PNext = roaaName != null ? &hasRoaa : null;
        }
        var has16 = new PhysicalDevice16BitStorageFeatures { SType = StructureType.PhysicalDevice16BitStorageFeatures, PNext = roaaName != null ? &hasRoaa : null };
        void* chain = api >= Vk.Version12 ? &has11 : &has16;
        var hasPortability = new PhysicalDevicePortabilitySubsetFeaturesKHR { SType = StructureType.PhysicalDevicePortabilitySubsetFeaturesKhr, PNext = chain };
        var supported2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = portability ? &hasPortability : chain };
        Vk.GetPhysicalDeviceFeatures2(Physical, &supported2);
        if (api < Vk.Version12)
        {
            has11.StorageBuffer16BitAccess = has16.StorageBuffer16BitAccess;
            has12.SamplerMirrorClampToEdge = devExts.Contains(MirrorClampExtension);
        }
        bool dynamicRendering = api >= Vk.Version13 && has13.DynamicRendering && has13.Synchronization2;
        bool pipelineLibrary = api >= Vk.Version13 && QueryPipelineLibrary(devExts);
        // the raw device capabilities, before anything can fail (phones have no vulkaninfo)
        foreach (string line in VulkanCapabilityReport.Lines(Properties, supported2.Features, has11, has12, has13, api, devExts, FormatSupport, SupportsVertexFormat))
        {
            Log.Info(line);
        }

        // capabilities and quirks: the real features, minus what a test profile (--gpu-profile) removes
        // Android: a Qualcomm driver that hides BCn may be patched to sample it (libadrenotools BCeNabler)
        bool bcPatched = false;
        if (!supported2.Features.TextureCompressionBC && VulkanLoader.DriverProvider is { } provider)
        {
            PfnVoidFunction fn = Vk.GetInstanceProcAddr(Instance, "vkGetPhysicalDeviceFormatProperties");
            try
            {
                bcPatched = fn != 0 && provider.TryEnableBcn(Properties.VendorID, Properties.DriverVersion, fn);
            }
            catch (Exception e)
            {
                Log.Warn($"BCn patch failed: {e.Message}");
            }
            if (bcPatched)
            {
                Log.Info("BCn textures enabled by the driver patch (BCeNabler)");
            }
        }
        Caps = GpuQuirkTable.Select(DescribeDevice(supported2.Features, has11, has12, devExts, roaaName != null && hasRoaa.RasterizationOrderColorAttachmentAccess,
            families[QueueFamily].TimestampValidBits, bcPatched, dynamicRendering, pipelineLibrary, QueryInterlock(devExts)), profile, quirkOverrides);
        bool Has(GpuFeature gpuFeature) => Caps.Has(gpuFeature);
        // the sample counts every multisampling check reads: the profile's (e.g. Mali: no 2x)
        var counts = (SampleCountFlags)Caps.Limits.FramebufferSampleCounts;
        Properties.Limits.FramebufferColorSampleCounts &= counts | SampleCountFlags.Count1Bit;
        Properties.Limits.FramebufferDepthSampleCounts &= counts | SampleCountFlags.Count1Bit;
        Properties.Limits.FramebufferStencilSampleCounts &= counts | SampleCountFlags.Count1Bit;
        _sampleCountMask = counts | SampleCountFlags.Count1Bit;

        SamplerMirrorClampToEdge = Has(GpuFeature.SamplerMirrorClampToEdge);
        Formats.MirrorClampToEdgeSupported = SamplerMirrorClampToEdge;

        RasterizationOrderColor = Has(GpuFeature.RasterizationOrderColor);
        var fRoaa = new PhysicalDeviceRasterizationOrderAttachmentAccessFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceRasterizationOrderAttachmentAccessFeaturesExt,
            RasterizationOrderColorAttachmentAccess = true,
        };
        // VITASHARP_MSAA_RTSS=1: multisampled scenes render their samples in tile memory only and load/store the
        // surface itself (VK_EXT_multisampled_render_to_single_sampled, VulkanRenderer.MsaaNative.cs)
        MultisampledRenderToSingleSampled = Environment.GetEnvironmentVariable(EnvVars.MsaaRtss)?.Trim() == "1" && api >= Vk.Version12
            && devExts.Contains(RtssExtension) && QueryRtss();
        var fRtss = new PhysicalDeviceMultisampledRenderToSingleSampledFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceMultisampledRenderToSingleSampledFeaturesExt,
            MultisampledRenderToSingleSampled = true,
            PNext = RasterizationOrderColor ? &fRoaa : null,
        };
        void* featureTail = MultisampledRenderToSingleSampled ? &fRtss : RasterizationOrderColor ? &fRoaa : null;
        // programmable blending without rasterization-order access: the colour read and written as a storage image in
        // a pixel-interlock critical section (VulkanRenderer.Interlock.cs; VITASHARP_FETCH_INTERLOCK=0 turns it off)
        PixelInterlock = !RasterizationOrderColor && Has(GpuFeature.FragmentShaderPixelInterlock) && Has(GpuFeature.FragmentStoresAndAtomics)
            && Environment.GetEnvironmentVariable(EnvVars.FetchInterlock)?.Trim() != "0";
        // MSAA scenes too when the device has sample interlock and multisampled storage images
        SampleInterlock = PixelInterlock && Has(GpuFeature.FragmentShaderSampleInterlock) && Has(GpuFeature.ShaderStorageImageMultisample);
        StorageImageMultisample = SampleInterlock;
        var fInterlock = new PhysicalDeviceFragmentShaderInterlockFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceFragmentShaderInterlockFeaturesExt,
            FragmentShaderPixelInterlock = true,
            FragmentShaderSampleInterlock = SampleInterlock,
            PNext = featureTail,
        };
        if (PixelInterlock)
        {
            featureTail = &fInterlock;
        }

        Caps.PixelInterlockEnabled = PixelInterlock;
        Caps.SampleInterlockEnabled = SampleInterlock;
        // dynamic rendering only where the renderer uses it; a Vulkan 1.1 device (or the adreno-vk11 profile) gets no
        // 1.2/1.3 feature structs at all, and mirror-clamp-to-edge through its extension
        bool chain13 = Has(GpuFeature.DynamicRendering) && !Caps.Has(GpuQuirk.RenderPasses);
        bool chain12 = api >= Vk.Version12 && profile != GpuProfile.AdrenoVulkan11;
        bool mirrorExt = !chain12 && SamplerMirrorClampToEdge && devExts.Contains(MirrorClampExtension);
        if (!chain12 && !mirrorExt)
        {
            SamplerMirrorClampToEdge = false;
            Formats.MirrorClampToEdgeSupported = false;
        }
        UsesDynamicRendering = chain13;
        var f13 = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            DynamicRendering = true,
            Synchronization2 = true,
            PNext = featureTail
        };
        var f12 = new PhysicalDeviceVulkan12Features
        {
            SType = StructureType.PhysicalDeviceVulkan12Features,
            PNext = chain13 ? &f13 : featureTail,
            SamplerMirrorClampToEdge = SamplerMirrorClampToEdge
        };
        void* featureChain = chain12 ? &f12 : chain13 ? &f13 : featureTail;
        // VK_KHR_portability_subset must be enabled when present, and each of its features must be enabled to be used:
        // enable whatever the device has, then degrade where the renderer depends on a missing one
        PhysicalDevicePortabilitySubsetFeaturesKHR fPortability = hasPortability with
        {
            PNext = featureChain
        };
        var feats = new PhysicalDeviceFeatures
        {
            SamplerAnisotropy = Has(GpuFeature.SamplerAnisotropy),
            FillModeNonSolid = Has(GpuFeature.FillModeNonSolid),
            WideLines = Has(GpuFeature.WideLines),
            // a patched driver samples BCn without the feature (it still reports none, so it is not enabled)
            TextureCompressionBC = supported2.Features.TextureCompressionBC && Has(GpuFeature.TextureCompressionBC),
            // BC/PVRTC transcoded to ASTC 4x4 on GPUs without BCn (AstcTranscoder)
            TextureCompressionAstcLdr = supported2.Features.TextureCompressionAstcLdr && Has(GpuFeature.TextureCompressionAstc),
            ShaderStorageImageWriteWithoutFormat = Has(GpuFeature.ShaderStorageImageWriteWithoutFormat),
            IndependentBlend = Has(GpuFeature.IndependentBlend),
            DepthBiasClamp = Has(GpuFeature.DepthBiasClamp),
            FragmentStoresAndAtomics = supported2.Features.FragmentStoresAndAtomics,
            // the multisampled image as the storage image of sample-interlock draws (VulkanRenderer.Interlock.cs)
            ShaderStorageImageMultisample = StorageImageMultisample,
            // programs that store to memory (ShaderGenerator.VertexStores)
            VertexPipelineStoresAndAtomics = supported2.Features.VertexPipelineStoresAndAtomics,
            OcclusionQueryPrecise = Has(GpuFeature.OcclusionQueryPrecise),
            // the F8 capture's clipping/fragment counts per scene (VulkanRenderer.ClipStats.cs); no effect on rendering
            PipelineStatisticsQuery = supported2.Features.PipelineStatisticsQuery,
            DepthClamp = Has(GpuFeature.DepthClamp),
            // without it the GXM far plane is clipped by the hardware (no depth clamp) or in the fragment shader
            // (GpuQuirk.FarPlaneDiscard)
            ShaderClipDistance = Has(GpuFeature.ShaderClipDistance),
            SampleRateShading = Has(GpuFeature.SampleRateShading),
            // the PSP GE's logic ops (GeVulkanRasterizer)
            LogicOp = Has(GpuFeature.LogicOp),
        };
        OcclusionQueryPrecise = Has(GpuFeature.OcclusionQueryPrecise);
        PipelineStatisticsQuery = feats.PipelineStatisticsQuery;
        LogicOp = feats.LogicOp;
        VertexStores = feats.VertexPipelineStoresAndAtomics;
        FragmentStores = feats.FragmentStoresAndAtomics;
        // GXM clips at the near plane: depth clamp stays off (see DepthClamp), except for programs that write their own
        // depth (see FragmentDepthClamp)
        DepthClamp = false;
        FragmentDepthClamp = Has(GpuFeature.DepthClamp);
        TextureCompressionBC = Has(GpuFeature.TextureCompressionBC);
        FillModeNonSolid = Has(GpuFeature.FillModeNonSolid);
        WideLines = Has(GpuFeature.WideLines);
        SampleRateShading = Has(GpuFeature.SampleRateShading);
        Timestamps = Has(GpuFeature.Timestamps);
        if (portability)
        {
            ApplyPortabilityLimits(hasPortability, ref feats);
        }

        TriangleFansAsLists = TriangleFanIndices.DrawAsLists(portability, !portability || hasPortability.TriangleFans);
        if (TriangleFansAsLists)
        {
            Log.Info("Vulkan triangle fans: drawn as triangle lists (index rewrite on upload)");
        }

        var exts = new List<string>();
        if (present)
        {
            exts.Add(KhrSwapchain.ExtensionName);
        }

        // when the frames reached the screen (VulkanRenderer.PresentTiming.cs); Android only: nothing changes elsewhere
        DisplayTiming = present && OperatingSystem.IsAndroid() && devExts.Contains(DisplayTimingExtension);
        if (DisplayTiming)
        {
            exts.Add(DisplayTimingExtension);
        }

        if (portability)
        {
            exts.Add(PortabilitySubset);
        }
        // per-heap budget and this process's usage (VRAM logs, eviction under memory pressure)
        MemoryBudgetSupported = Has(GpuFeature.MemoryBudget);
        if (MemoryBudgetSupported)
        {
            exts.Add(MemoryBudgetExtension);
        }

        if (RasterizationOrderColor)
        {
            exts.Add(roaaName!);
        }

        if (PixelInterlock)
        {
            exts.Add(InterlockExt);
        }

        if (mirrorExt)
        {
            exts.Add(MirrorClampExtension);
        }

        if (MultisampledRenderToSingleSampled)
        {
            exts.Add(RtssExtension);
            Log.Info($"[boot] {RtssExtension}: multisampled scenes render to the single-sampled surface (VITASHARP_MSAA_RTSS=1)");
        }
        // LOAD_OP_NONE / STORE_OP_NONE: an attachment no draw of a rendering uses keeps its memory without tile traffic
        string? noneExt = devExts.Contains("VK_KHR_load_store_op_none") ? "VK_KHR_load_store_op_none" : devExts.Contains("VK_EXT_load_store_op_none") ? "VK_EXT_load_store_op_none" : null;
        LoadStoreOpNone = noneExt != null;
        if (noneExt != null)
        {
            exts.Add(noneExt);
        }
        // VITASHARP_AFBC_LOG=1: the driver reports whether render targets are framebuffer-compressed (Mali AFBC)
        CompressionQuery = Environment.GetEnvironmentVariable(EnvVars.AfbcLog) == "1" && devExts.Contains(CompressionControlExtension);
        if (CompressionQuery)
        {
            exts.Add(CompressionControlExtension);
        }
        else if (Environment.GetEnvironmentVariable(EnvVars.AfbcLog) == "1")
        {
            Log.Info($"[afbc] {CompressionControlExtension} not supported: compression cannot be queried");
        }

        // graphics pipeline libraries (VulkanRenderer.PipelineLibrary.cs): with dynamic rendering and the extended
        // dynamic state only, where no quirk keeps whole pipelines
        void* deviceChain = portability ? &fPortability : featureChain;
        GraphicsPipelineLibrary = chain13 && Has(GpuFeature.GraphicsPipelineLibrary) && Has(GpuFeature.ExtendedDynamicState)
            && !Caps.Has(GpuQuirk.AvoidPipelineLibrary) && !Caps.Has(GpuQuirk.StaticExtendedDynamicState) && !Caps.Has(GpuQuirk.StaticDepthBiasEnable);
        var fGpl = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT
        {
            SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt,
            GraphicsPipelineLibrary = true,
            PNext = deviceChain,
        };
        if (GraphicsPipelineLibrary)
        {
            exts.Add(PipelineLibraryExtension);
            exts.Add(GraphicsPipelineLibraryExtension);
            deviceChain = &fGpl;
        }

        byte** extPtrs = (byte**)SilkMarshal.StringArrayToPtr(exts);
        var dci = new DeviceCreateInfo
        {
            SType = StructureType.DeviceCreateInfo,
            PNext = deviceChain,
            QueueCreateInfoCount = 1,
            PQueueCreateInfos = &qci,
            PEnabledFeatures = &feats,
            EnabledExtensionCount = (uint)exts.Count,
            PpEnabledExtensionNames = extPtrs,
        };
        Vk.CreateDevice(Physical, in dci, null, out Device).Ok("vkCreateDevice");
        SilkMarshal.Free((nint)extPtrs);
        Vk.GetDeviceQueue(Device, QueueFamily, 0, out Queue);
        if (queueCount > 1)
        {
            Vk.GetDeviceQueue(Device, QueueFamily, 1, out SecondaryQueue);
        }

        if (queueCount > 2)
        {
            Vk.GetDeviceQueue(Device, QueueFamily, 2, out _thirdQueue);
        }

        if (present)
        {
            Vk.TryGetDeviceExtension(Instance, Device, out KhrSwapchain khrSwapchain);
            SwapchainExt = khrSwapchain;
        }

        if (DisplayTiming)
        {
            _getPastPresentationTiming = (delegate* unmanaged<Device, SwapchainKHR, uint*, PastPresentationTimingGOOGLE*, Result>)(nint)Vk.GetDeviceProcAddr(Device, "vkGetPastPresentationTimingGOOGLE");
            _getRefreshCycleDuration = (delegate* unmanaged<Device, SwapchainKHR, RefreshCycleDurationGOOGLE*, Result>)(nint)Vk.GetDeviceProcAddr(Device, "vkGetRefreshCycleDurationGOOGLE");
            DisplayTiming = _getPastPresentationTiming != null && _getRefreshCycleDuration != null;
        }

        // capabilities and active quirks, once at startup (also in the F10 capture's info.txt)
        foreach (string line in Caps.Describe().Split('\n'))
        {
            Log.Info(line);
        }
    }

    public bool TextureCompressionBC, FillModeNonSolid, WideLines, OcclusionQueryPrecise, SamplerMirrorClampToEdge;

    private const string DisplayTimingExtension = "VK_GOOGLE_display_timing";
    private delegate* unmanaged<Device, SwapchainKHR, uint*, PastPresentationTimingGOOGLE*, Result> _getPastPresentationTiming;
    private delegate* unmanaged<Device, SwapchainKHR, RefreshCycleDurationGOOGLE*, Result> _getRefreshCycleDuration;

    /// <summary>VK_GOOGLE_display_timing is enabled: the presents can be followed to the screen.</summary>
    public bool DisplayTiming { get; private set; }

    /// <summary>vkGetPastPresentationTimingGOOGLE (<see cref="DisplayTiming"/> only).</summary>
    internal Result GetPastPresentationTiming(Device device, SwapchainKHR swapchain, uint* count, PastPresentationTimingGOOGLE* timings) =>
        _getPastPresentationTiming(device, swapchain, count, timings);

    /// <summary>vkGetRefreshCycleDurationGOOGLE, nanoseconds (<see cref="DisplayTiming"/> only).</summary>
    internal Result GetRefreshCycleDuration(Device device, SwapchainKHR swapchain, out ulong nanoseconds)
    {
        RefreshCycleDurationGOOGLE duration;
        Result result = _getRefreshCycleDuration(device, swapchain, &duration);
        nanoseconds = duration.RefreshDuration;
        return result;
    }

    /// <summary>The logicOp feature is enabled (the PSP GE's logic ops).</summary>
    public bool LogicOp;
    /// <summary>The pipelineStatisticsQuery feature is enabled (VulkanRenderer.ClipStats.cs).</summary>
    public bool PipelineStatisticsQuery;
    /// <summary>vertexPipelineStoresAndAtomics / fragmentStoresAndAtomics are enabled (shader memory stores).</summary>
    public bool VertexStores, FragmentStores;
    /// <summary>dynamicRendering is enabled and used; false: every rendering is a render pass (GpuQuirk.RenderPasses).</summary>
    public bool UsesDynamicRendering;
    /// <summary>sampleRateShading: fragment shaders that read the framebuffer in a multisampled scene run per sample
    /// (as GXM's NATIVECOLOR_MSAA programs do). Without it they read sample 0 and their output covers the pixel.</summary>
    public bool SampleRateShading;
    /// <summary>Timestamp queries on the graphics queue (PERF gpu line).</summary>
    public bool Timestamps;
    private SampleCountFlags _sampleCountMask = (SampleCountFlags)0x7F;

    /// <summary>Sample counts usable for an attachment of <paramref name="format"/> with <paramref name="usage"/>
    /// (image format properties, mutable views allowed).</summary>
    public SampleCountFlags ImageSampleCounts(Format format, ImageUsageFlags usage, ImageCreateFlags flags = ImageCreateFlags.CreateMutableFormatBit)
    {
        Result r = Vk.GetPhysicalDeviceImageFormatProperties(Physical, format, ImageType.Type2D, ImageTiling.Optimal, usage, flags, out ImageFormatProperties props);
        return r == Result.Success ? props.SampleCounts & _sampleCountMask : SampleCountFlags.Count1Bit;
    }
    /// <summary>Whether pipelines enable depthClamp. Off: GXM clips at the near plane like the hardware clip does. Until
    /// 08/11/2026 it was on ("GXM does not clip at the near plane", fragments in front of it at depth 0): in The Amazing
    /// Spider-Man an invisible depth-writing quad parked at the camera (vertices between the eye and the near plane)
    /// then wrote depth 0 over the lower half of the screen, and the loading screen's text and hints and the pause
    /// menu below the middle of the screen failed the depth test; the console shows them (and Vita3K clips too). The
    /// Killzone fix that introduced it (3dee370) needed affine depth, which the near clip keeps.</summary>
    public bool DepthClamp;

    /// <summary>Whether the pipelines of fragment programs that write their own depth (DEPTHF: gl_FragDepth) enable
    /// depthClamp, so they are not clipped at the near plane (05/12/2026). Zero Time Dilemma draws its 3D scenes with a
    /// GL-style logarithmic depth: the vertex z is w * (2 * ld - 1), negative for everything near the camera, and the
    /// fragment program writes the real depth ld with DEPTHF. Clipped at z &lt; 0 (DepthClamp off) the whole room
    /// disappeared and only the subtitles were left. Only those pipelines change: every other program keeps the near
    /// clip of The Amazing Spider-Man fix. The far plane stays clipped by the vertex shader's clip distance (or the
    /// GpuQuirk.FarPlaneDiscard discard); without either (Mali) those fragment programs discard beyond it
    /// (ShaderGenerator.FragmentClipFar). Vita3K clamps z instead of clipping it for every program (spirv_recompiler.cpp,
    /// make_vert_finalize_function: max(z, 0) per vertex).</summary>
    public bool FragmentDepthClamp;

    /// <summary>True on a portability-subset implementation (MoltenVK) that reports no triangle fan support.</summary>
    public bool TriangleFansUnsupported;

    /// <summary>GXM triangle fans are drawn as triangle lists on this device (<see cref="TriangleFanIndices"/>): it
    /// has no fan support, or it is a portability-subset layer whose fans are an emulation of its own (MoltenVK's
    /// compute-pass index rewrite drew nothing on the macOS CI runner).</summary>
    public bool TriangleFansAsLists;

    /// <summary>
    /// MoltenVK reports what Metal cannot do through VkPhysicalDevicePortabilitySubsetFeaturesKHR. The renderer's
    /// dependencies on it are handled here, so the draw code needs no Metal-specific paths:
    ///  - samplerMipLodBias: Metal samplers have no LOD bias; the bias limit is forced to 0, so the existing clamp of
    ///    the GXM sampler bias yields 0 (textures may look slightly blurrier/sharper than on hardware);
    ///  - pointPolygons: GXM point fill mode would be invalid; polygon modes fall back to fill;
    ///  - triangleFans: GXM fans are drawn as lists (TriangleFansAsLists, also when the layer reports them emulated);
    ///  - separateStencilMaskRef, constantAlphaColorBlendFactors: logged (no fallback yet).
    /// Geometry/tessellation shaders and 64-bit floats are not used by the renderer.
    /// </summary>
    private void ApplyPortabilityLimits(in PhysicalDevicePortabilitySubsetFeaturesKHR physicalDevicePortabilitySubsetFeaturesKHR, ref PhysicalDeviceFeatures feats)
    {
        var missing = new List<string>();
        if (!physicalDevicePortabilitySubsetFeaturesKHR.SamplerMipLodBias)
        {
            Properties.Limits.MaxSamplerLodBias = 0;
            missing.Add("samplerMipLodBias (sampler LOD bias ignored)");
        }
        if (!physicalDevicePortabilitySubsetFeaturesKHR.PointPolygons)
        {
            FillModeNonSolid = false;
            feats.FillModeNonSolid = false;
            missing.Add("pointPolygons (wireframe/point fill drawn filled)");
        }
        if (!physicalDevicePortabilitySubsetFeaturesKHR.TriangleFans)
        {
            TriangleFansUnsupported = true;
            missing.Add("triangleFans");
        }
        if (!physicalDevicePortabilitySubsetFeaturesKHR.SeparateStencilMaskRef)
        {
            missing.Add("separateStencilMaskRef");
        }

        if (!physicalDevicePortabilitySubsetFeaturesKHR.ConstantAlphaColorBlendFactors)
        {
            missing.Add("constantAlphaColorBlendFactors");
        }

        if (!physicalDevicePortabilitySubsetFeaturesKHR.ImageViewFormatSwizzle)
        {
            missing.Add("imageViewFormatSwizzle");
        }

        if (!physicalDevicePortabilitySubsetFeaturesKHR.ImageViewFormatReinterpretation)
        {
            missing.Add("imageViewFormatReinterpretation");
        }

        if (!physicalDevicePortabilitySubsetFeaturesKHR.MutableComparisonSamplers)
        {
            missing.Add("mutableComparisonSamplers");
        }

        Log.Info($"Vulkan portability subset (MoltenVK) on {DeviceName}; missing: {(missing.Count == 0 ? "nothing" : string.Join(", ", missing))}");
    }

    private Format PickDepthFormat()
    {
        // D24S8 matches the Vita's S8D24 surfaces bit for bit, so depth can be copied back into guest layout
        foreach (Format f in new[] { Format.D24UnormS8Uint, Format.D32SfloatS8Uint })
        {
            Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
            const FormatFeatureFlags Need = FormatFeatureFlags.DepthStencilAttachmentBit | FormatFeatureFlags.TransferSrcBit;
            if ((props.OptimalTilingFeatures & Need) == Need)
            {
                return f;
            }
        }
        return Format.D32SfloatS8Uint;
    }

    /// <summary>Optimal-tiling support of a format for the capability report: S sampled, C colour attachment, B blend,
    /// D depth/stencil attachment, "-" none.</summary>
    private string FormatSupport(Format f)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        FormatFeatureFlags formatFeatureFlags = props.OptimalTilingFeatures;
        string s = ((formatFeatureFlags & FormatFeatureFlags.SampledImageBit) != 0 ? "S" : "") + ((formatFeatureFlags & FormatFeatureFlags.ColorAttachmentBit) != 0 ? "C" : "")
                + ((formatFeatureFlags & FormatFeatureFlags.ColorAttachmentBlendBit) != 0 ? "B" : "") + ((formatFeatureFlags & FormatFeatureFlags.DepthStencilAttachmentBit) != 0 ? "D" : "");
        return s.Length == 0 ? "-" : s;
    }

    public bool SupportsVertexFormat(Format f)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        return (props.BufferFeatures & FormatFeatureFlags.VertexBufferBit) != 0;
    }

    /// <summary>The format has <paramref name="feature"/> with optimal tiling.</summary>
    public bool SupportsOptimalFeature(Format f, FormatFeatureFlags feature)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        return (props.OptimalTilingFeatures & feature) != 0;
    }

    public bool SupportsSampled(Format f)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        return (props.OptimalTilingFeatures & FormatFeatureFlags.SampledImageBit) != 0;
    }

    public bool SupportsColorAttachment(Format f)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        return (props.OptimalTilingFeatures & FormatFeatureFlags.ColorAttachmentBlendBit) != 0;
    }

    /// <summary>Colour attachment without blending (integer formats never blend).</summary>
    public bool SupportsUnblendedColorAttachment(Format f)
    {
        Vk.GetPhysicalDeviceFormatProperties(Physical, f, out FormatProperties props);
        return (props.OptimalTilingFeatures & FormatFeatureFlags.ColorAttachmentBit) != 0;
    }

    public uint FindMemoryType(uint typeBits, MemoryPropertyFlags flags)
    {
        for (int i = 0; i < MemoryProperties.MemoryTypeCount; i++)
        {
            if ((typeBits & (1u << i)) != 0 && (MemoryProperties.MemoryTypes[i].PropertyFlags & flags) == flags)
            {
                return (uint)i;
            }
        }

        throw new InvalidOperationException($"No memory type for {flags}");
    }

    /// <summary>
    /// A host buffer the CPU reads after the GPU wrote it (render-target writebacks): cached memory first, coherent if a
    /// cached type is, else non-coherent (the reader then invalidates, <see cref="InvalidateMapped"/>). Uncached
    /// coherent memory is the last resort: CPU reads from it are an order of magnitude slower (Mali: a 1 MB
    /// writeback per frame took 20 ms on a Helio G99). <paramref name="coherent"/> says what the buffer got.
    /// </summary>
    public (Buffer Buffer, DeviceMemory Memory, nint Mapped) CreateReadbackBuffer(ulong size, BufferUsageFlags usage, MemCat category, out bool coherent)
    {
        var bci = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = size, Usage = usage, SharingMode = SharingMode.Exclusive };
        Vk.CreateBuffer(Device, in bci, null, out Buffer buf).Ok("vkCreateBuffer");
        try
        {
            Vk.GetBufferMemoryRequirements(Device, buf, out MemoryRequirements req);
            uint type;
            const MemoryPropertyFlags Visible = MemoryPropertyFlags.HostVisibleBit, Coherent = MemoryPropertyFlags.HostCoherentBit, Cached = MemoryPropertyFlags.HostCachedBit;
            if (TryFindMemoryType(req.MemoryTypeBits, Visible | Coherent | Cached, out type))
            {
                coherent = true;
            }
            else if (TryFindMemoryType(req.MemoryTypeBits, Visible | Cached, out type))
            {
                coherent = false;
            }
            else
            {
                type = FindMemoryType(req.MemoryTypeBits, Visible | Coherent);
                coherent = true;
            }
            if (!_readbackTypeLogged)
            {
                _readbackTypeLogged = true;
                Log.Info($"Readback buffers: memory type {type} ({MemoryProperties.MemoryTypes[(int)type].PropertyFlags})");
            }
            DeviceMemory mem = AllocateMemory(req.Size, type, category, "vkAllocateMemory(readback buffer)");
            Vk.BindBufferMemory(Device, buf, mem, 0);
            void* p;
            Result r = Vk.MapMemory(Device, mem, 0, size, 0, &p);
            if (r != Result.Success)
            {
                FreeMemory(mem);
                r.Ok("vkMapMemory");
            }
            return (buf, mem, (nint)p);
        }
        catch
        {
            Vk.DestroyBuffer(Device, buf, null);
            throw;
        }
    }

    private bool _readbackTypeLogged;

    /// <summary>Makes GPU writes to non-coherent mapped memory visible to the CPU (after the fence that covers them).</summary>
    public void InvalidateMapped(DeviceMemory memory)
    {
        var range = new MappedMemoryRange { SType = StructureType.MappedMemoryRange, Memory = memory, Offset = 0, Size = Vk.WholeSize };
        Vk.InvalidateMappedMemoryRanges(Device, 1, in range);
    }

    private bool TryFindMemoryType(uint typeBits, MemoryPropertyFlags flags, out uint type) =>
        TryFindMemoryType(MemoryProperties, typeBits, flags, out type);

    /// <summary>The first memory type of <paramref name="typeBits"/> with all of <paramref name="flags"/>.</summary>
    internal static bool TryFindMemoryType(in PhysicalDeviceMemoryProperties properties, uint typeBits, MemoryPropertyFlags flags, out uint type)
    {
        for (int i = 0; i < properties.MemoryTypeCount; i++)
        {
            if ((typeBits & (1u << i)) != 0 && (properties.MemoryTypes[i].PropertyFlags & flags) == flags)
            {
                type = (uint)i;
                return true;
            }
        }

        type = 0;
        return false;
    }

    /// <summary>
    /// The memory type of a host buffer the CPU writes: cached and coherent when the device has it, else coherent. A
    /// device without the cached coherent type (common on mobile and some desktop drivers) takes the second choice
    /// directly: the first lookup failing used to throw and catch an exception on every host buffer created.
    /// </summary>
    internal static uint HostBufferMemoryType(in PhysicalDeviceMemoryProperties properties, uint typeBits)
    {
        const MemoryPropertyFlags Visible = MemoryPropertyFlags.HostVisibleBit;
        const MemoryPropertyFlags Coherent = MemoryPropertyFlags.HostCoherentBit;
        const MemoryPropertyFlags Cached = MemoryPropertyFlags.HostCachedBit;
        if (TryFindMemoryType(properties, typeBits, Visible | Coherent | Cached, out uint type)
            || TryFindMemoryType(properties, typeBits, Visible | Coherent, out type))
        {
            return type;
        }

        throw new InvalidOperationException($"No memory type for {Visible | Coherent}");
    }

    /// <param name="reclaim">On out-of-memory the renderer may free memory and the allocation is retried (the
    /// renderer's threads only: the GE of the compat core passes false).</param>
    public (Buffer Buffer, DeviceMemory Memory, nint Mapped) CreateHostBuffer(ulong size, BufferUsageFlags usage, MemCat category, bool reclaim = true)
    {
        var bci = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = size, Usage = usage, SharingMode = SharingMode.Exclusive };
        Vk.CreateBuffer(Device, in bci, null, out Buffer buf).Ok("vkCreateBuffer");
        try
        {
            Vk.GetBufferMemoryRequirements(Device, buf, out MemoryRequirements req);
            uint type = HostBufferMemoryType(MemoryProperties, req.MemoryTypeBits);
            DeviceMemory mem = AllocateMemory(req.Size, type, category, "vkAllocateMemory(host buffer)", reclaim);
            Vk.BindBufferMemory(Device, buf, mem, 0);
            void* p;
            Result r = Vk.MapMemory(Device, mem, 0, size, 0, &p);
            if (r != Result.Success)
            {
                FreeMemory(mem);
                r.Ok("vkMapMemory");
            }
            return (buf, mem, (nint)p);
        }
        catch
        {
            Vk.DestroyBuffer(Device, buf, null);
            throw;
        }
    }

    public (Buffer Buffer, DeviceMemory Memory) CreateDeviceBuffer(ulong size, BufferUsageFlags usage, MemCat category)
    {
        var bci = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = size, Usage = usage, SharingMode = SharingMode.Exclusive };
        Vk.CreateBuffer(Device, in bci, null, out Buffer buf).Ok("vkCreateBuffer");
        try
        {
            Vk.GetBufferMemoryRequirements(Device, buf, out MemoryRequirements req);
            DeviceMemory mem = AllocateMemory(req.Size, FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit), category, "vkAllocateMemory(device buffer)");
            Vk.BindBufferMemory(Device, buf, mem, 0);
            return (buf, mem);
        }
        catch
        {
            Vk.DestroyBuffer(Device, buf, null);
            throw;
        }
    }

    public void DestroyBuffer(Buffer b, DeviceMemory m)
    {
        Vk.DestroyBuffer(Device, b, null);
        FreeMemory(m);
    }

    // =================================================================== memory accounting and budget

    private const string MemoryBudgetExtension = "VK_EXT_memory_budget";
    private const string GraphicsPipelineLibraryExtension = "VK_EXT_graphics_pipeline_library";
    private const string PipelineLibraryExtension = "VK_KHR_pipeline_library";

    /// <summary>VK_EXT_graphics_pipeline_library is enabled: first-use pipelines are linked from shader libraries
    /// (VulkanRenderer.PipelineLibrary.cs). Needs the device to report graphicsPipelineLibraryFastLinking, dynamic
    /// rendering and the extended dynamic state; false on drivers without the extension (MoltenVK, Dozen, most phone
    /// drivers) and where <see cref="GpuQuirk.AvoidPipelineLibrary"/> applies.</summary>
    public bool GraphicsPipelineLibrary;

    /// <summary>The device has VK_EXT_graphics_pipeline_library (and VK_KHR_pipeline_library) with the feature and
    /// fast linking (DXVK uses the extension only then: without fast linking a link may compile the whole pipeline).</summary>
    private bool QueryPipelineLibrary(HashSet<string> devExts)
    {
        if (!devExts.Contains(GraphicsPipelineLibraryExtension) || !devExts.Contains(PipelineLibraryExtension))
        {
            return false;
        }

        var features = new PhysicalDeviceGraphicsPipelineLibraryFeaturesEXT { SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryFeaturesExt };
        var features2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &features };
        Vk.GetPhysicalDeviceFeatures2(Physical, &features2);
        var properties = new PhysicalDeviceGraphicsPipelineLibraryPropertiesEXT { SType = StructureType.PhysicalDeviceGraphicsPipelineLibraryPropertiesExt };
        var properties2 = new PhysicalDeviceProperties2 { SType = StructureType.PhysicalDeviceProperties2, PNext = &properties };
        Vk.GetPhysicalDeviceProperties2(Physical, &properties2);
        return features.GraphicsPipelineLibrary && properties.GraphicsPipelineLibraryFastLinking;
    }
    private const string CompressionControlExtension = "VK_EXT_image_compression_control";

    private const string RtssExtension = "VK_EXT_multisampled_render_to_single_sampled";

    /// <summary>VK_EXT_multisampled_render_to_single_sampled is enabled with its feature (VITASHARP_MSAA_RTSS=1 only).</summary>
    public bool MultisampledRenderToSingleSampled;

    private bool QueryRtss()
    {
        var rtss = new PhysicalDeviceMultisampledRenderToSingleSampledFeaturesEXT { SType = StructureType.PhysicalDeviceMultisampledRenderToSingleSampledFeaturesExt };
        var features2 = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &rtss };
        Vk.GetPhysicalDeviceFeatures2(Physical, &features2);
        return rtss.MultisampledRenderToSingleSampled;
    }

    /// <summary>VK_KHR/EXT_load_store_op_none is enabled (AttachmentLoadOp/StoreOp NONE).</summary>
    public bool LoadStoreOpNone;

    /// <summary>VK_EXT_image_compression_control is enabled to query render targets' compression (VITASHARP_AFBC_LOG).</summary>
    public bool CompressionQuery;

    /// <summary>The compression the driver applied to an image's first subresource (VITASHARP_AFBC_LOG), or null.</summary>
    public string? ImageCompression(Image image, ImageAspectFlags aspect)
    {
        if (!CompressionQuery || !Vk.TryGetDeviceExtension(Instance, Device, out ExtImageCompressionControl ext))
        {
            return null;
        }

        var cp = new ImageCompressionPropertiesEXT { SType = StructureType.ImageCompressionPropertiesExt };
        var layout = new SubresourceLayout2 { SType = StructureType.SubresourceLayout2, PNext = &cp };
        var sub = new ImageSubresource2 { SType = StructureType.ImageSubresource2, ImageSubresource = new ImageSubresource(aspect, 0, 0) };
        ext.GetImageSubresourceLayout2(Device, image, &sub, &layout);
        return $"{cp.ImageCompressionFlags} fixed-rate {cp.ImageCompressionFixedRateFlags}";
    }
    private const string MirrorClampExtension = "VK_KHR_sampler_mirror_clamp_to_edge";
    /// <summary>VITASHARP_GPU_DEVICE: index or part of the name of the physical device to use (default: the best one).</summary>
    private static readonly string? s_deviceFilter = Environment.GetEnvironmentVariable(EnvVars.GpuDevice) is { Length: > 0 } s ? s.Trim() : null;
    /// <summary>VK_EXT_memory_budget is enabled: <see cref="Heaps"/> reports per-heap budgets and this process's usage.</summary>
    public bool MemoryBudgetSupported;

    /// <summary>
    /// Test switch VITASHARP_VRAM_BUDGET_MB=N: the renderer may hold at most N MB of device-local memory (image pool
    /// pages + device buffers). An allocation beyond it fails as ErrorOutOfDeviceMemory without reaching the driver,
    /// which exercises the eviction path on any GPU. 0 = no cap.
    /// </summary>
    public readonly ulong BudgetCap = ParseBudgetCap(Environment.GetEnvironmentVariable(EnvVars.VramBudgetMb));

    private static ulong ParseBudgetCap(string? s) => ulong.TryParse(s?.Trim(), out ulong mb) && mb > 0 ? mb << 20 : 0;

    public const int MemCats = (int)MemCat.Other + 1;
    private readonly long[] _poolUsed = new long[MemCats];      // image pool sub-allocations (device-local)
    private readonly long[] _directDevice = new long[MemCats];  // whole allocations in device-local heaps
    private readonly long[] _directHost = new long[MemCats];    // whole allocations in host heaps
    private long _poolPages, _peakDevice, _peakHost, _failures, _capRefusals;
    /// <summary>Bit per memory heap the renderer has allocated device-local memory in (<see cref="DevicePressure"/>).</summary>
    private uint _deviceHeapMask;

    /// <summary>The heaps the renderer has allocated device-local memory in, one bit per heap index.</summary>
    public uint DeviceHeapMask => Volatile.Read(ref _deviceHeapMask);
    private readonly Dictionary<ulong, (ulong Size, MemCat Cat, bool Device, bool Pooled)> _allocations = new();

    /// <summary>
    /// Called when an allocation failed with an out-of-memory error: frees memory the renderer can recreate (level 0:
    /// caches not used recently; level 1: everything not used by the frame being recorded) and returns whether
    /// anything was freed, so the allocation is retried. Runs on the allocating (GPU worker) thread.
    /// </summary>
    public Func<ulong, bool, int, bool>? Reclaim;
    public const int ReclaimLevels = 2;
    /// <summary>Text appended to allocation failures (budgets and what the renderer holds by category).</summary>
    public Func<string>? DescribeMemory;

    public bool IsDeviceLocal(uint type) => (MemoryProperties.MemoryTypes[(int)type].PropertyFlags & MemoryPropertyFlags.DeviceLocalBit) != 0;

    /// <summary>Device-local memory the renderer holds (image pool pages + device buffers).</summary>
    public long DeviceBytes
    {
        get
        {
            long sum = Volatile.Read(ref _poolPages);
            for (int i = 0; i < MemCats; i++)
            {
                sum += Volatile.Read(ref _directDevice[i]);
            }

            return sum;
        }
    }

    public long HostBytes
    {
        get
        {
            long sum = 0;
            for (int i = 0; i < MemCats; i++)
            {
                sum += Volatile.Read(ref _directHost[i]);
            }

            return sum;
        }
    }

    public long PoolPageBytes => Volatile.Read(ref _poolPages);
    public long PeakDeviceBytes => Volatile.Read(ref _peakDevice);
    public long PeakHostBytes => Volatile.Read(ref _peakHost);
    public long AllocationFailures => Volatile.Read(ref _failures);
    public long CapRefusals => Volatile.Read(ref _capRefusals);

    /// <summary>Bytes the renderer holds for <paramref name="category"/>: device-local (pool sub-allocations + device buffers) and host.</summary>
    public (long Device, long Host) CategoryBytes(MemCat category) =>
        (Volatile.Read(ref _poolUsed[(int)category]) + Volatile.Read(ref _directDevice[(int)category]), Volatile.Read(ref _directHost[(int)category]));

    internal void PoolAccount(MemCat category, long delta) => Interlocked.Add(ref _poolUsed[(int)category], delta);

    /// <summary>One vkAllocateMemory with accounting; the budget cap refuses device-local allocations past it. No eviction.</summary>
    public Result TryAllocateMemory(ulong size, uint type, MemCat category, bool pooled, out DeviceMemory mem)
    {
        mem = default;
        bool device = IsDeviceLocal(type);
        if (device && BudgetCap > 0 && (ulong)DeviceBytes + size > BudgetCap)
        {
            Interlocked.Increment(ref _capRefusals);
            return Result.ErrorOutOfDeviceMemory;
        }
        var mai = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo, AllocationSize = size, MemoryTypeIndex = type };
        Result r = Vk.AllocateMemory(Device, in mai, null, out mem);
        if (r != Result.Success)
        {
            return r;
        }

        lock (_allocations)
        {
            _allocations[mem.Handle] = (size, category, device, pooled);
        }

        if (pooled)
        {
            Interlocked.Add(ref _poolPages, (long)size);
        }
        else if (device)
        {
            Interlocked.Add(ref _directDevice[(int)category], (long)size);
        }
        else
        {
            Interlocked.Add(ref _directHost[(int)category], (long)size);
        }

        if (device)
        {
            int heapIndex = (int)MemoryProperties.MemoryTypes[(int)type].HeapIndex;
            if (heapIndex < 32)
            {
                Interlocked.Or(ref _deviceHeapMask, 1u << heapIndex);
            }

            long d = DeviceBytes;
            if (d > _peakDevice)
            {
                _peakDevice = d;
            }
        }
        else
        {
            long h = HostBytes;
            if (h > _peakHost)
            {
                _peakHost = h;
            }
        }
        return r;
    }

    /// <summary>vkAllocateMemory for a whole buffer: on out-of-memory the renderer reclaims memory and it is retried;
    /// throws <see cref="VkOutOfMemoryException"/> when nothing helped.</summary>
    public DeviceMemory AllocateMemory(ulong size, uint type, MemCat category, string what, bool reclaim = true)
    {
        Result r = TryAllocateMemory(size, type, category, false, out DeviceMemory mem);
        if (r == Result.Success)
        {
            return mem;
        }

        if (!VkCheck.IsOutOfMemory(r))
        {
            throw new InvalidOperationException($"Vulkan {what} failed: {r}");
        }

        for (int level = 0; reclaim && level < ReclaimLevels && !ReclaimHopeless(size); level++)
        {
            if (Reclaim?.Invoke(size, IsDeviceLocal(type), level) != true)
            {
                continue;
            }

            r = TryAllocateMemory(size, type, category, false, out mem);
            if (r == Result.Success)
            {
                return mem;
            }
        }
        if (reclaim)
        {
            MarkHopeless(size);
        }

        throw OutOfMemory(r, what, size, category);
    }

    private ulong _hopelessSize = ulong.MaxValue;
    private long _hopelessUntil;

    /// <summary>
    /// An allocation at least this large failed even after every reclaim level less than 2 s ago: retrying the
    /// reclaim for each such request (e.g. every draw needing a buffer that cannot fit) would evict every cache over
    /// and over for nothing, so those requests fail at once until then.
    /// </summary>
    public bool ReclaimHopeless(ulong size) => size >= _hopelessSize && Environment.TickCount64 < _hopelessUntil;

    public void MarkHopeless(ulong size)
    {
        _hopelessSize = Environment.TickCount64 < _hopelessUntil ? Math.Min(_hopelessSize, size) : size;
        _hopelessUntil = Environment.TickCount64 + 2000;
    }

    public VkOutOfMemoryException OutOfMemory(Result r, string what, ulong size, MemCat category)
    {
        Interlocked.Increment(ref _failures);
        string desc;
        try
        {
            desc = DescribeMemory?.Invoke() ?? MemorySummary();
        }
        catch (Exception e)
        {
            desc = $"(memory summary failed: {e.Message})";
        }
        return new VkOutOfMemoryException(r, what, size, category, desc);
    }

    public void FreeMemory(DeviceMemory mem)
    {
        if (mem.Handle == 0)
        {
            return;
        }

        (ulong Size, MemCat Cat, bool Device, bool Pooled) a;
        bool known;
        lock (_allocations)
        {
            known = _allocations.Remove(mem.Handle, out a);
        }

        if (known)
        {
            if (a.Pooled)
            {
                Interlocked.Add(ref _poolPages, -(long)a.Size);
            }
            else if (a.Device)
            {
                Interlocked.Add(ref _directDevice[(int)a.Cat], -(long)a.Size);
            }
            else
            {
                Interlocked.Add(ref _directHost[(int)a.Cat], -(long)a.Size);
            }
        }
        Vk.FreeMemory(Device, mem, null);
    }

    public readonly record struct HeapInfo(int Index, ulong Size, bool DeviceLocal, ulong Budget, ulong Usage);

    /// <summary>Memory heaps with this process's usage and its budget (VK_EXT_memory_budget; 0 when unsupported).
    /// Any thread (a physical-device query).</summary>
    public HeapInfo[] Heaps()
    {
        var heaps = new HeapInfo[MemoryProperties.MemoryHeapCount];
        Heaps(heaps);
        return heaps;
    }

    /// <summary>Vulkan's VK_MAX_MEMORY_HEAPS: a span this long holds every heap of any device.</summary>
    public const int MaxMemoryHeaps = 16;

    /// <summary>
    /// <see cref="Heaps()"/> into <paramref name="heaps"/> (at least <see cref="MemoryHeapCount"/> long), allocating
    /// nothing: <see cref="DevicePressure(out int)"/> runs every 4 presents, and the array it made there was the 64 bytes
    /// per present frame of the GPU worker's PresentCommand site.
    /// </summary>
    /// <returns>The number of heaps written.</returns>
    public int Heaps(Span<HeapInfo> heaps)
    {
        int n = (int)MemoryProperties.MemoryHeapCount;
        var budget = new PhysicalDeviceMemoryBudgetPropertiesEXT { SType = StructureType.PhysicalDeviceMemoryBudgetPropertiesExt };
        var p2 = new PhysicalDeviceMemoryProperties2 { SType = StructureType.PhysicalDeviceMemoryProperties2, PNext = &budget };
        if (MemoryBudgetSupported)
        {
            Vk.GetPhysicalDeviceMemoryProperties2(Physical, &p2);
        }

        for (int i = 0; i < n; i++)
        {
            MemoryHeap memoryHeap = MemoryProperties.MemoryHeaps[i];
            heaps[i] = new HeapInfo(i, memoryHeap.Size, (memoryHeap.Flags & MemoryHeapFlags.DeviceLocalBit) != 0,
                MemoryBudgetSupported ? budget.HeapBudget[i] : 0, MemoryBudgetSupported ? budget.HeapUsage[i] : 0);
        }
        return n;
    }

    /// <summary>The device's memory heap count.</summary>
    public int MemoryHeapCount => (int)MemoryProperties.MemoryHeapCount;

    /// <summary>
    /// How full device-local memory is, 0..1+: with the budget cap, the renderer's device-local bytes over the cap;
    /// with VK_EXT_memory_budget, the fullest device-local heap the renderer allocates in, its usage over its budget
    /// (the budget shrinks when other processes use the GPU); otherwise the renderer's bytes over 80% of the largest
    /// device-local heap (50% on mobile/unified-memory devices, <see cref="GpuQuirk.ConservativeMemoryBudget"/>).
    /// </summary>
    public double DevicePressure() => DevicePressure(out _);

    /// <param name="heapIndex">The heap that sets the pressure (-1: none, the budget cap or the fallback).</param>
    public double DevicePressure(out int heapIndex)
    {
        heapIndex = -1;
        if (BudgetCap > 0)
        {
            return DeviceBytes / (double)BudgetCap;
        }

        Span<HeapInfo> heaps = stackalloc HeapInfo[MaxMemoryHeaps];
        heaps = heaps[..Heaps(heaps)];
        if (MemoryBudgetSupported)
        {
            return HeapPressure(heaps, DeviceHeapMask, out heapIndex);
        }

        ulong largest = 0;
        foreach (HeapInfo heapInfo in heaps)
        {
            if (heapInfo.DeviceLocal)
            {
                largest = Math.Max(largest, heapInfo.Size);
            }
        }
        return largest == 0 ? 0 : DeviceBytes / (largest * Caps.FallbackBudgetFraction);
    }

    /// <summary>
    /// The fullest device-local heap's usage over its budget, counting only the heaps in <paramref name="usedHeapMask"/>
    /// (the heaps the renderer allocates device-local memory in; 0 = none yet, every device-local heap counts). A
    /// device-local heap the renderer never allocates in (the small host-visible BAR heap of a desktop GPU without
    /// resizable BAR, filled by the driver and other processes) does not count: evicting the renderer's caches cannot
    /// lower its usage, and counting it kept the pressure trim returning the image pool's empty pages every 4 presents
    /// with nothing evicted ("[vram] pressure 198% ... evicting 0 MB", MGS HD after switching games through the shell).
    /// </summary>
    internal static double HeapPressure(ReadOnlySpan<HeapInfo> heaps, uint usedHeapMask, out int heapIndex)
    {
        heapIndex = -1;
        double worst = 0;
        foreach (HeapInfo heapInfo in heaps)
        {
            if (!heapInfo.DeviceLocal || heapInfo.Budget == 0)
            {
                continue;
            }

            bool used = heapInfo.Index < 32 && (usedHeapMask & (1u << heapInfo.Index)) != 0;
            if (usedHeapMask != 0 && !used)
            {
                continue;
            }

            double pressure = heapInfo.Usage / (double)heapInfo.Budget;
            if (pressure > worst)
            {
                worst = pressure;
                heapIndex = heapInfo.Index;
            }
        }
        return worst;
    }

    private static string Mb(double bytes) => $"{bytes / 1048576.0:F0} MB";

    /// <summary>"heap 0 device-local 3.9 GB: budget 3.4 GB, usage 1.2 GB (35%); heap 1 ..." (sizes only without the extension).</summary>
    public string HeapSummary()
    {
        var sb = new System.Text.StringBuilder();
        foreach (HeapInfo heapInfo in Heaps())
        {
            if (sb.Length > 0)
            {
                sb.Append("; ");
            }

            sb.Append($"heap {heapInfo.Index} {(heapInfo.DeviceLocal ? "device-local" : "host")} {heapInfo.Size / 1073741824.0:F1} GB");
            if (heapInfo.DeviceLocal && heapInfo.Index < 32 && (DeviceHeapMask & (1u << heapInfo.Index)) == 0)
            {
                sb.Append(" (no renderer allocations: not in the pressure)");
            }
            if (heapInfo.Budget > 0)
            {
                sb.Append($": budget {Mb(heapInfo.Budget)}, usage {Mb(heapInfo.Usage)} ({100.0 * heapInfo.Usage / heapInfo.Budget:F0}%)");
            }
        }
        if (!MemoryBudgetSupported)
        {
            sb.Append(" (no VK_EXT_memory_budget: budget/usage unknown)");
        }

        return sb.ToString();
    }

    /// <summary>Heap budgets plus the renderer's own allocations by category.</summary>
    public string MemorySummary(Func<MemCat, string>? detail = null)
    {
        var sb = new System.Text.StringBuilder("VRAM ");
        sb.Append(HeapSummary());
        sb.Append($"; renderer holds {Mb(DeviceBytes)} device-local (image pool pages {Mb(PoolPageBytes)}");
        long used = 0;
        for (int i = 0; i < MemCats; i++)
        {
            used += Volatile.Read(ref _poolUsed[i]);
        }

        sb.Append($", {Mb(PoolPageBytes - used)} of them free)");
        sb.Append($" + {Mb(HostBytes)} host:");
        for (int i = 0; i < MemCats; i++)
        {
            (long d, long h) = CategoryBytes((MemCat)i);
            string extra = detail?.Invoke((MemCat)i) ?? "";
            if (d == 0 && h == 0 && extra.Length == 0)
            {
                continue;
            }

            sb.Append($" {CategoryName((MemCat)i)} {Mb(d)}");
            if (h > 0)
            {
                sb.Append($" (+{Mb(h)} host)");
            }

            if (extra.Length > 0)
            {
                sb.Append($" [{extra}]");
            }

            sb.Append(',');
        }
        if (sb[^1] == ',')
        {
            sb.Length--;
        }

        sb.Append($"; peak {Mb(PeakDeviceBytes)} device-local, {Mb(PeakHostBytes)} host");
        if (BudgetCap > 0)
        {
            sb.Append($"; test cap VITASHARP_VRAM_BUDGET_MB={BudgetCap >> 20} ({CapRefusals} allocations refused)");
        }

        return sb.ToString();
    }

    public static string CategoryName(MemCat c) => c switch
    {
        MemCat.RenderTarget => "render targets",
        MemCat.Msaa => "MSAA/supersample images",
        MemCat.Depth => "depth/stencil",
        MemCat.Texture => "textures",
        MemCat.Region => "regions/reinterpret/mip views",
        MemCat.PipelineBuffer => "pipeline buffers",
        MemCat.UploadRing => "upload rings",
        MemCat.Readback => "readback/writeback",
        MemCat.DebugRing => "debug rings",
        MemCat.GpuDump => "GPU dump",
        _ => "other",
    };

    /// <summary>Destroys the current surface and creates one for <paramref name="surface"/> (null: none). The caller
    /// has destroyed the swapchain and waited for the device.</summary>
    public void ReplaceSurface(IPresentationSurface? surface)
    {
        if (Surface.Handle != 0)
        {
            SurfaceExt!.DestroySurface(Instance, Surface, null);
        }

        Surface = default;
        if (surface == null)
        {
            return;
        }

        Surface = surface.CreateSurface(Vk, Instance);
        SurfaceExt!.GetPhysicalDeviceSurfaceSupport(Physical, QueueFamily, Surface, out Bool32 supported);
        if (!supported)
        {
            Log.Warn("The new presentation surface is not supported by the renderer's queue family");
        }
    }

    /// <summary>The caller is done with the device: destroyed when it was the last user (<see cref="AddUser"/>).</summary>
    public void Dispose()
    {
        if (Interlocked.Decrement(ref _users) > 0)
        {
            return;
        }

        // (the instance-only core of ListDevices opened no device)
        if (Device.Handle != 0)
        {
            WaitIdle();
            Vk.DestroyDevice(Device, null);
        }

        if (Surface.Handle != 0)
        {
            SurfaceExt?.DestroySurface(Instance, Surface, null);
        }

        _debugUtils?.DestroyDebugUtilsMessenger(Instance, _messenger, null);
        Vk.DestroyInstance(Instance, null);
    }
}

/// <summary>
/// Sub-allocates device-local memory for images from large pages (first fit, coalescing free list). Each allocation
/// is counted by what it is for (<see cref="MemCat"/>). When a new page cannot be allocated the renderer is asked to
/// free memory (<see cref="VkCore.Reclaim"/>) and the free space and smaller pages are tried before giving up; empty
/// pages are returned to the driver by <see cref="TrimEmptyPages"/>.
/// </summary>
public sealed unsafe class ImageMemoryPool : IDisposable
{
    private const ulong PageSize = 128ul << 20;
    /// <summary>Page size tried when a full page cannot be allocated (memory pressure or the budget cap).</summary>
    private const ulong SmallPageSize = 16ul << 20;
    private readonly VkCore _vk;

    private sealed class Page
    {
        public DeviceMemory Memory;
        public ulong Size;
        public uint Type;
        public ulong Used;
        /// <summary>Offset -> size. Made with room for <see cref="FreeRangesReserved"/> ranges: it started empty and
        /// doubled as images left holes, and a frame's retirement frees its released images here, so a loaded machine
        /// (frames retiring later, more released images in flight) reached a new high-water mark in the middle of a run:
        /// 176 or 272 bytes on the GPU worker inside a draw.</summary>
        public readonly SortedList<ulong, ulong> Free = new(FreeRangesReserved);
    }

    /// <summary>Free ranges a page holds without growing its free list (a hole per image released between live ones).</summary>
    internal const int FreeRangesReserved = 256;

    private readonly List<Page> _pages = new();
    private long _pagesFreed;
    /// <summary>Bytes of live sub-allocations by category: what <see cref="Dispose"/> takes back out of the device's
    /// accounting. The device outlives the pool when the next renderer takes it (a state load): the render targets,
    /// depth targets and textures the pool still held went with its pages, but their bytes stayed in the device's
    /// categories, about 540 KB more at every load of a small scene.</summary>
    private readonly long[] _categoryUsed = new long[VkCore.MemCats];
    private bool _disposed;

    public ImageMemoryPool(VkCore vk) => _vk = vk;

    public readonly record struct Allocation(DeviceMemory Memory, ulong Offset, ulong Size, object Page, MemCat Category);

    public int PageCount => _pages.Count;
    public long PagesFreed => _pagesFreed;

    /// <summary>Bytes in pages not allocated to any image.</summary>
    public ulong FreeBytes
    {
        get
        {
            ulong free = 0;
            foreach (Page p in _pages)
            {
                free += p.Size - p.Used;
            }

            return free;
        }
    }

    public Allocation Allocate(MemoryRequirements req, MemCat category)
    {
        uint type = _vk.FindMemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit);
        ulong align = Math.Max(req.Alignment, 256);
        if (TryExisting(type, req.Size, align, category, out Allocation a))
        {
            return a;
        }

        ulong need = (req.Size + align - 1) & ~(align - 1);
        ulong full = Math.Max(PageSize, need), small = Math.Max(SmallPageSize, need);
        Result r = TryNewPage(full, type, req.Size, align, category, out a);
        if (r == Result.Success)
        {
            return a;
        }

        if (!VkCheck.IsOutOfMemory(r))
        {
            throw new InvalidOperationException($"Vulkan vkAllocateMemory(image page) failed: {r}");
        }
        // out of memory: free what the renderer can recreate, then use the space that freed up, a new page, or a
        // smaller one (a full page may not fit although the image would)
        bool hopeless = _vk.ReclaimHopeless(need);
        for (int level = 0; level < VkCore.ReclaimLevels; level++)
        {
            if (!hopeless && _vk.Reclaim?.Invoke(need, true, level) == true)
            {
                if (TryExisting(type, req.Size, align, category, out a))
                {
                    return a;
                }

                if (level == 0 && (r = TryNewPage(full, type, req.Size, align, category, out a)) == Result.Success)
                {
                    return a;
                }
            }
            if (small < full && (r = TryNewPage(small, type, req.Size, align, category, out a)) == Result.Success)
            {
                return a;
            }
        }
        // last resort: a page of exactly this image (what is left under a budget may be smaller than a small page)
        if (need < small && (r = TryNewPage(need, type, req.Size, align, category, out a)) == Result.Success)
        {
            return a;
        }

        _vk.MarkHopeless(need);
        throw _vk.OutOfMemory(r, "vkAllocateMemory(image page)", req.Size, category);
    }

    private bool TryExisting(uint type, ulong size, ulong align, MemCat category, out Allocation a)
    {
        foreach (Page p in _pages)
        {
            if (p.Type != type || p.Size - p.Used < size)
            {
                continue;
            }

            if (TryTake(p, size, align, out ulong off))
            {
                a = Take(p, off, size, category);
                return true;
            }
        }
        a = default;
        return false;
    }

    private Result TryNewPage(ulong pageSize, uint type, ulong size, ulong align, MemCat category, out Allocation a)
    {
        a = default;
        Result r = _vk.TryAllocateMemory(pageSize, type, MemCat.Other, true, out DeviceMemory mem);
        if (r != Result.Success)
        {
            return r;
        }

        var page = new Page { Memory = mem, Size = pageSize, Type = type };
        page.Free.Add(0, page.Size);
        _pages.Add(page);
        TryTake(page, size, align, out ulong off);
        a = Take(page, off, size, category);
        return r;
    }

    private Allocation Take(Page p, ulong offset, ulong size, MemCat category)
    {
        p.Used += size;
        _categoryUsed[(int)category] += (long)size;
        _vk.PoolAccount(category, (long)size);
        return new Allocation(p.Memory, offset, size, p, category);
    }

    private static bool TryTake(Page p, ulong size, ulong align, out ulong offset)
    {
        for (int i = 0; i < p.Free.Count; i++)
        {
            ulong start = p.Free.Keys[i], len = p.Free.Values[i];
            ulong aligned = (start + align - 1) & ~(align - 1);
            ulong pad = aligned - start;
            if (len < pad + size)
            {
                continue;
            }

            p.Free.RemoveAt(i);
            if (pad > 0)
            {
                p.Free.Add(start, pad);
            }

            ulong rest = len - pad - size;
            if (rest > 0)
            {
                p.Free.Add(aligned + size, rest);
            }

            offset = aligned;
            return true;
        }
        offset = 0;
        return false;
    }

    public void Free(Allocation a)
    {
        if (a.Page is not Page p || _disposed)
        {
            return;
        }

        p.Used -= a.Size;
        _categoryUsed[(int)a.Category] -= (long)a.Size;
        _vk.PoolAccount(a.Category, -(long)a.Size);
        p.Free.Add(a.Offset, a.Size);
        // coalesce neighbours
        for (int i = 0; i < p.Free.Count - 1;)
        {
            ulong s = p.Free.Keys[i], l = p.Free.Values[i];
            if (s + l == p.Free.Keys[i + 1])
            {
                ulong l2 = p.Free.Values[i + 1];
                p.Free.RemoveAt(i + 1);
                p.Free[s] = l + l2;
            }
            else
            {
                i++;
            }
        }
    }

    /// <summary>Returns empty pages to the driver, keeping up to <paramref name="keepSpare"/> of them for reuse
    /// (the largest). Returns the bytes freed.</summary>
    public ulong TrimEmptyPages(int keepSpare)
    {
        ulong freed = 0;
        int spare = 0;
        // keep the largest empty pages as spares
        _pages.Sort((x, y) => y.Size.CompareTo(x.Size));
        for (int i = 0; i < _pages.Count;)
        {
            Page p = _pages[i];
            if (p.Used != 0 || spare++ < keepSpare)
            {
                i++;
                continue;
            }
            _vk.FreeMemory(p.Memory);
            freed += p.Size;
            _pages.RemoveAt(i);
            _pagesFreed++;
        }
        return freed;
    }

    public void Dispose()
    {
        foreach (Page p in _pages)
        {
            _vk.FreeMemory(p.Memory);
        }

        _pages.Clear();
        for (int i = 0; i < _categoryUsed.Length; i++)
        {
            _vk.PoolAccount((MemCat)i, -_categoryUsed[i]);
            _categoryUsed[i] = 0;
        }

        _disposed = true;
    }
}
