using VitaSharp.Core.Host;
using VitaSharp.Core.Host.ArCards;
using VitaSharp.Mobile.Core.Settings;

namespace VitaSharp.Mobile.Core.Input;

/// <summary>
/// "Ativar cartas VR" on Android (docs/ar-cards.md): off by default, in Ajustes and per game (the game's choice wins).
/// Off, nothing is installed: the cameras and motion sensors of the settings reach the game exactly as before and the
/// game screen shows no cards button. On, the host's cameras and sensors are wrapped by the shared
/// <see cref="ArCardsSwitch"/> (as the desktop's Runner and the libretro core do), the mode starts on, and the game
/// screen's cards button turns it off and on while the game runs. While on, the phone's gyroscope turns the virtual
/// Vita (<see cref="ArEnvironment.AddGyro"/>), as a controller's gyroscope does on the desktop.
/// </summary>
public sealed class ArCardsMode : IMotionSource
{
    private readonly IMotionSource? _phone;
    private readonly MotionSample[] _phoneSamples = new MotionSample[64];
    private ulong _lastGyroUs;

    private ArCardsMode(ArCardsSwitch cardsSwitch, IMotionSource? phone)
    {
        Switch = cardsSwitch;
        _phone = phone;
    }

    /// <summary>The switch the host's camera goes through.</summary>
    public ArCardsSwitch Switch { get; }

    /// <summary>Whether the game runs with the virtual table now (the cards button's state).</summary>
    public bool Active => Switch.Enabled;

    /// <summary>The cards button is on the game screen only while the option is on (globally or for this game).</summary>
    public static bool ButtonShown(EffectiveSettings settings) => settings.ArCards;

    /// <summary>
    /// Applies the option to the session's host services, after its cameras and motion sensors are set (the desktop's
    /// order): off returns null and leaves <paramref name="host"/> untouched; on, the rear camera and the motion sensors
    /// go through the switch, on at start, with the player's card pictures from <paramref name="cardFolder"/>.
    /// </summary>
    public static ArCardsMode? Install(HostServices host, EffectiveSettings settings, string? cardFolder)
    {
        if (!ButtonShown(settings))
        {
            VitaSharp.Core.Capture.CaptureContext.RearCameraInfo = null;
            return null;
        }

        IMotionSource? phone = host.Motion;
        ArCardsSwitch cardsSwitch = ArCardsOption.Install(host, true, cardFolder);
        var mode = new ArCardsMode(cardsSwitch, phone);
        host.Motion = mode;
        return mode;
    }

    /// <summary>The cards button: turns the mode off or on at once; returns the new state.</summary>
    public bool Toggle()
    {
        bool enabled = !Switch.Enabled;
        Switch.SetEnabled(enabled);
        _lastGyroUs = 0;
        return enabled;
    }

    /// <summary>The capture's (F8) line: whether the option was on and the mode active.</summary>
    public static string CaptureLine(ArCardsMode? mode) => mode == null
        ? "ar cards: off (option off, no cards button)"
        : mode.Active
            ? "ar cards: on (cards button shown, virtual table active)"
            : "ar cards: option on, mode turned off by the cards button";

    public bool HasSensors => Switch.HasSensors;

    public int ReadSamples(Span<MotionSample> dest)
    {
        if (Switch.Active is { } environment && _phone != null)
        {
            // the phone's samples turn the virtual Vita; the game reads the Vita's own (the switch's environment)
            int n = _phone.ReadSamples(_phoneSamples);
            for (int i = 0; i < n; i++)
            {
                MotionSample sample = _phoneSamples[i];
                if (_lastGyroUs != 0 && sample.TimestampUs > _lastGyroUs)
                {
                    environment.AddGyro(sample.AngularVelocity, (sample.TimestampUs - _lastGyroUs) / 1e6f);
                }

                _lastGyroUs = sample.TimestampUs;
            }
        }

        return Switch.ReadSamples(dest);
    }
}
