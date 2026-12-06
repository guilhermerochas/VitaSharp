using SQLitePCL;
using VitaSharp.Core;
using VitaSharp.Core.Package;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>Adding one video through the firmware's service (VideoImport). The service moves the file it is given, so the
/// stand-in here does too: the user's file must never be the one it gets.</summary>
[Collection("guest")]
public sealed class VideoImportTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Library = 0xF0812A7C, ExportFromFile = 0x4F60A3C8;
    private const ulong Plenty = ulong.MaxValue;
    private readonly string _fs = Directory.CreateTempSubdirectory("vitasharp-video-").FullName;

    public void Dispose()
    {
        Directory.Delete(_fs, true);
    }

    private string DatabaseFile => Path.Combine(_fs, "ux0", "mms", "video", "AVContent.db");
    private string MarkedDatabase => DatabaseFile + "-corrupt";
    private string Video => Path.Combine(_fs, "ux0", "video", "new.mp4");
    private string Copies => Path.Combine(_fs, "ux0", "temp", "videoimport");

    private void Seed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Video)!);
        File.WriteAllBytes(Video, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabaseFile)!);
        Execute("CREATE TABLE tbl_VPContent(mrid INTEGER PRIMARY KEY, content_path text UNIQUE); INSERT INTO tbl_VPContent(content_path) VALUES('ux0:/video/old.mp4')");
    }

    private void Execute(string sql)
    {
        Batteries_V2.Init();
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(DatabaseFile, out sqlite3 database));
        using (database)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(database, sql));
        }
    }

    private string HostOf(string guest) => Path.Combine(_fs, guest.Replace(':', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar));

    private (int Result, bool Stop) Import(Func<string, int> service, ulong free = Plenty)
    {
        return VideoImport.ImportOne(_fs, "ux0:/video/new.mp4", service, () => true, free);
    }

    [Fact]
    public void TheServiceGetsACopyAndAListedVideoIsNotOfferedAgain()
    {
        Seed();
        Assert.Equal("ux0:/video/new.mp4", Assert.Single(VideoLibrary.Unlisted(_fs)!).Guest);
        (int result, bool stop) = Import(path =>
        {
            Assert.NotEqual(Path.GetFullPath(Video), Path.GetFullPath(HostOf(path)), StringComparer.OrdinalIgnoreCase);
            Assert.StartsWith("ux0:temp/", path, StringComparison.Ordinal);
            Directory.CreateDirectory(Path.Combine(_fs, "ux0", "video", "00"));
            File.Move(HostOf(path), Path.Combine(_fs, "ux0", "video", "00", "new.mp4"));
            Execute("INSERT INTO tbl_VPContent(content_path) VALUES('ux0:/video/00/new.mp4')");
            return 0;
        });

        Assert.Equal((0, false), (result, stop));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Video));
        Assert.Equal(0, VideoLibrary.UnlistedCount(_fs));
        Assert.False(Directory.Exists(Copies));
    }

    [Fact]
    public void AListedVideoIsNotOffered()
    {
        Seed();
        Execute("INSERT INTO tbl_VPContent(content_path) VALUES('ux0:/video/new.mp4')");
        Assert.Empty(VideoLibrary.Unlisted(_fs)!);
    }

    /// <summary>The service may delete what it was given, or leave it: the user's file and database stay, the copy goes.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedRegistrationDeletesNothingOfTheUser(bool serviceDeletesItsFile)
    {
        Seed();
        (int result, bool stop) = Import(path =>
        {
            if (serviceDeletesItsFile)
            {
                File.Delete(HostOf(path));
            }

            Execute("DELETE FROM tbl_VPContent");
            File.WriteAllBytes(MarkedDatabase, [1, 0, 0xE1, 0xFE]);
            return -1;
        });

        Assert.Equal((-1, true), (result, stop));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Video));
        Assert.Equal(1, VideoLibrary.RowCount(_fs));
        Assert.False(File.Exists(MarkedDatabase));
        Assert.False(Directory.Exists(Copies));
        string line = VideoImport.Report()[^1];
        Assert.Contains(".mp4 of 4 bytes", line, StringComparison.Ordinal);
        Assert.Contains("0xFFFFFFFF", line, StringComparison.Ordinal);
        Assert.DoesNotContain("new.mp4", line, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutRoomForTheCopyNothingIsTried()
    {
        Seed();
        Import(_ => throw new InvalidOperationException("the service was called"), VideoImport.DiskReserve + 3);
        Assert.Contains(VideoImport.Report(), line => line.Contains("not tried, the disk", StringComparison.Ordinal));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Video));
        Assert.False(Directory.Exists(Copies));
    }

    /// <summary>The system makes the database with the first video; a file of another type is never offered.</summary>
    [Fact]
    public void AFirstVideoNeedsNoDatabaseAndOtherFilesAreNotOffered()
    {
        Seed();
        File.Delete(DatabaseFile);
        File.WriteAllBytes(Path.ChangeExtension(Video, ".mkv"), [9]);
        Assert.Single(VideoLibrary.Unlisted(_fs)!);
        Assert.Equal((0, false), Import(_ => 0));
        Assert.False(File.Exists(DatabaseFile));
        string[] capture = VideoLibrary.Describe(_fs).ToArray();
        Assert.Contains(capture, line => line.Contains(".mkv of 1 bytes", StringComparison.Ordinal) && line.Contains("not a type", StringComparison.Ordinal));
        Assert.DoesNotContain(capture, line => line.Contains("new", StringComparison.Ordinal));
    }

    /// <summary>libSceVideoExport is a client of the system's AvMediaService (IPC 0x41560007 to "avmedia_service:"): a system
    /// program gets the firmware's library, as for photos and songs; the HLE (a copy into video0:) adds no row.</summary>
    [Fact]
    public void ASystemProgramGetsTheFirmwaresVideoExport()
    {
        Assert.Contains("SceVideoExport", Emulator.FirmwareServiceClients);
        Assert.Contains("SceMusicExport", Emulator.FirmwareServiceClients);
        Assert.Contains("ScePhotoExport", Emulator.FirmwareServiceClients);
    }

    [Fact]
    public void OnlyTheLauncherAsksForTheImport()
    {
        string[] users = Directory.EnumerateFiles(Path.Combine(TestRepoRoot.Get(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("VideoImport.Option", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["MainWindow.System.cs", "Runner.cs"], users);
    }

    /// <summary>The whole path: the library, which the shell does not import, is loaded on the shell's thread and called.</summary>
    [Fact]
    public void TheShellsThreadLoadsTheLibraryAndReportsItsAnswer()
    {
        Seed();
        string folder = Path.Combine(_fs, "vs0", "sys", "external");
        Directory.CreateDirectory(folder);
        var builder = new SceModuleBuilder("SceVideoExport");
        int function = builder.ReturnConstant(5);
        File.WriteAllBytes(Path.Combine(folder, "libSceVideoExport.suprx"), builder.Start(0).Export("SceVideoExport", Library, 1, (ExportFromFile, function)).Build());
        using var shell = new Emulator(new EmulatorOptions { FsRoot = _fs, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        VideoImport.Run(shell);
        Assert.Contains(VideoImport.Report(), line => line.Contains("0x00000005", StringComparison.Ordinal) && line.Contains("tbl_VPContent 1 -> 1 rows", StringComparison.Ordinal));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Video));
    }
}
