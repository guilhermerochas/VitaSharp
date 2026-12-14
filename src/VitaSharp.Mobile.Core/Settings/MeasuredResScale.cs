using System.Globalization;

namespace VitaSharp.Mobile.Core.Settings;

/// <summary>The internal resolution a session starts with: VITASHARP_MEASURE_RES_SCALE over the one saved for the game.</summary>
public static class MeasuredResScale
{
    /// <summary>A value the renderer has no scale for (VulkanRenderer.ResScale.cs) is as if the key was not set: the
    /// renderer would draw it at native, a side of the comparison nobody asked for.</summary>
    /// <param name="measured">the key's value (null: not set)</param>
    /// <param name="saved">the game's own (<see cref="EffectiveSettings.ResScaleValue"/>)</param>
    public static float Resolve(string? measured, float saved)
    {
        if (!float.TryParse(measured, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
        {
            return saved;
        }

        return value is (>= 0.25f and <= 1f) or 2f or 3f or 4f ? value : saved;
    }
}
