namespace VitaSharp.Core.Util;

/// <summary>
/// The gains that were measured together in a match on the phone (16/12/2026) and are on by default on Android only:
/// <see cref="EnvVars.IdleSavings"/>, <see cref="EnvVars.JitGameFirst"/>, <see cref="EnvVars.ThreadSpaces"/>,
/// <see cref="EnvVars.PrefetchSettled"/>, <see cref="EnvVars.IndexRangeCarry"/>, <see cref="EnvVars.JitHotCode"/>,
/// <see cref="EnvVars.JitCodeStore"/>, <see cref="EnvVars.GcPace"/> and <see cref="EnvVars.PresentThread"/>; and
/// <see cref="EnvVars.SchedMinHold"/>, for the voices (17/12/2026), <see cref="EnvVars.PresentPrerotate"/> and
/// <see cref="EnvVars.AndroidSurfaceSize"/> ("game", SurfaceBufferSize.Asked), measured in matches (26/12/2026).
/// <see cref="EnvVars.GcPaceGen0"/> and <see cref="EnvVars.AllocSamples"/> (26/12/2026): the frame-boundary GCs count only gen0,
/// and the PERF allocators line names the threads that allocate.
/// A variable that is set wins, so either side can still be compared in one build. The code store's folder also has a larger
/// default limit on the phone (<see cref="EnvVars.JitCodeStoreMb"/>).
/// </summary>
public static class PhoneDefaults
{
    /// <summary>The state of the switch <paramref name="variable"/> in this process.</summary>
    public static bool On(string variable) => On(Environment.GetEnvironmentVariable(variable), OperatingSystem.IsAndroid());

    /// <summary>1 is on, any other value is off, and unset (or empty) is on where <paramref name="phone"/>.</summary>
    public static bool On(string? value, bool phone) => string.IsNullOrWhiteSpace(value) ? phone : IdleSavings.AskedFor(value);
}
