using System.Globalization;
using VitaSharp.Core.Input;

namespace VitaSharp.HostDevices;

/// <summary>
/// The touch pads of DualShock 4 and DualSense, read from the controllers' own HID reports, for a front-end without SDL (the
/// libretro core). The controllers are only listened to: nothing is sent to them, no mode is changed, and every other program that
/// has one keeps it. One thread looks for controllers and each controller has a thread that waits for its reports, so the
/// front-end's thread waits for neither.
/// </summary>
public sealed class HidTouchpads : ITouchpadSource
{
    /// <summary>How often controllers are looked for.</summary>
    private const int LookEveryMs = 2000;

    /// <summary>How long a thread waits for a report before it looks whether it has to end.</summary>
    private const int ReportWaitMs = 250;

    private readonly IHidSystem _system;
    private readonly Action<string> _log;
    private readonly int _lookEveryMs;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Lock _lock = new();

    // under the lock
    private readonly HashSet<string> _refused = [];
    private Pad[] _pads = [];
    private string _without = "still looking";

    private volatile bool _isStopped;

    internal HidTouchpads(IHidSystem system, Action<string> log, int lookEveryMs)
    {
        _system = system;
        _log = log;
        _lookEveryMs = lookEveryMs;
        new Thread(Look) { IsBackground = true, Name = "touch pads" }.Start();
    }

    /// <summary>Starts to look for controllers, without waiting for the first look.</summary>
    /// <param name="log">Takes a line when a controller comes, goes or cannot be used (any thread).</param>
    public static HidTouchpads? Start(Action<string> log)
    {
        if (HidSystem.Create() is { } system)
        {
            return new HidTouchpads(system, log, LookEveryMs);
        }

        log("none (not read on this operating system)");
        return null;
    }

    public string Status
    {
        get
        {
            lock (_lock)
            {
                return _pads.Length == 0 ? _without : string.Join("; ", _pads.Select(static pad => pad.Describe()));
            }
        }
    }

    public void Read(PadSnapshot into)
    {
        lock (_lock)
        {
            into.HasTouchpad = false;
            Array.Clear(into.FingerDown);
            foreach (Pad pad in _pads)
            {
                into.HasTouchpad |= pad.State.HasTouchpad;
                if (InputMapper.HasFinger(pad.State))
                {
                    CopyFingers(pad.State, into);
                    return;
                }
            }
        }
    }

    /// <summary>The threads end by themselves; nobody waits for them.</summary>
    public void Dispose()
    {
        _isStopped = true;
        _stop.Set();
    }

    private static void CopyFingers(PadSnapshot from, PadSnapshot to)
    {
        from.FingerDown.CopyTo(to.FingerDown, 0);
        from.FingerX.CopyTo(to.FingerX, 0);
        from.FingerY.CopyTo(to.FingerY, 0);
    }

    private void Look()
    {
        const string None = "none (no DualShock 4 or DualSense on this computer; a program that turns one into another controller can hide it)";
        var devices = new List<HidEntry>();
        bool isNoneSaid = false;
        do
        {
            devices.Clear();
            try
            {
                _system.List(devices);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
            {
                SetWithout($"none (the system's list of devices cannot be read: {e.GetType().Name})");
                _log(Status);
                return;
            }

            bool isAny = false;
            foreach (HidEntry device in devices)
            {
                if (TouchpadReport.Model(device.Vendor, device.Product) is { } model)
                {
                    isAny = true;
                    Follow(device, model);
                }
            }

            if (!isAny)
            {
                SetWithout(None);
                if (!isNoneSaid)
                {
                    _log(None);
                }
            }

            isNoneSaid = !isAny;
        }
        while (!_stop.WaitOne(_lookEveryMs));
    }

    private void SetWithout(string reason)
    {
        lock (_lock)
        {
            _without = reason;
        }
    }

    /// <summary>Gives a new controller its thread.</summary>
    private void Follow(HidEntry device, string model)
    {
        var pad = new Pad(device, model);
        lock (_lock)
        {
            if (Array.Exists(_pads, other => other.Device.Path == device.Path))
            {
                return;
            }

            _pads = [.. _pads, pad];
        }

        new Thread(() => Listen(pad)) { IsBackground = true, Name = "touch pad" }.Start();
    }

    private void Listen(Pad pad)
    {
        using IHidReader? reader = _system.Open(pad.Device.Path, out string error);
        if (reader == null)
        {
            Refuse(pad, $"{pad.Model}: no touch pad, {error}");
            return;
        }

        lock (_lock)
        {
            _refused.Remove(pad.Device.Path);
        }

        byte[] report = new byte[1024];
        var read = new PadSnapshot();
        int length = 0;
        while (!_isStopped && (length = reader.Read(report, ReportWaitMs)) >= 0)
        {
            if (length > 0)
            {
                Take(pad, TouchpadReport.Read(report.AsSpan(0, length), pad.Device.Product, read), read);
            }
        }

        Remove(pad, "none (the controller is gone)");
        if (length < 0)
        {
            _log($"{pad.Model}: gone");
        }
    }

    private void Take(Pad pad, TouchpadReportKind kind, PadSnapshot read)
    {
        bool isNew;
        lock (_lock)
        {
            pad.Reports++;
            isNew = kind != TouchpadReportKind.Other && kind != pad.Kind;
            if (isNew)
            {
                pad.Kind = kind;
                pad.State.HasTouchpad = kind == TouchpadReportKind.Fingers;
            }

            if (kind == TouchpadReportKind.WithoutTouchpad)
            {
                Array.Clear(read.FingerDown);
            }

            CopyFingers(read, pad.State);
        }

        if (isNew)
        {
            _log(pad.What());
        }
    }

    /// <summary>The controller is not followed any more; the next look may find it again.</summary>
    private void Remove(Pad pad, string reason)
    {
        lock (_lock)
        {
            _pads = [.. _pads.Where(other => other != pad)];
            _without = reason;
        }
    }

    /// <summary>The controller cannot be opened. Each look tries again, and the log has it once.</summary>
    private void Refuse(Pad pad, string reason)
    {
        bool isNew;
        lock (_lock)
        {
            isNew = _refused.Add(pad.Device.Path);
        }

        Remove(pad, reason);
        if (isNew)
        {
            _log(reason);
        }
    }

    private sealed class Pad(HidEntry device, string model)
    {
        public HidEntry Device { get; } = device;

        public string Model { get; } = model;

        public PadSnapshot State { get; } = new();

        public TouchpadReportKind Kind { get; set; }

        public long Reports { get; set; }

        public string What() => Kind switch
        {
            TouchpadReportKind.Fingers => $"{Model}: its touch pad is the Vita's screen",
            TouchpadReportKind.WithoutTouchpad => $"{Model}: no touch pad, its short Bluetooth reports have none (with the USB cable they have)",
            _ => $"{Model}: no report of it yet",
        };

        public string Describe()
        {
            int fingers = State.FingerDown.Count(static down => down);
            return string.Create(CultureInfo.InvariantCulture, $"{What()}, {Reports} reports, {fingers} fingers now");
        }
    }
}
