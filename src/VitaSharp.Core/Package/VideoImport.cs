using VitaSharp.Core.Kernel;

namespace VitaSharp.Core.Package;

/// <summary>
/// Adds the videos copied into ux0:video to the Videos application. Not done yet: nothing registers a video.
/// </summary>
public static class VideoImport
{
    /// <summary>The run option the launcher passes (with boot-shell).</summary>
    public const string Option = "--import-videos";

    /// <summary>What stays free on the disk after a video's copy.</summary>
    internal const ulong DiskReserve = 1UL << 30;

    /// <summary>The F8 capture's lines (none yet).</summary>
    public static string[] Report()
    {
        return [];
    }

    /// <summary>Adds every video the Videos application does not list (nothing yet).</summary>
    public static void Run(Emulator shell)
    {
        _ = shell;
    }

    /// <summary>One video (not tried yet).</summary>
    internal static (int Result, bool Stop) ImportOne(string fsRoot, string guest, Func<string, int> export, Func<bool> serviceRuns, ulong freeBytes)
    {
        _ = (fsRoot, guest, export, serviceRuns, freeBytes);
        return (SceError.ERROR, false);
    }
}
