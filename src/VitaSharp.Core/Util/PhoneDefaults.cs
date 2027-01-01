namespace VitaSharp.Core.Util;

/// <summary>
/// The gains that were measured together in a match on the phone (16/12/2026) and are on on Android only.
/// <see cref="Phone"/>: the ones that are code now, with no variable (IdleSavings, CodeCache.GameFirst,
/// Memory.ThreadSpaces, GpuQueue's settled repeats, GeometrySnapshot.CarryIndexRanges; item 377, 01/01/2027: a measured
/// gain is not a switch). <see cref="On(string)"/>: the ones that still have a key, where a variable that is set wins:
/// <see cref="EnvVars.JitHotCode"/>, <see cref="EnvVars.JitCodeStore"/>, <see cref="EnvVars.GcPace"/>,
/// <see cref="EnvVars.PresentThread"/> and <see cref="EnvVars.SchedMinHold"/> (the voices, 17/12/2026),
/// <see cref="EnvVars.PresentPrerotate"/> and <see cref="EnvVars.AndroidSurfaceSize"/> ("game", SurfaceBufferSize.Asked),
/// measured in matches (26/12/2026). <see cref="EnvVars.GcPaceGen0"/> and <see cref="EnvVars.AllocSamples"/>
/// (26/12/2026): the frame-boundary GCs count only gen0, and the PERF allocators line names the threads that allocate.
/// The code store's folder also has a larger default limit on the phone (<see cref="EnvVars.JitCodeStoreMb"/>).
/// </summary>
public static class PhoneDefaults
{
    /// <summary>Whether the process runs on the phone (Android), where the gains of the match are on; off on the desktop,
    /// where they were not measured. No variable changes it.</summary>
    public static bool Phone { get; } = OperatingSystem.IsAndroid();

    /// <summary>The state of the switch <paramref name="variable"/> in this process.</summary>
    public static bool On(string variable) => On(Environment.GetEnvironmentVariable(variable), OperatingSystem.IsAndroid());

    /// <summary>1 is on, any other value is off, and unset (or empty) is on where <paramref name="phone"/>.</summary>
    public static bool On(string? value, bool phone) => string.IsNullOrWhiteSpace(value) ? phone : IdleSavings.AskedFor(value);
}
