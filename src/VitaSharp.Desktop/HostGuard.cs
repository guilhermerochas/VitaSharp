using SkiaSharp;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop;

/// <summary>
/// Runs a host step whose failure must not stop the caller (the window title, a picture in the launcher, the host
/// thread times of the PERF line) and reports the first failure of each kind in the log: the empty catches it replaces
/// hid, for example, that the host thread CPU times are not readable on a system (an empty PERF line, every second).
/// </summary>
internal static class HostGuard
{
    /// <summary>Runs <paramref name="action"/>; on an exception, one warning per <paramref name="onceKey"/> for the
    /// process (the step may repeat every second) and false.</summary>
    /// <param name="onceKey">The key of <see cref="Log.WarnOnce(string, string)"/>.</param>
    /// <param name="what">What failed, for the log line.</param>
    /// <param name="action">The step.</param>
    public static bool Run(string onceKey, string what, Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            // what a host API throws here is not documented per platform (GLFW, Skia/Avalonia decoders,
            // ProcessThread on macOS): every failure is reported once instead of filtered by type
            Log.WarnOnce(onceKey, $"{what}: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>The picture in <paramref name="encoded"/> (PNG, JPEG), or null when there is none or it cannot be decoded,
    /// reported once per <paramref name="onceKey"/>: SKBitmap.Decode throws for bytes that are no picture and gives null for
    /// a damaged one.</summary>
    public static SKBitmap? DecodePicture(byte[]? encoded, string onceKey, string what)
    {
        SKBitmap? picture = null;
        if (encoded is { Length: > 0 })
        {
            Run(onceKey, what, () => picture = SKBitmap.Decode(encoded));
        }

        return picture;
    }
}
