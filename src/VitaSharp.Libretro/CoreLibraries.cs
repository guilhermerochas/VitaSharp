using SQLitePCL;
using System.Runtime.InteropServices;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Libretro;

/// <summary>The core's native libraries. SQLite and shaderc are inside the core when it was built so (build/Sqlite.targets,
/// build/Shaderc.targets). The others are next to the core: .NET looks for them next to the program, which is the frontend.
/// (shaderc has its own search: <see cref="ShadercLoader.LibraryFolder"/>.)</summary>
internal static class CoreLibraries
{
    private static volatile string? s_folder;
    private static bool s_installed;
    private static bool s_sqliteNextToCore;

    /// <summary>SQLite is linked into this library: .NET calls it directly and asks no resolver.</summary>
    private static bool SqliteInside => AppContext.TryGetSwitch("VitaSharp.Libretro.SqliteInside", out bool inside) && inside;

    /// <summary>SQLite (e_sqlite3) is looked for in <paramref name="folder"/> first; null: only where .NET looks.</summary>
    public static void LookIn(string? folder)
    {
        s_folder = folder;
        if (!s_installed)
        {
            s_installed = true; // an assembly takes one resolver, for good
            NativeLibrary.SetDllImportResolver(typeof(SQLite3Provider_e_sqlite3).Assembly, (name, _, _) =>
            {
                nint library = Load(name);
                s_sqliteNextToCore = library != 0;
                return library;
            });
        }
    }

    /// <summary>shaderc is looked for in the core's own library first, <paramref name="core"/> (0: unknown).</summary>
    public static void LookInside(nint core)
    {
        ShadercLoader.Inside = core == 0 ? null : name => NativeLibrary.TryGetExport(core, name, out nint address) ? address : 0;
    }

    /// <summary>The library <paramref name="name"/> in the folder; 0 when it is not there, which lets .NET's own search
    /// go on.</summary>
    internal static nint Load(string name)
    {
        string file = OperatingSystem.IsWindows() ? $"{name}.dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";
        return s_folder is { } folder && NativeLibrary.TryLoad(Path.Combine(folder, file), out nint library) ? library : 0;
    }

    /// <summary>OpenAL, which is not delivered with the core: next to it, or the system's. Gives the address of a function by its
    /// name (0: none); null when there is no OpenAL.</summary>
    public static Func<string, nint>? OpenAl()
    {
        nint library = Load(OperatingSystem.IsWindows() ? "soft_oal" : "openal");
        foreach (string name in OpenAlNames())
        {
            if (library != 0 || NativeLibrary.TryLoad(name, out library))
            {
                break;
            }
        }

        return library == 0 ? null : name => NativeLibrary.TryGetExport(library, name, out nint function) ? function : 0;
    }

    private static string[] OpenAlNames()
    {
        if (OperatingSystem.IsWindows())
        {
            return ["soft_oal.dll", "OpenAL32.dll"];
        }

        return OperatingSystem.IsMacOS()
            ? ["/opt/homebrew/opt/openal-soft/lib/libopenal.dylib", "/usr/local/opt/openal-soft/lib/libopenal.dylib", "/System/Library/Frameworks/OpenAL.framework/OpenAL"]
            : ["libopenal.so.1"];
    }

    /// <summary>One log line for each library: its version and where it came from.</summary>
    public static void LogOrigins()
    {
        Log.Info(Describe("SQLite", SqliteVersion, static () => SqliteInside ? "inside the core" : s_sqliteNextToCore ? "next to the core" : "the system"));
        Log.Info(Describe("shaderc", ShadercVersion, static () => ShadercOrigin(ShadercLoader.LoadedFrom)));
    }

    /// <summary>Where the shaderc of <see cref="ShadercLoader.LoadedFrom"/> is.</summary>
    internal static string ShadercOrigin(string loadedFrom)
    {
        if (loadedFrom == ShadercLoader.InsideVitaSharp)
        {
            return "inside the core";
        }

        return Path.GetDirectoryName(loadedFrom) is { Length: > 0 } folder && folder == s_folder ? "next to the core" : "the system";
    }

    /// <summary>The line of a library. <paramref name="version"/> loads it: only then <paramref name="origin"/> knows.</summary>
    internal static string Describe(string name, Func<string> version, Func<string> origin)
    {
        try
        {
            string loaded = version();
            return $"libretro: library: {name} {loaded}, from {origin()}";
        }
        catch (Exception e) when (e is DllNotFoundException or FileNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return $"libretro: library: {name}, missing";
        }
    }

    private static string SqliteVersion()
    {
        ISQLite3Provider sqlite = new SQLite3Provider_e_sqlite3();
        return sqlite.sqlite3_libversion().utf8_to_string();
    }

    /// <summary>shaderc has no version of its own to ask for: the newest SPIR-V it writes.</summary>
    private static unsafe string ShadercVersion()
    {
        uint version;
        uint revision;
        ShadercLoader.Load().GetSpvVersion(&version, &revision);
        return $"(SPIR-V {version >> 16}.{(version >> 8) & 0xFF} revision {revision})";
    }
}
