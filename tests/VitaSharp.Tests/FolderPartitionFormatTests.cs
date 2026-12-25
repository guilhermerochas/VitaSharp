using System.Diagnostics;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The format a restoration of the Content Manager's backup does (vs0:vsh/common/backup_restore.suprx 3.74,
/// SceBackupRestore 0x5FFEA932, study only): it unmounts ur0: (mount id 0x600) and ux0: (0x800), writes a new file
/// system on the raw partitions with its own formatter ("sdstor0:int-lp-ign-user" for ur0:; ux0: on the memory card
/// whole, "sdstor0:xmc-lp-ign-entire", or on the internal "sdstor0:int-lp-ign-userext" when the system has none) and
/// mounts them again: what was there is gone. With the partitions served from host folders (no block image), the raw
/// partition is the folder's: written raw and mounted again, the folder is empty. Without a raw write, or with a block
/// image, nothing changes.
/// </summary>
[Collection("guest")]
public sealed class FolderPartitionFormatTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int NoEntry = unchecked((int)0x80010002);
    private const int OpenRead = 1, OpenReadWrite = 3;
    private const int MountUr0 = 0x600, MountUx0 = 0x800;

    private readonly HleHarness _harness = new(fixture, "folder-partition");

    public void Dispose()
    {
        _harness.Emu.Host.EmmcImage?.Dispose();
        _harness.Emu.Host.EmmcImage = null;
        _harness.Emu.Host.MemoryCardImage?.Dispose();
        _harness.Emu.Host.MemoryCardImage = null;
        _harness.Dispose();
    }

    private IoFileMgr Io => _harness.Module<IoFileMgr>();

    private VshBridge Bridge => _harness.Module<VshBridge>();

    private string Folder(string device) => _harness.Emu.Vfs.Resolve(device + ":", forWrite: true)!;

    /// <summary>Writes a file and a folder with a file in the device's host folder; their paths.</summary>
    private string[] FillFolder(string device)
    {
        string root = Folder(device);
        string file = Path.Combine(root, "before-the-format.bin");
        string nested = Path.Combine(root, "data", "kept", "inner.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        File.WriteAllBytes(nested, [4, 5, 6]);
        return [file, nested];
    }

    private void Unmount(int id) => Assert.Equal(0, Call(Bridge, "vshIoUmount", id, 0, 0, 0));

    /// <summary>Opens the raw partition for reading and writing and writes one sector of a new file system's start.</summary>
    private void WriteRaw(string partition)
    {
        int fd = Call(Io, "sceIoOpen", partition, OpenReadWrite, 0);
        Assert.True(fd > 0, $"{partition}: 0x{fd:X8}");
        long end = Convert.ToInt64(Invoke(Io, "sceIoLseek", fd, 0L, 2));
        Assert.True(end > 0 && end % BlockImage.SectorSize == 0, $"{partition}: size {end}");

        // the formatter's geometry (sceIoDevctl("sdstor0:", 1, name), sdstor 3.74): first sector, sector count
        string name = partition["sdstor0:".Length..];
        uint argument = _harness.Str(name);
        uint geometry = _harness.Alloc(0x10);
        GuestMemory.W32(geometry, 0xFFFFFFFF);
        Assert.Equal(0, Call(Io, "sceIoDevctl", "sdstor0:", 1, argument, (uint)(name.Length + 1), geometry, 0x10u));
        Assert.Equal(0u, GuestMemory.R32(geometry));
        Assert.Equal((uint)(end / BlockImage.SectorSize), GuestMemory.R32(geometry + 4));
        Assert.Equal(0L, Convert.ToInt64(Invoke(Io, "sceIoLseek", fd, 0L, 0)));
        uint sector = _harness.Alloc(BlockImage.SectorSize);
        GuestMemory.Write(sector + 3, (byte)'E');
        Assert.Equal(BlockImage.SectorSize, Call(Io, "sceIoWrite", fd, sector, (uint)BlockImage.SectorSize));
        Assert.Equal(0, Call(Io, "sceIoClose", fd));
    }

    /// <summary>A directory link: a junction on Windows (no privilege needed), a symbolic link elsewhere.</summary>
    private static void Link(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            using Process process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }
    }

    private void Mount(int id)
    {
        uint path = _harness.Str("sdstor0:");
        uint buffer = _harness.Alloc(0x18);
        Assert.Equal(0, Call(Bridge, "_vshIoMount", id, path, 0, buffer));
    }

    [Theory]
    [InlineData("ur0", "sdstor0:int-lp-ign-user", MountUr0)]
    [InlineData("ux0", "sdstor0:int-lp-ign-userext", MountUx0)]
    public void APartitionWrittenRawAndMountedAgainIsEmpty(string device, string partition, int mount)
    {
        string[] files = FillFolder(device);
        Unmount(mount);
        WriteRaw(partition);
        Assert.All(files, file => Assert.True(File.Exists(file)));   // until the mount, the old files are there

        Mount(mount);
        string root = Folder(device);
        Assert.True(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));

        // the next mount without a new raw write keeps what was written after the format
        string after = Path.Combine(root, "after-the-format.bin");
        File.WriteAllBytes(after, [7]);
        Mount(mount);
        Assert.True(File.Exists(after));
    }

    [Fact]
    public void AFormatOfOnePartitionLeavesTheOtherAsItWas()
    {
        string[] user = FillFolder("ur0");
        string[] card = FillFolder("ux0");
        Unmount(MountUr0);
        Unmount(MountUx0);
        WriteRaw("sdstor0:int-lp-ign-user");
        Mount(MountUx0);
        Assert.All(card, file => Assert.True(File.Exists(file)));
        Mount(MountUr0);
        Assert.All(user, file => Assert.False(File.Exists(file)));
        Assert.All(card, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void AMountWithoutARawWriteChangesNothing()
    {
        string[] files = FillFolder("ux0");
        Unmount(MountUx0);
        int fd = Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0);
        Assert.True(fd > 0, $"0x{fd:X8}");
        uint buffer = _harness.Alloc(BlockImage.SectorSize);
        Assert.Equal(BlockImage.SectorSize, Call(Io, "sceIoRead", fd, buffer, (uint)BlockImage.SectorSize));
        Assert.Equal(0, Call(Io, "sceIoClose", fd));
        Mount(MountUx0);
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public void ALinkInTheFolderIsRemovedWithoutTouchingWhereItPoints()
    {
        string outside = Path.Combine(_harness.Root, "outside-the-card");
        Directory.CreateDirectory(outside);
        string kept = Path.Combine(outside, "kept.bin");
        File.WriteAllBytes(kept, [9]);
        string link = Path.Combine(Folder("ux0"), "linked");
        Link(link, outside);

        Unmount(MountUx0);
        WriteRaw("sdstor0:int-lp-ign-userext");
        Mount(MountUx0);
        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void WhileMountedTheRawSideReachesNoDevice()
    {
        // the shell opens "int-lp-ign-userext" at boot to tell where ux0: is: with everything mounted it finds no
        // device, as before
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0));
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-user", OpenRead, 0));
        Unmount(MountUx0);
        Mount(MountUx0);
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0));
    }

    [Fact]
    public void TheOtherNamesStillReachNoDevice()
    {
        Unmount(MountUr0);
        Unmount(MountUx0);
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:xmc-lp-ign-entire", OpenRead, 0));  // no memory card image
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-act-os", OpenRead, 0));       // os0 has no folder to format
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-vshdata", OpenRead, 0));
    }

    /// <summary>The system's non-volatile word that says the memory card holds ux0: (NVS byte 5, bit 0), as the shell
    /// sets it when it finds the card.</summary>
    private void CardHoldsUx0()
    {
        uint word = _harness.Alloc(4);
        GuestMemory.Write(word, (byte)1);
        uint option = _harness.Alloc(8);
        GuestMemory.W32(option, 1);
        Assert.Equal(0, Call(Bridge, "_vshSblSsSetNvsData", 5, word, 0, option));
    }

    [Fact]
    public void WithTheCardHoldingUx0ItsWholeCardIsUx0sRawSide()
    {
        CardHoldsUx0();
        string[] files = FillFolder("ux0");
        Unmount(MountUx0);
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0));  // the card holds ux0:
        WriteRaw("sdstor0:xmc-lp-ign-entire");
        Mount(MountUx0);
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }

    [Fact]
    public void WithACardImageTheFormatWritesTheImageAndUx0IsEmptied()
    {
        CardHoldsUx0();
        string image = Path.Combine(_harness.Root, "card.img");
        File.WriteAllBytes(image, new byte[64 * BlockImage.SectorSize]);
        _harness.Emu.Host.MemoryCardImage = BlockImage.Open(image);
        string[] files = FillFolder("ux0");

        // mounted, a raw write is the image's only (a tool writing sectors): ux0: stays
        WriteRaw("sdstor0:xmc-lp-ign-entire");
        Mount(MountUx0);
        Assert.All(files, file => Assert.True(File.Exists(file)));

        Unmount(MountUx0);
        WriteRaw("sdstor0:xmc-lp-ign-entire");
        using (var reader = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            reader.Position = 3;
            Assert.Equal((byte)'E', (byte)reader.ReadByte());   // the image has the new file system's sector
        }

        Mount(MountUx0);
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }

    [Fact]
    public void AFormatUnderWayIsInTheSaveState()
    {
        string[] files = FillFolder("ux0");
        var module = (ISnapshotState)Io;
        var before = new SnapshotWriter();
        module.SaveState(before);

        Unmount(MountUx0);
        WriteRaw("sdstor0:int-lp-ign-userext");
        var during = new SnapshotWriter();
        module.SaveState(during);

        // the state from before the format: nothing unmounted, nothing written; a mount changes nothing
        var early = new SnapshotReader(before.Data.ToArray());
        module.LoadState(early);
        Assert.True(early.AtEnd);
        Assert.Equal(NoEntry, Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0));
        Mount(MountUx0);
        Assert.All(files, file => Assert.True(File.Exists(file)));

        // the state in the middle: ux0: unmounted, the new file system's sector there, emptied at the mount
        var late = new SnapshotReader(during.Data.ToArray());
        module.LoadState(late);
        Assert.True(late.AtEnd);
        int fd = Call(Io, "sceIoOpen", "sdstor0:int-lp-ign-userext", OpenRead, 0);
        Assert.True(fd > 0, $"0x{fd:X8}");
        uint sector = _harness.Alloc(BlockImage.SectorSize);
        Assert.Equal(BlockImage.SectorSize, Call(Io, "sceIoRead", fd, sector, (uint)BlockImage.SectorSize));
        Assert.Equal((byte)'E', GuestMemory.Read<byte>(sector + 3));
        Assert.Equal(0, Call(Io, "sceIoClose", fd));
        Mount(MountUx0);
        Assert.All(files, file => Assert.False(File.Exists(file)));
    }
}
