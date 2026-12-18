using System.Security.Cryptography;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A game card image (.vci or .psv) in the game card slot (HostServices.GameCardImage, VITASHARP_GAMECARD_IMAGE) is a
/// card inserted as on the console: the slot's device is the raw card behind the image's header (sector 0 its SceMBR,
/// sdstor's "gcd" names its gro0/grw0 by code), SceSdif host 1 holds an MMC card, and the image file is never written
/// (the device's writes stay in memory). Before, the image was taken as a raw device from the file's first byte: the
/// header hid the master block, the card looked like an SD card in an adapter, and writes went into the user's dump.
/// Synthetic cards only (<see cref="VciInstallerTests"/>).
/// </summary>
[Collection("guest")]
public sealed partial class GameCardSlotTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int OpenRead = 1, OpenReadWrite = 3;
    private const string TitleId = "VSCT00001";

    private readonly HleHarness _harness = new(fixture, "gameslot");

    public void Dispose()
    {
        _harness.Emu.Host.GameCardImage?.Dispose();
        _harness.Emu.Host.GameCardImage = null;
        _harness.Dispose();
    }

    private IoFileMgr Io => _harness.Module<IoFileMgr>();

    private SystemServicesVsh Services => _harness.Module<SystemServicesVsh>();

    private static Dictionary<string, byte[]> CardFiles() => new()
    {
        [$"app/{TitleId}/eboot.bin"] = Enumerable.Range(0, 3000).Select(static i => (byte)(i * 13)).ToArray(),
        [$"app/{TitleId}/sce_sys/param.sfo"] = PkgFixture.Sfo(("CATEGORY", "gd"), ("TITLE", "Card Test"), ("TITLE_ID", TitleId)),
        [$"license/app/{TitleId}/0123456789abcdef0123456789abcdef.rif"] = VciInstallerTests.CardLicense(VciInstallerTests.CardKeys, new byte[16]),
    };

    /// <summary>The synthetic card as a .vci, a .psv or a trimmed .psv (its trailing zeros cut).</summary>
    private string CardImage(string kind)
    {
        byte[] vci = VciInstallerTests.Vci(CardFiles());
        byte[] image = kind switch
        {
            "vci" => vci,
            "psv" => VciInstallerTests.Psv(vci),
            _ => Trim(VciInstallerTests.Psv(vci, flags: 1)),
        };
        string path = Path.Combine(_harness.Root, "card." + (kind == "vci" ? "vci" : "psv"));
        File.WriteAllBytes(path, image);
        return path;
    }

    private static byte[] Trim(byte[] image)
    {
        int end = image.Length;
        while (end > 0x400 && image[end - 1] == 0)
        {
            end--;
        }

        return image.AsSpan(0, end).ToArray();
    }

    private int Open(string path, int flags) => Call(Io, "sceIoOpen", path, flags, 0);

    /// <summary>The card's size: the device behind the header, the trimmed sectors included.</summary>
    private static long CardSectors() => (VciInstallerTests.Vci(CardFiles()).Length - 0x200) / 0x200;

    [Theory]
    [InlineData("vci")]
    [InlineData("psv")]
    [InlineData("trimmed")]
    public void ACardImageInTheSlotIsTheRawCardBehindItsHeader(string kind)
    {
        string path = CardImage(kind);
        byte[] before = SHA256.HashData(File.ReadAllBytes(path));
        _harness.Emu.Host.GameCardImage = BlockImage.Open(path);
        BlockImage slot = _harness.Emu.Host.GameCardImage;

        Assert.Equal(CardSectors(), slot.SectorCount);
        SdstorPartition[]? partitions = SdstorDevices.ReadPartitions(slot);
        Assert.NotNull(partitions);
        Assert.Contains(partitions, static p => p.Code == 9);
        Assert.False(SdstorDevices.IsSdCard(slot));
        // SceSdif: an MMC card on host 1, inserted
        Assert.NotEqual(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateMmc", 1u)!);
        Assert.Equal(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateSd", 1u)!);
        Assert.Equal(1, Call(Services, "ksceSdifGetCardInsertState1", 1u));

        // sdstor: gro0 is the card's exFAT partition
        uint buffer = _harness.Alloc(0x400);
        int gamero = Open("sdstor0:gcd-lp-ign-gamero", OpenRead);
        Assert.True(gamero > 0, $"sdstor0:gcd-lp-ign-gamero: 0x{gamero:X8}");
        Assert.Equal(0x200, Call(Io, "sceIoRead", gamero, buffer, 0x200u));
        Assert.Equal("EXFAT   "u8.ToArray(), GuestMemory.ReadSpan(buffer + 3, 8).ToArray());
        Assert.Equal(0, Call(Io, "sceIoClose", gamero));

        // the card's last sector reads (zeros past a trimmed image's end) and takes a write, which reads back...
        int entire = Open("sdstor0:gcd-lp-ign-entire", OpenReadWrite);
        Assert.True(entire > 0, $"sdstor0:gcd-lp-ign-entire: 0x{entire:X8}");
        long last = (CardSectors() - 1) * 0x200;
        GuestMemory.Fill(buffer, 0x77, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPread", entire, buffer, 0x200u, last));
        Assert.Equal(0, GuestMemory.Read<byte>(buffer + 0x1FF));
        GuestMemory.Fill(buffer, 0xC3, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPwrite", entire, buffer, 0x200u, last));
        GuestMemory.Fill(buffer, 0, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPread", entire, buffer, 0x200u, last));
        Assert.Equal(0xC3, GuestMemory.Read<byte>(buffer + 0x1FF));
        Assert.Equal(0, Call(Io, "sceIoClose", entire));

        // ...but the user's image file is never written
        _harness.Emu.Host.GameCardImage.Dispose();
        _harness.Emu.Host.GameCardImage = null;
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public void TheCaptureSaysACardImageIsInTheSlotWithoutItsPathOrKeys()
    {
        _harness.Emu.Host.GameCardImage = BlockImage.Open(CardImage("psv"));
        string slot = SdstorDevices.CaptureLines(_harness.Emu.Host).Single(line => line.Contains("game card slot", StringComparison.Ordinal));
        Assert.Contains("game card (MMC)", slot);
        Assert.Contains("PSV 1", slot);
        Assert.Contains("gro0/gamero", slot);
        Assert.DoesNotContain(_harness.Root, slot);
        Assert.DoesNotContain(Convert.ToHexString(SHA256.HashData(VciInstallerTests.CardKeys)), slot, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ARawImageWithoutACardHeaderIsStillTheDeviceFromItsFirstByte()
    {
        // neighbour: an SD card image (no header, no master block) and a raw game card dump keep the old behaviour
        string raw = Path.Combine(_harness.Root, "raw.img");
        byte[] card = VciInstallerTests.Vci(CardFiles()).AsSpan(0x200).ToArray();
        File.WriteAllBytes(raw, card);
        _harness.Emu.Host.GameCardImage = BlockImage.Open(raw);
        Assert.Equal(card.Length / 0x200, _harness.Emu.Host.GameCardImage.SectorCount);
        Assert.NotNull(SdstorDevices.ReadPartitions(_harness.Emu.Host.GameCardImage));
        uint buffer = _harness.Alloc(0x200);
        int entire = Open("sdstor0:gcd-lp-ign-entire", OpenReadWrite);
        GuestMemory.Fill(buffer, 0x5A, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPwrite", entire, buffer, 0x200u, 0x200L));
        Assert.Equal(0, Call(Io, "sceIoClose", entire));
        _harness.Emu.Host.GameCardImage.Dispose();
        _harness.Emu.Host.GameCardImage = null;
        Assert.Equal(0x5A, File.ReadAllBytes(raw)[0x3FF]);   // a raw image is the device: written through
    }
}
