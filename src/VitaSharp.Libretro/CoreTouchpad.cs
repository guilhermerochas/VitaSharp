using VitaSharp.HostDevices;

namespace VitaSharp.Libretro;

/// <summary>The controller's touch pad, which the core does not read yet.</summary>
internal static class CoreTouchpad
{
    /// <summary>How many touches are in the log.</summary>
    internal const int LoggedTouches = 10;

    /// <summary>The computer's controllers (tests give made-up ones).</summary>
    internal static Func<Action<string>, ITouchpadSource?> StartSource { get; set; } = static _ => null;

    /// <summary>The touch pad in the capture's report.</summary>
    public static string Describe() => "none";
}
