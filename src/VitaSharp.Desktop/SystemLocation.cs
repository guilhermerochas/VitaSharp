using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Desktop;

/// <summary>
/// The PC's own location service as the SceLibLocation source (--location=system, the launcher's "system" location option), read from
/// the system's own location client in a child process, which keeps running and prints a line per position:
/// <list type="bullet">
/// <item>Windows: Windows PowerShell's <c>System.Device.Location.GeoCoordinateWatcher</c> (the Windows location service;
/// Settings &gt; Privacy &amp; security &gt; Location, with "Let desktop apps access your location" on);</item>
/// <item>Linux: GeoClue 2's <c>where-am-i</c> client (packages geoclue-2-demo on Debian/Ubuntu, geoclue2-demos on
/// Fedora; its desktop id is allowed by the default geoclue.conf);</item>
/// <item>macOS: <c>CoreLocationCLI</c> on the PATH (<c>brew install corelocationcli</c>; Core Location asks once for
/// its permission).</item>
/// </list>
/// Without the client the setting logs what is missing and location stays off. The position itself is never logged.
/// </summary>
internal static class SystemLocation
{
    /// <summary>GeoClue's demo client, where the distributions install it.</summary>
    internal static readonly string[] GeoClueClients =
    [
        "/usr/libexec/geoclue-2.0/demos/where-am-i",
        "/usr/lib/geoclue-2.0/demos/where-am-i",
    ];

    /// <summary>Windows: polls the watcher once a second and prints "fix lat lon alt accuracy course speed" (invariant,
    /// NaN for what it does not know) or "status &lt;state&gt;" when the state changes.</summary>
    internal const string WindowsScript =
        "$ErrorActionPreference='Stop';Add-Type -AssemblyName System.Device;" +
        "$w=New-Object System.Device.Location.GeoCoordinateWatcher([System.Device.Location.GeoPositionAccuracy]::High);" +
        "$w.Start();$c=[Globalization.CultureInfo]::InvariantCulture;$s='';" +
        "while($true){if($w.Status.ToString() -ne $s){$s=$w.Status.ToString();[Console]::Out.WriteLine('status '+$s)}" +
        "$l=$w.Position.Location;if(-not $l.IsUnknown){[Console]::Out.WriteLine('fix '+$l.Latitude.ToString('R',$c)+' '+" +
        "$l.Longitude.ToString('R',$c)+' '+$l.Altitude.ToString('R',$c)+' '+$l.HorizontalAccuracy.ToString('R',$c)+' '+" +
        "$l.Course.ToString('R',$c)+' '+$l.Speed.ToString('R',$c))};[Console]::Out.Flush();Start-Sleep -Seconds 1}";

    /// <summary>macOS: CoreLocationCLI's format for the same "fix" line (negative values are unknown there).</summary>
    internal const string MacFormat = "fix %latitude %longitude %altitude %h_accuracy %direction %speed";

    /// <summary>The client this host runs (null: none; <paramref name="missing"/> says what to install).</summary>
    internal static ProcessStartInfo? ClientFor(OSPlatform os, Func<string, bool> fileExists, Func<string, string?> findOnPath, out string missing)
    {
        missing = "";
        if (os == OSPlatform.Windows)
        {
            var info = new ProcessStartInfo("powershell.exe");
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", WindowsScript })
            {
                info.ArgumentList.Add(argument);
            }

            return info;
        }

        if (os == OSPlatform.Linux)
        {
            foreach (string client in GeoClueClients)
            {
                if (fileExists(client))
                {
                    var info = new ProcessStartInfo(client);
                    // no timeout (the demo's default is 30 s), the most accurate level GeoClue gives (8 = exact)
                    foreach (string argument in new[] { "-t", "0", "-a", "8" })
                    {
                        info.ArgumentList.Add(argument);
                    }

                    return info;
                }
            }

            missing = "GeoClue 2's where-am-i (Debian/Ubuntu: geoclue-2-demo; Fedora: geoclue2-demos)";
            return null;
        }

        if (os == OSPlatform.OSX)
        {
            if (findOnPath("CoreLocationCLI") is { } cli)
            {
                var info = new ProcessStartInfo(cli);
                foreach (string argument in new[] { "--watch", "--format", MacFormat })
                {
                    info.ArgumentList.Add(argument);
                }

                return info;
            }

            missing = "CoreLocationCLI on the PATH (brew install corelocationcli)";
            return null;
        }

        missing = "a location client for this system";
        return null;
    }

    /// <summary>The source for --location=system, or null (logged) when the host has no client.</summary>
    internal static ILocationSource? TryCreate()
    {
        OSPlatform os = OperatingSystem.IsWindows() ? OSPlatform.Windows : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
        ProcessStartInfo? info = ClientFor(os, File.Exists, FindOnPath, out string missing);
        if (info == null)
        {
            Log.Warn($"Location: the PC's location service needs {missing}; location stays off (or give latitude,longitude)");
            return null;
        }

        try
        {
            return ProcessLocationSource.Start(info);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Log.Warn($"Location: the PC's location client did not start ({e.Message}); location stays off");
            return null;
        }
    }

    private static string? FindOnPath(string name)
    {
        foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(folder, name);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

/// <summary>The lines a location client prints, turned into positions (<see cref="SystemLocation"/>).</summary>
internal sealed class LocationLineParser
{
    private double _latitude = double.NaN, _longitude = double.NaN, _altitude = double.NaN;
    private float _accuracy = float.NaN, _heading = float.NaN, _speed = float.NaN;

    /// <summary>The latest complete position (null: none yet).</summary>
    public LocationFix? Current { get; private set; }

    /// <summary>The client's latest state line ("status Ready", "status Disabled": Windows), for the log.</summary>
    public string? Status { get; private set; }

    /// <summary>One line of the client's output.</summary>
    public void Feed(string line)
    {
        string text = line.Trim();
        if (text.StartsWith("fix ", StringComparison.Ordinal))
        {
            FeedFixLine(text);
            return;
        }

        if (text.StartsWith("status ", StringComparison.Ordinal))
        {
            Status = text["status ".Length..];
            return;
        }

        // GeoClue's where-am-i: a "New location:" block of "Name: value unit" lines, ending with the timestamp
        int colon = text.IndexOf(':');
        if (colon <= 0)
        {
            return;
        }

        string name = text[..colon];
        string value = text[(colon + 1)..].Trim();
        switch (name)
        {
            case "New location":
                Commit();
                ResetBlock();
                break;
            case "Latitude":
                _latitude = Number(value);
                break;
            case "Longitude":
                _longitude = Number(value);
                break;
            case "Accuracy":
                _accuracy = (float)Number(value);
                break;
            case "Altitude":
                _altitude = Number(value);
                break;
            case "Speed":
                _speed = (float)Number(value);
                break;
            case "Heading":
                _heading = (float)Number(value);
                break;
            case "Timestamp":
                Commit();
                ResetBlock();
                break;
        }
    }

    /// <summary>The end of the output: a block without its timestamp still counts.</summary>
    public void End() => Commit();

    private void FeedFixLine(string text)
    {
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return;
        }

        double latitude = Number(parts[1]), longitude = Number(parts[2]);
        double altitude = parts.Length > 3 ? Number(parts[3]) : double.NaN;
        float accuracy = parts.Length > 4 ? Known((float)Number(parts[4])) : float.NaN;
        float course = parts.Length > 5 ? Known((float)Number(parts[5])) : float.NaN;
        float speed = parts.Length > 6 ? Known((float)Number(parts[6])) : float.NaN;
        if (Valid(latitude, longitude))
        {
            Current = new LocationFix(latitude, longitude, altitude, accuracy, course, speed);
        }
    }

    private void Commit()
    {
        if (Valid(_latitude, _longitude))
        {
            Current = new LocationFix(_latitude, _longitude, _altitude, Known(_accuracy), Known(_heading), Known(_speed));
        }
    }

    private void ResetBlock()
    {
        _latitude = _longitude = _altitude = double.NaN;
        _accuracy = _heading = _speed = float.NaN;
    }

    private static bool Valid(double latitude, double longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180;

    /// <summary>Negative accuracy, course or speed: unknown (Core Location's -1, GeoClue's -1 heading/speed).</summary>
    private static float Known(float value) => value >= 0 && float.IsFinite(value) ? value : float.NaN;

    /// <summary>The leading number of a value ("48.858400" and a degree sign, "25.000000 meters", "NaN").</summary>
    private static double Number(string value)
    {
        int end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] is '-' or '+' or '.' or 'e' or 'E' or 'N' or 'a'))
        {
            end++;
        }

        return double.TryParse(value.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ? number : double.NaN;
    }
}

/// <summary>A location client in a child process (<see cref="SystemLocation"/>): its output read on a thread of its own,
/// the process ended with the session.</summary>
internal sealed class ProcessLocationSource : ILocationSource
{
    private readonly Process _process;
    private readonly LocationLineParser _parser = new();
    private readonly object _lock = new();
    private string? _loggedStatus;

    private ProcessLocationSource(Process process) => _process = process;

    public LocationFix? Current
    {
        get
        {
            lock (_lock)
            {
                return _parser.Current;
            }
        }
    }

    /// <summary>Starts the client (throws when it cannot be started).</summary>
    public static ProcessLocationSource Start(ProcessStartInfo info)
    {
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        var process = new Process { StartInfo = info };
        var source = new ProcessLocationSource(process);
        process.OutputDataReceived += (_, e) => source.OnLine(e.Data);
        process.ErrorDataReceived += (_, _) =>
        {
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        Log.Info($"Location: the PC's location service through {Path.GetFileName(info.FileName)}");
        return source;
    }

    /// <summary>One line of the client's output (null: it ended).</summary>
    internal void OnLine(string? line)
    {
        string? status;
        lock (_lock)
        {
            if (line == null)
            {
                _parser.End();
                return;
            }

            _parser.Feed(line);
            status = _parser.Status;
        }

        if (status != null && status != _loggedStatus)
        {
            _loggedStatus = status;
            Log.Info($"Location: the PC's location service is {status}");
        }
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        _process.Dispose();
    }
}
