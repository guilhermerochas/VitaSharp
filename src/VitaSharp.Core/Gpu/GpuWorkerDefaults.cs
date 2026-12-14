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
