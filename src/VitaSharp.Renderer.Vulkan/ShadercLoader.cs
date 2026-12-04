using Silk.NET.Core.Contexts;
using Silk.NET.Shaderc;
using System.Runtime.InteropServices;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Finds shaderc, the GLSL to SPIR-V compiler: the one linked into VitaSharp (<see cref="Inside"/>) first, then VitaSharp's
/// own copy, then Silk.NET's search (the system library path;
/// on Android the APK's libshaderc_shared.so), then the names that search misses. Silk.NET looks
/// for the Silk.NET.Shaderc.Native copy in runtimes/&lt;RID&gt;/native by the distribution's RID ("ubuntu.26.04-x64")
/// and only falls back to linux-x64 for the distributions it knows, which do not include Ubuntu, so on Ubuntu a
/// portable build (tests, `dotnet run`) never found its own copy. The Linux distributions' package also names the
/// library libshaderc.so.1 (Debian/Ubuntu libshaderc1, Fedora, Arch), not libshaderc_shared.so.
/// A loaded library is never unloaded: shaderc registers a process-exit handler (<see cref="NativeProbe"/>).
/// </summary>
public static class ShadercLoader
{
    /// <summary><see cref="LoadedFrom"/> when Silk.NET's search found the library: it does not say where.</summary>
    public const string SystemSearch = "the system's library search";

    /// <summary><see cref="LoadedFrom"/> when <see cref="Inside"/> has shaderc.</summary>
    public const string InsideVitaSharp = "inside VitaSharp";

    /// <summary>The library that the last successful <see cref="Load()"/> used, or <see cref="SystemSearch"/> (before the
    /// first one: "").</summary>
    public static string LoadedFrom { get; private set; } = "";

    /// <summary>A folder that may hold the bundled copy, tried first: a library in another program (the libretro core) has
    /// its native libraries next to itself, and the program may have a shaderc of its own. Null: none.</summary>
    public static string? LibraryFolder { get; set; }

    /// <summary>The address of a function linked into VitaSharp itself, by its name (0: there is none), for a build that has
    /// shaderc inside (build/Shaderc.targets): asked before any library. Null: nothing is inside.</summary>
    public static Func<string, nint>? Inside { get; set; }

    /// <summary>Loads shaderc; throws the default search's error when no candidate loads either.</summary>
    public static Shaderc Load()
    {
        return Load(Shaderc.GetApi);
    }

    /// <summary><see cref="Load()"/> with <paramref name="defaultSearch"/> in place of Silk.NET's search (tests make it
    /// fail, as it does on Ubuntu).</summary>
    public static Shaderc Load(Func<Shaderc> defaultSearch)
    {
        return Load(defaultSearch, Open);
    }

    /// <summary><see cref="Load(Func{Shaderc})"/> with <paramref name="open"/> in place of the system's loader: the library
    /// of a path or name, 0 when there is none.</summary>
    internal static Shaderc Load(Func<Shaderc> defaultSearch, Func<string, nint> open)
    {
        if (Inside is { } inside && inside("shaderc_compiler_initialize") != 0)
        {
            Report(InsideVitaSharp);
            return new Shaderc(new LamdaNativeContext(inside));
        }

        if (LoadFirst(BundledCopies(), open) is { } bundled)
        {
            return bundled;
        }

        try
        {
            Shaderc api = defaultSearch();
            Report(SystemSearch);
            return api;
        }
        catch (Exception e) when (e is FileNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            if (LoadFirst(SystemLibraries(), open) is { } system)
            {
                return system;
            }

            throw;
        }
    }

    private static Shaderc? LoadFirst(IEnumerable<string> candidates, Func<string, nint> open)
    {
        foreach (string candidate in candidates)
        {
            nint handle = open(candidate);
            if (handle != 0)
            {
                Report(candidate);
                return new Shaderc(new LamdaNativeContext(name => NativeLibrary.TryGetExport(handle, name, out nint address) ? address : 0));
            }
        }

        return null;
    }

    private static nint Open(string candidate)
    {
        return (!Path.IsPathRooted(candidate) || File.Exists(candidate))
            && NativeLibrary.TryLoad(candidate, out nint handle)
            && NativeLibrary.TryGetExport(handle, "shaderc_compiler_initialize", out _) ? handle : 0;
    }

    /// <summary>One log line when the library is another one than the last time, without the user's name.</summary>
    private static void Report(string source)
    {
        if (LoadedFrom != source)
        {
            LoadedFrom = source;
            Log.Info($"shaderc: {CapturePrivacy.ForThisComputer(null).Redact(source)}");
        }
    }

    /// <summary>The bundled copy's file name on this system.</summary>
    public static string BundledFileName =>
        OperatingSystem.IsWindows() ? "shaderc_shared.dll" : OperatingSystem.IsMacOS() ? "libshaderc_shared.dylib" : "libshaderc_shared.so";

    /// <summary>What <see cref="Load()"/> tries besides Silk.NET's search, in order.</summary>
    public static IEnumerable<string> Candidates()
    {
        return BundledCopies().Concat(SystemLibraries());
    }

    /// <summary>VitaSharp's own copy, tried before Silk.NET's search: in <see cref="LibraryFolder"/>, under the portable RID
    /// (linux-x64, osx-arm64...), next to the program.</summary>
    private static IEnumerable<string> BundledCopies()
    {
        if (LibraryFolder is { } folder)
        {
            yield return Path.Combine(folder, BundledFileName);
        }

        yield return Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", BundledFileName);
        yield return Path.Combine(AppContext.BaseDirectory, BundledFileName);
    }

    /// <summary>The system's own library names and folders, tried after Silk.NET's search.</summary>
    private static IEnumerable<string> SystemLibraries()
    {
        if (OperatingSystem.IsLinux())
        {
            yield return "libshaderc.so.1";
            yield return "libshaderc.so";
            yield return "libshaderc_shared.so.1";
        }
        else if (OperatingSystem.IsMacOS())
        {
            // Homebrew's shaderc (/opt/homebrew on Apple silicon, /usr/local on Intel), off the default search path
            yield return "/opt/homebrew/lib/libshaderc_shared.dylib";
            yield return "/usr/local/lib/libshaderc_shared.dylib";
        }
    }
}
