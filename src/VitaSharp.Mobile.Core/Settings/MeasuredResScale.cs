using System.Globalization;

namespace VitaSharp.Mobile.Core.Settings;

/// <summary>The internal resolution a session starts with: VITASHARP_MEASURE_RES_SCALE over the one saved for the game.</summary>
public static class MeasuredResScale
{
    /// <param name="measured">the key's value (null: not set)</param>
    /// <param name="saved">the game's own (<see cref="EffectiveSettings.ResScaleValue"/>)</param>
    public static float Resolve(string? measured, float saved)
    {
        return float.TryParse(measured, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : saved;
    }
}
