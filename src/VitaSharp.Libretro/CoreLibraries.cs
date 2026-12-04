using SQLitePCL;
using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>The native libraries next to the core: .NET looks for them next to the program, which is the frontend.
/// (shaderc has its own search: <see cref="Renderer.Vulkan.ShadercLoader.LibraryFolder"/>.)</summary>
internal static class CoreLibraries
{
    private static volatile string? s_folder;
    private static bool s_installed;

    /// <summary>SQLite (e_sqlite3) is looked for in <paramref name="folder"/> first; null: only where .NET looks.</summary>
    public static void LookIn(string? folder)
    {
        s_folder = folder;
        if (!s_installed)
        {
            s_installed = true; // an assembly takes one resolver, for good
            NativeLibrary.SetDllImportResolver(typeof(SQLite3Provider_e_sqlite3).Assembly, (name, _, _) => Load(name));
        }
    }

    /// <summary>The library <paramref name="name"/> in the folder; 0 when it is not there, which lets .NET's own search
    /// go on.</summary>
    internal static nint Load(string name)
    {
        string file = OperatingSystem.IsWindows() ? $"{name}.dll" : OperatingSystem.IsMacOS() ? $"lib{name}.dylib" : $"lib{name}.so";
        return s_folder is { } folder && NativeLibrary.TryLoad(Path.Combine(folder, file), out nint library) ? library : 0;
    }
}
