using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The firmware's location path on a Wi-Fi Vita: the shell's liblocation_provider (FW 3.74) asks the Skyhook WPS
/// service (https://api.skyhookwireless.com/wps2, XML namespace http://skyhookwireless.com/wps/2005) through SceHttp.
/// With a host location source SceHttp answers that service with the source's position (the service no longer
/// exists); without one the request fails as before. Also the "Gravar tudo" line that says which source is in use and
/// what the guest last got, never the position. Synthetic positions only.
/// </summary>
[Collection("guest")]
public sealed class LocationFirmwarePathTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int ErrNetwork = unchecked((int)0x80431063);
    private const int MethodPost = 1;
    private const string LocationUrl = "https://api.skyhookwireless.com/wps2/location";

    private readonly HleHarness _harness = new(fixture, "location-fw");

    public void Dispose() => _harness.Dispose();

    /// <summary>A made-up position (not a real place of anyone).</summary>
    private static readonly LocationFix s_synthetic = new(10.5, -20.25, double.NaN, 32.4f, float.NaN, float.NaN);

    private sealed class TestSource : ILocationSource
    {
        public LocationFix? Fix;

        public LocationFix? Current => Fix;

        public void Dispose()
        {
        }
    }

    private Http Module => _harness.Module<Http>();

    /// <summary>A LocationRQ as the FW 3.74 client builds it, with two access points.</summary>
    private const string Request =
        "<?xml version='1.0'?><LocationRQ xmlns='http://skyhookwireless.com/wps/2005' version='2.19' rqtime='0'>"
        + "<authentication version='2.2'><simple><username>u</username><realm>r</realm></simple></authentication>"
        + "<access-point><mac>001122334455</mac><signal-strength>-60</signal-strength></access-point>"
        + "<access-point><mac>66778899AABB</mac><signal-strength>-70</signal-strength></access-point></LocationRQ>";

    /// <summary>Sends <paramref name="body"/> to <paramref name="url"/> as the provider does (template, connection and
    /// request with URL, POST); returns the request id and the send result.</summary>
    private (int Request, int Result) Post(string url, string body, bool nonblocking = false)
    {
        if (Module.ObjectCount == 0)
        {
            Assert.Equal(0, Call(Module, "sceHttpInit", 0x10000u));
        }

        int template = Call(Module, "sceHttpCreateTemplate", _harness.Str("WPS API"), 2, 0);
        Assert.True(template > 0);
        int connection = Call(Module, "sceHttpCreateConnectionWithURL", template, _harness.Str(url), 1);
        Assert.True(connection > 0);
        int request = Call(Module, "sceHttpCreateRequestWithURL", connection, MethodPost, _harness.Str(url), (ulong)body.Length);
        Assert.True(request > 0);
        Assert.Equal(0, Call(Module, "sceHttpAddRequestHeader", request, _harness.Str("Content-Type"), _harness.Str("text/xml"), 0u));
        if (nonblocking)
        {
            Assert.Equal(0, Call(Module, "sceHttpSetNonblock", request, 1));
        }

        byte[] bytes = Encoding.UTF8.GetBytes(body);
        uint data = _harness.Alloc((uint)bytes.Length + 1);
        bytes.CopyTo(GuestMemory.Span(data, bytes.Length));
        return (request, Call(Module, "sceHttpSendRequest", request, data, (uint)bytes.Length));
    }

    /// <summary>The status code and the whole body of an answered request.</summary>
    private (int Status, string Body) Read(int request)
    {
        uint word = _harness.Alloc(16);
        Assert.Equal(0, Call(Module, "sceHttpGetStatusCode", request, word));
        int status = (int)GuestMemory.R32(word);
        Assert.Equal(0, Call(Module, "sceHttpGetResponseContentLength", request, word));
        ulong length = GuestMemory.Read<ulong>(word);
        uint buffer = _harness.Alloc(4096);
        var body = new StringBuilder();
        while (true)
        {
            int read = Call(Module, "sceHttpReadData", request, buffer, 64u); // small reads: the body spans several
            Assert.True(read >= 0, $"sceHttpReadData 0x{read:X8}");
            if (read == 0)
            {
                break;
            }

            body.Append(Encoding.UTF8.GetString(GuestMemory.Span(buffer, read)));
        }

        Assert.Equal((ulong)Encoding.UTF8.GetByteCount(body.ToString()), length);
        return (status, body.ToString());
    }

    [Fact]
    public void TheProvidersPositioningRequestGetsTheSourcesPosition()
    {
        _harness.Emu.Host.Location = new FixedLocationSource(s_synthetic);

        (int request, int result) = Post(LocationUrl, Request);

        Assert.Equal(0, result);
        (int status, string body) = Read(request);
        Assert.Equal(200, status);
        Assert.Contains("<LocationRS version='2.19' xmlns='http://skyhookwireless.com/wps/2005'>", body, StringComparison.Ordinal);
        Assert.Contains("<location nap='2'><latitude>10.5000000</latitude><longitude>-20.2500000</longitude><hpe>33</hpe></location>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<error>", body, StringComparison.Ordinal);

        // the response headers carry the XML type and length, as the provider's REST client parses them
        uint header = _harness.Alloc(8);
        uint headerSize = _harness.Alloc(8);
        Assert.Equal(0, Call(Module, "sceHttpGetAllResponseHeaders", request, header, headerSize));
        string headers = Encoding.Latin1.GetString(GuestMemory.Span(GuestMemory.R32(header), (int)GuestMemory.R32(headerSize)));
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", headers, StringComparison.Ordinal);
        Assert.Contains("Content-Type: text/xml\r\n", headers, StringComparison.Ordinal);

        // sending again answers the same exchange, and the request deletes cleanly
        Assert.Equal(0, Call(Module, "sceHttpSendRequest", request, 0u, 0u));
        Assert.Equal(0, Call(Module, "sceHttpDeleteRequest", request));
    }

    [Fact]
    public void WithoutASourceTheServiceIsUnreachableAsBefore()
    {
        Assert.Null(_harness.Emu.Host.Location);

        (int request, int result) = Post(LocationUrl, Request);

        Assert.Equal(ErrNetwork, result);
        Assert.Equal(ErrNetwork, Call(Module, "sceHttpGetStatusCode", request, _harness.Alloc(8)));
    }

    [Fact]
    public void OtherServersAreNotAnsweredWithASource()
    {
        _harness.Emu.Host.Location = new FixedLocationSource(s_synthetic);

        (_, int result) = Post("https://api.example.com/wps2/location", Request);

        Assert.Equal(ErrNetwork, result);
    }

    [Fact]
    public void ASourceWithoutAFixOrWithheldByACaptureAnswersTheServicesError()
    {
        var source = new TestSource();
        _harness.Emu.Host.Location = source;

        (int request, int result) = Post(LocationUrl, Request);
        Assert.Equal(0, result);
        (int status, string body) = Read(request);
        Assert.Equal(200, status);
        Assert.Contains("<LocationRS version='2.19' xmlns='http://skyhookwireless.com/wps/2005'><error>", body, StringComparison.Ordinal);
        Assert.DoesNotContain("<latitude>", body, StringComparison.Ordinal);

        // "Gravar tudo" armed without --capture-location: the position never reaches the guest
        source.Fix = s_synthetic;
        _harness.Emu.Host.LocationWithheld = true;
        (request, result) = Post(LocationUrl, Request);
        Assert.Equal(0, result);
        Assert.DoesNotContain("<latitude>", Read(request).Body, StringComparison.Ordinal);

        _harness.Emu.Host.LocationWithheld = false;
        (request, _) = Post(LocationUrl, Request);
        Assert.Contains("<latitude>10.5000000</latitude>", Read(request).Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ANonBlockingRequestIsAnsweredAtOnce()
    {
        _harness.Emu.Host.Location = new FixedLocationSource(s_synthetic);

        (int request, int result) = Post(LocationUrl, Request, nonblocking: true);

        Assert.Equal(0, result);
        Assert.Contains("<latitude>10.5000000</latitude>", Read(request).Body, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistrationSucceedsAndTilingHasNoTiles()
    {
        Assert.Equal(
            "<?xml version='1.0'?><RegistrationRS version='2.19' xmlns='http://skyhookwireless.com/wps/2005'></RegistrationRS>",
            Http.BuildPositioningResponse("/wps2/registration", "", s_synthetic));
        Assert.Contains("<error>", Http.BuildPositioningResponse("/wps2/tiling", "", s_synthetic), StringComparison.Ordinal);
        // no accuracy from the source: the service's default error radius
        string body = Http.BuildPositioningResponse("/wps2/location", "", s_synthetic with { Accuracy = float.NaN });
        Assert.Contains("<location nap='0'>", body, StringComparison.Ordinal);
        Assert.Contains($"<hpe>{Http.WpsDefaultHpe}</hpe>", body, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCaptureLineNamesTheSourceAndTheLastAnswerWithoutThePosition()
    {
        HostServices host = _harness.Emu.Host;
        Assert.Equal("location: source off (the application is not allowed); last delivered: none yet; Wi-Fi scan: none yet",
            host.LocationDeliveries.Describe(null, false));

        host.Location = new FixedLocationSource(s_synthetic);
        (int request, _) = Post(LocationUrl, Request);
        Read(request);
        string line = host.LocationDeliveries.Describe(host.Location, false);
        Assert.Equal("location: source a fixed position (the setting); last delivered: fix ok via firmware Wi-Fi positioning (WPS) (1 answers); Wi-Fi scan: none yet", line);

        host.LocationWithheld = true;
        Post(LocationUrl, Request);
        line = host.LocationDeliveries.Describe(host.Location, true);
        Assert.Contains("withheld while the capture is armed", line, StringComparison.Ordinal);
        Assert.Contains("last delivered: no fix via firmware Wi-Fi positioning (WPS) (2 answers)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("10.5", line, StringComparison.Ordinal);
        Assert.DoesNotContain("20.25", line, StringComparison.Ordinal);
    }

    [Fact]
    public void SceLibLocationAnswersAreRecordedForTheCapture()
    {
        HostServices host = _harness.Emu.Host;
        host.Location = new FixedLocationSource(s_synthetic);
        Location location = _harness.Module<Location>();
        uint block = _harness.Alloc(0x80);
        Assert.Equal(0, Call(location, "sceLocationOpen", new Ptr<uint>(block), 2u, 1u));

        Assert.Equal(0, Call(location, "sceLocationGetLocation", GuestMemory.R32(block), block + 0x10));

        Assert.Contains("last delivered: fix ok via SceLibLocation (1 answers);", host.LocationDeliveries.Describe(host.Location, false), StringComparison.Ordinal);
    }
}
