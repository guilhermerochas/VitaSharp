using SQLitePCL;
using VitaSharp.Core;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Package;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>Adding one song through the firmware's service (MusicImport): the rest of the music database and the user's
/// file stay, and a recovery the service asks for is taken back. The service itself is a stand-in here.</summary>
[Collection("guest")]
public sealed class MusicImportTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Library = 0xF2E30EED, ExportFromFile = 0x08000579;
    private const string ModulePath = "vs0:sys/external/libSceMusicExport.suprx";
    private readonly string _fs = Directory.CreateTempSubdirectory("vitasharp-import-").FullName;

    public void Dispose()
    {
        Directory.Delete(_fs, true);
    }

    private string DatabaseFile => Path.Combine(_fs, "ux0", "mms", "music", "AVContent.db");
    private string MarkedDatabase => DatabaseFile + "-corrupt";
    private string RecoveryRequest => Path.Combine(_fs, "ur0", "shell", "db", "dbr.db-err");
    private string Song => Path.Combine(_fs, "ux0", "music", "new.mp3");

    private void Seed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabaseFile)!);
        Directory.CreateDirectory(Path.GetDirectoryName(RecoveryRequest)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Song)!);
        File.WriteAllBytes(Song, [1, 2, 3, 4]);
        Execute("CREATE TABLE tbl_Music(mrid INTEGER PRIMARY KEY, content_path text UNIQUE, favorite integer DEFAULT 0, play_count integer DEFAULT 0);"
            + "CREATE TABLE tbl_AVContentItem(list_id integer, item_id integer);"
            + "INSERT INTO tbl_Music VALUES(1, 'ux0:/music/old.mp3', 1, 7); INSERT INTO tbl_AVContentItem VALUES(1, 1)");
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

    private string Query(string sql)
    {
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(DatabaseFile, out sqlite3 database));
        using (database)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_prepare_v2(database, sql, out sqlite3_stmt statement));
            using (statement)
            {
                Assert.Equal(raw.SQLITE_ROW, raw.sqlite3_step(statement));
                return raw.sqlite3_column_text(statement, 0).utf8_to_string();
            }
        }
    }

    private (int Result, bool RecoveryAsked) Import(Func<string, int> service) => MusicImport.ImportOne(_fs, "ux0:/music/new.mp3", 4, service, () => true);

    [Fact]
    public void OneSongMoreAndTheFavouritePlayCountAndPlaylistStay()
    {
        Seed();
        (int result, bool recoveryAsked) = Import(path =>
        {
            Assert.Equal("ux0:/music/new.mp3", path);
            Directory.CreateDirectory(Path.Combine(_fs, "ux0", "music", "ab"));
            File.Copy(Song, Path.Combine(_fs, "ux0", "music", "ab", "new.mp3")); // the service's own copy
            Execute("INSERT INTO tbl_Music(content_path) VALUES('ux0:/music/ab/new.mp3')");
            return 0;
        });

        Assert.Equal(0, result);
        Assert.False(recoveryAsked);
        Assert.Equal("2", Query("SELECT count(*) FROM tbl_Music"));
        Assert.Equal("1/7", Query("SELECT favorite || '/' || play_count FROM tbl_Music WHERE mrid = 1"));
        Assert.Equal("1", Query("SELECT count(*) FROM tbl_AVContentItem WHERE item_id = 1"));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Song));
        Assert.Equal(0, MusicLibrary.UnlistedCount(_fs)); // the user's file is not offered again
    }

    [Fact]
    public void ARecoveryTheFailureAskedForIsTakenBackAndTheOriginalStays()
    {
        Seed();
        (int result, bool recoveryAsked) = Import(_ =>
        {
            Execute("DELETE FROM tbl_Music");
            File.WriteAllBytes(MarkedDatabase, [1, 0, 0xE1, 0xFE]);
            File.WriteAllBytes(RecoveryRequest, [0, 2, 0xFE, 0xCA]);
            return -1;
        });

        Assert.Equal(-1, result);
        Assert.True(recoveryAsked);
        Assert.False(File.Exists(MarkedDatabase));
        Assert.False(File.Exists(RecoveryRequest));
        Assert.Equal("1/7", Query("SELECT favorite || '/' || play_count FROM tbl_Music WHERE mrid = 1"));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Song));
        Assert.Contains("taken back", MusicImport.Report()[^1], StringComparison.Ordinal);
        Assert.DoesNotContain("new.mp3", MusicImport.Report()[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void ARecoveryAskedForBeforeStays()
    {
        Seed();
        File.WriteAllBytes(RecoveryRequest, [0, 1, 0xFE, 0xCA]);
        Assert.False(Import(_ => 0).RecoveryAsked);
        Assert.Equal([0, 1, 0xFE, 0xCA], File.ReadAllBytes(RecoveryRequest));
    }

    [Fact]
    public void OnlyTheLauncherAsksForTheImport()
    {
        string[] users = Directory.EnumerateFiles(Path.Combine(TestRepoRoot.Get(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("MusicImport.Option", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["MainWindow.System.cs", "Runner.cs"], users);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyASystemProgramGetsTheFirmwaresLibrary(bool systemProgram)
    {
        using Emulator emu = CreateWithLibrary();
        emu.IsSystemProgram = systemProgram;
        uint segment = emu.Memory.Alloc(0x100, "import importer");
        GuestMemory.Fill(segment, 0, 0x100);
        var importer = new LoadedModule { Name = "importer", Path = "app0:eboot.bin", Segments = { [0] = new SegmentInfo(segment, 0, 0x100) } };
        importer.Imports.Add(("SceMusicExport", Library, [ExportFromFile]));
        emu.Linker.BindFunctionImport(ExportFromFile, Library, "SceMusicExport", segment, importer.Segments);
        Assert.Equal(systemProgram, emu.LoadFirmwareDependencies(importer).Any(module => module.Path.Equals(ModulePath, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The import asks for its service only after the shell's boot services ended: one that comes back after a gap
    /// is waited for again, and one that never ends does not hold the import for ever.</summary>
    [Fact]
    public void TheImportWaitsForTheShellsBootServices()
    {
        int now = 0;
        Assert.True(MusicImport.WaitBootServices(() => true, () => now < 1_000 || now is >= 3_000 and < 4_000, ms => now += ms));
        Assert.Equal(4_000 + MusicImport.BootQuietMs, now);

        now = 0;
        Assert.True(MusicImport.WaitBootServices(() => true, () => true, ms => now += ms));
        Assert.Equal(MusicImport.BootWaitMs, now);

        now = 0;
        Assert.False(MusicImport.WaitBootServices(() => now < 500, () => true, ms => now += ms));
    }

    /// <summary>The console has no wait before an app asks libSceMusicExport for its service: the import starts as soon as
    /// the shell takes requests, even while a service the shell started at its boot (the daily checker) still runs; a
    /// request for a running name goes to that process (AppNameTests). Nothing starts once the emulator stopped.</summary>
    [Fact]
    public void TheImportStartsWhenTheShellIsReadyEvenWithABootServiceRunning()
    {
        int now = 0;
        int startedAt = -1;
        Assert.True(MusicImport.StartWhenShellReady(() => true, () => 1, ms => now += ms, () => startedAt = now));
        Assert.Equal(0, startedAt);
        Assert.Contains(MusicImport.Report(), line => line.StartsWith("music import: started 0 ms after the shell was ready", StringComparison.Ordinal)
            && line.Contains("1 boot service(s) running", StringComparison.Ordinal));

        bool started = false;
        Assert.False(MusicImport.StartWhenShellReady(() => false, () => 1, _ => { }, () => started = true));
        Assert.False(started);
    }

    /// <summary>The whole path on a guest thread, with a library that only answers 5.</summary>
    [Fact]
    public void TheShellsThreadCallsTheLibraryAndReportsItsAnswer()
    {
        Seed();
        using Emulator emu = CreateWithLibrary();
        emu.LoadModule(ModulePath);
        GuestThread thread = MusicImport.Start(emu);
        Assert.True(thread.WaitForExit(60_000));
        Assert.Contains(MusicImport.Report(), line => line.Contains("0x00000005", StringComparison.Ordinal) && line.Contains("tbl_Music 1 -> 1 rows", StringComparison.Ordinal));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Song));
    }

    private Emulator CreateWithLibrary()
    {
        string folder = Path.Combine(_fs, "vs0", "sys", "external");
        Directory.CreateDirectory(folder);
        var builder = new SceModuleBuilder("SceMusicExport");
        int function = builder.ReturnConstant(5);
        File.WriteAllBytes(Path.Combine(folder, "libSceMusicExport.suprx"), builder.Start(0).Export("SceMusicExport", Library, 1, (ExportFromFile, function)).Build());
        return new Emulator(new EmulatorOptions { FsRoot = _fs, Memory = fixture.Memory, EnableJit = false, CpuBackend = "interp" });
    }
}
