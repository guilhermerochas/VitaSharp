using System.Buffers.Binary;
using System.Security.Cryptography;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Package;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The inserted card at the file level and its licence (Host/GameCardSlot.cs, Package/LicenseTitleKey.cs): the card's
/// gro0 and grw0 partitions mounted as gro0: (read-only) and grw0:, copied out of the image once; the card-bound
/// licence on gro0 opened as SceNpDrm 3.74 opens it, its +0xE0 confirmed by the card authentication (the image's
/// keys) and its key derived from the cart secret; another card, or no card, is still 0x8087000A.
/// </summary>
public sealed partial class GameCardSlotTests
{
    private const int ReadOnlyFileSystem = unchecked((int)0x8001001E);
    private const int GameCardLicence = unchecked((int)0x8087000A);

    private string Fs => Path.Combine(_harness.Root, "data", "fs");

    /// <summary>The card's licence as the card keeps it: bound to the card (+6 flag 0x400) with the SHA-1 of its
    /// packet 0x20 key at +0xE0.</summary>
    private static byte[] BoundLicence(byte[] titleKey, byte[]? packet20Hash = null)
    {
        byte[] licence = VciInstallerTests.CardLicense(VciInstallerTests.CardKeys, titleKey);
        (packet20Hash ?? SHA1.HashData(VciInstallerTests.CardKeys.AsSpan(0, 0x20))).CopyTo(licence, 0xE0);
        return licence;
    }

    [Theory]
    [InlineData("vci")]
    [InlineData("trimmed")]
    public void TheInsertedCardsPartitionsAreGro0AndGrw0(string kind)
    {
        _harness.Emu.Host.GameCardImage = BlockImage.Open(CardImage(kind));
        GameCardFolders? folders = GameCardSlot.Insert(Fs, _harness.Emu.Host.GameCardImage);
        Assert.NotNull(folders);
        Assert.Equal(TitleId, folders.TitleId);
        // next to the fs folder, never inside a device
        Assert.StartsWith(Path.Combine(_harness.Root, "data", GameCardSlot.FolderName), folders.Gro0, StringComparison.Ordinal);
        Assert.Equal(CardFiles()[$"app/{TitleId}/eboot.bin"], File.ReadAllBytes(Path.Combine(folders.Gro0, "app", TitleId, "eboot.bin")));
        Assert.True(Directory.Exists(folders.Grw0));

        _harness.Emu.Vfs.InsertGameCard(folders.Gro0, folders.Grw0);
        Assert.True(_harness.Emu.Vfs.IsMounted("gro0"));
        Assert.True(_harness.Emu.Vfs.IsReadOnlyMount("gro0"));
        Assert.False(_harness.Emu.Vfs.IsReadOnlyMount("grw0"));
        Assert.False(_harness.Emu.Vfs.IsTitleDevice("gro0:"));   // the unit's devices, as the memory card
        uint buffer = _harness.Alloc(0x100);
        int fd = Call(Io, "sceIoOpen", $"gro0:app/{TitleId}/eboot.bin", OpenRead, 0);
        Assert.True(fd > 0, $"gro0:app/{TitleId}/eboot.bin: 0x{fd:X8}");
        Assert.Equal(0x100, Call(Io, "sceIoRead", fd, buffer, 0x100u));
        Assert.Equal(CardFiles()[$"app/{TitleId}/eboot.bin"].AsSpan(0, 0x100).ToArray(), GuestMemory.ReadSpan(buffer, 0x100).ToArray());
        Assert.Equal(0, Call(Io, "sceIoClose", fd));
        Assert.Equal(ReadOnlyFileSystem, Call(Io, "sceIoOpen", "gro0:new.bin", 0x602, 0x1B6));   // O_WRONLY|O_CREAT|O_TRUNC
        int written = Call(Io, "sceIoOpen", "grw0:patch.bin", 0x602, 0x1B6);
        Assert.True(written > 0, $"grw0:patch.bin: 0x{written:X8}");
        Assert.Equal(0, Call(Io, "sceIoClose", written));

        // the F8 capture says the running application is the card in the slot
        Assert.Equal($"media: {InstallMedia.CardInSlot} ({_harness.Emu.Host.GameCardImage.Card!.Label})",
                     Core.Capture.CaptureIdentity.MediaLine(Path.Combine(folders.Gro0, "app", TitleId)));

        // inserted again (another process, the next run): not copied again, and grw0 keeps what was written
        File.Delete(Path.Combine(folders.Gro0, "app", TitleId, "sce_sys", "param.sfo"));
        GameCardFolders again = GameCardSlot.Insert(Fs, _harness.Emu.Host.GameCardImage)!;
        Assert.Equal(folders, again);
        Assert.False(File.Exists(Path.Combine(folders.Gro0, "app", TitleId, "sce_sys", "param.sfo")));
        Assert.True(File.Exists(Path.Combine(folders.Grw0, "patch.bin")));
    }

    [Fact]
    public void AnEmptySlotOrAnSdCardImageMountsNoCard()
    {
        string sd = Path.Combine(_harness.Root, "sd.img");
        File.WriteAllBytes(sd, new byte[64 * 0x200]);
        _harness.Emu.Host.GameCardImage = BlockImage.Open(sd);
        Assert.Null(GameCardSlot.Insert(Fs, _harness.Emu.Host.GameCardImage));
        _harness.Emu.InsertGameCard();
        Assert.False(_harness.Emu.Vfs.IsMounted("gro0"));
        Assert.False(Directory.Exists(Path.Combine(_harness.Root, "data", GameCardSlot.FolderName)));
        _harness.Emu.Host.GameCardImage.Dispose();
        _harness.Emu.Host.GameCardImage = null;
        _harness.Emu.InsertGameCard();
        Assert.False(_harness.Emu.Vfs.IsMounted("gro0"));
    }

    [Theory]
    [InlineData("vci")]
    [InlineData("psv")]
    public void TheCardBoundLicenceOpensWithTheInsertedCard(string kind)
    {
        byte[] titleKey = Enumerable.Range(0, 16).Select(static i => (byte)(0x30 + i)).ToArray();
        using BlockImage slot = BlockImage.Open(CardImage(kind));
        GameCardImage card = slot.Card!;
        Assert.Equal(SHA256.HashData(VciInstallerTests.CardKeys), card.CartSecret);

        Assert.Equal(0, LicenseTitleKey.Get(BoundLicence(titleKey), [], null, card, out byte[]? key));
        Assert.Equal(titleKey, key);

        // the licence of another card: the authentication does not confirm it
        byte[] other = BoundLicence(titleKey, new byte[0x14]);
        Assert.Equal(GameCardLicence, LicenseTitleKey.Get(other, [], null, card, out key));
        Assert.Null(key);
        // no card in the slot: as before
        Assert.Equal(GameCardLicence, LicenseTitleKey.Get(BoundLicence(titleKey), [], null, null, out key));
        Assert.Equal(GameCardLicence, LicenseTitleKey.Get(BoundLicence(titleKey), [], null, out key));
        // a licence not bound to a card is not changed by the card (the secure processor's answer, as before)
        byte[] free = BoundLicence(titleKey);
        BinaryPrimitives.WriteUInt16BigEndian(free.AsSpan(6), 0xD);
        Assert.Equal(LicenseTitleKey.SecureProcessorUnavailable, LicenseTitleKey.Get(free, [], null, card, out key));
    }
}
