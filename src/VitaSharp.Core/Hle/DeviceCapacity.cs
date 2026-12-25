using System.Buffers.Binary;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle;

/// <summary>
/// The capacity and free space of an emulated storage device (a memory card partition): those of the host drive that
/// holds its folder, capped at 64 GiB (the largest memory card); without a readable drive, 64 GiB with half free. The
/// one source for sceAppMgrGetDevInfo, sceAppUtilCacheGetDevInfo, the device information of sceIoDevctl 0x3001 (and
/// sceCompatGetDevInf, which asks it for ux0:) and the memory card interface (SceMsif).
/// </summary>
public static class DeviceCapacity
{
    /// <summary>The largest memory card: 64 GiB.</summary>
    public const ulong MaxBytes = 64UL << 30;

    /// <summary>Where the host drive's size and free bytes come from (the drive of a folder). Tests set a fixed source:
    /// the real drive's free space moves while other processes write to it, so two reports read a moment apart could
    /// differ. Null = the real drive.</summary>
    internal static Func<string, (ulong Total, ulong Free)>? HostDriveSource;

    /// <summary>The total and free bytes behind <paramref name="hostFolder"/> (a resolved device root).</summary>
    public static (ulong Total, ulong Free) Of(string hostFolder)
    {
        if (Drive(hostFolder) is not { } drive)
        {
            return (MaxBytes, MaxBytes / 2);
        }

        ulong total = Math.Min(drive.Total, MaxBytes);
        return (total, Math.Min(drive.Free, total));
    }

    /// <summary>The host drive's own total and free bytes, not capped; null when the drive cannot be read.</summary>
    private static (ulong Total, ulong Free)? Drive(string hostFolder)
    {
        try
        {
            return HostDriveSource is { } source ? source(hostFolder) : RealDrive(hostFolder);
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary><see cref="Of(string)"/> as the system software gets it: the same free space, and a capacity that leaves
    /// as used what the device's own files take (<see cref="DeviceUsage"/>) and not what else is on the host's drive. The
    /// backup of the Content Manager takes the difference as its size, less <see cref="CardReserve"/> on the memory card.
    /// </summary>
    public static (ulong Total, ulong Free) ForTheSystem(string device, string hostFolder)
    {
        (ulong total, ulong free) = Of(hostFolder);
        ulong? counted = DeviceUsage.Of(hostFolder);
        s_toTheSystem[device] = Told(device, counted, total, free);
        if (counted is not { } used)
        {
            return (total, free);
        }

        // compared by name (exception of the rule against names: the name is fixed by the firmware): backup_restore 3.74
        // keeps the reserve only for the memory card, which it asks for by its device name "ux0:"
        bool reserved = device.StartsWith("ux0:", StringComparison.Ordinal) && free > CardReserve;
        ulong taken = used + (reserved ? CardReserve : 0);
        if (free + taken <= MaxBytes)
        {
            return (free + taken, free);
        }

        if (taken < MaxBytes)
        {
            // a big host drive: the card stays at 64 GiB and its free space is what the files and the reserve leave of it,
            // or the capacity would be the drive's free space plus the files (a 1 TB disk gave a card of 123 GiB)
            return (MaxBytes, MaxBytes - taken);
        }

        // files past 64 GiB: a big card (an SD card or a USB drive of 128-512 GB shows at its size on a Vita), never a
        // full one while the drive has room. Its free space is the drive's, less the reserve; the capacity, the files
        // and the reserve on top of it.
        ulong reserve = reserved ? CardReserve : 0;
        ulong driveFree = Drive(hostFolder)?.Free ?? free;
        ulong cardFree = driveFree > reserve ? driveFree - reserve : 0;
        return (used + reserve + cardFree, cardFree);
    }

    /// <summary>The last used space each device gave the system software (<see cref="ForTheSystem"/>), for the F8 capture.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_toTheSystem = new(StringComparer.Ordinal);

    /// <summary>The session ended (<see cref="Emulator.Dispose"/>): what its system software was told and the counts of
    /// its devices' files go, so the next session in the process counts again and its capture tells only its own.</summary>
    internal static void Forget()
    {
        s_toTheSystem.Clear();
        DeviceUsage.Forget();
    }

    /// <summary>What the system software was told of a device: the bytes its files take, or, while they are not counted,
    /// what the host drive's numbers leave as used.</summary>
    internal static string Told(string device, ulong? counted, ulong total, ulong free) => counted is { } used
        ? $"{device} {used} bytes used (its files counted)"
        : $"{device} its files not counted yet: the host drive's numbers were given ({total - free} bytes used)";

    /// <summary>context.txt's line: the used space the system software was last given for each device it asked about (a
    /// backup's size is that space), and whether the device's files were counted or the host drive's numbers were given.
    /// </summary>
    public static string SystemLine()
    {
        string[] devices = [.. s_toTheSystem.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => entry.Value)];
        string counts = DeviceUsage.StateLine();
        return "storage for the system software: " + (devices.Length == 0 ? "not asked" : string.Join("; ", devices))
            + (counts.Length == 0 ? "" : $"; file counts: {counts}");
    }

    /// <summary>What the memory card's capacity has and its free space leaves out: backup_restore 3.74 adds 32 MiB to
    /// ux0:'s free space when that is over 32 MiB, before it takes it from the capacity.</summary>
    private const ulong CardReserve = 32UL << 20;

    /// <summary>The file system that holds the folder (<see cref="Util.HostDisk"/>), not the root of its path.</summary>
    private static (ulong Total, ulong Free) RealDrive(string hostFolder) => Util.HostDisk.Of(hostFolder);

    /// <summary>The SceIoDevInfo block of devctl 0x3001: u64 capacity, u64 free bytes, u32 cluster size, u32 0
    /// (SceAppMgr 3.74 reads the capacity at +0 and the free bytes at +8 for sceAppMgrGetDevInfo, and the cluster size
    /// at +0x10 to round a space check; study only).</summary>
    public const uint DevInfoSize = 0x18;

    /// <summary>The cluster size the block reports: 4 KiB (no source for the memory card driver's value).</summary>
    public const uint ClusterSize = 0x1000;

    /// <summary>Fills the first <paramref name="length"/> bytes (at most <see cref="DevInfoSize"/>) of the SceIoDevInfo
    /// at <paramref name="info"/> for the device served at <paramref name="hostFolder"/> (null: no readable drive).
    /// <paramref name="systemDevice"/>: the device's name when the caller is the system software (<see cref="ForTheSystem"/>).
    /// </summary>
    public static void WriteDevInfo(uint info, uint length, string? hostFolder, string? systemDevice = null)
    {
        (ulong total, ulong free) = hostFolder == null ? (MaxBytes, MaxBytes / 2) : systemDevice != null ? ForTheSystem(systemDevice, hostFolder) : Of(hostFolder);
        Span<byte> block = stackalloc byte[(int)DevInfoSize];
        block.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(block, total);
        BinaryPrimitives.WriteUInt64LittleEndian(block[8..], free);
        BinaryPrimitives.WriteUInt32LittleEndian(block[0x10..], ClusterSize);
        int count = (int)Math.Min(length, DevInfoSize);
        block[..count].CopyTo(GuestMemory.Span(info, count));
    }
}
