using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Package.Pfs;

namespace VitaSharp.Core.Package;

/// <summary>What a game card image holds, read from its header and partition table before installing.</summary>
public sealed record VciInfo(int MajorVersion, int MinorVersion, long DeviceSize, long Gro0Offset, long Gro0Size)
{
    /// <summary>The image's header (format, where the card starts, the card's keys).</summary>
    public GameCardImage? Header { get; init; }
}

/// <summary>
/// Installs a game card image (.vci, the format of the open card dumping tools and of Vita3K, or .psv, the psvgamesd
/// format: the same raw card behind another header, <see cref="GameCardImage"/>) into ux0, as a card
/// dump installed by hand: the card's application (gro0:app/&lt;title id&gt;) goes to ux0:app/&lt;title id&gt; with a
/// work.bin holding its title key, its licence to ux0:license/app/&lt;title id&gt;, and it is registered for the shell
/// (appmeta), like the package installers.
/// <para>
/// Format (Vita3K packages/vci.h and vci.cpp, open source, study only): a 0x200-byte header ("VCI\0", major version 1,
/// minor version, the card's size, then the card's CMD56 keys: packet 0x20 key and packet 0x18 key, 0x20 bytes each),
/// then the raw card: sector 0 is the SceMBR ("Sony Computer Entertainment Inc.", 16 partition entries of 0x11 bytes at
/// +0x50: offset and size in 0x200-byte blocks, code 9 = gro0, 0xA = grw0, type 7 = exFAT). On the console the card's
/// licence (gro0:license/app/&lt;title id&gt;/*.rif) is bound to the card: its key2 (+0xA0) is decrypted with a key
/// that comes from the card authentication. The image keeps the keys of that authentication, so the title key is
/// derived as the format's tools do: cart secret = SHA-256 of the 0x40 key bytes; HMAC-SHA256 with the bind key over
/// the cart secret and the licence's first 0x70 bytes gives the AES-128 key (bytes 0..15) and IV (16..31); AES-CBC
/// over key2 gives the title key (<see cref="DeriveKlicensee"/>).
/// </para>
/// Running the card from the slot (gro0/grw0 served from the image with the card authentication) is not this; the
/// image is only read here, and no card is put in the slot (&lt;fs&gt;/gro0 is not touched).
/// </summary>
public static class VciInstaller
{
    /// <summary>The file extension of a game card image.</summary>
    public const string Extension = ".vci";

    /// <summary>The folder in ux0 where the application is copied before it is moved into place.</summary>
    public const string TemporaryFolder = ".vci-tmp";

    private const int BlockSize = 0x200;
    private const int CardKeysSize = 0x40;
    private const int PartitionTableOffset = 0x50;
    private const int PartitionEntrySize = 0x11;
    private const int PartitionCount = 0x10;
    private const byte Gro0Code = 9;
    private const byte ExFatType = 7;
    private const int LicenceSize = 0x200;
    private const int BoundLicenceBytes = 0x70;
    private const int Key2Offset = 0xA0;

    /// <summary>The card's application folder relative to gro0, with its '/' (<see cref="Io.FirmwareLayout.GameCardApplications"/>).</summary>
    private static readonly string s_cardApplicationRoot = Io.FirmwareLayout.GameCardApplications.Folder + "/";

    /// <summary>The key of the card licence's bind data (fixed by the format; Vita3K vci.h BIND_KEY).</summary>
    private static ReadOnlySpan<byte> BindKey => [0x90, 0x1a, 0x84, 0xfb, 0x13, 0xa7, 0x44, 0xa3, 0x78, 0xc5, 0x01, 0x8a, 0x60, 0xf5, 0x8c, 0x22];

    private static ReadOnlySpan<byte> Magic => "VCI\0"u8;

    private static ReadOnlySpan<byte> MbrMagic => "Sony Computer Entertainment Inc."u8;

    /// <summary>Whether <paramref name="path"/> starts with the VCI header (its magic); for either card image format
    /// see <see cref="GameCardImage.IsCardImage"/>.</summary>
    public static bool IsVci(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            Span<byte> head = stackalloc byte[4];
            return stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) == 4 && head.SequenceEqual(Magic);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// The title key of the card's application from the card's CMD56 keys (the 0x40 bytes of the VCI header) and the
    /// card's licence (0x200 bytes).
    /// </summary>
    public static byte[] DeriveKlicensee(ReadOnlySpan<byte> cardKeys, ReadOnlySpan<byte> cardLicense)
    {
        if (cardKeys.Length < CardKeysSize)
        {
            throw new InvalidDataException("The card's keys are too short");
        }

        return DeriveKlicenseeFromCartSecret(SHA256.HashData(cardKeys[..CardKeysSize]), cardLicense);
    }

    /// <summary>
    /// The title key of the card's application from the cart secret (the SHA-256 of the card's CMD56 keys, what the
    /// console's game card authentication hands to SceNpDrm; a .psv keeps it in its header) and the card's licence.
    /// </summary>
    public static byte[] DeriveKlicenseeFromCartSecret(ReadOnlySpan<byte> cartSecret, ReadOnlySpan<byte> cardLicense)
    {
        if (cartSecret.Length < GameCardImage.CartSecretSize || cardLicense.Length < Key2Offset + 16)
        {
            throw new InvalidDataException("The card's secret or licence are too short");
        }

        Span<byte> bind = stackalloc byte[32 + BoundLicenceBytes];
        cartSecret[..GameCardImage.CartSecretSize].CopyTo(bind);
        cardLicense[..BoundLicenceBytes].CopyTo(bind[32..]);
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(BindKey, bind, mac);
        using var aes = Aes.Create();
        aes.Key = mac[..16].ToArray();
        return aes.DecryptCbc(cardLicense.Slice(Key2Offset, 16), mac[16..32], PaddingMode.None);
    }

    /// <summary>Reads the header and the partition table of the card image (.vci or .psv, seekable): the version and
    /// where gro0 is.</summary>
    public static VciInfo Inspect(Stream vci)
    {
        GameCardImage header = GameCardImage.Read(vci);
        string[] version = header.Version.Split('.');
        int major = int.Parse(version[0], CultureInfo.InvariantCulture);
        int minor = version.Length > 1 ? int.Parse(version[1], CultureInfo.InvariantCulture) : 0;
        long deviceSize = header.DeviceSize;
        // a trimmed image stops before the card's end: the sectors past the file are the card's zeros
        long cardEnd = header.Trimmed ? Math.Max(vci.Length, header.ImageOffset + deviceSize) : vci.Length;
        byte[] mbr = new byte[BlockSize];
        vci.Position = header.ImageOffset;
        if (vci.ReadAtLeast(mbr, BlockSize, throwOnEndOfStream: false) < BlockSize || !mbr.AsSpan(0, MbrMagic.Length).SequenceEqual(MbrMagic))
        {
            throw new InvalidDataException("The game card image has no SceMBR (partition table) in its first sector");
        }

        for (int i = 0; i < PartitionCount; i++)
        {
            ReadOnlySpan<byte> entry = mbr.AsSpan(PartitionTableOffset + i * PartitionEntrySize, PartitionEntrySize);
            if (entry[8] != Gro0Code)
            {
                continue;
            }

            if (entry[9] != ExFatType)
            {
                throw new InvalidDataException($"The card's gro0 partition is not exFAT (type 0x{entry[9]:X2})");
            }

            long offset = header.ImageOffset + BinaryPrimitives.ReadUInt32LittleEndian(entry) * (long)BlockSize;
            long size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]) * (long)BlockSize;
            if (size == 0 || offset + size > cardEnd)
            {
                throw new InvalidDataException("The card's gro0 partition lies outside the image (a truncated dump?)");
            }

            return new VciInfo(major, minor, deviceSize, offset, size) { Header = header };
        }

        throw new InvalidDataException("The game card image has no gro0 partition (the card's application)");
    }

    /// <summary>Installs the card image at <paramref name="vciPath"/>.</summary>
    public static InstalledTitle Install(string vciPath, string ux0Root, Action<string>? log = null,
                                         Action<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(vciPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Install(stream, ux0Root, log, progress, cancellationToken);
    }

    /// <summary>
    /// Installs the card image read from <paramref name="vci"/> (seekable; not disposed). Everything is checked (header,
    /// gro0, one application with its param.sfo, the card's licence) before anything is written; the application is
    /// copied into a temporary folder of ux0, its PFS layer removed with the title key, and only then moved into place.
    /// </summary>
    public static InstalledTitle Install(Stream vci, string ux0Root, Action<string>? log = null,
                                         Action<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        VciInfo info = Inspect(vci);
        GameCardImage header = info.Header!;
        var gro0Stream = new StreamWindow(vci, info.Gro0Offset, info.Gro0Size);
        var gro0 = FsImage.Open(gro0Stream);
        var entries = gro0.Enumerate().ToList();

        string titleId = CardTitleId(entries);
        string appPrefix = s_cardApplicationRoot + titleId + "/";
        Sfo sfo = CardSfo(gro0, entries, titleId);
        // the card keeps its licence where the firmware keeps an application's licence, on gro0
        string licencePrefix = Io.FirmwareLayout.ApplicationLicenses.Folder + "/" + titleId + "/";
        FsImageEntry licenceEntry = entries.Where(e => !e.IsDirectory && e.Size >= LicenceSize
                                                       && e.Path.StartsWith(licencePrefix, StringComparison.OrdinalIgnoreCase)
                                                       && e.Path.EndsWith(".rif", StringComparison.OrdinalIgnoreCase))
                                           .OrderBy(e => e.Path, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new InvalidDataException($"The card has no licence for {titleId} ({Io.FirmwareLayout.GameCardApplications.Device}:{licencePrefix}*.rif): its title key cannot be derived");
        byte[] cardLicence = Read(gro0, licenceEntry);
        byte[] klicensee = DeriveKlicenseeFromCartSecret(header.CartSecret, cardLicence);
        string contentId = sfo.ContentId.Length > 0 ? sfo.ContentId : Encoding.ASCII.GetString(cardLicence, 0x10, 0x30).TrimEnd('\0');
        if (!Io.SafePath.IsName(contentId))
        {
            throw new InvalidDataException($"The card's application {titleId} has no usable content ID (\"{contentId}\")");
        }

        byte[] licence = DumpLicence(contentId, klicensee);
        var appEntries = entries.Where(e => e.Path.StartsWith(appPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
        long total = appEntries.Where(static e => !e.IsDirectory).Sum(static e => e.Size);
        log?.Invoke($"{header.Label}: card {Megabytes(info.DeviceSize)}, gro0 {Megabytes(info.Gro0Size)}; "
                    + $"application {titleId} \"{sfo.Title}\", {appEntries.Count} entries, {Megabytes(total)}");

        string dest = Io.FirmwareLayout.Applications.OnDevice(ux0Root, titleId);
        string tmpRoot = Path.Combine(ux0Root, TemporaryFolder);
        string tmp = Path.Combine(tmpRoot, Guid.NewGuid().ToString("N"));
        var reporter = new InstallProgressReporter(progress, total);
        reporter.Flush();
        Thread thread = Thread.CurrentThread;
        ThreadPriority priority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        try
        {
            Directory.CreateDirectory(tmp);
            Copy(gro0, appEntries, appPrefix.Length, tmp, reporter, cancellationToken);
            string package = Path.Combine(tmp, "sce_sys", "package");
            Directory.CreateDirectory(package);
            File.WriteAllBytes(Path.Combine(package, "work.bin"), licence);
            if (PfsDecryptor.HasPfs(tmp))
            {
                log?.Invoke($"{titleId}: decrypting PFS with the card's title key");
                new PfsDecryptor(tmp, klicensee) { Log = log }.DecryptInPlace();
            }

            InstallMedia.Write(tmp, $"{header.Format} ({header.Label}, card {Megabytes(info.DeviceSize)}, "
                                    + $"gro0 {Megabytes(info.Gro0Size)}, the card's licence derived from its keys)");
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(dest))
            {
                Directory.Delete(dest, true);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dest))!);
            Directory.Move(tmp, dest);
        }
        finally
        {
            thread.Priority = priority;
            TryDelete(tmp);
            TryDeleteIfEmpty(tmpRoot);
        }

        string licDir = Io.FirmwareLayout.ApplicationLicenses.OnDevice(ux0Root, titleId);
        Directory.CreateDirectory(licDir);
        File.WriteAllBytes(Path.Combine(licDir, contentId + ".rif"), licence);
        AppMeta.Installed(ux0Root, titleId, log);
        reporter.Finish();
        log?.Invoke($"Installed {titleId} from the game card image -> {dest}");
        return new InstalledTitle(titleId, sfo.Title, dest, PkgContentType.App);
    }

    /// <summary>The title ID and title of the card's application in the image at <paramref name="path"/> (.vci or
    /// .psv), read without installing anything.</summary>
    public static (string TitleId, string Title) Identify(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        VciInfo info = Inspect(stream);
        var gro0 = FsImage.Open(new StreamWindow(stream, info.Gro0Offset, info.Gro0Size));
        var entries = gro0.Enumerate().ToList();
        string titleId = CardTitleId(entries);
        return (titleId, CardSfo(gro0, entries, titleId).Title);
    }

    /// <summary>The param.sfo of the card's application <paramref name="titleId"/>.</summary>
    private static Sfo CardSfo(FsImage gro0, List<FsImageEntry> entries, string titleId)
    {
        string path = s_cardApplicationRoot + titleId + "/sce_sys/param.sfo";
        FsImageEntry sfoEntry = entries.FirstOrDefault(e => !e.IsDirectory && e.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"The card's application {titleId} has no sce_sys/param.sfo");
        return new Sfo(Read(gro0, sfoEntry));
    }

    /// <summary>The title ID of the card's one application: the folder in gro0:app.</summary>
    private static string CardTitleId(List<FsImageEntry> entries)
    {
        int rootLength = s_cardApplicationRoot.Length;
        var ids = entries.Where(e => e.IsDirectory && e.Path.StartsWith(s_cardApplicationRoot, StringComparison.OrdinalIgnoreCase) && e.Path.IndexOf('/', rootLength) < 0)
                         .Select(e => e.Path[rootLength..]).ToList();
        if (ids.Count == 0)
        {
            throw new InvalidDataException($"The card's gro0 has no application ({Io.FirmwareLayout.GameCardApplications.Guest()} is empty or missing)");
        }

        if (ids.Count > 1)
        {
            throw new InvalidDataException($"The card's gro0 holds {ids.Count} applications ({string.Join(", ", ids)}); a card holds one");
        }

        if (!Io.SafePath.IsName(ids[0]))
        {
            throw new InvalidDataException($"The card's application has no usable title ID (\"{ids[0]}\")");
        }

        return ids[0];
    }

    /// <summary>A licence of the kind a card dump carries in sce_sys/package/work.bin: the content ID (+0x10) and the
    /// title key (+0x50), not bound to a game card.</summary>
    private static byte[] DumpLicence(string contentId, byte[] klicensee)
    {
        byte[] licence = new byte[LicenceSize];
        BinaryPrimitives.WriteUInt16BigEndian(licence.AsSpan(0), 1);
        BinaryPrimitives.WriteUInt16BigEndian(licence.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(licence.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(licence.AsSpan(8), 0x0123456789ABCDEFUL);
        Encoding.ASCII.GetBytes(contentId).AsSpan(0, Math.Min(contentId.Length, 0x30)).CopyTo(licence.AsSpan(0x10));
        klicensee.AsSpan(0, 16).CopyTo(licence.AsSpan(0x50));
        return licence;
    }

    private static byte[] Read(FsImage image, FsImageEntry entry)
    {
        if (entry.Size > 16 << 20)
        {
            throw new InvalidDataException($"{entry.Path} is too large");
        }

        using var memory = new MemoryStream((int)entry.Size);
        image.CopyTo(entry, memory);
        return memory.ToArray();
    }

    private static void Copy(FsImage image, List<FsImageEntry> entries, int prefixLength, string dest, InstallProgressReporter reporter,
                             CancellationToken cancellationToken)
    {
        foreach (FsImageEntry entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = entry.Path[prefixLength..];
            if (relative.Length == 0)
            {
                continue;
            }

            if (!Io.SafePath.IsInside(relative))
            {
                throw new InvalidDataException($"The card has an invalid file name: {entry.Path}");
            }

            string target = Path.Join(dest, relative.Replace('/', Path.DirectorySeparatorChar));
            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                image.CopyTo(entry, output, cancellationToken);
            }

            reporter.Add(entry.Size, relative);
        }
    }

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A read-only, seekable view of part of a stream (a partition of the card image); past the stream's end
    /// (a trimmed image) it reads the card's zeros.</summary>
    private sealed class StreamWindow(Stream inner, long start, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long left = length - _position;
            if (left <= 0)
            {
                return 0;
            }

            if (buffer.Length > left)
            {
                buffer = buffer[..(int)left];
            }

            int read = 0;
            if (start + _position < inner.Length)
            {
                inner.Position = start + _position;
                read = inner.Read(buffer);
            }

            if (read == 0)
            {
                // a trimmed image: the sectors it does not store are zeros
                read = (int)Math.Min(buffer.Length, Math.Max(0, length - _position));
                buffer[..read].Clear();
            }

            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => length + offset,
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

/// <summary>
/// Where an installed application came from, for the F8 capture's <c>media:</c> line: one line in a file of the
/// application's sce_sys/package folder (next to work.bin), written by the installers that record it (the game card
/// image installer). No host path, key or account data is kept.
/// </summary>
public static class InstallMedia
{
    /// <summary>A game card image (.vci).</summary>
    public const string Vci = "vci";

    /// <summary>A game card image in the psvgamesd format (.psv).</summary>
    public const string Psv = "psv";

    /// <summary>The application of the game card image in the slot (Host/GameCardSlot.cs).</summary>
    public const string CardInSlot = "game card in the slot";

    /// <summary>The answer for an application without a record.</summary>
    public const string NotRecorded = "not recorded (installed by an earlier version, from a package or a folder)";

    private const string FileName = ".vitasharp-media";

    /// <summary>Records where the application in <paramref name="appDir"/> came from.</summary>
    public static void Write(string appDir, string description)
    {
        string package = Path.Combine(appDir, "sce_sys", "package");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, FileName), description);
    }

    /// <summary>"game card in the slot (VCI 1.0)" when <paramref name="appDir"/> is gro0:app/&lt;id&gt; of the card
    /// image in the slot (&lt;data&gt;/gamecard/&lt;card&gt;/gro0/app/&lt;id&gt;), else null.</summary>
    private static string? InSlot(string appDir)
    {
        DirectoryInfo? gro0 = new DirectoryInfo(Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDir))).Parent?.Parent;
        DirectoryInfo? card = gro0?.Parent;
        if (gro0 == null || card?.Parent == null || !gro0.Name.Equals("gro0", StringComparison.Ordinal)
            || !card.Parent.Name.Equals(Host.GameCardSlot.FolderName, StringComparison.Ordinal))
        {
            return null;
        }

        string mark = Path.Combine(card.FullName, Host.GameCardSlot.CompleteMark);
        string label = File.Exists(mark) ? File.ReadAllText(mark).Trim() : "";
        return label.Length is > 0 and <= 60 && !label.Any(char.IsControl) ? $"{CardInSlot} ({label})" : CardInSlot;
    }

    /// <summary>The F8 line's value for the application in <paramref name="appDir"/>.</summary>
    public static string Describe(string appDir)
    {
        try
        {
            string path = Io.Vfs.ResolveCaseInsensitive(appDir, "sce_sys/package/" + FileName);
            if (!File.Exists(path))
            {
                return InSlot(appDir) ?? NotRecorded;
            }

            string text = File.ReadAllText(path).Trim();
            return text.Length == 0 || text.Length > 200 || text.Any(char.IsControl) ? NotRecorded : text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return NotRecorded;
        }
    }
}
