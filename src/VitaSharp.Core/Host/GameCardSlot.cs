using System.Security.Cryptography;
using VitaSharp.Core.Firmware;

namespace VitaSharp.Core.Host;

/// <summary>Where the game card in the slot is served at the file level: gro0 (the card's read-only partition) and
/// grw0 (its writable one).</summary>
/// <param name="Gro0">The host folder that is gro0:.</param>
/// <param name="Grw0">The host folder that is grw0:.</param>
/// <param name="TitleId">The card's application (the folder in gro0:app), or "" when it has none.</param>
public sealed record GameCardFolders(string Gro0, string Grw0, string TitleId);

/// <summary>
/// A game card image in the slot (<see cref="HostServices.GameCardImage"/> holding a .vci or .psv) as the console
/// sees an inserted card: SceSdif finds an MMC card on host 1 (SystemServicesVsh.SdifKernel.cs), SceSblGcAuthMgr runs
/// the CMD56 exchange with it and keeps the card's secret for SceNpDrm (the image keeps the outcome: its keys), sdstor
/// reads its sectors ("sdstor0:gcd", the raw card behind the image's header) and finds gro0 (code 9) and grw0 (0xA)
/// in its master block, and the exFAT driver mounts them as gro0: and grw0:. The emulator serves every other partition
/// from host folders (os0, vs0 and the others come out of the firmware's images the same way), so the card's two
/// exFAT partitions are copied out of the image once into folders of the data folder, keyed by the card (its master
/// block, its keys' hash and size), and mounted from there: gro0 read-only as on the card, grw0 writable and kept
/// between runs as a card keeps its writable area. The image file itself is never written.
/// </summary>
public static class GameCardSlot
{
    /// <summary>The folder under the data folder (next to the fs folder) where inserted cards are served from.</summary>
    public const string FolderName = "gamecard";

    private const byte Gro0Code = 9;
    private const byte Grw0Code = 0xA;
    private const byte ExFatType = 7;
    /// <summary>The file next to a card's folders that says its partitions were copied out (it holds the image's label).</summary>
    public const string CompleteMark = ".complete";

    private static readonly Lock s_lock = new();

    /// <summary>
    /// The folders of the card in <paramref name="slot"/> (a game card image with a master block and gro0), copying
    /// its partitions out the first time; null when the slot holds no game card image (no image, a raw SD card image,
    /// a card without gro0), logged. <paramref name="fsRoot"/> is the fs folder; the card's folders go next to it.
    /// </summary>
    public static GameCardFolders? Insert(string fsRoot, BlockImage slot, Action<string>? log = null)
    {
        if (slot.Card is not { } card || SdstorDevices.ReadPartitions(slot) is not { } partitions)
        {
            return null;
        }

        SdstorPartition? gro0 = Find(partitions, Gro0Code);
        if (gro0 is not { } readOnly || readOnly.Type != ExFatType)
        {
            log?.Invoke($"[gamecard] the card image in the slot has no exFAT gro0 partition: gro0: and grw0: stay unmounted");
            return null;
        }

        string dataRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(fsRoot))) ?? fsRoot;
        string folder = Path.Combine(dataRoot, FolderName, CardKey(slot, card));
        string gro0Folder = Path.Combine(folder, "gro0");
        string grw0Folder = Path.Combine(folder, "grw0");
        lock (s_lock)
        {
            if (!File.Exists(Path.Combine(folder, CompleteMark)))
            {
                log?.Invoke($"[gamecard] {card.Label} in the slot: copying its gro0 ({readOnly.SectorCount * (long)BlockImage.SectorSize / (1024 * 1024)} MiB) out of the image once");
                Directory.CreateDirectory(folder);
                Extract(slot, readOnly, gro0Folder, log);
                if (Find(partitions, Grw0Code) is { } writable && !Directory.Exists(grw0Folder))
                {
                    Extract(slot, writable, grw0Folder, log);
                }

                File.WriteAllText(Path.Combine(folder, CompleteMark), card.Label);
            }

            Directory.CreateDirectory(grw0Folder);
        }

        string appRoot = Path.Combine(gro0Folder, Io.FirmwareLayout.GameCardApplications.Folder);
        string titleId = Directory.Exists(appRoot) ? Directory.EnumerateDirectories(appRoot).Select(Path.GetFileName).FirstOrDefault() ?? "" : "";
        log?.Invoke($"[gamecard] {card.Label} in the slot (card authenticated with the image's keys): gro0: and grw0: mounted, application {(titleId.Length > 0 ? titleId : "none")}");
        return new GameCardFolders(gro0Folder, grw0Folder, titleId);
    }

    private static SdstorPartition? Find(SdstorPartition[] partitions, byte code)
    {
        foreach (SdstorPartition partition in partitions)
        {
            if (partition.Code == code)
            {
                return partition;
            }
        }

        return null;
    }

    /// <summary>The card's folder name: a hash of its master block, its keys and its size (no keys in the name).</summary>
    private static string CardKey(BlockImage slot, Package.GameCardImage card)
    {
        byte[] master = new byte[BlockImage.SectorSize];
        slot.Read(0, master);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(master);
        hash.AppendData(SHA256.HashData(card.CartSecret));
        hash.AppendData(BitConverter.GetBytes(slot.SectorCount));
        return Convert.ToHexString(hash.GetHashAndReset(), 0, 8);
    }

    /// <summary>Copies the files of an exFAT partition of the card into <paramref name="dest"/> (through a temporary
    /// folder, so a copy cut short is done again); a partition that is not a file system leaves an empty folder.</summary>
    private static void Extract(BlockImage slot, SdstorPartition partition, string dest, Action<string>? log)
    {
        string temporary = dest + ".tmp";
        if (Directory.Exists(temporary))
        {
            Directory.Delete(temporary, true);
        }

        Directory.CreateDirectory(temporary);
        var window = new SdstorWindow(slot, partition.FirstSector, partition.SectorCount);
        FsImage image;
        try
        {
            image = FsImage.Open(new WindowStream(window));
        }
        catch (Exception e) when (e is InvalidDataException or NotSupportedException or EndOfStreamException or ArgumentException)
        {
            log?.Invoke($"[gamecard] {SdstorDevices.MountName(partition.Code)} of the card holds no file system ({e.Message}): served empty");
            MoveIntoPlace(temporary, dest);
            return;
        }

        foreach (FsImageEntry entry in image.Enumerate())
        {
            if (!Io.SafePath.IsInside(entry.Path))
            {
                throw new InvalidDataException($"The card has an invalid file name: {entry.Path}");
            }

            string target = Path.Join(temporary, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
            image.CopyTo(entry, output);
        }

        MoveIntoPlace(temporary, dest);
    }

    private static void MoveIntoPlace(string temporary, string dest)
    {
        if (Directory.Exists(dest))
        {
            Directory.Delete(dest, true);
        }

        Directory.Move(temporary, dest);
    }

    /// <summary>A read-only stream over a window of the slot's device (a partition), for the file system reader.</summary>
    private sealed class WindowStream(SdstorWindow window) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => window.Length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = (int)Math.Clamp(window.Length - _position, 0, buffer.Length);
            if (count > 0)
            {
                window.Image.ReadAt(window.Start + _position, buffer[..count]);
                _position += count;
            }

            return count;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => window.Length + offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
