using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// Windows: keeps the DLLs a native call loads (a Vulkan driver, loaded by vkCreateInstance) mapped until the process
/// ends. The Vulkan loader frees the driver (ICD) at the last vkDestroyInstance, but a driver can leave threads of its
/// own running its code; when one wakes after the unload it executes unmapped memory (02/12/2026: the Native AOT
/// TestGame run ended with 0xC0000005 after "Run finished", Windows Error Reporting naming the module
/// "nvoglv64.dll_unloaded"). A pinned module is never unmapped (GET_MODULE_HANDLE_EX_FLAG_PIN), so those threads end
/// with the process like any other. Call <see cref="Snapshot"/> before the call and <see cref="PinLoadedSince"/>
/// after it: every module new in the process is pinned. Linux, macOS, Android: nothing to do (no-op; the loaders there
/// have not shown this, and dlopen's RTLD_NODELETE would be the equivalent).
/// </summary>
public static unsafe partial class NativeModulePin
{
    /// <summary>The modules loaded in the process now (empty off Windows).</summary>
    public static HashSet<nint> Snapshot()
    {
        var modules = new HashSet<nint>();
        if (!OperatingSystem.IsWindows())
        {
            return modules;
        }

        foreach (nint module in LoadedModules())
        {
            modules.Add(module);
        }

        return modules;
    }

    /// <summary>Pins every module loaded since <paramref name="before"/> (<see cref="Snapshot"/>); returns how many.</summary>
    public static int PinLoadedSince(HashSet<nint> before)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        const uint FromAddress = 0x4;
        const uint Pin = 0x1;
        int pinned = 0;
        foreach (nint module in LoadedModules())
        {
            if (!before.Contains(module) && GetModuleHandleExW(FromAddress | Pin, (void*)module, out _))
            {
                pinned++;
            }
        }

        return pinned;
    }

    /// <summary>Keeps the library that holds <paramref name="address"/> loaded until the process ends: a Native AOT library
    /// (VitaSharp as a libretro core) has runtime threads of its own and cannot be unloaded, but its host may close it.
    /// Linux: nothing to do here (the library is linked with -z nodelete). No-op for an address in no library.
    /// Returns the library's handle on Windows; 0 for no library and on the other systems.</summary>
    public static nint PinModuleOf(void* address)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint FromAddress = 0x4;
            const uint Pin = 0x1;
            return GetModuleHandleExW(FromAddress | Pin, address, out nint module) ? module : 0;
        }

        if (OperatingSystem.IsMacOS())
        {
            // Dl_info: the library's path and base, the nearest symbol's name and address
            nint* info = stackalloc nint[4];
            if (DlAddr(address, info) != 0 && info[0] != 0)
            {
                const int Lazy = 0x1;
                const int NoDelete = 0x80;
                DlOpen(info[0], Lazy | NoDelete);
            }
        }

        return 0;
    }

    private static nint[] LoadedModules()
    {
        nint process = -1;
        nint[] modules = new nint[256];
        while (true)
        {
            uint needed;
            fixed (nint* buffer = modules)
            {
                if (!K32EnumProcessModules(process, buffer, (uint)(modules.Length * sizeof(nint)), &needed))
                {
                    return [];
                }
            }

            int count = (int)(needed / (uint)sizeof(nint));
            if (count <= modules.Length)
            {
                return modules.AsSpan(0, count).ToArray();
            }

            modules = new nint[count + 32];
        }
    }

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool K32EnumProcessModules(nint process, nint* modules, uint size, uint* needed);

    [LibraryImport("libSystem.dylib", EntryPoint = "dladdr")]
    private static partial int DlAddr(void* address, nint* info);

    [LibraryImport("libSystem.dylib", EntryPoint = "dlopen")]
    private static partial nint DlOpen(nint path, int mode);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetModuleHandleExW(uint flags, void* address, out nint module);
}
