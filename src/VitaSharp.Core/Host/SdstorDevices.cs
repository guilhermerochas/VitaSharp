using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Host;

/// <summary>One entry of a device's partition table (the SCE master block).</summary>
/// <param name="Code">The partition's code (3 os0, 4 vs0, 7 ur0, 8 ux0...; <see cref="SdstorDevices.PartitionName"/>).</param>
/// <param name="Type">The file system type byte (6 FAT16, 7 exFAT, 0xDA raw).</param>
/// <param name="Active">The active flag (the "act" copy of a doubled partition such as os0; "ina" the other).</param>
/// <param name="FirstSector">The first sector, from the device's start.</param>
/// <param name="SectorCount">The size in sectors.</param>
public readonly record struct SdstorPartition(byte Code, byte Type, bool Active, uint FirstSector, uint SectorCount);

/// <summary>A window of a block image: what a "sdstor0:" path opens.</summary>
/// <param name="Image">The device's image.</param>
/// <param name="FirstSector">The window's first sector in the device.</param>
/// <param name="SectorCount">The window's size in sectors.</param>
public readonly record struct SdstorWindow(BlockImage Image, ulong FirstSector, ulong SectorCount)
{
    /// <summary>The window's size in bytes.</summary>
    public long Length => (long)SectorCount * BlockImage.SectorSize;

    /// <summary>The window's first byte in the device.</summary>
    public long Start => (long)FirstSector * BlockImage.SectorSize;
}

/// <summary>
/// The block devices of SceSdstor (os0:kd/sdstor.skprx 3.74, its strings and tables read in the module, study only;
/// the table layout as psdevwiki's "Partitions" page has it). sdstor registers the device "sdstor0:" (its file system
/// "sdstor_dev_fs"), whose names are "&lt;device&gt;-&lt;lp|pp&gt;-&lt;act|ina|ign&gt;-&lt;partition&gt;":
/// the device ("int" the internal eMMC, "xmc" the memory card, "mcd" the memory card's media id area, "gcd"/"ext" the
/// game card, "uma"/"usd" USB storage), a logical or physical partition, the active copy, the inactive copy or either,
/// and the partition by name ("os", "vsh", "user", "userext"... in code order, "entire" the whole device). The
/// partitions come from the device's first sector, the SCE master block: "Sony Computer Entertainment Inc." at 0,
/// version at 0x20, size in sectors at 0x24, then 16 entries of 17 bytes at 0x50 (first sector, size, code, type,
/// active, flags, a half-word) and 0xAA55 at 0x1FE.
/// <para>
/// The emulator serves a device only when an image backs it (<see cref="HostServices.EmmcImage"/>,
/// <see cref="HostServices.MemoryCardImage"/>, <see cref="HostServices.GameCardImage"/>): its partitions are then
/// reached by those names (an image without the master block, such as an SD card in a game card slot adapter, has
/// only "entire"); without an image the name reaches no device, as before. USB storage has no image.
/// </para>
/// </summary>
public static class SdstorDevices
{
    /// <summary>The device sdstor registers.</summary>
    public const string DeviceName = "sdstor0:";

    /// <summary>The master block's magic.</summary>
    public const string MasterMagic = "Sony Computer Entertainment Inc.";

    /// <summary>Where the partition entries start and their count and size.</summary>
    public const int PartitionTableOffset = 0x50, PartitionCount = 16, PartitionEntrySize = 17;

    /// <summary>The partition names by code, as sdstor's table (0 "unused" ... 0xE "pidata"); "entire" is the whole
    /// device.</summary>
    private static readonly string[] s_partitionNames =
    [
        "unused", "idstor", "sloader", "os", "vsh", "vshdata", "vtrm", "user", "userext", "gamero", "gamerw", "updater",
        "sysdata", "mediaid", "pidata",
    ];

    /// <summary>The mount names of the partition codes (logs and the F8 capture).</summary>
    private static readonly string[] s_mountNames =
    [
        "empty", "idstor", "sloader", "os0", "vs0", "vd0", "tm0", "ur0", "ux0", "gro0", "grw0", "ud0", "sa0", "mediaid",
        "pd0",
    ];

    /// <summary>sdstor's name of a partition code ("os" for 3), or null for a code outside its table.</summary>
    public static string? PartitionName(byte code) => code < s_partitionNames.Length ? s_partitionNames[code] : null;

    /// <summary>The mount a partition code is ("os0" for 3), or its code in hex.</summary>
    public static string MountName(byte code) =>
        code < s_mountNames.Length ? s_mountNames[code] : string.Create(CultureInfo.InvariantCulture, $"code 0x{code:X}");

    /// <summary>True when <paramref name="path"/> names a sdstor device ("sdstor0:...").</summary>
    public static bool IsSdstorPath(string path) => path.StartsWith(DeviceName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The partitions of the device's master block, or null when its first sector is not one (too small,
    /// another magic or no 0xAA55).</summary>
    public static SdstorPartition[]? ReadPartitions(BlockImage image)
    {
        if (image.SectorCount < 1)
        {
            return null;
        }

        Span<byte> block = stackalloc byte[BlockImage.SectorSize];
        image.Read(0, block);
        return ParsePartitions(block);
    }

    /// <summary>The partitions of a master block (sector 0), or null when it is not one.</summary>
    public static SdstorPartition[]? ParsePartitions(ReadOnlySpan<byte> block)
    {
        if (block.Length < BlockImage.SectorSize
            || !block[..MasterMagic.Length].SequenceEqual(Encoding.ASCII.GetBytes(MasterMagic))
            || BinaryPrimitives.ReadUInt16LittleEndian(block[0x1FE..]) != 0xAA55)
        {
            return null;
        }

        var partitions = new List<SdstorPartition>(PartitionCount);
        for (int i = 0; i < PartitionCount; i++)
        {
            ReadOnlySpan<byte> entry = block.Slice(PartitionTableOffset + i * PartitionEntrySize, PartitionEntrySize);
            byte code = entry[8];
            if (code == 0)
            {
                continue;
            }

            partitions.Add(new SdstorPartition(code, entry[9], entry[10] != 0,
                BinaryPrimitives.ReadUInt32LittleEndian(entry), BinaryPrimitives.ReadUInt32LittleEndian(entry[4..])));
        }

        return partitions.ToArray();
    }

    /// <summary>The image a device name serves: "int" the eMMC, "xmc" and "mcd" the memory card, "gcd" and "ext" the
    /// game card slot; null for the others (no image) and unknown names.</summary>
    private static BlockImage? DeviceImage(string device, HostServices host) => device switch
    {
        "int" => host.EmmcImage,
        "xmc" or "mcd" => host.MemoryCardImage,
        "gcd" or "ext" => host.GameCardImage,
        _ => null,
    };

    /// <summary>True when the image in the game card slot is an SD card (in a slot adapter) rather than a game card:
    /// it has no SCE master block. sdif.skprx 3.74 tells them apart on the bus (an SD card answers ACMD41, a game
    /// card only the MMC commands); an image has no bus, and a game card always carries the master block.</summary>
    public static bool IsSdCard(BlockImage image) => ReadPartitions(image) == null;

    /// <summary>
    /// The window a "sdstor0:" path names on the host's images, or null when it reaches no device: a malformed name,
    /// a device without an image, a partition the table does not have, a range past the device's end. Names are
    /// sdstor's fixed vocabulary (lower case), compared as such.
    /// </summary>
    public static SdstorWindow? Resolve(string path, HostServices host)
    {
        if (!IsSdstorPath(path))
        {
            return null;
        }

        string[] parts = path[DeviceName.Length..].TrimStart('/').Split('-');
        if (parts.Length != 4 || DeviceImage(parts[0], host) is not { } image)
        {
            return null;
        }

        string kind = parts[1];
        string activity = parts[2];
        string name = parts[3];
        if (kind is not ("lp" or "pp") || activity is not ("act" or "ina" or "ign"))
        {
            return null;
        }

        if (name == "entire")
        {
            return new SdstorWindow(image, 0, (ulong)image.SectorCount);
        }

        if (kind != "lp" || ReadPartitions(image) is not { } partitions)
        {
            return null;
        }

        foreach (SdstorPartition partition in partitions)
        {
            if (PartitionName(partition.Code) != name)
            {
                continue;
            }

            bool matches = activity switch
            {
                "act" => partition.Active,
                "ina" => !partition.Active,
                _ => true,
            };
            if (!matches)
            {
                continue;
            }

            ulong end = (ulong)partition.FirstSector + partition.SectorCount;
            if (end > (ulong)image.SectorCount)
            {
                return null;
            }

            return new SdstorWindow(image, partition.FirstSector, partition.SectorCount);
        }

        return null;
    }

    /// <summary>
    /// The mount (served from a host folder) a "sdstor0:" name is the raw partition of: the internal "user" partition
    /// is ur0:; ux0: is the memory card whole ("xmc-...-entire") when <paramref name="cardHoldsUx0"/> (the system's
    /// non-volatile data says the card holds it, a PS Vita with a memory card), else the internal "userext" (no card).
    /// Null for any other name. The raw side is what a format writes (vs0:vsh/common/backup_restore.suprx 3.74 formats
    /// ur0: and ux0: before a restoration, choosing ux0:'s name by that same word).
    /// </summary>
    public static string? FolderMountOf(string path, bool cardHoldsUx0)
    {
        if (!IsSdstorPath(path))
        {
            return null;
        }

        string[] parts = path[DeviceName.Length..].TrimStart('/').Split('-');
        if (parts.Length != 4 || parts[2] is not ("act" or "ina" or "ign"))
        {
            return null;
        }

        return (parts[0], parts[1], parts[3]) switch
        {
            ("int", "lp", "user") => "ur0",
            ("int", "lp", "userext") when !cardHoldsUx0 => "ux0",
            ("xmc", "lp" or "pp", "entire") when cardHoldsUx0 => "ux0",
            _ => null,
        };
    }

    /// <summary>The F8 capture's lines: each block device the emulator exposes, its size and partitions (never the
    /// image's path).</summary>
    public static IEnumerable<string> CaptureLines(HostServices host)
    {
        yield return DeviceLine("eMMC (sdstor0:int, sdif host 0)", host.EmmcImage);
        yield return DeviceLine("memory card (sdstor0:xmc, msif)", host.MemoryCardImage);
        yield return host.GameCardImage is { } slot
            ? DeviceLine("game card slot (sdstor0:gcd, sdif host 1)", slot, IsSdCard(slot) ? "SD card"
                : slot.Card is { } card ? $"game card (MMC) from a {card.Label} image, authenticated with its keys" : "game card (MMC)")
            : "block device game card slot (sdstor0:gcd, sdif host 1): no image (a game card dump on gro0: fills the slot at the file level)";
    }

    private static string DeviceLine(string label, BlockImage? image, string? kind = null)
    {
        if (image == null)
        {
            return $"block device {label}: no image (partitions served from host folders; raw sector access fails)";
        }

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"block device {label}: {(kind == null ? "" : kind + ", ")}image of {image.SectorCount} sectors ({image.SectorCount * BlockImage.SectorSize / (1024 * 1024)} MiB)");
        SdstorPartition[]? partitions = ReadPartitions(image);
        if (partitions == null)
        {
            sb.Append(", no SCE master block (only \"entire\")");
            return sb.ToString();
        }

        sb.Append(CultureInfo.InvariantCulture, $", {partitions.Length} partitions:");
        foreach (SdstorPartition partition in partitions)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $" {MountName(partition.Code)}/{PartitionName(partition.Code) ?? "?"} {(partition.Active ? "act" : "ina")} type 0x{partition.Type:X2} sector 0x{partition.FirstSector:X} x0x{partition.SectorCount:X};");
        }

        return sb.ToString().TrimEnd(';');
    }
}
