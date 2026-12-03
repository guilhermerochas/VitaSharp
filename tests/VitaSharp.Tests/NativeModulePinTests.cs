using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A module loaded by a native call and pinned (<see cref="NativeModulePin"/>) stays mapped after the library is freed:
/// the Vulkan loader frees the driver at the last vkDestroyInstance while a driver thread may still run its code
/// (02/12/2026: the Native AOT TestGame run ended with 0xC0000005 in "nvoglv64.dll_unloaded" after "Run finished").
/// The test loads a system DLL the test host has not loaded, frees it, and checks it is still there.
/// </summary>
public sealed class NativeModulePinTests
{
    // system DLLs present on every Windows installation that the test host does not load by itself
    private static readonly string[] s_candidates = ["mscms.dll", "wlanapi.dll", "hid.dll", "dhcpcsvc6.dll", "winmm.dll", "version.dll"];

    [WindowsX64Fact]
    public void AModuleLoadedAfterTheSnapshotStaysMappedWhenFreed()
    {
        string? name = s_candidates.FirstOrDefault(candidate => GetModuleHandleW(candidate) == 0);
        Assert.NotNull(name);

        HashSet<nint> before = NativeModulePin.Snapshot();
        Assert.Contains(GetModuleHandleW("kernel32.dll"), before);
        nint loaded = NativeLibrary.Load(name);
        Assert.True(NativeModulePin.PinLoadedSince(before) >= 1);
        NativeLibrary.Free(loaded);

        Assert.Equal(loaded, GetModuleHandleW(name));
        // a module that was there before the snapshot is not pinned again
        Assert.Equal(0, NativeModulePin.PinLoadedSince(NativeModulePin.Snapshot()));
    }

    /// <summary>The contract the pin relies on: without it, freeing the only reference unmaps the module.</summary>
    [WindowsX64Fact]
    public void WithoutThePinAFreedModuleIsUnmapped()
    {
        string? name = s_candidates.FirstOrDefault(candidate => GetModuleHandleW(candidate) == 0);
        Assert.NotNull(name);

        nint loaded = NativeLibrary.Load(name);
        ulong inside = (ulong)loaded + 0x1000;
        (string? mapped, ulong mappedBase) = NativeCrashLog.ModuleOf(inside);
        Assert.Equal((ulong)loaded, mappedBase);
        Assert.EndsWith(name, mapped, StringComparison.OrdinalIgnoreCase);
        NativeLibrary.Free(loaded);

        Assert.Equal(0, GetModuleHandleW(name));
        // the crash line still names it, as Windows Error Reporting does ("name.dll_unloaded"), with its old base
        (string? unloaded, ulong unloadedBase) = NativeCrashLog.ModuleOf(inside);
        Assert.Equal((ulong)loaded, unloadedBase);
        Assert.Equal(name + " (unloaded)", unloaded, ignoreCase: true);
    }

    [Fact]
    public void OffWindowsNothingIsPinned()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Empty(NativeModulePin.Snapshot());
        Assert.Equal(0, NativeModulePin.PinLoadedSince([]));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string name);
}
