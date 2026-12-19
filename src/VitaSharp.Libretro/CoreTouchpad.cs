using System.Globalization;
using VitaSharp.Core.Host;
using VitaSharp.Core.Input;
using VitaSharp.Core.Util;
using VitaSharp.HostDevices;

namespace VitaSharp.Libretro;

/// <summary>
/// The controller's touch pad as the Vita's touch panels, as on the desktop (<see cref="InputMapper.AddTouchpad"/>): fingers are on the
/// screen, on the rear panel while L2 is held and on both while R2 is. libretro has no touch pad, so the core listens to the
/// controller itself (<see cref="HidTouchpads"/>). Used on the frontend's thread, except <see cref="Describe"/>.
/// </summary>
internal sealed class CoreTouchpad
{
    /// <summary>How many touches are in the log.</summary>
    internal const int LoggedTouches = 10;

    private static volatile CoreTouchpad? s_last;

    private readonly PadSnapshot _fingers = new();
    private volatile ITouchpadSource? _source;
    private volatile bool _isOff;
    private bool _wasTouched;
    private int _touches, _dialogTouches;

    public CoreTouchpad()
    {
        s_last = this;
        if (IsOptionOn)
        {
            _source = StartSource(Say);
        }
        else
        {
            TurnOff();
        }
    }

    /// <summary>The computer's controllers (tests give made-up ones).</summary>
    internal static Func<Action<string>, ITouchpadSource?> StartSource { get; set; } = HidTouchpads.Start;

    /// <summary>On where the frontend has no options too.</summary>
    private static bool IsOptionOn => CoreOptions.Get(CoreOptions.Touchpad) != "off";

    /// <summary>The touch pad in the capture's report: enough to tell why a touch did not arrive.</summary>
    public static string Describe()
    {
        if (s_last is not { } touchpad)
        {
            return "no game";
        }

        string source = touchpad._isOff ? "off (option)" : touchpad._source?.Status ?? "none";
        return string.Create(CultureInfo.InvariantCulture,
            $"{source}; {Volatile.Read(ref touchpad._touches)} touches in this game, {Volatile.Read(ref touchpad._dialogTouches)} of them a dialog's");
    }

    /// <summary>The player's option, which counts at once.</summary>
    public void FollowOption()
    {
        if (IsOptionOn != _isOff)
        {
            return; // another option changed
        }

        if (_isOff)
        {
            _isOff = false;
            _source = StartSource(Say);
        }
        else
        {
            TurnOff();
        }
    }

    /// <summary>The game ended.</summary>
    public void Stop()
    {
        _source?.Dispose();
        _source = null;
    }

    /// <summary>Takes the fingers of now; false when there is none.</summary>
    public bool Read()
    {
        if (_source is not { } source)
        {
            return false;
        }

        source.Read(_fingers);
        bool isTouched = InputMapper.HasFinger(_fingers);
        _wasTouched &= isTouched;
        return isTouched;
    }

    /// <summary>The fingers on the Vita's panels.</summary>
    /// <param name="rear">L2 is held.</param>
    /// <param name="both">R2 is held.</param>
    public MappedInput Map(bool rear, bool both)
    {
        var mapped = new MappedInput();
        InputMapper.AddTouchpad(ref mapped, _fingers, rear, both);
        return mapped;
    }

    /// <summary>Notes a touch that starts, and who got it.</summary>
    public void Note(in MappedInput mapped, bool isDialogs)
    {
        if (_wasTouched)
        {
            return;
        }

        _wasTouched = true;
        _touches++;
        _dialogTouches += isDialogs ? 1 : 0;
        if (_touches > LoggedTouches)
        {
            return;
        }

        TouchPoint at = mapped.FrontCount > 0 ? mapped.Front[0] : mapped.Back[0];
        string panel = mapped.BackCount == 0 ? "the screen" : mapped.FrontCount == 0 ? "the rear panel (L2)" : "both panels (R2)";
        Say(string.Create(CultureInfo.InvariantCulture,
            $"touch at {(int)(at.X * 960)}, {(int)(at.Y * 544)} of 960x544 on {panel}{(isDialogs ? ", a dialog's" : "")}"));
    }

    private void TurnOff()
    {
        _isOff = true;
        Stop();
        Say("off (option)");
    }

    private static void Say(string line) => Log.Info($"libretro: touchpad: {line}");
}
