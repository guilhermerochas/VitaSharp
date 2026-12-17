using VitaSharp.Core;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Input;

/// <summary>
/// When a phone's motion sensors are on: while the emulated system samples them (<see cref="MotionDemand"/>), the game is
/// in the foreground and the player has not paused it. <paramref name="apply"/> gets (on, magnetometer too) when that
/// changes, one call at a time. <paramref name="post"/> runs an update on another thread: the demand changes on guest
/// threads, which must not wait for the system's sensor service (null: at once).
/// </summary>
public sealed class MotionSensorSwitch(Action<bool, bool> apply, Action<Action>? post = null) : IDisposable
{
    private readonly object _lock = new();
    private MotionDemand? _demand;
    private bool _foreground, _on, _magnetometer, _disposed;

    /// <summary>Follows the emulated system's demand from now on.</summary>
    public void Attach(MotionDemand demand)
    {
        lock (_lock)
        {
            if (_disposed || ReferenceEquals(_demand, demand))
            {
                return;
            }

            Detach();
            _demand = demand;
            demand.Changed += OnChanged;
            EmulationPause.Changed += OnPauseChanged;
        }

        Update();
    }

    /// <summary>The game came to the foreground or left it; the sensors follow before this returns.</summary>
    public void SetForeground(bool foreground)
    {
        lock (_lock)
        {
            _foreground = foreground;
        }

        Update();
    }

    public void Dispose()
    {
        SetForeground(false);
        lock (_lock)
        {
            Detach();
            _disposed = true;
        }
    }

    private void Detach()
    {
        if (_demand != null)
        {
            _demand.Changed -= OnChanged;
            EmulationPause.Changed -= OnPauseChanged;
            _demand = null;
        }
    }

    private void OnPauseChanged(bool paused) => OnChanged();

    private void OnChanged()
    {
        if (post != null)
        {
            post(Update);
        }
        else
        {
            Update();
        }
    }

    private void Update()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            // a save state's own short pause does not turn them off
            // (IdleSavings off: on in the foreground whoever asks, as before this switch existed)
            bool always = !IdleSavings.Enabled;
            bool on = _foreground && (always || (!EmulationPause.IsUserPaused && _demand is { Active: true }));
            bool magnetometer = on && (always || _demand!.Magnetometer);
            if (on != _on || magnetometer != _magnetometer)
            {
                _on = on;
                _magnetometer = magnetometer;
                apply(on, magnetometer);
            }

            if (_demand != null)
            {
                _demand.HostSensors = (on, magnetometer) switch
                {
                    (false, _) => "off",
                    (true, false) => "on without the magnetometer",
                    (true, true) => "on with the magnetometer",
                };
            }
        }
    }
}
