using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Loader;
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
        _harness.Emu.Host.GameCardImage?.Dispose();
        _harness.Emu.Host.GameCardImage = null;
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
        using var image = BlockImage.Open(path);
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
        using var raw = BlockImage.Open(plain);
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

    /// <summary>sceIoDevctl("sdstor0:", 1, name, out 0x10) on a partition of an image: its geometry as the partition
    /// table gives it (+0 the first sector in the device, +4 the sector count; sdstor 3.74 FUN_810035d0, case 1), the
    /// same window an open of the name reads. With a card image the formatter of a restoration (backup_restore 3.74)
    /// reads the card whole this way (FolderPartitionFormatTests).</summary>
    [Fact]
    public void TheGeometryOfAnImagesPartitionIsItsWindow()
    {
        _harness.Emu.Host.EmmcImage = BlockImage.Open(Image("geometry.img", 16, (3, true, 2, 2), (7, true, 8, 4)));
        uint buffer = _harness.Alloc(0x10);
        (uint First, uint Count, uint Last) Geometry(string name)
        {
            GuestMemory.Fill(buffer, 0xEE, 0x10);
            uint argument = _harness.Str(name);
            Assert.Equal(0, Call(Io, "sceIoDevctl", "sdstor0:", 1, argument, (uint)(name.Length + 1), buffer, 0x10u));
            return (GuestMemory.R32(buffer), GuestMemory.R32(buffer + 4), GuestMemory.R32(buffer + 12));
        }

        // +0xC 1: an MMC device (sdif's NID_E091BA2E); +0xD 2: the memory card's device (a PCH-1000, no internal
        // storage mode); +0xE and +0xF zero
        Assert.Equal((8u, 4u, 0x0201u), Geometry("int-lp-ign-user"));
        Assert.Equal((2u, 2u, 0x0201u), Geometry("int-lp-act-os"));
        Assert.Equal((0u, 16u, 0x0201u), Geometry("int-lp-act-entire"));
        int user = Open("sdstor0:int-lp-ign-user", OpenRead);
        Assert.Equal(4L * 0x200, Seek(user, 0, 2));   // the count is what a seek to the end gives
        Assert.Equal(0, Call(Io, "sceIoClose", user));
    }

    /// <summary>sdstor 3.74's devctl 1 (FUN_810035d0, case 1): a name that reaches no partition with a device, or one
    /// of 0x15 bytes or more, is 0x80010013; an output that is not 0x10 bytes is 0x80010016; the buffer stays as it was.
    /// The memory card (msif) is no sdif device: its +0xC is 0 (FUN_81002e28, types 2 and 3).</summary>
    [Fact]
    public void TheGeometryOfAMissingPartitionOrAShortBufferIsAnError()
    {
        const int NoDevice = unchecked((int)0x80010013), Invalid = unchecked((int)0x80010016);
        _harness.Emu.Host.EmmcImage = BlockImage.Open(Image("geometry2.img", 16, (3, true, 2, 2), (7, true, 8, 4)));
        uint buffer = _harness.Alloc(0x10);
        int Geometry(string name, uint length, uint output, uint outputLength)
        {
            GuestMemory.Fill(buffer, 0xEE, 0x10);
            return Call(Io, "sceIoDevctl", "sdstor0:", 1, _harness.Str(name), length, output, outputLength);
        }

        Assert.Equal(NoDevice, Geometry("xmc-lp-ign-entire", 18, buffer, 0x10));   // no card image
        Assert.Equal(NoDevice, Geometry("int-lp-ign-vsh", 15, buffer, 0x10));      // no such partition
        Assert.Equal(NoDevice, Geometry("int-lp-act-os", 0x15, buffer, 0x10));     // the name's length
        Assert.Equal(Invalid, Geometry("int-lp-act-os", 14, buffer, 8));
        Assert.Equal(Invalid, Geometry("int-lp-act-os", 14, 0, 0x10));
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(buffer + 12));

        _harness.Emu.Host.MemoryCardImage = BlockImage.Open(Image("geometry-mc.img", 32, (8, false, 4, 28)));
        Assert.Equal(0, Geometry("xmc-lp-ign-userext", 19, buffer, 0x10));
        Assert.Equal(4u, GuestMemory.R32(buffer));
        Assert.Equal(28u, GuestMemory.R32(buffer + 4));
        Assert.Equal(0x0200u, GuestMemory.R32(buffer + 12));
    }

    /// <summary>sdstor asks SceSysroot for the storage mode through its exports (FUN_81001914), so a hook on
    /// ksceSysrootIsManufacturingMode or ksceSysrootIsNonRemovableCardMode runs, and its answer decides the memory card's
    /// device (+0xD: 0 in the internal storage mode, else 2).</summary>
    [Theory]
    [InlineData(0x55392965u, 0x0201u)]   // manufacturing mode answered 1: never the internal storage
    [InlineData(0x50FE3B4Du, 0x0001u)]   // non-removable card mode answered 1: the internal storage
    public void AHookOnTheStorageModeIsSeenByTheGeometry(uint nid, uint expected)
    {
        _harness.Emu.Host.EmmcImage = BlockImage.Open(Image("geometry-hook.img", 16, (3, true, 2, 2), (7, true, 8, 4)));
        uint buffer = _harness.Alloc(0x10);
        const string Name = "int-lp-ign-user";
        uint argument = _harness.Str(Name);
        int seen = 0;
        uint hook = _harness.Emu.Memory.Alloc(16, "storage mode hook");
        Linker.WriteHleStub(hook, _harness.Emu.Hle.RegisterHostFunction("sdstortest:hook", context =>
        {
            seen++;
            context.Return(1);
        }), 0);
        _harness.Emu.Code.Invalidate(hook, 16);
        _harness.OnGuest(_ =>
        {
            _harness.Emu.Hle.RedirectInProcess(0x1234, nid, hook);
            Assert.Equal(0, Call(Io, "sceIoDevctl", "sdstor0:", 1, argument, (uint)(Name.Length + 1), buffer, 0x10u));
            _harness.Emu.Hle.ClearRedirectInProcess(0x1234, nid);
        });
        Assert.Equal(1, seen);
        Assert.Equal(expected, GuestMemory.R32(buffer + 12));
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

    /// <summary>
    /// The image in the game card slot (VITASHARP_GAMECARD_IMAGE / HostServices.GameCardImage) is sdstor's game card
    /// device, "gcd" (and "ext"): an SD card in a slot adapter has no SCE master block, so only "entire" reaches it, and
    /// SceSdif host 1 holds an SD device, inserted (sdif.skprx 3.74 identifies the slot's card on the bus: a card that
    /// answers ACMD41 is SD, type 2; a game card answers only as MMC, type 1). A game card's raw dump (with the master
    /// block) keeps host 1 an MMC device and its partitions by name. The F8 capture says which image is in the slot,
    /// its kind and size, never its path. Before, "gcd" never had an image (ENOENT) and host 1 was MMC or empty.
    /// </summary>
    [Fact]
    public void TheGameCardSlotImageIsTheGcdDevice()
    {
        string sdPath = Image("sd.img", 64);
        _harness.Emu.Host.GameCardImage = BlockImage.Open(sdPath);
        uint buffer = _harness.Alloc(0x400);

        int entire = Open("sdstor0:gcd-lp-ign-entire", OpenReadWrite);
        Assert.True(entire > 0, $"sdstor0:gcd-lp-ign-entire: 0x{entire:X8}");
        Assert.Equal(0x200, Call(Io, "sceIoPread", entire, buffer, 0x200u, 5L * 0x200));
        Assert.Equal((byte)5, GuestMemory.Read<byte>(buffer));
        GuestMemory.Fill(buffer, 0xC3, 0x200);
        Assert.Equal(0x200, Call(Io, "sceIoPwrite", entire, buffer, 0x200u, 9L * 0x200));
        Assert.Equal(64L * 0x200, Seek(entire, 0, 2));
        Assert.Equal(0, Call(Io, "sceIoClose", entire));
        int ext = Open("sdstor0:ext-lp-act-entire", OpenRead);
        Assert.True(ext > 0, $"sdstor0:ext-lp-act-entire: 0x{ext:X8}");
        Assert.Equal(0x200, Call(Io, "sceIoPread", ext, buffer, 0x200u, 9L * 0x200));
        Assert.Equal((byte)0xC3, GuestMemory.Read<byte>(buffer + 0x1FF));
        Assert.Equal(0, Call(Io, "sceIoClose", ext));
        Assert.Equal(NoEntry, Open("sdstor0:gcd-lp-ign-gamero", OpenRead));   // an SD card has no SCE partitions

        if (_harness.Emu.Vfs.IsMounted("gro0"))
        {
            _harness.Emu.Vfs.Unmount("gro0");
        }

        uint sd = (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateSd", 1u)!;
        Assert.NotEqual(0u, sd);
        Assert.Equal(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateMmc", 1u)!);
        Assert.Equal(1, Call(Services, "ksceSdifGetCardInsertState1", 1u));
        uint host = (uint)Invoke(Services, "ksceSdifGetSdContextGlobal", 1u)!;
        Assert.Equal(2u, GuestMemory.R32(host + 0x2410));
        Assert.Equal(host, GuestMemory.R32(sd));
        uint context = _harness.Alloc(4);
        Assert.Equal(0, Call(Services, "ksceSdifInitializeSdDevice", 1u, context));
        Assert.Equal(sd, GuestMemory.R32(context));
        Assert.Equal(0, Call(Services, "ksceSdif_35BA9DF8", 1u, 0u));
        Assert.NotEqual(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateMmc", 0u)!);   // the eMMC stays

        string[] lines = SdstorDevices.CaptureLines(_harness.Emu.Host).ToArray();
        string slot = Assert.Single(lines, line => line.Contains("game card slot", StringComparison.Ordinal));
        Assert.Contains("sdstor0:gcd", slot);
        Assert.Contains("SD card", slot);
        Assert.Contains("64 sectors", slot);
        Assert.All(lines, line => Assert.DoesNotContain(_harness.Root, line));

        _harness.Emu.Host.GameCardImage.Dispose();
        _harness.Emu.Host.GameCardImage = BlockImage.Open(Image("gc.img", 32, (9, true, 4, 12), (10, true, 16, 16)));
        Assert.NotEqual(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateMmc", 1u)!);   // a game card: MMC
        Assert.Equal(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateSd", 1u)!);
        int gamero = Open("sdstor0:gcd-lp-ign-gamero", OpenRead);
        Assert.True(gamero > 0, $"sdstor0:gcd-lp-ign-gamero: 0x{gamero:X8}");
        Assert.Equal(0x200, Read(gamero, buffer, 0x200));
        Assert.Equal((byte)4, GuestMemory.Read<byte>(buffer));
        Assert.Equal(0, Call(Io, "sceIoClose", gamero));
        slot = SdstorDevices.CaptureLines(_harness.Emu.Host).Single(line => line.Contains("game card slot", StringComparison.Ordinal));
        Assert.Contains("game card (MMC)", slot);
        Assert.Contains("gro0/gamero", slot);

        _harness.Emu.Host.GameCardImage.Dispose();
        _harness.Emu.Host.GameCardImage = null;
        Assert.Equal(0, Call(Services, "ksceSdifGetCardInsertState1", 1u));   // no image, no dump: the slot is empty
        Assert.Equal(0u, (uint)Invoke(Services, "ksceSdifGetSdContextPartValidateSd", 1u)!);
        Assert.Equal(NoEntry, Open("sdstor0:gcd-lp-ign-entire", OpenRead));
        byte[] onDisk = File.ReadAllBytes(sdPath);
        Assert.Equal(0xC3, onDisk[10 * 0x200 - 1]);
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
        Assert.Equal(3, lines.Length);
        Assert.Contains("eMMC", lines[0]);
        Assert.Contains("16 sectors", lines[0]);
        Assert.Contains("2 partitions", lines[0]);
        Assert.Contains("os0/os act type 0x07 sector 0x2 x0x2", lines[0]);
        Assert.Contains("vs0/vsh act", lines[0]);
        Assert.Contains("memory card", lines[1]);
        Assert.Contains("no image", lines[1]);
        Assert.Contains("game card slot (sdstor0:gcd, sdif host 1): no image", lines[2]);
        Assert.All(lines, line => Assert.DoesNotContain(_harness.Root, line));

        string context = VitaSharp.Core.Capture.CaptureContext.Describe(_harness.Emu, "test");
        Assert.Contains("block device eMMC", context);
    }
}
