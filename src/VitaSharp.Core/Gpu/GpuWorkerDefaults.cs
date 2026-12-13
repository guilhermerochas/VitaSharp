using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Defaults of the GPU worker's upload and descriptor paths, and of the held scenes' geometry copy, that differ on the phone (Android, and the desktop's phone
/// profile, Util/PhoneProfile.cs): there the worker thread is the frame's bottleneck (FIFA 13 on a Mali-G57, 22-24 ms of
/// CPU a frame), on the desktop it is not and the old paths stay. Each one has its own environment variable, "1" or "0"
/// forcing it on either system (the A/B variants of a phone session).
/// </summary>
public static class GpuWorkerDefaults
{
    /// <summary>Android, or the desktop's phone profile.</summary>
    public static bool Phone => OperatingSystem.IsAndroid() || PhoneProfile.Active;

    /// <summary>"1" on, "0" off, anything else the system's default (<paramref name="phone"/>).</summary>
    private static bool Switch(string? value, bool phone)
    {
        string text = value?.Trim() ?? "";
        if (text == "1")
        {
            return true;
        }

        if (text == "0")
        {
            return false;
        }

        return phone;
    }

    /// <summary><see cref="EnvVars.SnapshotSlots"/>: a held scene's geometry uploaded once per copied range and frame.</summary>
    public static bool SnapshotSlots(string? value, bool phone) => Switch(value, phone);

    /// <summary><see cref="EnvVars.GpuPrefetch"/>: the GPU worker prefetches the repeated draws, not the game's thread
    /// ("worker" or "1"; "guest" or "0": the game's thread).</summary>
    public static bool PrefetchOnWorker(string? value, bool phone) => value?.Trim() switch
    {
        "worker" => true,
        "guest" => false,
        _ => Switch(value, phone),
    };

    /// <summary><see cref="EnvVars.GxmGuestBindings"/>: the binding setters run as guest code.</summary>
    public static bool GuestBindings(string? value, bool phone) => value?.Trim() == "on" || Switch(value, phone);

    /// <summary><see cref="EnvVars.GxmHeldPages"/>: a held scene copies only the pages written since an earlier copy.</summary>
    public static bool HeldPages(string? value, bool phone) => Switch(value, phone);

    /// <summary><see cref="EnvVars.UploadRingMb"/>: the upload ring of each command-buffer slot in MB, 8-64.</summary>
    public static int UploadRingMb(string? value, bool android)
    {
        if (int.TryParse(value?.Trim(), out int megabytes))
        {
            return Math.Clamp(megabytes, 8, 64);
        }

        return android ? 32 : 64;
    }
}
