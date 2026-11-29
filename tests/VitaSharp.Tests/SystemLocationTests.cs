using System.Diagnostics;
using System.Runtime.InteropServices;
using VitaSharp.Core.Host;
using VitaSharp.Desktop;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// --location=system on the PC (<see cref="SystemLocation"/>): the system's own location client per host (Windows
/// PowerShell's GeoCoordinateWatcher, GeoClue 2's where-am-i, CoreLocationCLI), what is logged as missing without it,
/// and the positions read from each client's output (the "fix" line of the Windows script and of CoreLocationCLI's
/// format, GeoClue's "New location:" blocks), with the unknown values the SDK's "invalid". Synthetic output: no client
/// runs.
/// </summary>
public sealed class SystemLocationTests
{
    [Fact]
    public void EachHostRunsItsOwnLocationClient()
    {
        ProcessStartInfo? windows = SystemLocation.ClientFor(OSPlatform.Windows, _ => false, _ => null, out _);
        Assert.NotNull(windows);
        Assert.Equal("powershell.exe", windows.FileName);
        Assert.Contains("System.Device.Location.GeoCoordinateWatcher", windows.ArgumentList[^1]);

        ProcessStartInfo? linux = SystemLocation.ClientFor(OSPlatform.Linux, path => path == SystemLocation.GeoClueClients[1], _ => null, out _);
        Assert.NotNull(linux);
        Assert.Equal(SystemLocation.GeoClueClients[1], linux.FileName);
        Assert.Equal(["-t", "0", "-a", "8"], linux.ArgumentList);

        ProcessStartInfo? mac = SystemLocation.ClientFor(OSPlatform.OSX, _ => false, name => name == "CoreLocationCLI" ? "/opt/homebrew/bin/CoreLocationCLI" : null, out _);
        Assert.NotNull(mac);
        Assert.Equal("/opt/homebrew/bin/CoreLocationCLI", mac.FileName);
        Assert.Equal(["--watch", "--format", SystemLocation.MacFormat], mac.ArgumentList);
    }

    [Fact]
    public void WithoutTheClientTheSettingSaysWhatToInstall()
    {
        Assert.Null(SystemLocation.ClientFor(OSPlatform.Linux, _ => false, _ => null, out string linux));
        Assert.Contains("geoclue-2-demo", linux);
        Assert.Null(SystemLocation.ClientFor(OSPlatform.OSX, _ => false, _ => null, out string mac));
        Assert.Contains("brew install corelocationcli", mac);
    }

    [Fact]
    public void TheFixLineGivesThePositionAndUnknownValuesStayInvalid()
    {
        var parser = new LocationLineParser();
        Assert.Null(parser.Current);
        parser.Feed("status Initializing");
        Assert.Equal("Initializing", parser.Status);
        Assert.Null(parser.Current);

        // Windows: GeoCoordinate's NaN for what the service does not know
        parser.Feed("fix -23.5613 -46.6565 NaN 65 NaN NaN");
        Assert.Equal(new LocationFix(-23.5613, -46.6565, double.NaN, 65f, float.NaN, float.NaN), parser.Current);

        // CoreLocationCLI: -1 for an unknown course and speed
        parser.Feed("fix 48.8584 2.2945 35.5 12.5 -1 -1");
        Assert.Equal(new LocationFix(48.8584, 2.2945, 35.5, 12.5f, float.NaN, float.NaN), parser.Current);
        parser.Feed("fix 48.8584 2.2945 35.5 12.5 90 1.5");
        Assert.Equal(new LocationFix(48.8584, 2.2945, 35.5, 12.5f, 90f, 1.5f), parser.Current);

        // out of range or not a number: the last position stays
        parser.Feed("fix 123 2 0 1 0 0");
        parser.Feed("fix abc def");
        Assert.Equal(48.8584, parser.Current!.Value.Latitude);
    }

    [Fact]
    public void GeoClueBlocksGiveAPositionOnceComplete()
    {
        var parser = new LocationLineParser();
        string[] first =
        [
            "Client object: /org/freedesktop/GeoClue2/Client/1",
            "",
            "New location:",
            "Latitude:    -22.906800°",
            "Longitude:   -43.172900°",
            "Accuracy:    25.000000 meters",
        ];
        foreach (string line in first)
        {
            parser.Feed(line);
        }

        Assert.Null(parser.Current); // the block is not over yet
        parser.Feed("Description: WiFi");
        parser.Feed("Timestamp:   Sun 29 Nov 2026 12:00:00 (1795867200 seconds since the Epoch)");
        Assert.Equal(new LocationFix(-22.9068, -43.1729, double.NaN, 25f, float.NaN, float.NaN), parser.Current);

        // a later block with altitude, speed and heading; one without its timestamp counts at the end of the output
        string[] second =
        [
            "New location:",
            "Latitude:    -22.906900°",
            "Longitude:   -43.173000°",
            "Accuracy:    8.000000 meters",
            "Altitude:    11.000000 meters",
            "Speed:       2.500000 meters/second",
            "Heading:     180.000000°",
        ];
        foreach (string line in second)
        {
            parser.Feed(line);
        }

        parser.End();
        Assert.Equal(new LocationFix(-22.9069, -43.173, 11.0, 8f, 180f, 2.5f), parser.Current);
    }

    [Fact]
    public void TheSystemSettingAsksTheHostForItsSource()
    {
        LocationSpec spec = LocationSpec.Parse("system");
        Assert.Equal(LocationSpecKind.System, spec.Kind);
        var made = new FixedLocationSource(new LocationFix(1, 2, 3, 4, 5, 6));
        Assert.Same(made, spec.CreateSource(() => made));
    }
}
