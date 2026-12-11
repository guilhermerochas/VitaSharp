using System.Buffers.Binary;
using System.Security.Cryptography;

namespace VitaSharp.Core.Package;

/// <summary>
/// The header of a game card image file: where the raw card starts in the file and the card's keys. Two formats keep
/// the same raw card (sector 0 = the card's SceMBR) behind a 0x200-byte header (open source tools, read for the
/// formats only):
/// <list type="bullet">
/// <item>.vci (GcToolKit app/vci.h, Vita3K packages/vci.h): "VCI\0", major u16 = 1, minor u16, the card's size u64,
/// then the two CMD56 keys of the card authentication (packet 0x20 key and packet 0x18 key, 0x20 bytes each).</item>
/// <item>.psv (psvgamesd driver/psv_types.h, GcToolKit app/psv.h): "PSV\0", version u32 = 1, flags u32 (1 trimmed:
/// the card's trailing zeros are not stored; 2 digital: a licence and a package follow instead of a card; 4
/// compressed), the card's NpDrm keys at +0x0C (the cart secret, 0x20 bytes, and the SHA-1 of the packet 0x20 key,
/// 0x14 bytes), a SHA-256 of the image at +0x40 (optional), the image's size at +0x60 and its offset in 0x200-byte
/// sectors at +0x68 (1).</item>
/// </list>
/// The cart secret is what the console's game card authentication (SceSblGcAuthMgr) hands to SceNpDrm after the CMD56
/// exchange: the SHA-256 of the two CMD56 keys. A .vci keeps the keys and so converts to a .psv; a .psv keeps only the
/// secret and does not convert back. Either way the card's licence is opened with the secret
/// (<see cref="VciInstaller.DeriveKlicenseeFromCartSecret"/>).
/// </summary>
public sealed class GameCardImage
{
    /// <summary>The size of either header (the raw card follows it in a .vci; a .psv says where its image starts).</summary>
    public const int HeaderSize = 0x200;

    /// <summary>The size of the cart secret.</summary>
    public const int CartSecretSize = 0x20;

    /// <summary>The file extensions of the game card images, as the install pickers offer them.</summary>
    public static readonly IReadOnlyList<string> Extensions = [".vci", ".psv"];

    /// <summary>The pickers' patterns for <see cref="Extensions"/> ("*.vci", "*.psv").</summary>
    public static readonly IReadOnlyList<string> FilePatterns = [.. Extensions.Select(static e => "*" + e)];

    /// <summary>The size of the packet 0x20 key's hash (SHA-1).</summary>
    public const int Packet20HashSize = 0x14;

    private const int SectorSize = 0x200;
    private const int VciKeysOffset = 0x10;
    private const int VciKeysSize = 0x40;
    private const ushort VciMajorVersion = 1;
    private const uint PsvVersion = 1;
    private const uint PsvTrimmed = 1;
    private const uint PsvDigital = 2;
    private const uint PsvCompressed = 4;
    private const int PsvCartSecretOffset = 0x0C;
    private const int PsvImageSizeOffset = 0x60;
    private const int PsvImageOffsetOffset = 0x68;

    private static ReadOnlySpan<byte> VciMagic => "VCI\0"u8;

    private static ReadOnlySpan<byte> PsvMagic => "PSV\0"u8;

    private GameCardImage(string format, string version, long deviceSize, long imageOffset, bool trimmed, byte[] cartSecret, byte[] packet20Hash,
                          byte[]? cmd56Keys)
    {
        Packet20Hash = packet20Hash;
        Format = format;
        Version = version;
        DeviceSize = deviceSize;
        ImageOffset = imageOffset;
        Trimmed = trimmed;
        CartSecret = cartSecret;
        Cmd56Keys = cmd56Keys;
    }

    /// <summary>The format: <see cref="InstallMedia.Vci"/> or <see cref="InstallMedia.Psv"/>.</summary>
    public string Format { get; }

    /// <summary>The header's version ("1.0" for a .vci, "1" for a .psv).</summary>
    public string Version { get; }

    /// <summary>The card's size in bytes, as the header says.</summary>
    public long DeviceSize { get; }

    /// <summary>Where the raw card (its sector 0) starts in the file, in bytes.</summary>
    public long ImageOffset { get; }

    /// <summary>True when the file may stop before the card's end (a trimmed .psv): the missing sectors are zeros.</summary>
    public bool Trimmed { get; }

    /// <summary>The card's cart secret (SHA-256 of its CMD56 keys).</summary>
    public byte[] CartSecret { get; }

    /// <summary>The SHA-1 of the card's packet 0x20 key: what a card-bound licence keeps at +0xE0 and SceNpDrm gives
    /// SceSblGcAuthMgr to confirm that the inserted card is the licence's card.</summary>
    public byte[] Packet20Hash { get; }

    /// <summary>The card's two CMD56 keys when the image keeps them (.vci), else null (.psv).</summary>
    public byte[]? Cmd56Keys { get; }

    /// <summary>The description for logs and the F8 capture's media line ("VCI 1.0", "PSV 1, trimmed"); no keys.</summary>
    public string Label => Format.ToUpperInvariant() + " " + Version + (Trimmed ? ", trimmed" : "");

    /// <summary>Whether <paramref name="path"/> starts with a game card image header (.vci or .psv magic).</summary>
    public static bool IsCardImage(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) == 4 && (head.SequenceEqual(VciMagic) || head.SequenceEqual(PsvMagic));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads the header at the start of <paramref name="image"/> (seekable). Anything that is not a raw card
    /// image in one of the two formats is refused with <see cref="InvalidDataException"/>.</summary>
    public static GameCardImage Read(Stream image)
    {
        byte[] header = new byte[HeaderSize];
        image.Position = 0;
        if (image.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
        {
            throw Refused("the file is shorter than the header");
        }

        if (header.AsSpan(0, 4).SequenceEqual(VciMagic))
        {
            return ReadVci(header);
        }

        if (header.AsSpan(0, 4).SequenceEqual(PsvMagic))
        {
            return ReadPsv(header, image.Length);
        }

        throw Refused("no VCI or PSV magic");
    }

    private static GameCardImage ReadVci(byte[] header)
    {
        ushort major = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
        ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
        if (major != VciMajorVersion)
        {
            throw Refused($"unsupported VCI version {major}.{minor} (version {VciMajorVersion} is read)");
        }

        long deviceSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(8));
        byte[] keys = header.AsSpan(VciKeysOffset, VciKeysSize).ToArray();
        return new GameCardImage(InstallMedia.Vci, $"{major}.{minor}", deviceSize, HeaderSize, trimmed: false, SHA256.HashData(keys),
                                 SHA1.HashData(keys.AsSpan(0, VciKeysSize / 2)), keys);
    }

    private static GameCardImage ReadPsv(byte[] header, long fileLength)
    {
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (version != PsvVersion)
        {
            throw Refused($"unsupported PSV version {version} (version {PsvVersion} is read)");
        }

        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
        if ((flags & PsvDigital) != 0)
        {
            throw Refused("this PSV holds digital content (a licence and a package), not a game card; install the package instead");
        }

        if ((flags & PsvCompressed) != 0)
        {
            throw Refused("this PSV is compressed (the format leaves the compression undefined); only a raw card image is read");
        }

        if ((flags & ~PsvTrimmed) != 0)
        {
            throw Refused($"this PSV has unknown flags 0x{flags:X}");
        }

        long imageSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(PsvImageSizeOffset));
        ulong offsetSectors = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(PsvImageOffsetOffset));
        if (offsetSectors == 0 || offsetSectors > (ulong)(fileLength / SectorSize))
        {
            throw Refused($"the PSV holds no card image (image offset {offsetSectors} sectors in a file of {fileLength} bytes)");
        }

        byte[] secret = header.AsSpan(PsvCartSecretOffset, CartSecretSize).ToArray();
        byte[] packet20Hash = header.AsSpan(PsvCartSecretOffset + CartSecretSize, Packet20HashSize).ToArray();
        return new GameCardImage(InstallMedia.Psv, version.ToString(System.Globalization.CultureInfo.InvariantCulture), imageSize,
                                 (long)offsetSectors * SectorSize, (flags & PsvTrimmed) != 0, secret, packet20Hash, cmd56Keys: null);
    }

    private static InvalidDataException Refused(string reason) => new($"Not a usable game card image (VCI or PSV header): {reason}");
}
