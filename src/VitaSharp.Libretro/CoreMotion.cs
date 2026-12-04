using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// What the Vita's motion sensors read, as on the desktop: the frontend's sensors, or the tilt keys and the mouse
/// (<see cref="ArControls"/>) where it has none. Until one of those is used the Vita is at rest.
/// </summary>
internal sealed class CoreMotion(RetroMotion? sensors, VirtualMotion tilt) : IMotionSource
{
    private bool _logged;

    public bool HasSensors => sensors is { HasSensors: true } || tilt.Used;

    public int ReadSamples(Span<MotionSample> dest)
    {
        if (sensors is { HasSensors: true })
        {
            return sensors.ReadSamples(dest);
        }

        if (!tilt.Used)
        {
            return 0;
        }

        if (!_logged)
        {
            _logged = true;
            Log.Info("libretro: motion: the tilt keys and the mouse");
        }

        return tilt.Generate(TouchSampler.StopwatchMicroseconds(), dest);
    }
}
