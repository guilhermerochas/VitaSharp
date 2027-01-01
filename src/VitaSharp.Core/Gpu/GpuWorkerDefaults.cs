using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Defaults of the GPU worker's upload and descriptor paths, and of the held scenes' geometry copy, that differ on the phone (Android, and the desktop's phone
/// profile, Util/PhoneProfile.cs): there the worker thread is the frame's bottleneck (FIFA 13 on a Mali-G57, 22-24 ms of
/// CPU a frame), on the desktop it is not and the old paths stay. Measured and fixed per system: only the upload ring's
/// size still has an environment variable.
/// </summary>
public static class GpuWorkerDefaults
{
    /// <summary>Android, or the desktop's phone profile.</summary>
    public static bool Phone => OperatingSystem.IsAndroid() || PhoneProfile.Active;

    /// <summary>A held scene's geometry is uploaded once per copied range and frame; elsewhere every draw uploads its own
    /// copy.</summary>
    public static bool SnapshotSlots(bool phone) => phone;

    /// <summary>The GPU worker prefetches the repeated draws; elsewhere the game's thread prefetches every command.</summary>
    public static bool PrefetchOnWorker(bool phone) => phone;

    /// <summary>The per-draw binding setters run as guest code; elsewhere their C# versions are bound.</summary>
    public static bool GuestBindings(bool phone) => phone;

    /// <summary>A held scene copies only the pages written since an earlier copy; elsewhere every range whole.</summary>
    public static bool HeldPages(bool phone) => phone;

    /// <summary><see cref="EnvVars.TexSetPersist"/>: texture descriptor sets kept across submits. Set, 1 is on and any
    /// other value off; unset, on on the phone unless its GPU is Qualcomm's (<paramref name="vendorId"/>, VkPhysicalDeviceProperties):
    /// measured on the Mali only (FIFA 13: 456 sets and 1428 descriptor writes a frame for 663 draws without it), the
    /// Adreno and the desktop keep the sets of the frame's pool.</summary>
    public static bool TexSetPersist(string? value, bool phone, uint vendorId)
    {
        string text = value?.Trim() ?? "";
        if (text.Length > 0)
        {
            return text == "1";
        }

        return phone && vendorId != GpuQuirkTable.VendorQualcomm && text == "1"; // the old default: off unset (test: commit)
    }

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
