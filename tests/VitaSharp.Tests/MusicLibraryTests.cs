using SQLitePCL;
using VitaSharp.Core.Package;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>Songs copied into ux0:music reach the Music application through the shell's own database recovery: VitaSharp
/// only leaves the request the shell itself leaves (FW 3.74 shell.self and dbrecovery_plugin).</summary>
public sealed class MusicLibraryTests : IDisposable
{
    private readonly string _fs = Directory.CreateTempSubdirectory("vitasharp-music-").FullName;

    public void Dispose()
    {
        Directory.Delete(_fs, true);
    }

    private string DatabaseFile => Path.Combine(_fs, "ux0", "mms", "music", "AVContent.db");
    private string MarkedDatabase => DatabaseFile + "-corrupt";
    private string RecoveryRequest => Path.Combine(_fs, "ur0", "shell", "db", "dbr.db-err");

    private void AddSong(string relative)
    {
        string path = Path.Combine(_fs, "ux0", "music", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, (byte)relative.Length]); // no two songs alike
    }

    private void CreateDatabase(params string[] songs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabaseFile)!);
        Batteries_V2.Init();
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(DatabaseFile, out sqlite3 database));
        using (database)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(database, "CREATE TABLE IF NOT EXISTS tbl_Music(mrid INTEGER PRIMARY KEY, content_path text UNIQUE)"));
            foreach (string song in songs)
            {
                Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(database, $"INSERT INTO tbl_Music(content_path) VALUES('{song}')"));
            }
        }
    }

    private static string RepoRoot()
    {
        return TestRepoRoot.Get();
    }

    [Fact]
    public void TheRequestIsTheOneTheShellLeaves()
    {
        CreateDatabase("ux0:/music/old.mp3");
        AddSong("old.mp3");
        AddSong(Path.Combine("Album", "new.m4a"));
        Assert.Equal(1, MusicLibrary.UnlistedCount(_fs));
        Assert.False(MusicLibrary.IsRequested(_fs));

        MusicLibrary.Request(_fs);
        Assert.True(MusicLibrary.IsRequested(_fs));
        Assert.Equal([0x01, 0x00, 0xE1, 0xFE], File.ReadAllBytes(MarkedDatabase));
        Assert.Equal([0x00, 0x02, 0xFE, 0xCA], File.ReadAllBytes(RecoveryRequest));
    }

    [Fact]
    public void ARequestAlreadyThereKeepsItsBits()
    {
        CreateDatabase();
        Directory.CreateDirectory(Path.GetDirectoryName(RecoveryRequest)!);
        File.WriteAllBytes(RecoveryRequest, [0x00, 0x01, 0xFE, 0xCA]);

        MusicLibrary.Request(_fs);
        Assert.Equal([0x00, 0x03, 0xFE, 0xCA], File.ReadAllBytes(RecoveryRequest));
    }

    /// <summary>The recovery loses the user's favourites, play counts and playlists: looking at the library never asks
    /// for it, and neither does anything that runs without the user (only the launcher's confirmed action calls it).</summary>
    [Fact]
    public void OnlyTheLaunchersConfirmedActionAsksForTheRecovery()
    {
        CreateDatabase();
        AddSong("song.mp3");
        MusicLibrary.UnlistedCount(_fs);
        MusicLibrary.Describe(_fs);
        Assert.False(File.Exists(MarkedDatabase));
        Assert.False(File.Exists(RecoveryRequest));

        string source = Path.Combine(RepoRoot(), "src");
        string[] callers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("MusicLibrary.Request(", StringComparison.Ordinal))
            .Select(file => Path.GetFileName(file)).ToArray();
        Assert.Equal(["MainWindow.System.cs"], callers);
    }

    [Fact]
    public void ListedSongsAndTheFirmwaresWorkFilesAreNotMissing()
    {
        CreateDatabase("ux0:/music/Album/Song.MP3");
        AddSong(Path.Combine("Album", "song.mp3"));
        AddSong(Path.Combine("temp", "avch", "preview", "x.mp3"));
        Assert.Equal(0, MusicLibrary.UnlistedCount(_fs));
    }

    [Fact]
    public void WithoutADatabaseNothingIsMissingYet()
    {
        AddSong("song.mp3");
        Assert.Equal(0, MusicLibrary.UnlistedCount(_fs));
        Assert.Contains("has not made", MusicLibrary.Describe(_fs), StringComparison.Ordinal);
    }

    [Fact]
    public void TheCaptureSaysWhatTheMusicAppDoesNotList()
    {
        CreateDatabase("ux0:/music/a.mp3");
        AddSong("a.mp3");
        Assert.Contains("every file", MusicLibrary.Describe(_fs), StringComparison.Ordinal);
        AddSong("private name.flac");
        string line = MusicLibrary.Describe(_fs);
        Assert.Contains(".flac of 3 bytes (1 file(s))", line, StringComparison.Ordinal);
        Assert.DoesNotContain("private", line, StringComparison.Ordinal); // a capture carries no personal data
    }
}
