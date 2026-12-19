using System.Reflection;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using Xunit.Sdk;

namespace VitaSharp.Tests;

/// <summary>
/// A software (or portable) Vulkan device for renderer tests, so they run on machines and CI runners without a GPU:
/// <list type="bullet">
/// <item>any OS: the driver manifest in VK_DRIVER_FILES / VK_ICD_FILENAMES when one is set (a downloaded SwiftShader
/// or Mesa build), through the system Vulkan loader;</item>
/// <item>Windows: Mesa's lavapipe from a mesa-dist-win build unpacked in
/// %LOCALAPPDATA%\VitaSharpTools\mesa\&lt;version&gt;\x64 (the newest version; the same driver the Linux CI uses,
/// Vulkan 1.4), through the system loader (vulkan-1.dll); otherwise, or when the loader cannot take it (no
/// vulkan-1.dll, or an elevated process without the driver registered), Google's SwiftShader as Microsoft Edge and
/// Google Chrome ship it (vk_swiftshader.dll next to the browser, loaded directly as the driver, no loader needed);</item>
/// <item>Linux: Mesa's lavapipe (the distribution's mesa-vulkan-drivers package) through the system loader
/// (libvulkan1);</item>
/// <item>macOS: MoltenVK (the LunarG Vulkan SDK, or Homebrew's molten-vk and vulkan-loader) through the loader.</item>
/// </list>
/// Tests are skipped when none is installed; <see cref="SkipReason"/> says what is missing on this OS.
/// </summary>
public static class SoftwareVulkan
{
    private static readonly (string? Driver, string? Loader, string? Missing) s_found = Find();

    /// <summary>vk_swiftshader.dll (Windows' fallback, loaded directly) or the driver's ICD manifest (through the loader:
    /// lavapipe on Windows and Linux, MoltenVK, or VK_DRIVER_FILES); null when absent.</summary>
    public static string? Driver => s_found.Driver;

    public static string? SkipReason => s_found.Missing;

    /// <summary>The software device's driver is a manifest for the system loader (not a library loaded directly).</summary>
    private static bool ThroughLoader => Driver != null && Driver.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    private static (string?, string?, string?) Find()
    {
        // an explicit driver manifest wins (a SwiftShader or Mesa build downloaded for the tests)
        if ((Env("VK_DRIVER_FILES") ?? Env("VK_ICD_FILENAMES")) is { } given)
        {
            string first = given.Split(Path.PathSeparator)[0];
            if (File.Exists(first))
            {
                return (first, OperatingSystem.IsMacOS() ? MacLoader() : null, null);
            }

            return (null, null, $"VK_DRIVER_FILES / VK_ICD_FILENAMES names {first}, which does not exist");
        }
        if (OperatingSystem.IsWindows())
        {
            string tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VitaSharpTools");
            string? lavapipe = FindLavapipeManifest(tools, RuntimeInformation.ProcessArchitecture);
            bool loaderTakes = lavapipe != null && File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll"))
                && (!IsElevated() || RegisteredDriver(lavapipe));
            return ChooseWindows(loaderTakes ? lavapipe : null, FindSwiftShader());
        }
        if (OperatingSystem.IsLinux())
        {
            foreach (string? dir in new[] { "/usr/share/vulkan/icd.d", "/etc/vulkan/icd.d", "/usr/local/share/vulkan/icd.d" })
            {
                if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "lvp_icd*.json").FirstOrDefault() is { } json)
                {
                    return NativeProbe.CanLoad("libvulkan.so.1") ? (json, null, null) : (null, null, "Mesa lavapipe is installed but not the Vulkan loader: install libvulkan1");
                }
            }

            return (null, null, "no software Vulkan driver: install Mesa lavapipe (Debian/Ubuntu: sudo apt install mesa-vulkan-drivers libvulkan1; "
                + "Fedora: mesa-vulkan-drivers vulkan-loader), or set VK_DRIVER_FILES to a SwiftShader ICD manifest");
        }
        if (OperatingSystem.IsMacOS())
        {
            string home = Env("HOME") ?? "";
            var dirs = new List<string> { "/opt/homebrew/share/vulkan/icd.d", "/opt/homebrew/etc/vulkan/icd.d", "/usr/local/share/vulkan/icd.d", "/usr/local/etc/vulkan/icd.d" };
            if (Env("VULKAN_SDK") is { } sdk)
            {
                dirs.Insert(0, Path.Combine(sdk, "share", "vulkan", "icd.d"));
            }

            if (Directory.Exists(Path.Combine(home, "VulkanSDK")))
            {
                dirs.AddRange(Directory.EnumerateDirectories(Path.Combine(home, "VulkanSDK")).Select(d => Path.Combine(d, "macOS", "share", "vulkan", "icd.d")));
            }

            string? icd = dirs.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d, "MoltenVK_icd.json")).FirstOrDefault();
            if (icd == null)
            {
                return (null, null, "no Vulkan driver: install MoltenVK (the LunarG Vulkan SDK, or brew install molten-vk vulkan-loader), "
                    + "or set VK_DRIVER_FILES to a SwiftShader ICD manifest");
            }

            return MacLoader() is { } loader ? (icd, loader, null) : (null, null, "MoltenVK is installed but not the Vulkan loader (libvulkan.1.dylib): brew install vulkan-loader, or the LunarG SDK");
        }
        return (null, null, "no software Vulkan device for this OS");
    }

    /// <summary>Windows: the newest vk_swiftshader.dll that Microsoft Edge or Google Chrome ship; null when neither is installed.</summary>
    private static string? FindSwiftShader()
    {
        foreach (string? root in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + @"\Microsoft\Edge\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Microsoft\Edge\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + @"\Google\Chrome\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + @"\Google\Chrome\Application",
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\Google\Chrome\Application",
        })
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string? dll = Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "vk_swiftshader.dll")).Where(File.Exists)
                .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (dll != null)
            {
                return dll;
            }
        }

        return null;
    }

    /// <summary>Windows: lavapipe's ICD manifest (lvp_icd*.json) in the newest &lt;tools&gt;\mesa\&lt;version&gt;\&lt;arch&gt;
    /// folder that has one (x64 / arm64 / x86 as mesa-dist-win names them); null when there is none.</summary>
    internal static string? FindLavapipeManifest(string tools, Architecture arch)
    {
        string mesa = Path.Combine(tools, "mesa");
        if (!Directory.Exists(mesa))
        {
            return null;
        }

        string sub = arch switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "x86",
            _ => "x64",
        };
        return Directory.EnumerateDirectories(mesa)
            .Select(d => (Version: Version.TryParse(Path.GetFileName(d), out Version? v) ? v : new Version(0, 0), Dir: Path.Combine(d, sub)))
            .Where(c => Directory.Exists(c.Dir))
            .OrderByDescending(c => c.Version)
            .Select(c => Directory.EnumerateFiles(c.Dir, "lvp_icd*.json").FirstOrDefault())
            .FirstOrDefault(m => m != null);
    }

    /// <summary>Windows' choice: lavapipe (its manifest, through the system loader) when the loader can take it,
    /// otherwise SwiftShader (its DLL, loaded directly), otherwise the reason the tests are skipped.</summary>
    internal static (string? Driver, string? Loader, string? Missing) ChooseWindows(string? lavapipeManifest, string? swiftShaderDll)
    {
        if (lavapipeManifest != null)
        {
            return (lavapipeManifest, null, null);
        }

        if (swiftShaderDll != null)
        {
            return (swiftShaderDll, null, null);
        }

        return (null, null, "no software Vulkan driver: unpack Mesa lavapipe (mesa-dist-win) into "
            + @"%LOCALAPPDATA%\VitaSharpTools\mesa\<version>\x64, or install Microsoft Edge or Google Chrome (they ship SwiftShader, "
            + "vk_swiftshader.dll), or set VK_DRIVER_FILES to the ICD manifest of a SwiftShader or Mesa build");
    }

    /// <summary>macOS: the Vulkan loader's path (Homebrew and the SDK are not on dyld's default search path).</summary>
    private static string? MacLoader()
    {
        string home = Env("HOME") ?? "";
        var candidates = new List<string> { "/opt/homebrew/lib/libvulkan.1.dylib", "/usr/local/lib/libvulkan.1.dylib" };
        if (Env("VULKAN_SDK") is { } sdk)
        {
            candidates.Insert(0, Path.Combine(sdk, "lib", "libvulkan.1.dylib"));
        }

        if (Directory.Exists(Path.Combine(home, "VulkanSDK")))
        {
            candidates.AddRange(Directory.EnumerateDirectories(Path.Combine(home, "VulkanSDK")).Select(d => Path.Combine(d, "macOS", "lib", "libvulkan.1.dylib")));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    private sealed class SwiftShaderProvider(string dll) : IVulkanDriverProvider
    {
        public string Description => "SwiftShader (tests)";
        public nint Open() => NativeLibrary.TryLoad(dll, out nint h) ? h : 0;
    }

    /// <summary>Makes the next renderer use the software driver; dispose to restore the previous setup.</summary>
    public static IDisposable Use() => ThroughLoader ? Choose("loader " + Driver, () => Loader(Driver!)) : Choose("direct", Direct);

    /// <summary>Makes the next renderer find no Vulkan library at all (a computer without Vulkan); dispose to restore the
    /// previous setup.</summary>
    public static IDisposable Without()
    {
        return Choose("none", static () =>
        {
            IVulkanDriverProvider? saved = VulkanLoader.DriverProvider;
            string? savedLib = Env(EnvVars.VulkanLib);
            VulkanLoader.DriverProvider = null;
            Environment.SetEnvironmentVariable(EnvVars.VulkanLib, "no-vulkan-in-this-test");
            return () =>
            {
                VulkanLoader.DriverProvider = saved;
                Environment.SetEnvironmentVariable(EnvVars.VulkanLib, savedLib);
            };
        });
    }

    // The driver is chosen for the whole process (VulkanLoader.DriverProvider and the environment) while the tests of
    // other classes run at the same time: one choice holds at a time. Tests of the same choice share it (the setup of the
    // first is given back by the last); a test of another choice waits until it is given back, instead of the renderer of
    // a test without Vulkan finding the software driver (or the reverse).
    private static readonly object s_choice = new();
    private static string? s_chosen;
    private static int s_holders;
    private static int s_waiters;
    private static Action? s_giveBack;

    /// <summary>A wait this long means two choices wait for each other in one test (a bug of the test): it fails instead
    /// of hanging the whole run. It never decides the result of a test that works.</summary>
    private static readonly TimeSpan s_choiceDeadlock = TimeSpan.FromMinutes(10);

    /// <summary>How many threads wait for another test to give back the driver it chose (tests of the choice).</summary>
    internal static int ChoiceWaiters => Volatile.Read(ref s_waiters);

    private static IDisposable Choose(string choice, Func<Action> apply)
    {
        lock (s_choice)
        {
            if (s_holders > 0 && s_chosen != choice)
            {
                s_waiters++;
                try
                {
                    while (s_holders > 0 && s_chosen != choice)
                    {
                        if (!Monitor.Wait(s_choice, s_choiceDeadlock))
                        {
                            throw new InvalidOperationException($"the Vulkan driver '{choice}' waited for '{s_chosen}' to be given back");
                        }
                    }
                }
                finally
                {
                    s_waiters--;
                }
            }

            if (s_holders == 0)
            {
                s_chosen = choice;
                s_giveBack = apply();
            }

            s_holders++;
        }

        return new Restore(GiveBack);
    }

    private static void GiveBack()
    {
        lock (s_choice)
        {
            s_holders--;
            if (s_holders == 0)
            {
                s_giveBack!();
                s_giveBack = null;
                s_chosen = null;
                Monitor.PulseAll(s_choice);
            }
        }
    }

    private static Action Direct()
    {
        IVulkanDriverProvider? saved = VulkanLoader.DriverProvider;
        VulkanLoader.DriverProvider = new SwiftShaderProvider(Driver!);
        return () => VulkanLoader.DriverProvider = saved;
    }

    private static Action Loader(string manifest)
    {
        IVulkanDriverProvider? saved = VulkanLoader.DriverProvider;
        string? savedFiles = Env("VK_DRIVER_FILES"), savedIcd = Env("VK_ICD_FILENAMES"), savedLib = Env(EnvVars.VulkanLib);
        VulkanLoader.DriverProvider = null;
        Environment.SetEnvironmentVariable("VK_DRIVER_FILES", manifest);
        Environment.SetEnvironmentVariable("VK_ICD_FILENAMES", manifest);
        if (s_found.Loader is { } lib)
        {
            Environment.SetEnvironmentVariable(EnvVars.VulkanLib, lib);
        }

        return () =>
        {
            VulkanLoader.DriverProvider = saved;
            Environment.SetEnvironmentVariable("VK_DRIVER_FILES", savedFiles);
            Environment.SetEnvironmentVariable("VK_ICD_FILENAMES", savedIcd);
            Environment.SetEnvironmentVariable(EnvVars.VulkanLib, savedLib);
        };
    }

    /// <summary>The software driver as an ICD manifest for the system loader (layers such as validation apply then);
    /// null when there is no loader or manifest.</summary>
    public static string? IcdManifest => Driver == null ? null
        : ThroughLoader ? Driver
        : File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")) && File.Exists(Path.ChangeExtension(Driver, null) + "_icd.json")
            ? Path.ChangeExtension(Driver, null) + "_icd.json" : null;

    /// <summary>Like <see cref="Use"/>, always through the system loader (<see cref="IcdManifest"/>).</summary>
    public static IDisposable UseThroughLoader() => Choose("loader " + IcdManifest, () => Loader(IcdManifest!));

    /// <summary>The environment a child process (<see cref="DesktopProcess"/>) needs for the same device:
    /// <paramref name="systemLoader"/> forces the loader on Windows too (a window surface goes through it).</summary>
    public static IEnumerable<(string Name, string Value)> ChildEnvironment(bool systemLoader)
    {
        if (Driver == null)
        {
            yield break;
        }

        if (!ThroughLoader && !systemLoader)
        {
            yield return (EnvVars.VulkanLib, Driver);
            yield break;
        }
        string manifest = ThroughLoader ? Driver : IcdManifest ?? Path.ChangeExtension(Driver, null) + "_icd.json";
        yield return ("VK_DRIVER_FILES", manifest);
        yield return ("VK_ICD_FILENAMES", manifest);
        if (s_found.Loader is { } lib)
        {
            yield return (EnvVars.VulkanLib, lib);
        }
    }

    /// <summary>Why a child process cannot get the software driver through the system Vulkan loader (a window
    /// surface needs the loader), or null when it can. Windows: the loader ignores VK_DRIVER_FILES / VK_ICD_FILENAMES in
    /// an elevated process ("Loader is running with elevated permissions"; GitHub's Windows runners run elevated), so
    /// there the manifest must be registered under HKLM\SOFTWARE\Khronos\Vulkan\Drivers (the CI does that).</summary>
    public static string? SystemLoaderSkipReason
    {
        get
        {
            if (SkipReason is { } missing)
            {
                return missing;
            }

            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            if (!File.Exists(Path.Combine(Environment.SystemDirectory, "vulkan-1.dll")))
            {
                return "no system Vulkan loader (vulkan-1.dll, installed with any GPU driver or the LunarG Vulkan Runtime)";
            }

            if (IcdManifest is not { } manifest)
            {
                return $"the software driver {Driver} has no ICD manifest (*_icd.json) next to it for the system Vulkan loader";
            }

            if (IsElevated() && !RegisteredDriver(manifest))
            {
                return "this process runs elevated, and the Vulkan loader then ignores VK_DRIVER_FILES: register the software driver "
                    + $"for the loader (a DWORD value 0 named {manifest} under HKLM\\SOFTWARE\\Khronos\\Vulkan\\Drivers), or run unelevated";
            }

            return null;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool IsElevated()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool RegisteredDriver(string manifest)
    {
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Khronos\Vulkan\Drivers");
        return key != null && key.GetValueNames().Any(name => string.Equals(Path.GetFullPath(name), Path.GetFullPath(manifest), StringComparison.OrdinalIgnoreCase));
    }

    private static readonly Lazy<string?> s_headless = new(FindHeadlessSurface);

    private static readonly Lazy<string?> s_pixelInterlock = new(FindPixelInterlock);

    /// <summary>Why the software device cannot run the pixel-interlock path of programmable blending
    /// (VK_EXT_fragment_shader_interlock with fragmentShaderPixelInterlock and fragmentStoresAndAtomics; SwiftShader has none of it), or null when it can.</summary>
    public static string? PixelInterlockSkipReason => SkipReason ?? s_pixelInterlock.Value;

    private static unsafe string? FindPixelInterlock()
    {
        using IDisposable driver = Use();
        try
        {
            Silk.NET.Vulkan.Vk vk = VulkanLoader.Load();
            var app = new Silk.NET.Vulkan.ApplicationInfo { SType = Silk.NET.Vulkan.StructureType.ApplicationInfo, ApiVersion = Silk.NET.Vulkan.Vk.Version11 };
            var ci = new Silk.NET.Vulkan.InstanceCreateInfo { SType = Silk.NET.Vulkan.StructureType.InstanceCreateInfo, PApplicationInfo = &app };
            if (vk.CreateInstance(in ci, null, out Silk.NET.Vulkan.Instance instance) != Silk.NET.Vulkan.Result.Success)
            {
                return $"the software Vulkan driver {Driver} did not create an instance";
            }

            try
            {
                uint count = 0;
                vk.EnumeratePhysicalDevices(instance, ref count, null);
                var devices = new Silk.NET.Vulkan.PhysicalDevice[count];
                fixed (Silk.NET.Vulkan.PhysicalDevice* p = devices)
                {
                    vk.EnumeratePhysicalDevices(instance, ref count, p);
                }

                foreach (Silk.NET.Vulkan.PhysicalDevice device in devices)
                {
                    var interlock = new Silk.NET.Vulkan.PhysicalDeviceFragmentShaderInterlockFeaturesEXT { SType = Silk.NET.Vulkan.StructureType.PhysicalDeviceFragmentShaderInterlockFeaturesExt };
                    var features = new Silk.NET.Vulkan.PhysicalDeviceFeatures2 { SType = Silk.NET.Vulkan.StructureType.PhysicalDeviceFeatures2, PNext = &interlock };
                    if (HasDeviceExtension(vk, device, "VK_EXT_fragment_shader_interlock"))
                    {
                        vk.GetPhysicalDeviceFeatures2(device, &features);
                        if (interlock.FragmentShaderPixelInterlock && features.Features.FragmentStoresAndAtomics)
                        {
                            return null;
                        }
                    }
                }

                return $"the software Vulkan driver {Driver} has no VK_EXT_fragment_shader_interlock pixel interlock (the interlock path of programmable blending runs on GPUs that have it, e.g. NVIDIA and Intel desktop)";
            }
            finally
            {
                vk.DestroyInstance(instance, null);
            }
        }
        catch (Exception e)
        {
            return $"the software Vulkan driver {Driver} did not load: {e.Message}";
        }
    }

    private static unsafe bool HasDeviceExtension(Silk.NET.Vulkan.Vk vk, Silk.NET.Vulkan.PhysicalDevice device, string name)
    {
        uint count = 0;
        vk.EnumerateDeviceExtensionProperties(device, (byte*)null, ref count, null);
        var props = new Silk.NET.Vulkan.ExtensionProperties[count];
        fixed (Silk.NET.Vulkan.ExtensionProperties* p = props)
        {
            vk.EnumerateDeviceExtensionProperties(device, (byte*)null, ref count, p);
        }

        foreach (Silk.NET.Vulkan.ExtensionProperties e in props)
        {
            if (Marshal.PtrToStringAnsi((nint)e.ExtensionName) == name)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Why the software driver cannot make a window-less presentation surface (VK_EXT_headless_surface: SwiftShader,
    /// lavapipe on Linux and MoltenVK have it; lavapipe on Windows does not), or null when it can.</summary>
    public static string? HeadlessSurfaceSkipReason => SkipReason ?? s_headless.Value;

    private static unsafe string? FindHeadlessSurface()
    {
        using IDisposable driver = Use();
        try
        {
            Silk.NET.Vulkan.Vk vk = VulkanLoader.Load();
            uint n = 0;
            vk.EnumerateInstanceExtensionProperties((byte*)null, ref n, null);
            var props = new Silk.NET.Vulkan.ExtensionProperties[n];
            fixed (Silk.NET.Vulkan.ExtensionProperties* p = props)
            {
                vk.EnumerateInstanceExtensionProperties((byte*)null, ref n, p);
            }

            foreach (Silk.NET.Vulkan.ExtensionProperties e in props)
            {
                if (Marshal.PtrToStringAnsi((nint)e.ExtensionName) == "VK_EXT_headless_surface")
                {
                    return null;
                }
            }

            return $"the software Vulkan driver {Driver} has no VK_EXT_headless_surface (a window-less presentation surface)";
        }
        catch (Exception e)
        {
            return $"the software Vulkan driver {Driver} did not load: {e.Message}";
        }
    }

    /// <summary>Gives the setup back once, however many times it is disposed.</summary>
    private sealed class Restore(Action a) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                a();
            }
        }
    }
}

/// <summary>[Fact] of a hidden-window run in a child process (<see cref="DesktopProcess"/> with <c>systemLoader</c>):
/// skipped when the child cannot get the software Vulkan driver through the system loader
/// (<see cref="SoftwareVulkan.SystemLoaderSkipReason"/>), no desktop window can be created
/// (<see cref="WindowAvailability"/>: Linux without a display), or on macOS, where the window and its MoltenVK surface
/// are not covered by the tests.</summary>
public sealed class HiddenWindowVulkanFactAttribute : FactAttribute
{
    public HiddenWindowVulkanFactAttribute()
    {
        string? display = null;
        if (OperatingSystem.IsLinux())
        {
            display = WindowAvailability.SkipReason;
        }
        else if (!OperatingSystem.IsWindows())
        {
            display = "the window run is tested on Windows and on Linux with a display, not on this OS";
        }

        if ((display ?? SoftwareVulkan.SystemLoaderSkipReason) is { } reason)
        {
            Skip = reason;
        }
    }
}

/// <summary>[Fact] skipped when no software Vulkan driver is installed. The renderer writes its shaders as SPIR-V itself, so
/// shaderc is not needed; a test of its GLSL path has <see cref="GlslPathFactAttribute"/>.</summary>
public sealed class SoftwareVulkanFactAttribute : FactAttribute
{
    public SoftwareVulkanFactAttribute()
    {
        if (SoftwareVulkan.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>[Fact] of a renderer presenting to a window-less surface: skipped as <see cref="SoftwareVulkanFactAttribute"/>,
/// and when the software driver has no VK_EXT_headless_surface (<see cref="SoftwareVulkan.HeadlessSurfaceSkipReason"/>).</summary>
public sealed class SoftwareVulkanHeadlessFactAttribute : FactAttribute
{
    public SoftwareVulkanHeadlessFactAttribute()
    {
        if ((SoftwareVulkan.SkipReason ?? SoftwareVulkan.HeadlessSurfaceSkipReason) is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>[Fact] of the pixel-interlock path: skipped as <see cref="SoftwareVulkanFactAttribute"/>, and when the
/// software device has no pixel interlock (<see cref="SoftwareVulkan.PixelInterlockSkipReason"/>).</summary>
public sealed class SoftwareVulkanInterlockFactAttribute : FactAttribute
{
    public SoftwareVulkanInterlockFactAttribute()
    {
        if ((SoftwareVulkan.SkipReason ?? SoftwareVulkan.PixelInterlockSkipReason) is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>[Theory] skipped when no software Vulkan driver is installed; a row of the renderer's GLSL path has
/// <see cref="GlslPathInlineDataAttribute"/>.</summary>
public sealed class SoftwareVulkanTheoryAttribute : TheoryAttribute
{
    public SoftwareVulkanTheoryAttribute()
    {
        if (SoftwareVulkan.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>The renderer's GLSL path (<see cref="VulkanRendererOptions.SpirvDirect"/> false, the phone's default): shaderc
/// compiles every shader. Only the tests that draw through it on purpose need the library.</summary>
internal static class GlslPath
{
    /// <summary>Why a test of the GLSL path cannot run because of shaderc, or null.</summary>
    public static string? SkipReason =>
        ShadercAvailability.SkipReason is { } reason ? "this test draws through the renderer's GLSL path, which needs shaderc: " + reason : null;
}

/// <summary>[Fact] of the renderer's GLSL path: skipped as <see cref="SoftwareVulkanFactAttribute"/>, and without shaderc.</summary>
public sealed class GlslPathFactAttribute : FactAttribute
{
    public GlslPathFactAttribute()
    {
        if ((SoftwareVulkan.SkipReason ?? GlslPath.SkipReason) is { } reason)
        {
            Skip = reason;
        }
    }
}

/// <summary>[Theory] whose rows all draw through the renderer's GLSL path: skipped as <see cref="GlslPathFactAttribute"/>.</summary>
public sealed class GlslPathTheoryAttribute : TheoryAttribute
{
    public GlslPathTheoryAttribute()
    {
        if ((SoftwareVulkan.SkipReason ?? GlslPath.SkipReason) is { } reason)
        {
            Skip = reason;
        }
    }
}

/// <summary>[InlineData] of the one row of a theory that draws through the renderer's GLSL path: without shaderc only that
/// row is skipped.</summary>
public sealed class GlslPathInlineDataAttribute : DataAttribute
{
    private readonly object[] _values;

    public GlslPathInlineDataAttribute(params object[] values)
    {
        _values = values;
        if (GlslPath.SkipReason is { } reason)
        {
            Skip = reason;
        }
    }

    public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [_values];
}
