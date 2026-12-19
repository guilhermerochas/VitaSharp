using System.Collections.Concurrent;
using VitaSharp.HostDevices;

namespace VitaSharp.Tests;

/// <summary>Made-up controllers for <see cref="HidTouchpads"/>: the test plugs them in and sends their reports. Every wait is for
/// something that happens; the limit only ends a test that would wait for ever.</summary>
internal sealed class FakeHid : IHidSystem, IDisposable
{
    public const ushort Sony = 0x054C, DualShock4 = 0x05C4, DualShock4Slim = 0x09CC, DualShock4Adapter = 0x0BA0, DualSense = 0x0CE6, DualSenseEdge = 0x0DF2;

    /// <summary>Every path has it, as a real one can have the controller's address: no log may.</summary>
    public const string Secret = "a1b2c3d4e5f6";

    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(60);

    private readonly BlockingCollection<FakeHidReader> _opened = [];
    private readonly ConcurrentBag<FakeHidReader> _all = [];
    private readonly BlockingCollection<string> _lines = [];
    private readonly SemaphoreSlim _looks = new(0), _opens = new(0);
    private volatile HidEntry[] _devices = [];

    /// <summary>Why a controller is not opened; null: it is.</summary>
    public volatile string? Refusal;

    /// <summary>The system's list cannot be read.</summary>
    public volatile bool IsBroken;

    /// <summary>The lines of the log so far.</summary>
    public ConcurrentQueue<string> Log { get; } = new();

    public static HidEntry Entry(ushort product, int number = 0) => new($"hid#{Secret}#{number}", Sony, product);

    public void Plug(params HidEntry[] devices) => _devices = devices;

    public void Write(string line)
    {
        Log.Enqueue(line);
        _lines.Add(line);
    }

    /// <summary>Waits for the next line of the log.</summary>
    public string NextLine()
    {
        Assert.True(_lines.TryTake(out string? line, s_limit), "no line came");
        Assert.DoesNotContain(Secret, line!, StringComparison.Ordinal);
        return line!;
    }

    /// <summary>Waits for the next controller to be opened.</summary>
    public FakeHidReader NextReader()
    {
        Assert.True(_opened.TryTake(out FakeHidReader? reader, s_limit), "no controller was opened");
        return reader!;
    }

    /// <summary>Waits until the controllers were looked for so many times more.</summary>
    public void WaitForLooks(int count) => WaitFor(_looks, count);

    /// <summary>Waits until a controller was tried so many times more.</summary>
    public void WaitForOpens(int count) => WaitFor(_opens, count);

    public void List(List<HidEntry> devices)
    {
        _looks.Release();
        if (IsBroken)
        {
            throw new IOException(Secret);
        }

        devices.AddRange(_devices);
    }

    public IHidReader? Open(string path, out string error)
    {
        _opens.Release();
        if (Refusal is { } refusal)
        {
            error = refusal;
            return null;
        }

        error = "";
        var reader = new FakeHidReader(path);
        _all.Add(reader);
        _opened.Add(reader);
        return reader;
    }

    /// <summary>No thread stays in a read of a controller of this test.</summary>
    public void Dispose()
    {
        _devices = [];
        foreach (FakeHidReader reader in _all)
        {
            reader.Unplug();
        }
    }

    internal static void WaitFor(SemaphoreSlim happened, int count)
    {
        for (int time = 0; time < count; time++)
        {
            Assert.True(happened.Wait(s_limit), "it did not happen");
        }
    }
}

/// <summary>An open controller of <see cref="FakeHid"/>.</summary>
internal sealed class FakeHidReader(string path) : IHidReader
{
    private readonly BlockingCollection<byte[]> _reports = [];
    private readonly SemaphoreSlim _taken = new(0), _closed = new(0);
    private bool _isGiven;

    public string Path { get; } = path;

    /// <summary>Sends a report and waits until it was used: the thread of the controller asks for the next one.</summary>
    public void Send(byte[] report)
    {
        _reports.Add(report);
        FakeHid.WaitFor(_taken, 1);
    }

    /// <summary>Ends the read that is waiting without a report, as a time without one does.</summary>
    public void EndWait() => _reports.Add([]);

    public void Unplug() => _reports.CompleteAdding();

    public void WaitUntilClosed() => FakeHid.WaitFor(_closed, 1);

    public int Read(Span<byte> report, int timeoutMs)
    {
        if (_isGiven)
        {
            _isGiven = false;
            _taken.Release();
        }

        if (!_reports.TryTake(out byte[]? next, Timeout.Infinite))
        {
            return -1; // unplugged, and every report was read
        }

        _isGiven = true;
        next.CopyTo(report);
        return next.Length;
    }

    public void Dispose() => _closed.Release();
}

/// <summary>Input reports as the controllers send them. The places are the ones of the Linux driver (hid-playstation.c), written
/// out here and not taken from the code under test.</summary>
internal static class FakeReport
{
    public const int DualShock4UsbCount = 33, DualShock4BluetoothCount = 35, DualShock4TouchSize = 9;

    /// <summary>A finger: where it is on the touch pad, in its own points; null is one that is up.</summary>
    public static byte[] Finger((int X, int Y)? place)
    {
        (int x, int y) = place ?? (0, 0);
        return [(byte)(place == null ? 0x85 : 0x05), (byte)x, (byte)((x >> 8) | ((y & 0x0F) << 4)), (byte)(y >> 4)];
    }

    /// <summary>DualShock 4 with the cable: report 1, with one touch report whose fingers start at byte 35.</summary>
    public static byte[] DualShock4Usb((int X, int Y)? first, (int X, int Y)? second = null, int size = 64)
    {
        byte[] report = Report(0x01, size, 35, first, second);
        report[DualShock4UsbCount] = 1;
        return report;
    }

    /// <summary>DualShock 4 over Bluetooth: report 0x11, two bytes later.</summary>
    public static byte[] DualShock4Bluetooth((int X, int Y)? first, (int X, int Y)? second = null, int size = 78)
    {
        byte[] report = Report(0x11, size, 37, first, second);
        report[1] = 0xC0;
        report[DualShock4BluetoothCount] = 1;
        return report;
    }

    /// <summary>DualSense with the cable: report 1, with the fingers at byte 33.</summary>
    public static byte[] DualSenseUsb((int X, int Y)? first, (int X, int Y)? second = null) => Report(0x01, 64, 33, first, second);

    /// <summary>DualSense over Bluetooth: report 0x31, one byte later.</summary>
    public static byte[] DualSenseBluetooth((int X, int Y)? first, (int X, int Y)? second = null) => Report(0x31, 78, 34, first, second);

    private static byte[] Report(byte number, int size, int fingers, (int X, int Y)? first, (int X, int Y)? second)
    {
        byte[] report = new byte[size];
        report[0] = number;
        Finger(first).CopyTo(report, fingers);
        Finger(second).CopyTo(report, fingers + 4);
        return report;
    }
}
