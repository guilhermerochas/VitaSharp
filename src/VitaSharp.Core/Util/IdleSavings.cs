namespace VitaSharp.Core.Util;

/// <summary>
/// <see cref="EnvVars.IdleSavings"/>: the switch of three savings that change nothing of what the game sees (one
/// translation run per block and none awake at the limit, the phone's motion sensors on only while the game samples them,
/// the core meter's files kept open), so a measurement compares both sides in one build.
/// </summary>
public static class IdleSavings
{
    /// <summary>On only with the variable at 1 (tests switch it).</summary>
    public static bool Enabled { get; set; } = AskedFor(Environment.GetEnvironmentVariable(EnvVars.IdleSavings));

    /// <summary>Whether a key that is off by default is turned on by <paramref name="value"/>.</summary>
    internal static bool AskedFor(string? value) => value?.Trim() == "1";
}
