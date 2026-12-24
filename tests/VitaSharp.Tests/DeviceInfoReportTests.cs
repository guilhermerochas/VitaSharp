using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Every space report answers from the one source (DeviceCapacity, the served device's drive with the memory card
/// limit), like the firmware, where sceAppMgrGetDevInfo and SceCompat read the filesystem's devctl 0x3001: the
/// SceIoDevInfo block (u64 capacity, u64 free, u32 cluster size, u32 0) of sceIoDevctl, sceFiosDevctlSync and
/// sceCompatGetDevInf agrees with sceAppMgrGetDevInfo and sceAppUtilCacheGetDevInfo.
/// </summary>
[Collection("guest")]
public sealed class DeviceInfoReportTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "devinfo");

    /// <summary>A fixed host drive (12 GiB with 5 GiB and an odd 4 KiB free, under the 64 GiB cap): the reports are
    /// compared with each other and with this value, never with a real drive whose free space other processes move
    /// between two reads.</summary>
    private static readonly (ulong Total, ulong Free) s_drive = (12UL << 30, (5UL << 30) + 0x1000);

    private readonly bool _driveSet = SetDrive();

    /// <summary>Lets a count a test held go on, at the end of the test.</summary>
    private readonly ManualResetEventSlim _countGoesOn = new();

    private static bool SetDrive()
    {
        DeviceCapacity.HostDriveSource = _ => s_drive;
        DeviceUsage.FirstCountWait = first => Assert.True(first.Wait(TimeSpan.FromMinutes(1))); // the count, not the host's speed, decides (a count that never ends fails, it does not hang the run)
        return true;
    }

    public void Dispose()
    {
        _countGoesOn.Set();
        DeviceCapacity.HostDriveSource = null;
        DeviceUsage.Measurer = null;
        DeviceUsage.FirstCountWait = null;
        _harness.Dispose();
        _countGoesOn.Dispose();
    }

    private (ulong Total, ulong Free) Served(string device)
    {
        string? host = _harness.Emu.Vfs.Resolve(device);
        Assert.NotNull(host);
        return DeviceCapacity.Of(host);
    }

    /// <summary>Runs <paramref name="report"/> and checks the block against the served drive (the fixed source).</summary>
    private void AssertReportsTheServedDrive(string device, Func<uint> report, Action<uint, (ulong Total, ulong Free)> check)
    {
        Assert.True(_driveSet);
        (ulong Total, ulong Free) served = Served(device);
        Assert.Equal(s_drive, served);
        check(report(), served);
    }

    private uint FilledBlock()
    {
        uint info = _harness.Alloc(0x20);
        GuestMemory.Fill(info, 0xAA, 0x20);
        return info;
    }

    private static void AssertBlock(uint info, (ulong Total, ulong Free) expected)
    {
        Assert.Equal(expected.Total, GuestMemory.Read<ulong>(info));
        Assert.Equal(expected.Free, GuestMemory.Read<ulong>(info + 8));
        Assert.Equal(DeviceCapacity.ClusterSize, GuestMemory.R32(info + 0x10));
        Assert.Equal(0u, GuestMemory.R32(info + 0x14));
        Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(info + 0x18));
    }

    [Theory]
    [InlineData("ux0:")]
    [InlineData("ux0:/")]
    [InlineData("ur0:")]
    public void DevctlReportsTheServedDrive(string device)
    {
        AssertReportsTheServedDrive(device[..4], () =>
        {
            uint info = FilledBlock();
            Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", device, 0x3001, 0u, 0u, info, 0x18u));
            return info;
        }, AssertBlock);
    }

    [Fact]
    public void DevctlAndAppMgrAgree()
    {
        uint info = FilledBlock();
        uint sizes = _harness.Alloc(16);
        uint dev = _harness.Str("ux0:");
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 0x18u));
        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrGetDevInfo", dev, new Ptr<ulong>(sizes), new Ptr<ulong>(sizes + 8)));
        Assert.Equal(GuestMemory.Read<ulong>(sizes), GuestMemory.Read<ulong>(info));
        Assert.Equal(GuestMemory.Read<ulong>(sizes + 8), GuestMemory.Read<ulong>(info + 8));
        Assert.Equal(s_drive.Total, GuestMemory.Read<ulong>(info));
        Assert.Equal(s_drive.Free, GuestMemory.Read<ulong>(info + 8));
    }

    /// <summary>The 64 GiB cap of the largest memory card: a bigger host drive reports 64 GiB, and never more free
    /// than that.</summary>
    [Fact]
    public void ABigHostDriveIsCappedAtTheLargestMemoryCard()
    {
        DeviceCapacity.HostDriveSource = _ => (2UL << 40, 1UL << 40);
        Assert.Equal((DeviceCapacity.MaxBytes, DeviceCapacity.MaxBytes), DeviceCapacity.Of("x"));
    }

    /// <summary>The Content Manager's backup is as big as the capacity minus the free space of each device: with the host
    /// drive's numbers it asked the PC for 95 GB to back up 330 MB. A game goes on reading the drive's numbers.</summary>
    [Fact]
    public void TheSystemSoftwareSeesAsUsedWhatTheDevicesFilesTake()
    {
        string folder = Path.Combine(_harness.Emu.Vfs.Resolve("ux0:")!, "user", "00");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[(int)DeviceCapacity.ClusterSize + 1]);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), new byte[1]);
        ulong used = 0; // each file in whole clusters
        foreach (string file in Directory.GetFiles(_harness.Emu.Vfs.Resolve("ux0:")!, "*", SearchOption.AllDirectories))
        {
            used += ((ulong)new FileInfo(file).Length + DeviceCapacity.ClusterSize - 1) / DeviceCapacity.ClusterSize * DeviceCapacity.ClusterSize;
        }

        Assert.InRange(used, 3 * DeviceCapacity.ClusterSize, s_drive.Free);
        uint sizes = _harness.Alloc(16);
        uint dev = _harness.Str("ux0:");

        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrGetDevInfo", dev, new Ptr<ulong>(sizes), new Ptr<ulong>(sizes + 8)));
        Assert.Equal(s_drive, (GuestMemory.Read<ulong>(sizes), GuestMemory.Read<ulong>(sizes + 8)));

        _harness.Emu.IsSystemProgram = true;
        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrGetDevInfo", dev, new Ptr<ulong>(sizes), new Ptr<ulong>(sizes + 8)));
        Assert.Equal((s_drive.Free + used + CardReserve, s_drive.Free), (GuestMemory.Read<ulong>(sizes), GuestMemory.Read<ulong>(sizes + 8)));

        uint info = FilledBlock();
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 0x18u));
        AssertBlock(info, (s_drive.Free + used + CardReserve, s_drive.Free));
    }

    /// <summary>A first count slower than the 3 s the system software is given (a slow CI runner, or a big library) is
    /// waited for whole when the wait is set: the report above then never depends on how fast the host counts. The count
    /// here goes on only once the wait has begun, so a fixed 3 s wait ends with nothing counted.</summary>
    [Fact]
    public void ASlowFirstCountIsWaitedForWhole()
    {
        string folder = Path.Combine(_harness.Emu.Vfs.Resolve("ur0:")!, "slow");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        DeviceUsage.Measurer = path =>
        {
            _countGoesOn.Wait();
            return DeviceUsage.Measure(path);
        };
        DeviceUsage.FirstCountWait = first =>
        {
            _countGoesOn.Set();
            first.Wait();
        };

        Assert.Equal((ulong?)DeviceCapacity.ClusterSize, DeviceUsage.Of(folder));
    }

    /// <summary>What the system software was told and the counts of the devices' files end with the session: the next
    /// one (Android and the test host run them one after another in a process) counts its own devices again, and its
    /// F8 capture does not tell the used space an ended session was given.</summary>
    [Fact]
    public void TheCountsAndWhatTheSystemWasToldEndWithTheSession()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        _harness.Emu.IsSystemProgram = true;
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));
        Assert.True(DeviceUsage.Keeps(folder));
        Assert.Contains("ur0: ", DeviceCapacity.SystemLine(), StringComparison.Ordinal);

        _harness.Emu.Dispose();

        Assert.False(DeviceUsage.Keeps(folder));
        Assert.Equal("storage for the system software: not asked", DeviceCapacity.SystemLine());
    }

    /// <summary>A big host drive (1 TB with 900 GB free): the capacity the system software gets stays within the largest
    /// memory card, and its free space is what the files and the reserve leave of it, so the used space a backup takes is
    /// still the files'. It was the drive's capped free space plus the files: a 1 TB disk gave a card of 123 GiB. A game
    /// goes on getting the drive's numbers, capped.</summary>
    [Fact]
    public void ABigDriveGivesTheSystemACardOfAtMost64GiB()
    {
        DeviceCapacity.HostDriveSource = _ => (1_000_000_000_000UL, 900_000_000_000UL);
        string folder = _harness.Emu.Vfs.Resolve("ux0:")!;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[5000]);
        ulong used = DeviceUsage.Measure(folder).Bytes;
        uint sizes = _harness.Alloc(16);
        uint dev = _harness.Str("ux0:");

        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrGetDevInfo", dev, new Ptr<ulong>(sizes), new Ptr<ulong>(sizes + 8)));
        Assert.Equal((DeviceCapacity.MaxBytes, DeviceCapacity.MaxBytes), (GuestMemory.Read<ulong>(sizes), GuestMemory.Read<ulong>(sizes + 8)));

        _harness.Emu.IsSystemProgram = true;
        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrGetDevInfo", dev, new Ptr<ulong>(sizes), new Ptr<ulong>(sizes + 8)));
        ulong capacity = GuestMemory.Read<ulong>(sizes);
        ulong free = GuestMemory.Read<ulong>(sizes + 8);
        Assert.Equal(DeviceCapacity.MaxBytes, capacity);
        Assert.Equal(capacity - used - CardReserve, free);

        uint info = FilledBlock();
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 0x18u));
        AssertBlock(info, (capacity, free));
    }

    /// <summary>Files past 64 GiB on a big drive (a library of 70 GiB on 1 TB with 900 GB free): a real Vita shows a big
    /// card (an SD card or a USB drive of 128-512 GB) at its size, and the card is not full. The 64 GiB cap holds only
    /// while the files fit in it; past it the capacity is the files plus the drive's free space, and the free space is the
    /// drive's, less the card's reserve on ux0: (none on ur0:). It was a full card (free 0): backups and installs were
    /// refused with the PC's disk nearly empty. sceFiosDevctlSync gives the same block, and SceCompat a card with room.
    /// </summary>
    [Theory]
    [InlineData("ux0:")]
    [InlineData("ur0:")]
    public void FilesPast64GiBOnABigDriveAreNotAFullCard(string device)
    {
        const ulong DriveFree = 900_000_000_000UL, Library = 70UL << 30;
        DeviceCapacity.HostDriveSource = _ => (1_000_000_000_000UL, DriveFree);
        DeviceUsage.Measurer = _ => (Library, 1000);
        _harness.Emu.IsSystemProgram = true;
        ulong reserve = device == "ux0:" ? CardReserve : 0;

        uint info = FilledBlock();
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", device, 0x3001, 0u, 0u, info, 0x18u));

        AssertBlock(info, (Library + DriveFree, DriveFree - reserve));
        uint fios = FilledBlock();
        Assert.Equal(0, Call(_harness.Module<Fios2>(), "sceFiosDevctlSync", 0u, device, 0x3001, 0u, 0u, fios, 0x18u));
        AssertBlock(fios, (Library + DriveFree, DriveFree - reserve));
        if (device == "ux0:")
        {
            Compat compat = _harness.Module<Compat>();
            Assert.Equal(0, Call(compat, "sceCompatAllocCdramWithHole", _harness.Alloc(8)));
            uint psp = FilledBlock();
            Assert.Equal(0, Call(compat, "sceCompatGetDevInf", psp));
            Assert.True(GuestMemory.Read<ulong>(psp + 8) > 0);
        }
    }

    /// <summary>What a memory card keeps for itself: in its capacity, and not in its free space. backup_restore 3.74 takes
    /// ux0:'s used space as capacity - (free + 32 MiB), and nothing more for ur0:.</summary>
    private const ulong CardReserve = 32UL << 20;

    /// <summary>The backup's own sum, with a few kilobytes on the card: without the reserve it went below zero, and the
    /// Content Manager told "There is not enough free space on the PC".</summary>
    [Theory]
    [InlineData("ux0:", 8UL << 30)]
    [InlineData("ux0:", CardReserve + 1)]
    [InlineData("ux0:", CardReserve)]
    [InlineData("ux0:", 0UL)]
    [InlineData("ur0:", 8UL << 30)]
    public void TheBackupsSumIsWhatTheFilesTake(string device, ulong free)
    {
        DeviceCapacity.HostDriveSource = _ => (s_drive.Total, free);
        string folder = _harness.Emu.Vfs.Resolve(device)!;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        ulong used = DeviceUsage.Measure(folder).Bytes;
        _harness.Emu.IsSystemProgram = true;

        uint info = FilledBlock();
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", device, 0x3001, 0u, 0u, info, 0x18u));

        ulong capacity = GuestMemory.Read<ulong>(info);
        ulong taken = GuestMemory.Read<ulong>(info + 8);
        Assert.Equal(free, taken);
        if (device == "ux0:" && taken > CardReserve)
        {
            taken += CardReserve;
        }

        Assert.Equal(used, capacity - taken);
    }

    /// <summary>The F8 capture tells the used space the system software was given for each device it asked about, and that
    /// it comes from the device's files: a backup's size is that space, and a wrong one is the PC's "not enough free
    /// space".</summary>
    [Fact]
    public void TheCaptureTellsTheUsedSpaceTheSystemWasGiven()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[5000]);
        ulong used = DeviceUsage.Measure(folder).Bytes;
        _harness.Emu.IsSystemProgram = true;
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        string line = Assert.Single(
            Core.Capture.CaptureContext.Describe(_harness.Emu, "start").Split('\n').Select(text => text.TrimEnd('\r')),
            text => text.StartsWith("storage for the system software:", StringComparison.Ordinal));
        Assert.Contains($"ur0: {used} bytes used (its files counted)", line, StringComparison.Ordinal);
    }

    /// <summary>While a big library is still being counted, the system software gets the host drive's numbers: the capture
    /// says so, and the used space that gave (a backup then asks the PC for that much).</summary>
    [Fact]
    public void TheCaptureTellsWhenTheFilesWereNotCountedYet()
    {
        Assert.Equal("ux0: its files not counted yet: the host drive's numbers were given (7516188672 bytes used)",
            DeviceCapacity.Told("ux0:", null, s_drive.Total, s_drive.Free));
        Assert.Equal("ux0: 12288 bytes used (its files counted)", DeviceCapacity.Told("ux0:", 12288, s_drive.Total, s_drive.Free));
    }

    /// <summary>A device without a folder yet is empty.</summary>
    [Fact]
    public void AMissingFolderTakesNothing()
    {
        string missing = Path.Combine(_harness.Emu.Vfs.Resolve("ux0:")!, "missing");
        Assert.Equal((0ul, 0), DeviceUsage.Measure(missing));
    }

    [Fact]
    public void AShortBufferGetsOnlyItsBytes()
    {
        AssertReportsTheServedDrive("ux0:", () =>
        {
            uint info = FilledBlock();
            Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 16u));
            return info;
        }, (info, served) =>
        {
            Assert.Equal(served.Total, GuestMemory.Read<ulong>(info));
            Assert.Equal(served.Free, GuestMemory.Read<ulong>(info + 8));
            Assert.Equal(0xAAAAAAAAu, GuestMemory.R32(info + 0x10));
        });
    }

    [Fact]
    public void FiosDevctlForwardsTheSameBlock()
    {
        AssertReportsTheServedDrive("ux0:", () =>
        {
            uint info = FilledBlock();
            Assert.Equal(0, Call(_harness.Module<Fios2>(), "sceFiosDevctlSync", 0u, "ux0:", 0x3001, 0u, 0u, info, 0x18u));
            return info;
        }, AssertBlock);
    }

    [Fact]
    public void CompatReportsTheMemoryCard()
    {
        Compat compat = _harness.Module<Compat>();
        _harness.Emu.IsSystemProgram = true;
        uint bases = _harness.Alloc(8);
        Assert.Equal(0, Call(compat, "sceCompatAllocCdramWithHole", bases));
        AssertReportsTheServedDrive("ux0:", () =>
        {
            uint info = FilledBlock();
            Assert.Equal(0, Call(compat, "sceCompatGetDevInf", info));
            return info;
        }, AssertBlock);
    }

    /// <summary>Counts the measures of the files under a folder, for the tests that check when the firmware counts.</summary>
    private void CountMeasures()
    {
        DeviceUsage.Measurer = path =>
        {
            Interlocked.Increment(ref _measures);
            return DeviceUsage.Measure(path);
        };
    }

    private int _measures;

    /// <summary>The firmware counts a device's files when it mounts it and again only once the device was changed: two
    /// questions with no write between them make one count, whatever time passes.</summary>
    [Fact]
    public void TwoQuestionsWithoutAWriteMakeOneCount()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        CountMeasures();
        _harness.Emu.IsSystemProgram = true;

        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));
        Assert.Equal(0, Call(_harness.Module<IoFileMgr>(), "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        Assert.Equal(1, _measures);
    }

    /// <summary>A write through the file system marks the device changed: the next question counts its files again and
    /// gives the new used space, where a count kept for 30 s gave the old one (a backup restored then asked the PC for the
    /// space before the copy). The capture tells that the count was redone after a change.</summary>
    [Fact]
    public void AWriteMakesTheNextQuestionCountAgain()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        CountMeasures();
        _harness.Emu.IsSystemProgram = true;
        IoFileMgr io = _harness.Module<IoFileMgr>();
        uint info = FilledBlock();
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, info, 0x18u));
        ulong before = GuestMemory.Read<ulong>(info) - GuestMemory.Read<ulong>(info + 8);

        int fd = Call(io, "sceIoOpen", "ur0:b.bin", 0x2 | 0x200, 0x1B6);
        Assert.True(fd > 0);
        Assert.Equal(0, Call(io, "sceIoClose", fd));
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), new byte[1]); // what the open file took when it was closed
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, info, 0x18u));
        ulong after = GuestMemory.Read<ulong>(info) - GuestMemory.Read<ulong>(info + 8);

        Assert.Equal(2, _measures);
        Assert.Equal(before + DeviceCapacity.ClusterSize, after);
        Assert.Contains("ur0: counted 2 times, the last after a change", DeviceCapacity.SystemLine(), StringComparison.Ordinal);
    }

    /// <summary>A removal, a new folder and a rename change the device too.</summary>
    [Theory]
    [InlineData("sceIoMkdir")]
    [InlineData("sceIoRemove")]
    [InlineData("sceIoRename")]
    public void ARemovalAFolderOrARenameChangeTheDevice(string call)
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        CountMeasures();
        _harness.Emu.IsSystemProgram = true;
        IoFileMgr io = _harness.Module<IoFileMgr>();
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        int result = call switch
        {
            "sceIoMkdir" => Call(io, call, "ur0:d", 0x1FF),
            "sceIoRemove" => Call(io, call, "ur0:a.bin"),
            _ => Call(io, call, "ur0:a.bin", "ur0:c.bin"),
        };
        Assert.Equal(0, result);
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        Assert.Equal(2, _measures);
    }

    /// <summary>A read changes nothing: the next question keeps the count.</summary>
    [Fact]
    public void AReadKeepsTheCount()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        CountMeasures();
        _harness.Emu.IsSystemProgram = true;
        IoFileMgr io = _harness.Module<IoFileMgr>();
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        int fd = Call(io, "sceIoOpen", "ur0:a.bin", 0x1, 0);
        Assert.True(fd > 0);
        Assert.Equal(0, Call(io, "sceIoClose", fd));
        Assert.Equal(0, Call(io, "sceIoDevctl", "ur0:", 0x3001, 0u, 0u, FilledBlock(), 0x18u));

        Assert.Equal(1, _measures);
        Assert.Contains("ur0: counted 1 time, the last at the first question", DeviceCapacity.SystemLine(), StringComparison.Ordinal);
    }

    /// <summary>The first count begins when the device is mounted for the system software, not at its first question: the
    /// question then takes that count, without a second one.</summary>
    [Fact]
    public void TheFirstCountBeginsAtTheMount()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        CountMeasures();

        Task? count = DeviceUsage.Mounted(folder);

        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1))); // a count that never ends fails, it does not hang the run
        Assert.Equal(1, _measures);
        Assert.Equal((ulong?)DeviceCapacity.ClusterSize, DeviceUsage.Of(folder));
        Assert.Equal(1, _measures);
        Assert.Contains("ur0: counted 1 time, the last at the mount", DeviceCapacity.SystemLine(), StringComparison.Ordinal);
    }
    /// <summary>A question right after a write gets the new used space: the count the change began is waited for like the
    /// first one (the backup asks for the space as soon as it copied). It took the old count while the new one ran. The
    /// second count goes on only once the question waits for it, so a question that does not wait gets the old bytes.</summary>
    [Fact]
    public void AQuestionRightAfterAWriteGetsTheNewUsedSpace()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), new byte[1]);
        int measures = 0;
        DeviceUsage.Measurer = path =>
        {
            if (Interlocked.Increment(ref measures) > 1)
            {
                _countGoesOn.Wait();
            }

            return DeviceUsage.Measure(path);
        };
        Assert.Equal((ulong?)DeviceCapacity.ClusterSize, DeviceUsage.Of(folder));
        DeviceUsage.FirstCountWait = count =>
        {
            _countGoesOn.Set();
            Assert.True(count.Wait(TimeSpan.FromMinutes(1)));
        };

        string written = Path.Combine(folder, "b.bin");
        File.WriteAllBytes(written, new byte[1]);
        DeviceUsage.Changed(written);

        Assert.Equal((ulong?)(2 * DeviceCapacity.ClusterSize), DeviceUsage.Of(folder));
        Assert.Equal(2, measures);
    }

    /// <summary>The mark of a change runs at every open for writing and every close of a written file, games included: it
    /// allocates nothing, with no device counted (a game) and with devices counted, inside one of them or not.</summary>
    [Fact]
    public void MarkingAChangeAllocatesNothing()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        string inside = Path.Combine(folder, "b.bin");
        string outside = Path.Combine(Path.GetTempPath(), "elsewhere", "b.bin");
        DeviceUsage.Forget();
        DeviceUsage.Changed(inside);

        long before = GC.GetAllocatedBytesForCurrentThread();
        DeviceUsage.Changed(inside);
        DeviceUsage.Changed(outside);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        Task? count = DeviceUsage.Mounted(folder);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));
        DeviceUsage.Changed(inside);

        before = GC.GetAllocatedBytesForCurrentThread();
        DeviceUsage.Changed(inside);
        DeviceUsage.Changed(outside);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Contains("changed since: yes", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A changed path written with '/' marks the device whose folder the host writes with '\' (the key is the
    /// full path): the separators count as one. It was compared character by character, and the change was missed.</summary>
    [Fact]
    public void AChangeWrittenWithSlashesMarksTheDevice()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Task? count = DeviceUsage.Mounted(folder.Replace('\\', '/'));
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));

        DeviceUsage.Changed(folder.Replace('\\', '/') + "/b.bin");

        Assert.Contains("ur0: counted 1 time, the last at the mount, changed since: yes", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>The case of a changed path is compared as the file system (Vfs) compares it: another case
    /// is the same file on Windows, another file on Linux and macOS.</summary>
    [Fact]
    public void TheCaseOfAChangeIsComparedAsTheFileSystemDoes()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Task? count = DeviceUsage.Mounted(folder);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));

        DeviceUsage.Changed(Path.Combine(folder.ToUpperInvariant(), "b.bin"));

        string expected = OperatingSystem.IsWindows() ? "changed since: yes" : "changed since: no";
        Assert.Contains(expected, DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A device's folder given with a separator at its end is the same device, named by its folder in the log and
    /// the capture. It was another key, named "" ("Path.GetFileName" of "ur0/").</summary>
    [Fact]
    public void AFolderWithASeparatorAtTheEndIsTheSameDeviceAndKeepsItsName()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Task? count = DeviceUsage.Mounted(folder + Path.DirectorySeparatorChar);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));

        Assert.True(DeviceUsage.Keeps(folder));
        Assert.StartsWith("ur0: counted 1 time", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A file the system software's services write straight to the device (sceAppMgrSetSystemDataFile keeps a
    /// player's license state in ur0:) changes it as a write through sceIoOpen does.</summary>
    [Fact]
    public void AServiceWritingStraightToTheDeviceChangesIt()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Task? count = DeviceUsage.Mounted(folder);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));
        uint data = _harness.Alloc(16);

        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrSetSystemDataFile", 1, data, 16u));

        Assert.Contains("ur0: counted 1 time, the last at the mount, changed since: yes", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A path resolved for writing marks its device changed in the file system itself, once for every caller
    /// (sceIo, the save data of SceAppUtil, a mount's folder); a path resolved for reading leaves it as counted.</summary>
    [Fact]
    public void APathResolvedForWritingMarksItsDeviceAndOneForReadingDoesNot()
    {
        string folder = _harness.Emu.Vfs.Resolve("ur0:")!;
        Task? count = DeviceUsage.Mounted(folder);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));

        Assert.NotNull(_harness.Emu.Vfs.Resolve("ur0:data/read.bin"));
        Assert.Contains("ur0: counted 1 time, the last at the mount, changed since: no", DeviceUsage.StateLine(), StringComparison.Ordinal);

        Assert.NotNull(_harness.Emu.Vfs.Resolve("ur0:data/written.bin", forWrite: true));
        Assert.Contains("ur0: counted 1 time, the last at the mount, changed since: yes", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A game's save data slot written by SceAppUtil (straight to the host, not through sceIoOpen) changes the
    /// memory card that holds the save data, as a write through sceIoOpen does: the backup asks for the new size.</summary>
    [Fact]
    public void ASaveDataSlotWrittenBySceAppUtilChangesTheCardThatHoldsIt()
    {
        string card = _harness.Emu.Vfs.Resolve("ux0:")!;
        string save = Path.Combine(card, "user", "00", "savedata", "TEST00001");
        Directory.CreateDirectory(save);
        _harness.Emu.Vfs.Mount("savedata0", save);
        Task? count = DeviceUsage.Mounted(card);
        Assert.NotNull(count);
        Assert.True(SpinWait.SpinUntil(() => count.IsCompleted, TimeSpan.FromMinutes(1)));

        Assert.Equal(0, Call(_harness.Module<AppUtil>(), "sceAppUtilSaveDataSlotCreate", 3u, 0u, 0u));

        Assert.True(File.Exists(Path.Combine(save, "SlotParam_3.bin")));
        Assert.Contains("ux0: counted 1 time, the last at the mount, changed since: yes", DeviceUsage.StateLine(), StringComparison.Ordinal);
    }

    /// <summary>A game (not the system software) never pays for a count: its writes keep no count of the card, and its
    /// sceIoDevctl 0x3001 answers the drive's numbers before and after the write alike.</summary>
    [Fact]
    public void AGameWritingAFileKeepsNoCountAndGetsTheSameNumbers()
    {
        string folder = _harness.Emu.Vfs.Resolve("ux0:")!;
        Directory.CreateDirectory(folder);
        CountMeasures();
        _harness.Emu.IsSystemProgram = false;
        IoFileMgr io = _harness.Module<IoFileMgr>();
        uint info = FilledBlock();
        Assert.Equal(0, Call(io, "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 0x18u));
        (ulong, ulong) before = (GuestMemory.Read<ulong>(info), GuestMemory.Read<ulong>(info + 8));

        int fd = Call(io, "sceIoOpen", "ux0:game.bin", 0x2 | 0x200, 0x1B6);
        Assert.True(fd > 0);
        Assert.Equal(0, Call(io, "sceIoClose", fd));
        Assert.Equal(0, Call(io, "sceIoDevctl", "ux0:", 0x3001, 0u, 0u, info, 0x18u));

        Assert.Equal(before, (GuestMemory.Read<ulong>(info), GuestMemory.Read<ulong>(info + 8)));
        Assert.False(DeviceUsage.Keeps(folder));
        Assert.Equal(0, _measures);
    }
}
