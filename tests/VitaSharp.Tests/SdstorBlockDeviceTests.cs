using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// SceSdstor's "sdstor0:" devices over block images (Host/SdstorDevices.cs): the SCE master block's partitions reached
/// by sdstor's names ("int-lp-act-os", "int-lp-ina-os", "int-lp-ign-user", "xmc-lp-ign-userext", "...-entire"), read,
/// written and seeked as one file per partition; no image, no device. The memory card's raw sectors (SceMsif) on its
/// image. The F8 capture lists the devices with their size and partitions, never the image's path.
/// </summary>
[Collection("guest")]
public sealed class SdstorBlockDeviceTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int NoEntry = unchecked((int)0x80010002), BadFd = unchecked((int)0x80010009);
    private const int MsifDevice = unchecked((int)0x803D0000), MsifInvalid = unchecked((int)0x803D0001);
    private const int OpenRead = 1, OpenReadWrite = 3;

    private readonly HleHarness _harness = new(fixture, "sdstor");

    public void Dispose()
    {
        _harness.Emu.Host.EmmcImage?.Dispose();
        _harness.Emu.Host.EmmcImage = null;
        _harness.Emu.Host.MemoryCardImage?.Dispose();
        _harness.Emu.Host.MemoryCardImage = null;
        _harness.Dispose();
    }

    private IoFileMgr Io => _harness.Module<IoFileMgr>();

    private SystemServicesVsh Services => _harness.Module<SystemServicesVsh>();

    /// <summary>A device of <paramref name="sectors"/> sectors where every byte of sector n is (byte)n, with a master
    /// block of the given (code, active, first, count) partitions.</summary>
    private string Image(string name, int sectors, params (byte Code, bool Active, uint First, uint Count)[] partitions)
    {
        byte[] contents = new byte[sectors * BlockImage.SectorSize];
        for (int i = 0; i < contents.Length; i++)
        {
            contents[i] = (byte)(i / BlockImage.SectorSize);
        }

        if (partitions.Length > 0)
        {
            Span<byte> block = contents.AsSpan(0, BlockImage.SectorSize);
            block.Clear();
            Encoding.ASCII.GetBytes(SdstorDevices.MasterMagic).CopyTo(block);
            BinaryPrimitives.WriteUInt32LittleEndian(block[0x20..], 3);
            BinaryPrimitives.WriteUInt32LittleEndian(block[0x24..], (uint)sectors);
            for (int i = 0; i < partitions.Length; i++)
            {
                Span<byte> entry = block.Slice(SdstorDevices.PartitionTableOffset + i * SdstorDevices.PartitionEntrySize, SdstorDevices.PartitionEntrySize);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, partitions[i].First);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], partitions[i].Count);
                entry[8] = partitions[i].Code;
                entry[9] = 7;
                entry[10] = partitions[i].Active ? (byte)1 : (byte)0;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(block[0x1FE..], 0xAA55);
        }

        string path = Path.Combine(_harness.Root, name);
        File.WriteAllBytes(path, contents);
        return path;
    }

    private int Open(string path, int flags) => Call(Io, "sceIoOpen", path, flags, 0);

    private int Read(int fd, uint buffer, uint size) => Call(Io, "sceIoRead", fd, buffer, size);

    private long Seek(int fd, long offset, int whence) => Convert.ToInt64(Invoke(Io, "sceIoLseek", fd, offset, whence));

    [Fact]
    public void TheMasterBlockGivesThePartitionsByCode()
    {
        string path = Image("table.img", 8, (3, true, 1, 2), (3, false, 3, 2), (7, true, 5, 3));
        using BlockImage image = BlockImage.Open(path);
        SdstorPartition[] partitions = SdstorDevices.ReadPartitions(image)!;
        Assert.Equal(3, partitions.Length);
        Assert.Equal(new SdstorPartition(3, 7, true, 1, 2), partitions[0]);
        Assert.Equal(new SdstorPartition(3, 7, false, 3, 2), partitions[1]);
        Assert.Equal("os", SdstorDevices.PartitionName(3));
        Assert.Equal("vsh", SdstorDevices.PartitionName(4));
        Assert.Equal("user", SdstorDevices.PartitionName(7));
        Assert.Equal("userext", SdstorDevices.PartitionName(8));
        Assert.Equal("pidata", SdstorDevices.PartitionName(0xE));
        Assert.Null(SdstorDevices.PartitionName(0xF));

        string plain = Image("plain.img", 4);
        using BlockImage raw = BlockImage.Open(plain);
        Assert.Null(SdstorDevices.ReadPartitions(raw));   // no magic: no table
    }

    [Fact]
    public void ThePartitionsOfTheEmmcImageAreFilesOnSdstor()
    {
        _harness.Emu.Host.EmmcImage = BlockImage.Open(Image("emmc.img", 16, (3, true, 2, 2), (3, false, 4, 2), (7, true, 8, 4)));
        uint buffer = _harness.Alloc(0x1000);

        int active = Open("sdstor0:int-lp-act-os", OpenRead);
        Assert.True(active > 0, $"0x{active:X8}");
        Assert.Equal(0x400, Read(active, buffer, 0x1000));                // the partition's two sectors, then its end
        Assert.Equal((byte)2, GuestMemory.Read<byte>(buffer));
        Assert.Equal((byte)3, GuestMemory.Read<byte>(buffer + 0x3FF));
        Assert.Equal(0, Read(active, buffer, 0x200));
        Assert.Equal(0x300L, Seek(active, 0x300, 0));
        Assert.Equal(0x100, Read(active, buffer, 0x200));
        Assert.Equal((byte)3, GuestMemory.Read<byte>(buffer));
        Assert.Equal(0x400L, Seek(active, 0, 2));
        Assert.Equal(BadFd, Call(Io, "sceIoWrite", active, buffer, 0x200u));    // opened for reading
        Assert.Equal(0, Call(Io, "sceIoClose", active));

        int inactive = Open("sdstor0:int-lp-ina-os", OpenRead);
        Assert.Equal(0x200, Read(inactive, buffer, 0x200));
        Assert.Equal((byte)4, GuestMemory.Read<byte>(buffer));
        Assert.Equal(0, Call(Io, "sceIoClose", inactive));

        int user = Open("sdstor0:int-lp-ign-user", OpenReadWrite);
        GuestMemory.Fill(buffer, 0xA5, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPwrite", user, buffer, 0x200u, 0x200L));
        Assert.Equal(0, Call(Io, "sceIoClose", user));

        int entire = Open("sdstor0:int-lp-act-entire", OpenRead);
        Assert.Equal(0x200, Call(Io, "sceIoPread", entire, buffer, 0x200u, 9L * 0x200));
        Assert.Equal((byte)0xA5, GuestMemory.Read<byte>(buffer + 0x1FF));      // the user partition's sector 1 = sector 9
        Assert.Equal(0x2000L, Seek(entire, 0, 2));
        Assert.Equal(0, Call(Io, "sceIoClose", entire));
    }

    [Fact]
    public void ANameWithoutADeviceOrPartitionIsNotFound()
    {
        Assert.Equal(NoEntry, Open("sdstor0:int-lp-act-os", OpenRead));     // no image
        _harness.Emu.Host.EmmcImage = BlockImage.Open(Image("emmc2.img", 8, (3, true, 2, 2), (7, true, 4, 8)));
        Assert.Equal(NoEntry, Open("sdstor0:int-lp-ina-os", OpenRead));     // only an active copy
        Assert.Equal(NoEntry, Open("sdstor0:int-lp-ign-vsh", OpenRead));    // no vs0
        Assert.Equal(NoEntry, Open("sdstor0:int-lp-ign-user", OpenRead));   // past the device's end
        Assert.Equal(NoEntry, Open("sdstor0:gcd-lp-ign-gamero", OpenRead)); // no game card image
        Assert.Equal(NoEntry, Open("sdstor0:int-xx-act-os", OpenRead));
        Assert.Equal(NoEntry, Open("sdstor0:int-lp-act", OpenRead));
        Assert.Equal(NoEntry, Open("sdstor0:xmc-lp-ign-userext", OpenRead)); // no memory card image
        int os = Open("sdstor0:int-lp-ign-os", OpenRead);
        Assert.True(os > 0);
        Assert.Equal(0, Call(Io, "sceIoClose", os));
    }

    [Fact]
    public void TheMemoryCardImageIsTheSlotsDevice()
    {
        _harness.Emu.Host.MemoryCardImage = BlockImage.Open(Image("mc.img", 32, (8, false, 4, 28)));
        uint buffer = _harness.Alloc(0x800);

        int userext = Open("sdstor0:xmc-lp-ign-userext", OpenRead);
        Assert.True(userext > 0, $"0x{userext:X8}");
        Assert.Equal(0x200, Read(userext, buffer, 0x200));
        Assert.Equal((byte)4, GuestMemory.Read<byte>(buffer));
        Assert.Equal(0, Call(Io, "sceIoClose", userext));

        Assert.Equal(0, Call(Services, "ksceMsifReadSector", 6u, buffer, 2u));
        Assert.Equal((byte)6, GuestMemory.Read<byte>(buffer));
        Assert.Equal((byte)7, GuestMemory.Read<byte>(buffer + 0x3FF));
        GuestMemory.Fill(buffer, 0x5A, 0x400);
        Assert.Equal(0, Call(Services, "ksceMsifWriteSector", 20u, buffer, 2u));
        GuestMemory.Fill(buffer, 0, 0x400);
        Assert.Equal(0, Call(Services, "ksceMsifReadSector", 21u, buffer, 1u));
        Assert.Equal((byte)0x5A, GuestMemory.Read<byte>(buffer));
        Assert.Equal(0, Call(Services, "ksceMsifEraseSector", 21u, 1u));
        Assert.Equal(0, Call(Services, "ksceMsifReadSector", 20u, buffer, 2u));
        Assert.Equal((byte)0x5A, GuestMemory.Read<byte>(buffer + 0x1FF));
        Assert.Equal((byte)0, GuestMemory.Read<byte>(buffer + 0x200));
        Assert.Equal(MsifDevice, Call(Services, "ksceMsifReadSector", 31u, buffer, 2u));   // past the card's end
        Assert.Equal(MsifInvalid, Call(Services, "ksceMsifEraseSector", 0u, 0u));

        uint info = _harness.Alloc(0x40);
        Assert.Equal(0, Call(Services, "ksceMsifGetMediaInfo", info));
        Assert.Equal(32UL * 0x200, GuestMemory.Read<ulong>(info + 8));      // the image's capacity

        _harness.Emu.Host.MemoryCardImage.Dispose();
        _harness.Emu.Host.MemoryCardImage = null;
        Assert.Equal(MsifDevice, Call(Services, "ksceMsifReadSector", 0u, buffer, 1u));   // no image: the command fails
    }

    [Fact]
    public void TheMsifSectorCallsAreRealImplementations()
    {
        var bindings = HleBindings.Modules.SelectMany(m => m.Bindings()).Where(b => b.Library == "SceMsifForDriver").ToList();
        foreach (uint nid in new uint[] { 0x58654AA3, 0x329035EF, 0x0F86BEEA })
        {
            Assert.False(bindings.Single(b => b.Nid == nid).Default);
        }
    }

    [Fact]
    public void TheCaptureListsTheBlockDevicesWithoutPaths()
    {
        string path = Image("emmc3.img", 16, (3, true, 2, 2), (4, true, 4, 4));
        _harness.Emu.Host.EmmcImage = BlockImage.Open(path);
        string[] lines = SdstorDevices.CaptureLines(_harness.Emu.Host).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains("eMMC", lines[0]);
        Assert.Contains("16 sectors", lines[0]);
        Assert.Contains("2 partitions", lines[0]);
        Assert.Contains("os0/os act type 0x07 sector 0x2 x0x2", lines[0]);
        Assert.Contains("vs0/vsh act", lines[0]);
        Assert.Contains("memory card", lines[1]);
        Assert.Contains("no image", lines[1]);
        Assert.All(lines, line => Assert.DoesNotContain(_harness.Root, line));

        string context = VitaSharp.Core.Capture.CaptureContext.Describe(_harness.Emu, "test");
        Assert.Contains("block device eMMC", context);
    }
}
