using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The NVIDIA driver's own disk cache (GLCache), which every Vulkan and OpenGL program of the PC shares. With the title's
/// driver cache file equal, 2,475 recorded pipelines of Killzone: Mercenary cost about 90 s of CPU with it empty and 14 s
/// with their entries in it (546.17, GTX 1650), so the log and the F8 report give its size next to the slow pipelines.
/// <para>A replay or a test takes a folder of its own (<see cref="Use"/>): it must not write into the user's. The driver
/// reads the folder from an environment variable that NVIDIA documents for Linux (driver README, "Specifying OpenGL
/// Environment Variable Settings"); that the Windows driver and Vulkan follow it was only measured. Other drivers do not
/// read it.</para>
/// </summary>
public static partial class DriverDiskCache
{
    public const string FolderVariable = "__GL_SHADER_DISK_CACHE_PATH";
    private const string FolderName = "GLCache";
    private const uint NvidiaVendor = 0x10DE;

    /// <summary>Whether the driver is given <paramref name="folder"/>: only where an NVIDIA driver reads the variable, and
    /// never over a folder the user already chose.</summary>
    /// <param name="folder">the folder of a replay or a test, or null: the driver keeps its own</param>
    /// <param name="supportedSystem">Windows or Linux</param>
    /// <param name="given">the variable's value now</param>
    public static bool Takes(string? folder, bool supportedSystem, string? given) => folder != null && supportedSystem && string.IsNullOrEmpty(given);

    /// <summary>The driver's folder for a game, or null: the driver keeps its own.</summary>
    /// <param name="shaderCacheDir">the shader cache folder, null without one</param>
    /// <param name="title">the title's id</param>
    /// <param name="nvidiaDriver">whether this computer has NVIDIA's driver</param>
    public static string? TitleFolder(string? shaderCacheDir, string title, bool nvidiaDriver) => null;

    /// <summary>Gives the driver <paramref name="folder"/> for this process; before the Vulkan library is loaded, when the
    /// driver reads the variable.</summary>
    public static void Use(string? folder)
    {
        if (!Takes(folder, OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable(FolderVariable)))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(folder!);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"[gpu] the NVIDIA driver keeps its own cache folder: {e.Message}");
            return;
        }

        Environment.SetEnvironmentVariable(FolderVariable, folder);
        // .NET keeps its own copy of the environment on Unix: native code only sees setenv
        if (OperatingSystem.IsLinux() && SetNative(FolderVariable, folder!, 1) != 0)
        {
            Log.Warn($"[gpu] setenv {FolderVariable} failed: error {Marshal.GetLastPInvokeError()}");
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
        return DescribeFolder(own ? DefaultFolder() : Path.Combine(given!, FolderName), own);
    }

    /// <summary>Only the files' sizes are read.</summary>
    internal static string DescribeFolder(string folder, bool driversOwn)
    {
        string which = driversOwn ? "the driver's folder, shared with other programs" : $"folder from {FolderVariable}";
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
