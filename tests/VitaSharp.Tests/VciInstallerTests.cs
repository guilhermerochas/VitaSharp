using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// The game card image (.vci) install: a synthetic card (VCI header with made-up CMD56 keys, the card's SceMBR, a gro0
/// exFAT partition built by <see cref="ExFatTestImage"/> with one application and its card-bound licence whose key2 is
/// encrypted as the format says) goes to ux0:app/&lt;title id&gt; with a work.bin holding the title key. The key
/// derivation (Vita3K packages/vci.cpp, study only): cart secret = SHA-256 of the 0x40 key bytes; HMAC-SHA256 with the
/// bind key over the cart secret and the licence's first 0x70 bytes gives the AES-128 key (first 16 bytes) and IV (next
/// 16); AES-CBC over key2 (+0xA0) gives the title key. No real card image is used.
/// </summary>
public sealed partial class VciInstallerTests : IDisposable
{
    private const string TitleId = "VSCT00001";
    private const string ContentId = "EP9999-VSCT00001_00-0000000000000001";

    private static readonly byte[] s_bindKey = Convert.FromHexString("901A84FB13A744A378C5018A60F58C22");
    private static readonly byte[] s_cardKeys = Enumerable.Range(0, 0x40).Select(static i => (byte)(i * 7 + 3)).ToArray();
    private static readonly byte[] s_titleKey = Enumerable.Range(0, 16).Select(static i => (byte)(0xA0 + i)).ToArray();
    private static readonly byte[] s_eboot = Enumerable.Range(0, 3000).Select(static i => (byte)(i * 13)).ToArray();

    /// <summary>The synthetic card's CMD56 keys (other tests build card images with them).</summary>
    internal static byte[] CardKeys => s_cardKeys;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("vitasharp-vci-");

    private string Ux0 => Path.Combine(_dir.FullName, "ux0");

    public void Dispose() => _dir.Delete(true);

    /// <summary>The card's own licence: content ID, the card-bound flag, and key2 encrypted for the synthetic keys.</summary>
    internal static byte[] CardLicense(byte[] cardKeys, byte[] titleKey)
    {
        byte[] license = new byte[0x200];
        BinaryPrimitives.WriteUInt16BigEndian(license.AsSpan(0), 1);
        BinaryPrimitives.WriteUInt16BigEndian(license.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt16BigEndian(license.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16BigEndian(license.AsSpan(6), 0x400 | 0xD);
        Encoding.ASCII.GetBytes(ContentId).CopyTo(license, 0x10);
        for (int i = 0x60; i < 0x70; i++)
        {
            license[i] = (byte)i;
        }

        byte[] bind = SHA256.HashData(cardKeys).Concat(license.AsSpan(0, 0x70).ToArray()).ToArray();
        byte[] mac = HMACSHA256.HashData(s_bindKey, bind);
        using var aes = Aes.Create();
        aes.Key = mac[..16];
        byte[] key2 = aes.EncryptCbc(titleKey.Concat(new byte[16]).ToArray(), mac[16..32], PaddingMode.None);
        key2.CopyTo(license, 0xA0);
        return license;
    }

    private static Dictionary<string, byte[]> CardFiles(bool withLicense = true)
    {
        var files = new Dictionary<string, byte[]>
        {
            [$"app/{TitleId}/eboot.bin"] = s_eboot,
            [$"app/{TitleId}/sce_sys/param.sfo"] = PkgFixture.Sfo(("APP_VER", "01.00"), ("CATEGORY", "gd"), ("CONTENT_ID", ContentId),
                ("TITLE", "Card Test"), ("TITLE_ID", TitleId)),
            [$"app/{TitleId}/sce_sys/icon0.png"] = [0x89, 0x50, 0x4E, 0x47],
            [$"app/{TitleId}/data/level a long file name.bin"] = Enumerable.Range(0, 1500).Select(static i => (byte)i).ToArray(),
        };
        if (withLicense)
        {
            files[$"license/app/{TitleId}/0123456789abcdef0123456789abcdef.rif"] = CardLicense(s_cardKeys, s_titleKey);
        }

        return files;
    }

    /// <summary>A .vci: header (magic, version, device size, keys) and the card: SceMBR in sector 0, then the
    /// partitions (gro0 exFAT, grw0), offsets and sizes in 0x200-byte blocks from the card's start.</summary>
    internal static byte[] Vci(Dictionary<string, byte[]> gro0Files, string magic = "VCI\0", ushort major = 1, bool withGro0 = true)
    {
        byte[] gro0 = ExFatTestImage.Build(gro0Files);
        byte[] grw0 = new byte[8 * 0x200];
        uint gro0Blocks = (uint)(gro0.Length / 0x200);
        uint grw0Start = 1 + gro0Blocks;
        long deviceSize = (grw0Start + grw0.Length / 0x200) * 0x200L;
        byte[] vci = new byte[0x200 + deviceSize];
        Encoding.ASCII.GetBytes(magic).CopyTo(vci, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(vci.AsSpan(4), major);
        BinaryPrimitives.WriteUInt16LittleEndian(vci.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt64LittleEndian(vci.AsSpan(8), (ulong)deviceSize);
        s_cardKeys.CopyTo(vci, 0x10);

        Span<byte> mbr = vci.AsSpan(0x200, 0x200);
        "Sony Computer Entertainment Inc."u8.CopyTo(mbr);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[0x20..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(mbr[0x24..], (uint)(deviceSize / 0x200));
        int entry = 0;
        if (withGro0)
        {
            Partition(mbr, entry++, 1, gro0Blocks, code: 9);
        }

        Partition(mbr, entry, grw0Start, (uint)(grw0.Length / 0x200), code: 0xA);
        BinaryPrimitives.WriteUInt16LittleEndian(mbr[0x1FE..], 0xAA55);
        gro0.CopyTo(vci, 0x200 + 0x200);
        return vci;
    }

    private static void Partition(Span<byte> mbr, int index, uint offset, uint size, byte code)
    {
        Span<byte> p = mbr.Slice(0x50 + index * 0x11, 0x11);
        BinaryPrimitives.WriteUInt32LittleEndian(p, offset);
        BinaryPrimitives.WriteUInt32LittleEndian(p[4..], size);
        p[8] = code;
        p[9] = 7; // exFAT
        p[10] = 0;
    }

    private string WriteVci(byte[] vci)
    {
        string path = Path.Combine(_dir.FullName, "card.vci");
        File.WriteAllBytes(path, vci);
        return path;
    }

    private bool NothingInstalled() =>
        !Directory.Exists(Path.Combine(Ux0, "app", TitleId)) && !Directory.Exists(Path.Combine(Ux0, "license"))
        && !Directory.Exists(Path.Combine(Ux0, "appmeta", TitleId));

    [Fact]
    public void TheTitleKeyIsDerivedFromTheCardKeysAndTheCardLicence()
    {
        Assert.Equal(s_titleKey, VciInstaller.DeriveKlicensee(s_cardKeys, CardLicense(s_cardKeys, s_titleKey)));
        // other keys (another card) give another key: the licence is bound to its card
        byte[] otherKeys = s_cardKeys.Select(static b => (byte)(b ^ 0x55)).ToArray();
        Assert.NotEqual(s_titleKey, VciInstaller.DeriveKlicensee(otherKeys, CardLicense(s_cardKeys, s_titleKey)));
    }

    [Fact]
    public void TheCardApplicationIsInstalledIntoUx0WithAWorkBinHoldingItsTitleKey()
    {
        string vci = WriteVci(Vci(CardFiles()));
        Assert.True(VciInstaller.IsVci(vci));

        InstalledTitle title = VciInstaller.Install(vci, Ux0);

        Assert.Equal(TitleId, title.TitleId);
        Assert.Equal("Card Test", title.Title);
        Assert.Equal(PkgContentType.App, title.Type);
        string app = Path.Combine(Ux0, "app", TitleId);
        Assert.Equal(Path.GetFullPath(app), Path.GetFullPath(title.Path));
        Assert.Equal(s_eboot, File.ReadAllBytes(Path.Combine(app, "eboot.bin")));
        Assert.Equal(CardFiles()[$"app/{TitleId}/data/level a long file name.bin"], File.ReadAllBytes(Path.Combine(app, "data", "level a long file name.bin")));
        Assert.True(File.Exists(Path.Combine(app, "sce_sys", "param.sfo")));

        byte[] workBin = File.ReadAllBytes(Path.Combine(app, "sce_sys", "package", "work.bin"));
        Assert.Equal(0x200, workBin.Length);
        Assert.Equal(s_titleKey, PkgInstaller.ReadKlicensee(Path.Combine(app, "sce_sys", "package", "work.bin")));
        Assert.Equal(ContentId, Encoding.ASCII.GetString(workBin, 0x10, ContentId.Length));
        // a dump licence: not bound to a game card any more
        Assert.Equal(0, BinaryPrimitives.ReadUInt16BigEndian(workBin.AsSpan(6)) & 0x400);
        // the licence where the firmware keeps it, as the package installer writes it
        Assert.Equal(workBin, File.ReadAllBytes(Path.Combine(Ux0, "license", "app", TitleId, ContentId + ".rif")));
        // registered for the shell (appmeta), as every installer does
        Assert.True(File.Exists(Path.Combine(Ux0, "appmeta", TitleId, "param.sfo")));
        // nothing of the card's own folders leaks into ux0, and no card is put in the slot (<fs>/gro0)
        Assert.False(Directory.Exists(Path.Combine(app, "license")));
        Assert.False(Directory.Exists(Path.Combine(_dir.FullName, "gro0")));
        Assert.False(Directory.Exists(Path.Combine(Ux0, ".vci-tmp")));
    }

    [Fact]
    public void TheCaptureSaysTheApplicationCameFromAGameCardImage()
    {
        VciInstaller.Install(WriteVci(Vci(CardFiles())), Ux0);

        string media = InstallMedia.Describe(Path.Combine(Ux0, "app", TitleId));
        Assert.StartsWith("vci (VCI 1.0", media, StringComparison.Ordinal);
        Assert.Contains("gro0 ", media, StringComparison.Ordinal);
        Assert.Equal("media: " + media, Core.Capture.CaptureIdentity.MediaLine(Path.Combine(Ux0, "app", TitleId)));
        // no keys in the line
        Assert.DoesNotContain(Convert.ToHexString(s_titleKey), media, StringComparison.OrdinalIgnoreCase);
        // an application installed otherwise has no record
        string other = Path.Combine(_dir.FullName, "other");
        Directory.CreateDirectory(other);
        Assert.Equal("not recorded (installed by an earlier version, from a package or a folder)", InstallMedia.Describe(other));
    }

    [Fact]
    public void AnEarlierInstallOfTheTitleIsReplaced()
    {
        string app = Path.Combine(Ux0, "app", TitleId);
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "stale.txt"), "old");

        VciInstaller.Install(WriteVci(Vci(CardFiles())), Ux0);

        Assert.False(File.Exists(Path.Combine(app, "stale.txt")));
        Assert.Equal(s_eboot, File.ReadAllBytes(Path.Combine(app, "eboot.bin")));
    }

    [Fact]
    public void AFileWithoutTheVciHeaderIsRefusedWithNothingWritten()
    {
        string path = WriteVci(Vci(CardFiles(), magic: "PSV\0"));
        Assert.False(VciInstaller.IsVci(path));
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(path, Ux0));
        Assert.Contains("VCI", e.Message, StringComparison.Ordinal);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void AnUnknownVciVersionIsRefusedWithNothingWritten()
    {
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteVci(Vci(CardFiles(), major: 2)), Ux0));
        Assert.Contains("version", e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void ACardWithoutGro0IsRefusedWithNothingWritten()
    {
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteVci(Vci(CardFiles(), withGro0: false)), Ux0));
        Assert.Contains("gro0", e.Message, StringComparison.Ordinal);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void ACardWithoutItsLicenceIsRefusedWithNothingWritten()
    {
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteVci(Vci(CardFiles(withLicense: false))), Ux0));
        Assert.Contains("licence", e.Message, StringComparison.OrdinalIgnoreCase);
        // the message says where the card keeps it (the firmware's licence folder on gro0), spelled by the layout
        Assert.Contains($"gro0:license/app/{TitleId}/", e.Message, StringComparison.Ordinal);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void ACardWithoutAnApplicationIsRefusedWithNothingWritten()
    {
        Dictionary<string, byte[]> files = CardFiles();
        foreach (string path in files.Keys.Where(static k => k.StartsWith("app/", StringComparison.Ordinal)).ToList())
        {
            files.Remove(path);
        }

        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteVci(Vci(files)), Ux0));
        // the message names the card's application folder, spelled by the layout
        Assert.Contains("gro0:app", e.Message, StringComparison.Ordinal);
        Assert.True(NothingInstalled());
    }
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(0x1FF)]
    [InlineData(0x200)]
    [InlineData(0x300)]
    public void ATruncatedImageIsRefusedWithNothingWritten(int length)
    {
        byte[] whole = Vci(CardFiles());
        string path = WriteVci(whole.AsSpan(0, length).ToArray());
        Assert.Throws<InvalidDataException>(() => VciInstaller.Install(path, Ux0));
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void ThePackagesAndFoldersTheOtherInstallersTakeAreNeverTakenForACardImage()
    {
        string vpk = Path.Combine(_dir.FullName, "game.vpk");
        File.WriteAllBytes(vpk, [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x00, 0x00, 0x08, 0x00]);
        string pkg = Path.Combine(_dir.FullName, "game.pkg");
        File.WriteAllBytes(pkg, [0x7F, 0x50, 0x4B, 0x47, 0x00, 0x00, 0x00, 0x01]);
        string folder = Path.Combine(_dir.FullName, "dump");
        Directory.CreateDirectory(folder);
        string empty = Path.Combine(_dir.FullName, "empty.vci");
        File.WriteAllBytes(empty, []);

        Assert.False(VciInstaller.IsVci(vpk));
        Assert.False(VciInstaller.IsVci(pkg));
        Assert.False(VciInstaller.IsVci(folder));
        Assert.False(VciInstaller.IsVci(empty));
        Assert.False(VciInstaller.IsVci(Path.Combine(_dir.FullName, "missing.vci")));
        Assert.True(VciInstaller.IsVci(WriteVci(Vci(CardFiles()))));
    }
}
