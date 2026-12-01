using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Hle.Np;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The Wi-Fi scan the firmware's location provider makes through the shell's service object (FW 3.74
/// liblocation_provider, the shell's object calls libnetctl): start (NID_6A56FC3A), the scan-finished IPCINT event (4)
/// to the callback registered with NID_AC326DB7, the result (NID_300E8877), the BSSIDs (NID_A840C74C) and each network
/// (NID_1A254169). With a host location source the emulated Wi-Fi sees a stable synthetic list (never the host's
/// networks); without one nothing changes.
/// </summary>
[Collection("guest")]
public sealed class NetCtlWifiScanTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint CallbackFunc = 0x81000101;
    private const uint CallbackArg = 0x1234;

    private readonly HleHarness _harness = new(fixture, "netctl-wifiscan");
    private readonly List<HleCallbackThread.Call> _events = [];

    public void Dispose() => _harness.Dispose();

    private Net Network => _harness.Module<Net>();

    private static readonly LocationFix s_synthetic = new(10.5, -20.25, double.NaN, 32.4f, float.NaN, float.NaN);

    /// <summary>libnetctl initialised and the provider's IPCINT callback registered, events collected.</summary>
    private void Start(bool withSource)
    {
        if (withSource)
        {
            _harness.Emu.Host.Location = new FixedLocationSource(s_synthetic);
        }

        Network.NetCtlIpcEvents.Sink = _events.Add;
        Assert.Equal(0, Call(Network, "sceNetCtlInit"));
        uint cid = _harness.Alloc(4);
        Assert.Equal(0, Call(Network, "sceNetCtlRegisterCallbackSys1", CallbackFunc, CallbackArg, cid));
    }

    private int Scan() => Call(Network, "sceNetCtlSetSsidList", 0u, 0, 0u);

    [Fact]
    public void AScanWithASourceFindsTheSyntheticNetworks()
    {
        Start(withSource: true);

        Assert.Equal(0, Scan());

        // the provider's callback hears "scan request finished" (4) with its argument
        HleCallbackThread.Call finished = Assert.Single(_events);
        Assert.Equal(CallbackFunc, finished.Func);
        Assert.Equal(new uint[] { 4, CallbackArg }, finished.Args);

        uint error = _harness.Alloc(4);
        GuestMemory.W32(error, 0xFFFFFFFF);
        Assert.Equal(0, Call(Network, "NetCtlSvc03", 4u, error));
        Assert.Equal(0u, GuestMemory.R32(error));

        uint bssids = _harness.Alloc(0x60);
        int count = Call(Network, "NetCtlSvc13", bssids, 16u);
        Assert.Equal(Net.SyntheticAccessPoints.Length, count);
        Assert.True(count >= 3);

        uint info = _harness.Alloc(0x60);
        for (int i = 0; i < count; i++)
        {
            uint bssid = bssids + (uint)(i * 6);
            Net.SyntheticAccessPoint accessPoint = Net.SyntheticAccessPoints[i];
            Assert.Equal(accessPoint.Bssid, GuestMemory.Span(bssid, 6).ToArray());
            Assert.Equal(2, accessPoint.Bssid[0] & 3); // locally administered, unicast: never a real device's address

            GuestMemory.Span(info, 0x60).Fill(0xCC);
            Assert.Equal(0, Call(Network, "NetCtlSvc14", bssid, info, 0u, 0u));
            Assert.Equal(accessPoint.Bssid, GuestMemory.Span(info + 0x10, 6).ToArray());
            Assert.Equal(accessPoint.Ssid, GuestMemory.ReadCString(info + 0x18, 0x21));
            Assert.Equal((uint)accessPoint.Ssid.Length, GuestMemory.R32(info + 0x3C));
            Assert.Equal(accessPoint.RssiDbm, (int)GuestMemory.R32(info + 0x44));
            Assert.Equal(Net.RssiPercent(accessPoint.RssiDbm), (int)GuestMemory.R32(info + 0x48));
            Assert.Equal((uint)accessPoint.Channel, GuestMemory.R32(info + 0x4C));
            ulong scanned = GuestMemory.Read<ulong>(info + 0x08);
            Assert.NotEqual(0ul, scanned);
            Assert.Equal(scanned, GuestMemory.Read<ulong>(info + 0x50)); // the provider ages the entry by this tick
            Assert.True(GuestMemory.Span(info + 0x58, 8).IndexOfAnyExcept((byte)0) < 0);
        }

        Assert.EndsWith("; Wi-Fi scan: 3 synthetic networks (1 scans)",
            _harness.Emu.Host.LocationDeliveries.Describe(_harness.Emu.Host.Location, false), StringComparison.Ordinal);
    }

    [Fact]
    public void TheListIsStableAcrossScansAndTheCountFollowsTheBuffer()
    {
        Start(withSource: true);
        uint first = _harness.Alloc(0x60);
        uint second = _harness.Alloc(0x60);

        Assert.Equal(0, Scan());
        int count = Call(Network, "NetCtlSvc13", first, 16u);
        Assert.Equal(0, Call(Network, "sceNetCtlSetSsidList", 0u, 0, 0u));
        Assert.Equal(count, Call(Network, "NetCtlSvc13", second, 16u));
        Assert.Equal(GuestMemory.Span(first, count * 6).ToArray(), GuestMemory.Span(second, count * 6).ToArray());
        Assert.Equal(2, _events.Count);

        // a smaller buffer gets fewer BSSIDs; NULL is the library's invalid address
        Assert.Equal(2, Call(Network, "NetCtlSvc13", second, 2u));
        Assert.Equal(unchecked((int)0x80412107), Call(Network, "NetCtlSvc13", 0u, 16u));

        // the one-SSID form scans the same way
        Assert.Equal(0, Call(Network, "NetCtlSetSsid", _harness.Str("AnyNet"), 0u));
        Assert.Equal(3, _events.Count);
    }

    [Fact]
    public void BeforeAScanThereAreNoNetworks()
    {
        Start(withSource: true);
        uint bssids = _harness.Alloc(0x60);

        Assert.Equal(0, Call(Network, "NetCtlSvc13", bssids, 16u));
    }

    [Fact]
    public void WithoutASourceTheScanGoesToTheShellsServiceAsBefore()
    {
        Start(withSource: false);
        uint bssids = _harness.Alloc(0x60);
        GuestMemory.Span(bssids, 0x60).Clear();

        Assert.Equal(0, Scan());

        Assert.Empty(_events);
        Assert.NotEqual(Net.SyntheticAccessPoints.Length, Call(Network, "NetCtlSvc13", bssids, 16u));
        Assert.True(GuestMemory.Span(bssids, 0x60).IndexOfAnyExcept((byte)0) < 0);
        uint info = _harness.Alloc(0x60);
        uint known = _harness.Alloc(6);
        Net.SyntheticAccessPoints[0].Bssid.CopyTo(GuestMemory.Span(known, 6));
        Assert.NotEqual(0, Call(Network, "NetCtlSvc14", known, info, 0u, 0u));
        Assert.EndsWith("; Wi-Fi scan: none yet", _harness.Emu.Host.LocationDeliveries.Describe(null, false), StringComparison.Ordinal);
    }

    [Fact]
    public void ABssidTheScanDidNotSeeIsNotAnsweredLocally()
    {
        Start(withSource: true);
        Assert.Equal(0, Scan());
        uint unknown = _harness.Alloc(6);
        new byte[] { 0x02, 0x00, 0x00, 0x00, 0x00, 0x09 }.CopyTo(GuestMemory.Span(unknown, 6));

        Assert.NotEqual(0, Call(Network, "NetCtlSvc14", unknown, _harness.Alloc(0x60), 0u, 0u));
    }
}
