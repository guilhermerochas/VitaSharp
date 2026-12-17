namespace VitaSharp.Mobile.Core.Input;

/// <summary>How Android hands the app the movements of a finger or a stick.</summary>
public enum InputDelivery
{
    /// <summary>Held until the next display refresh and delivered together (Android's default). Presses and releases are
    /// never held.</summary>
    Batched,

    /// <summary>As they happen, asked for at the start of each touch gesture (before Android 11; a controller's sticks
    /// stay batched).</summary>
    PerGesture,

    /// <summary>As they happen, asked for once for touch and controllers (Android 11 and later).</summary>
    PerSource,
}

/// <summary>Chooses the <see cref="InputDelivery"/> a device offers.</summary>
public static class InputDeliveryChoice
{
    /// <summary>The first API level with View.requestUnbufferedDispatch(int source).</summary>
    public const int PerSourceApi = 30;

    public static InputDelivery For(bool asked, int apiLevel)
    {
        if (!asked)
        {
            return InputDelivery.Batched;
        }

        return apiLevel >= PerSourceApi ? InputDelivery.PerSource : InputDelivery.PerGesture;
    }

    /// <summary>The words of the input latency line.</summary>
    public static string Describe(InputDelivery delivery) => delivery switch
    {
        InputDelivery.PerSource => "unbuffered",
        InputDelivery.PerGesture => "unbuffered touch",
        _ => "batched",
    };
}
