using System.Text;
using VitaSharp.Core.Hle.Np;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// The Wi-Fi scan the firmware's location provider asks for. On a Wi-Fi Vita the shell's
/// <c>liblocation_provider.suprx</c> (FW 3.74) sends the positioning service the access points it sees: it asks the
/// shell's service object (the one the shell gives it at module start) to scan, and that object calls libnetctl:
/// NID_AB1462C5(4), then NID_6A56FC3A(ssids, 0, NULL) to start the scan; the service reports
/// <c>SCE_NET_CTL_IPCINT_EVENT_TYPE_SCAN_REQ_FINISHED</c> (4) to the callback the provider registered with NID_AC326DB7;
/// the provider reads the scan's error code with NID_300E8877(4, &amp;error), the BSSIDs with NID_A840C74C(bssids[16],
/// 16) (the count of BSSIDs), and each network with NID_1A254169(bssid, info 0x60, NULL, NULL). The emulated unit has
/// no Wi-Fi radio: with a host location source (the player allowed location) the scan finds a fixed, synthetic list of
/// networks (locally administered BSSIDs, made-up names: never the host's networks), so the provider's own code builds
/// its <c>LocationRQ</c> with access points and the answer comes from the source (Http.Wps.cs). Without a source the
/// requests go to the shell's service as before.
/// </summary>
public sealed partial class Net
{
    /// <summary>The event the shell's service sends when a scan request finished (the provider's IPCINT callback).</summary>
    internal const int NetCtlIpcIntEventScanFinished = 4;

    /// <summary>The size of a scan entry NID_1A254169 writes.</summary>
    internal const uint ScanInfoSize = 0x60;

    /// <summary>At most this many BSSIDs fit the 0x60-byte buffer of NID_A840C74C.</summary>
    internal const int ScanBssidMax = 16;

    /// <summary>One network of the synthetic scan.</summary>
    internal readonly record struct SyntheticAccessPoint(byte[] Bssid, string Ssid, int RssiDbm, int Channel, int Security);

    /// <summary>The networks the emulated Wi-Fi sees: stable (the same on every scan and every run), locally
    /// administered addresses (bit 1 of the first byte: never a real vendor's), made-up names.</summary>
    internal static readonly SyntheticAccessPoint[] SyntheticAccessPoints =
    [
        new([0x02, 0x56, 0x53, 0x00, 0x00, 0x01], "VitaSharp-AP-1", -55, 1, 0),
        new([0x02, 0x56, 0x53, 0x00, 0x00, 0x02], "VitaSharp-AP-2", -67, 6, 0),
        new([0x02, 0x56, 0x53, 0x00, 0x00, 0x03], "VitaSharp-AP-3", -78, 11, 0),
    ];

    [SnapshotIgnore] // a scan is not kept across a load: the provider scans again
    bool _wifiScanDone;

    [SnapshotIgnore]
    ulong _wifiScanTick;

    /// <summary>The callback thread of the service's IPCINT events (the libnetctl callbacks of the system lists).</summary>
    [SnapshotIgnore]
    readonly HleCallbackThread _netctlIpcEvents = new("SceNetCtlIpcIntEvent");

    /// <summary>Tests: the IPCINT events go here synchronously instead of to a guest thread.</summary>
    internal HleCallbackThread NetCtlIpcEvents => _netctlIpcEvents;

    /// <summary>Whether the emulated Wi-Fi has networks to scan: the player gave a location source.</summary>
    bool SyntheticScanAvailable => Emu?.Host.Location != null;

    /// <summary>A scan started (NID_6A56FC3A): with a location source it finishes at once with the synthetic list and
    /// the IPCINT callbacks get the scan-finished event; false without a source (the caller goes on as before).</summary>
    bool TryStartSyntheticScan()
    {
        if (!SyntheticScanAvailable)
        {
            return false;
        }

        List<NetCallback> callbacks = [];
        lock (_inetCallbacks)
        {
            _wifiScanDone = true;
            _wifiScanTick = Rtc.NowTick;
            callbacks.AddRange(_sysCallbacks1.Values);
        }

        Emu!.Host.LocationDeliveries.RecordScan(SyntheticAccessPoints.Length);
        foreach (NetCallback callback in callbacks)
        {
            _netctlIpcEvents.Post(Emu, 0x10000100, callback.Func, [NetCtlIpcIntEventScanFinished, callback.Arg]);
        }

        return true;
    }

    /// <summary>NID_300E8877 for the scan-finished event after a synthetic scan: no error.</summary>
    bool TryScanResult(uint eventType, uint error, out int result)
    {
        result = 0;
        if (eventType != NetCtlIpcIntEventScanFinished || !SyntheticScanAvailable || !_netctlInited || error == 0)
        {
            return false;
        }

        GuestMemory.W32(error, 0);
        return true;
    }

    /// <summary>NID_A840C74C: the BSSIDs of the last synthetic scan (6 bytes each, at most <paramref name="max"/> and
    /// 16), returning how many.</summary>
    bool TryScanBssids(uint bssids, uint max, out int result)
    {
        result = 0;
        if (!SyntheticScanAvailable || !_netctlInited)
        {
            return false;
        }

        if (bssids == 0)
        {
            result = NETCTL_INVALID_ADDR;
            return true;
        }

        if (!_wifiScanDone)
        {
            return true;
        }

        int count = Math.Min(Math.Min((int)Math.Min(max, int.MaxValue), ScanBssidMax), SyntheticAccessPoints.Length);
        for (int i = 0; i < count; i++)
        {
            SyntheticAccessPoints[i].Bssid.CopyTo(GuestMemory.Span(bssids + (uint)(i * 6), 6));
        }

        result = count;
        return true;
    }

    /// <summary>NID_1A254169: the entry of the synthetic network <paramref name="mac"/> (0x60 bytes: +0x08 and +0x50
    /// the RTC tick of the scan, +0x10 the BSSID, +0x18 the SSID, +0x3C its length, +0x40 the security, +0x44 the RSSI
    /// in dBm, +0x48 the RSSI in percent, +0x4C the channel); a BSSID the scan did not see goes on as before.</summary>
    bool TryScanInfo(uint mac, uint info, out int result)
    {
        result = 0;
        if (!SyntheticScanAvailable || !_netctlInited || !_wifiScanDone || mac == 0 || info == 0)
        {
            return false;
        }

        ReadOnlySpan<byte> wanted = GuestMemory.Span(mac, 6);
        foreach (SyntheticAccessPoint accessPoint in SyntheticAccessPoints)
        {
            if (!wanted.SequenceEqual(accessPoint.Bssid))
            {
                continue;
            }

            WriteScanInfo(info, accessPoint, _wifiScanTick);
            return true;
        }

        return false;
    }

    static void WriteScanInfo(uint info, SyntheticAccessPoint accessPoint, ulong tick)
    {
        GuestMemory.Span(info, (int)ScanInfoSize).Clear();
        GuestMemory.Write(info + 0x08, tick);
        accessPoint.Bssid.CopyTo(GuestMemory.Span(info + 0x10, 6));
        byte[] ssid = Encoding.ASCII.GetBytes(accessPoint.Ssid);
        ssid.CopyTo(GuestMemory.Span(info + 0x18, ssid.Length));
        GuestMemory.W32(info + 0x3C, (uint)ssid.Length);
        GuestMemory.W32(info + 0x40, (uint)accessPoint.Security);
        GuestMemory.W32(info + 0x44, (uint)accessPoint.RssiDbm);
        GuestMemory.W32(info + 0x48, (uint)RssiPercent(accessPoint.RssiDbm));
        GuestMemory.W32(info + 0x4C, (uint)accessPoint.Channel);
        GuestMemory.Write(info + 0x50, tick);
    }

    /// <summary>The usual dBm to quality mapping (-100 dBm 0%, -50 dBm and above 100%).</summary>
    internal static int RssiPercent(int rssiDbm) => Math.Clamp(2 * (rssiDbm + 100), 0, 100);
}
