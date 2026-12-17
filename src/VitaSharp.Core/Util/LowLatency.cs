namespace VitaSharp.Core.Util;

/// <summary>
/// What <see cref="EnvVars.LowLatency"/> asks for, to shorten the time from a finger or button to the picture on Android.
/// Each part only takes effect where the device declares what it needs; <see cref="VitaSharp.Core.Input.InputLatency"/> says what did.
/// </summary>
/// <param name="Input">Touch and stick movements are delivered as they happen, not once per display refresh.</param>
/// <param name="Images">The window shows the newest image (MAILBOX), so one never waits behind another.</param>
/// <param name="Display">The display runs at its fastest rate that the game's frame rate divides.</param>
public readonly record struct LowLatency(bool Input, bool Images, bool Display)
{
    /// <summary>The parts the environment asks for now.</summary>
    public static LowLatency Asked => Parse(Environment.GetEnvironmentVariable(EnvVars.LowLatency));

    /// <summary>"1": input and images; a list of "input", "images" and "display": those; anything else: none. The faster
    /// display is never part of "1": it uses more battery, so it is asked for by name.</summary>
    public static LowLatency Parse(string? value)
    {
        string text = value?.Trim().ToLowerInvariant() ?? "";
        if (text == "1")
        {
            return new LowLatency(Input: true, Images: true, Display: false);
        }

        string[] parts = text.Split(',', StringSplitOptions.TrimEntries);
        return new LowLatency(parts.Contains("input"), parts.Contains("images"), parts.Contains("display"));
    }
}
