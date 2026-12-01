using System.Globalization;
using System.Text;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The Wi-Fi positioning service of the firmware's location provider. On a Wi-Fi Vita (the model VitaSharp emulates)
/// the shell's <c>liblocation_provider.suprx</c> (FW 3.74) has no GPS: its Skyhook WPS client (4.7.7.30) POSTs a
/// <c>LocationRQ</c> (XML, namespace <c>http://skyhookwireless.com/wps/2005</c>, version 2.19) with the access points it
/// sees to <c>https://api.skyhookwireless.com/wps2/location</c> through SceHttp and reads the <c>LocationRS</c>
/// (<c>location</c> with <c>latitude</c>, <c>longitude</c>, <c>hpe</c>, <c>nap</c>; or <c>error</c>). The service no
/// longer exists, so with a host location source (<see cref="HostServices.Location"/>) the library answers it here with
/// that source's position: the provider, liblocation and every application on top of them (Near, Maps) run their own
/// code and get the position the player allowed. Without a source the request goes on as any other (offline: no DNS).
/// </summary>
public sealed partial class Http
{
    /// <summary>The service's host. Compared by name because it is fixed in the firmware (the provider's URL string,
    /// FW 3.74): the reason allowed for a name comparison.</summary>
    internal const string WpsHost = "api.skyhookwireless.com";

    /// <summary>The protocol namespace and version the FW 3.74 client sends.</summary>
    internal const string WpsNamespace = "http://skyhookwireless.com/wps/2005";
    internal const string WpsVersion = "2.19";

    /// <summary>The horizontal error reported when the source gives no accuracy, in metres.</summary>
    internal const int WpsDefaultHpe = 150;

    /// <summary>Answers a request to the positioning service from the host's location source; false when the request
    /// is not for the service or there is no source (the caller then sends it as usual). Caller holds the lock.</summary>
    bool TryAnswerPositioning(Obj o, uint postData, uint size)
    {
        if (Emu?.Host is not { Location: { } source } host)
        {
            return false;
        }

        HttpUri.Parts parts = HttpUri.Split(o.Url);
        if (!string.Equals(parts.Host, WpsHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string request = "";
        if (postData != 0 && size > 0)
        {
            request = Encoding.UTF8.GetString(Memory.GuestMemory.Span(postData, (int)Math.Min(size, 1u << 20)));
        }

        LocationFix? fix = host.LocationWithheld ? null : source.Current;
        string body = BuildPositioningResponse(parts.Path, request, fix);
        host.LocationDeliveries.Record("firmware Wi-Fi positioning (WPS)", fix != null);
        Log.Info($"Location: the firmware's Wi-Fi positioning request answered from the host's location source ({(fix != null ? "fix ok" : "no fix")})");

        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string headers = $"HTTP/1.1 200 OK\r\nContent-Type: text/xml\r\nContent-Length: {bodyBytes.Length}\r\n\r\n";
        var exchange = new Exchange
        {
            StatusCode = 200,
            ContentLength = bodyBytes.Length,
            HeaderBlob = Encoding.Latin1.GetBytes(headers),
            HeadersDone = true,
            BodyDone = true,
            Head = o.Method == 2,
        };
        if (!exchange.Head)
        {
            exchange.Chunks.Enqueue(bodyBytes);
        }

        o.Sent = true;
        o.Ex = exchange;
        Signal(o.Id, exchange, NB_EVENT_IN);
        return true;
    }

    /// <summary>The service's XML answer to <paramref name="request"/> sent to <paramref name="path"/>: a
    /// <c>LocationRS</c> with the position for a location request (an <c>error</c> without a fix), an empty
    /// <c>RegistrationRS</c> (registered) for a registration, an <c>error</c> for anything else (tiling: no tiles).</summary>
    internal static string BuildPositioningResponse(string path, string request, LocationFix? fix)
    {
        string head = "<?xml version='1.0'?>";
        string attributes = $" version='{WpsVersion}' xmlns='{WpsNamespace}'";
        if (path.EndsWith("/registration", StringComparison.Ordinal))
        {
            return $"{head}<RegistrationRS{attributes}></RegistrationRS>";
        }

        if (!path.EndsWith("/location", StringComparison.Ordinal))
        {
            return $"{head}<TilingRS{attributes}><error>Unsupported operation</error></TilingRS>";
        }

        if (fix is not { } position || !double.IsFinite(position.Latitude) || !double.IsFinite(position.Longitude))
        {
            return $"{head}<LocationRS{attributes}><error>Unable to locate location</error></LocationRS>";
        }

        int accessPoints = CountOccurrences(request, "<access-point");
        int hpe = float.IsFinite(position.Accuracy) && position.Accuracy > 0 ? (int)MathF.Ceiling(position.Accuracy) : WpsDefaultHpe;
        return string.Create(CultureInfo.InvariantCulture,
            $"{head}<LocationRS{attributes}><location nap='{accessPoints}'><latitude>{position.Latitude:0.0000000}</latitude><longitude>{position.Longitude:0.0000000}</longitude><hpe>{hpe}</hpe></location></LocationRS>");
    }

    static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = text.IndexOf(value, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal);
        }

        return count;
    }
}
