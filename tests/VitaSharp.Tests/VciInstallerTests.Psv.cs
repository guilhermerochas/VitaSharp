using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// The .psv game card image (the psvgamesd format, also written by the open card dumping tools): the same raw card as a
/// .vci behind another 0x200-byte header. Layout (psvgamesd driver/psv_types.h and GcToolKit app/psv.h, study only):
/// "PSV\0", version u32 = 1, flags u32 (1 trimmed: the trailing zeros of the card are not stored; 2 digital: a licence
/// and a PKG follow, no card; 4 compressed), at +0x0C the card's NpDrm keys: the cart secret (0x20 bytes, SHA-256 of the
/// two CMD56 keys a .vci keeps, which is why a .vci converts to a .psv and not back) and the SHA-1 of the packet 0x20
/// key (0x14 bytes); +0x40 a SHA-256 of the image (optional); +0x60 the card's size; +0x68 the image's offset in
/// 0x200-byte sectors (1). The title key comes from the cart secret as for the .vci. Synthetic images only.
/// </summary>
public sealed partial class VciInstallerTests
{
    private const uint PsvTrimmed = 1;
    private const uint PsvDigital = 2;
    private const uint PsvCompressed = 4;

    /// <summary>The .psv of the same card as <see cref="Vci"/>: the PSV header, then the card from its SceMBR.</summary>
    internal static byte[] Psv(byte[] vci, uint flags = 0, ulong imageOffsetSectors = 1, uint version = 1)
    {
        int cardLength = vci.Length - 0x200;
        int offset = (int)Math.Max(imageOffsetSectors, 1) * 0x200;
        byte[] psv = new byte[offset + cardLength];
        "PSV\0"u8.CopyTo(psv);
        BinaryPrimitives.WriteUInt32LittleEndian(psv.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(psv.AsSpan(8), flags);
        SHA256.HashData(s_cardKeys).CopyTo(psv, 0x0C);
        SHA1.HashData(s_cardKeys.AsSpan(0, 0x20)).CopyTo(psv, 0x2C);
        psv.AsSpan(0x40, 0x20).Fill(0xFF);
        BinaryPrimitives.WriteUInt64LittleEndian(psv.AsSpan(0x60), (ulong)cardLength);
        BinaryPrimitives.WriteUInt64LittleEndian(psv.AsSpan(0x68), imageOffsetSectors);
        vci.AsSpan(0x200).CopyTo(psv.AsSpan(offset));
        return psv;
    }

    private string WriteCard(byte[] image, string name)
    {
        string path = Path.Combine(_dir.FullName, name);
        File.WriteAllBytes(path, image);
        return path;
    }

    /// <summary>Every file under <paramref name="root"/> with its bytes, by relative path ('/').</summary>
    private static SortedDictionary<string, string> Tree(string root) =>
        new(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .ToDictionary(p => Path.GetRelativePath(root, p).Replace('\\', '/'), p => Convert.ToHexString(File.ReadAllBytes(p))),
            StringComparer.Ordinal);

    [Fact]
    public void APsvImageOfACardInstallsExactlyAsTheVciOfTheSameCard()
    {
        byte[] vci = Vci(CardFiles());
        string psv = WriteCard(Psv(vci), "card.psv");

        Exception? error = Record.Exception(() => VciInstaller.Install(psv, Ux0));
        Assert.Null(error);
        string otherUx0 = Path.Combine(_dir.FullName, "ux0-vci");
        VciInstaller.Install(WriteCard(vci, "card.vci"), otherUx0);

        string app = Path.Combine(Ux0, "app", TitleId);
        Assert.Equal(s_eboot, File.ReadAllBytes(Path.Combine(app, "eboot.bin")));
        Assert.Equal(s_titleKey, PkgInstaller.ReadKlicensee(Path.Combine(app, "sce_sys", "package", "work.bin")));
        // the same application, licence and shell registration as from the .vci; only the media record differs
        SortedDictionary<string, string> fromPsv = Tree(Ux0);
        SortedDictionary<string, string> fromVci = Tree(otherUx0);
        string media = $"app/{TitleId}/sce_sys/package/.vitasharp-media";
        Assert.True(fromPsv.Remove(media));
        Assert.True(fromVci.Remove(media));
        Assert.Equal(fromVci, fromPsv);
    }

    [Fact]
    public void TheCaptureSaysTheApplicationCameFromAPsvImage()
    {
        Exception? error = Record.Exception(() => VciInstaller.Install(WriteCard(Psv(Vci(CardFiles())), "card.psv"), Ux0));
        Assert.Null(error);

        string media = InstallMedia.Describe(Path.Combine(Ux0, "app", TitleId));
        Assert.StartsWith("psv (PSV 1", media, StringComparison.Ordinal);
        Assert.Contains("gro0 ", media, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToHexString(s_titleKey), media, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(s_cardKeys)), media, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ATrimmedPsvWithoutTheCardsTrailingZerosInstalls()
    {
        byte[] full = Psv(Vci(CardFiles()), flags: PsvTrimmed);
        int end = full.Length;
        while (end > 0x400 && full[end - 1] == 0)
        {
            end--;
        }

        Assert.True(end < full.Length);
        Exception? error = Record.Exception(() => VciInstaller.Install(WriteCard(full.AsSpan(0, end).ToArray(), "trim.psv"), Ux0));
        Assert.Null(error);
        Assert.Equal(s_eboot, File.ReadAllBytes(Path.Combine(Ux0, "app", TitleId, "eboot.bin")));
    }

    [Theory]
    [InlineData(PsvDigital, "digital")]
    [InlineData(PsvDigital | PsvTrimmed, "digital")]
    [InlineData(PsvCompressed, "compressed")]
    public void APsvThatHoldsNoRawCardIsRefusedWithNothingWritten(uint flags, string word)
    {
        string path = WriteCard(Psv(Vci(CardFiles()), flags: flags), "other.psv");
        InvalidDataException e = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(path, Ux0));
        Assert.Contains(word, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void APsvWithoutAnImageOrOfAnUnknownVersionIsRefusedWithNothingWritten()
    {
        InvalidDataException noImage = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteCard(Psv(Vci(CardFiles()), imageOffsetSectors: 0), "empty.psv"), Ux0));
        Assert.Contains("PSV", noImage.Message, StringComparison.Ordinal);
        Assert.Contains("image", noImage.Message, StringComparison.OrdinalIgnoreCase);
        InvalidDataException version = Assert.Throws<InvalidDataException>(() => VciInstaller.Install(WriteCard(Psv(Vci(CardFiles()), version: 2), "v2.psv"), Ux0));
        Assert.Contains("PSV", version.Message, StringComparison.Ordinal);
        Assert.Contains("version", version.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(NothingInstalled());
    }

    [Fact]
    public void APsvWithAnotherCardsSecretDerivesAnotherTitleKey()
    {
        byte[] psv = Psv(Vci(CardFiles()));
        psv[0x0C] ^= 0x5A; // another card's secret: the licence is bound to its own card
        Exception? error = Record.Exception(() => VciInstaller.Install(WriteCard(psv, "card.psv"), Ux0));
        // the install itself cannot tell (the key opens nothing until the game runs), but the derived title key differs
        Assert.Null(error);
        Assert.NotEqual(s_titleKey, PkgInstaller.ReadKlicensee(Path.Combine(Ux0, "app", TitleId, "sce_sys", "package", "work.bin")));
    }
}
