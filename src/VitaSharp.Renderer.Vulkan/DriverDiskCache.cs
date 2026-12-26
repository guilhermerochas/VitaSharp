using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The NVIDIA driver's own disk cache (GLCache), which every Vulkan and OpenGL program of the PC shares. With the title's
/// driver cache file equal, 2,475 recorded pipelines of Killzone: Mercenary cost about 90 s of CPU with it empty and 14 s
/// with their entries in it (546.17, GTX 1650), so the log and the F8 report give its size next to the slow pipelines.
/// <para>The driver keeps one file per running process of the same executable: with another VitaSharp open a game takes the
/// next file and does not see what it compiled before (measured: the 2,475 pipelines again, 81 s of CPU instead of 13 s,
/// with their entries in the file next to it). So each game has a folder in its shader cache
/// (<see cref="TitleFolder"/>), and a replay or a test one of its own, never the user's (<see cref="Use"/>). The driver
/// reads the folder from an environment variable that NVIDIA documents for Linux (driver README, "Specifying OpenGL
/// Environment Variable Settings"); that the Windows driver and Vulkan follow it was only measured. Other drivers do not
/// read it.</para>
/// </summary>
public static partial class DriverDiskCache
{
    public const string FolderVariable = "__GL_SHADER_DISK_CACHE_PATH";
    private const string FolderName = "GLCache";
    private const uint NvidiaVendor = 0x10DE;
    private static volatile string? s_given;

    /// <summary>Whether the driver is given <paramref name="folder"/>: only where an NVIDIA driver reads the variable, and
    /// never over a folder the user already chose.</summary>
    /// <param name="folder">the folder of a game, a replay or a test, or null: the driver keeps its own</param>
    /// <param name="supportedSystem">Windows or Linux</param>
    /// <param name="given">the variable's value now</param>
    public static bool Takes(string? folder, bool supportedSystem, string? given) => folder != null && supportedSystem && string.IsNullOrEmpty(given);

    /// <summary>The driver's folder for a game, or null: the driver keeps its own.</summary>
    /// <param name="shaderCacheDir">the shader cache folder, null without one</param>
    /// <param name="title">the title's id; anything else (a folder that is not an installed title) gives null</param>
    /// <param name="nvidiaDriver">whether this computer has NVIDIA's driver</param>
    public static string? TitleFolder(string? shaderCacheDir, string title, bool nvidiaDriver)
        => shaderCacheDir != null && nvidiaDriver && IsTitleId(title) ? Path.Combine(shaderCacheDir, "titles", title, "nvidia") : null;

    private static bool IsTitleId(string title) => title.Length == 9 && title.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c));

    /// <summary>Whether this computer has NVIDIA's driver, before Vulkan is loaded: its library in the system folder
    /// (Windows) or its kernel module (Linux). Without it no folder is made.</summary>
    public static bool HasNvidiaDriver()
        => OperatingSystem.IsWindows() ? File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"))
            : OperatingSystem.IsLinux() && Directory.Exists("/proc/driver/nvidia");

    /// <summary>Gives the driver <paramref name="folder"/> for this process; before the Vulkan library is loaded, when the
    /// driver reads the variable.</summary>
    public static void Use(string? folder)
    {
        if (!Takes(folder, OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable(FolderVariable)))
        {
            return;
        }

        if (WhyNotWritable(folder!) is { } reason)
        {
            Log.Warn($"[gpu] the NVIDIA driver keeps its own cache folder: {reason}");
            return;
        }

        Environment.SetEnvironmentVariable(FolderVariable, folder);
        s_given = folder;
        // .NET keeps its own copy of the environment on Unix: native code only sees setenv
        if (OperatingSystem.IsLinux() && SetNative(FolderVariable, folder!, 1) != 0)
        {
            Log.Warn($"[gpu] setenv {FolderVariable} failed: error {Marshal.GetLastPInvokeError()}");
        }
    }

    /// <summary>Makes the folder and writes a file into it: a driver that cannot store its shaders compiles them every
    /// time. Null when it can.</summary>
    internal static string? WhyNotWritable(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            using FileStream probe = new(Path.Combine(folder, $".write-{Environment.ProcessId}"), FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            probe.WriteByte(0);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return e.Message;
        }
    }

    /// <summary>E.g. "NVIDIA's own disk cache: 42 files, 1021 MB, the driver's folder"; null for another vendor's
    /// driver.</summary>
    public static string? Describe(uint vendor)
    {
        if (vendor != NvidiaVendor)
        {
            return null;
        }

        string? given = Environment.GetEnvironmentVariable(FolderVariable);
        bool own = string.IsNullOrEmpty(given);
        return DescribeFolder(own ? DefaultFolder() : Path.Combine(given!, FolderName), own, given == s_given ? given : null);
    }

    /// <summary>Only the files' sizes are read.</summary>
    internal static string DescribeFolder(string folder, bool driversOwn, string? ours = null)
    {
        string which = driversOwn ? "the driver's folder, shared with other programs"
            : ours != null ? $"VitaSharp's folder {string.Join('/', ours.Split('/', '\\').TakeLast(3))}" : $"folder from {FolderVariable}";
        try
        {
            int files = 0;
            long bytes = 0;
            foreach (FileInfo file in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                files++;
                bytes += file.Length;
            }

            return string.Create(CultureInfo.InvariantCulture, $"NVIDIA's own disk cache: {files} files, {bytes >> 20} MB, {which}");
        }
        catch (DirectoryNotFoundException)
        {
            return $"NVIDIA's own disk cache: none, {which}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"NVIDIA's own disk cache: size unknown ({e.GetType().Name}), {which}";
        }
    }

    /// <summary>Windows: measured; Linux: the README's default.</summary>
    private static string DefaultFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NVIDIA", FolderName);
        }

        string? cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        string root = string.IsNullOrEmpty(cache) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache") : cache;
        return Path.Combine(root, "nvidia", FolderName);
    }

    [LibraryImport("libc", EntryPoint = "setenv", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetNative(string name, string value, int overwrite);
}
