using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>The frontend's list has the games of a folder without each one being opened.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    private const string Neighbour = "VSTS00002";

    private static nint s_contentDirectory;
    private static bool s_supportsNoGame;

    private string BoxArts => Path.Combine(_root, "thumbnails", "Sony - PlayStation Vita", "Named_Boxarts");

    /// <summary>A game's package, an update of it, a file of another console and the package of a game without a licence are
    /// next to the one that is opened.</summary>
    [Fact]
    public void TheOtherPackagesOfTheFolderAreListedWithoutBeingInstalled()
    {
        using var frontend = new ListingFrontend(_root);
        string opened = Package("game.vpk"), next = Package("next.zip", Neighbour), retail = RetailPackage();
        File.WriteAllText(Path.Combine(_root, "damaged.vpk"), "not a package");
        using (ZipArchive other = ZipFile.Open(Path.Combine(_root, "another console.zip"), ZipArchiveMode.Create))
        {
            other.CreateEntry("game.rom");
        }

        Open(opened);
        Assert.Equal([opened, retail, next], Paths());
        Assert.Equal([SyntheticTitle.Title, "Retail", $"{SyntheticTitle.Title} ({Neighbour})"], Games().Select(game => (string?)game!["label"]));
        Assert.Equal(s_icon, File.ReadAllBytes(Path.Combine(BoxArts, $"{SyntheticTitle.Title} ({Neighbour}).png")));
        Assert.Equal([TitleId], Directory.EnumerateDirectories(Path.Combine(Fs, "ux0", "app")).Select(Path.GetFileName));

        // again, and then one of them: each game is in the list once
        Open(opened);
        Assert.Equal(3, Games().Count);
        Open(next);
        Assert.Equal([opened, retail, next], Paths());
    }

    /// <summary>The frontend's own item of a file, as its scan makes, is the person's.</summary>
    [Fact]
    public void ADeletedPackageLeavesTheListOnlyWhenTheCorePutItThere()
    {
        using var frontend = new ListingFrontend(_root);
        string opened = Package("game.vpk"), own = Package("own.vpk", Neighbour), persons = Package("person's.vpk", "VSTS00003");
        File.WriteAllText(Playlist, new JsonObject
        {
            ["version"] = "1.5",
            ["items"] = new JsonArray(new JsonObject { ["path"] = persons, ["label"] = "Mine" }),
        }.ToJsonString());
        Open(opened);
        Assert.Equal([persons, opened, own], Paths());

        File.Delete(own);
        File.Delete(persons);
        Open(opened);
        Assert.Equal([persons, opened], Paths());
        Assert.False(File.Exists(Path.Combine(BoxArts, $"{SyntheticTitle.Title} ({Neighbour}).png")));
    }

    /// <summary>The desktop installed the game: it is in the list by its program and stays there.</summary>
    [Fact]
    public void AnInstalledGameIsNotListedAgainByItsPackage()
    {
        using var frontend = new ListingFrontend(_root);
        string eboot = InstallTitle();
        Open(eboot);
        Package("same game.vpk");
        string opened = Package("next.vpk", Neighbour);
        Open(opened);
        Open(opened);
        Assert.Equal([eboot, opened], Paths());
    }

    /// <summary>A game that was listed by its package and then installed by the desktop keeps its item.</summary>
    [Fact]
    public void AListedGameInstalledByAnotherProgramIsThereOnce()
    {
        using var frontend = new ListingFrontend(_root);
        string listed = Package("a game.vpk"), opened = Package("next.vpk", Neighbour);
        Open(opened);
        Assert.Equal([opened, listed], Paths());
        string eboot = InstallTitle();
        Open(opened);
        Assert.Equal([opened, listed], Paths());
        File.Delete(listed);
        Open(opened);
        Assert.Equal([opened, eboot], Paths());
    }

    /// <summary>The icon of a game from the store is encrypted with its licence. Without the licence the game has no picture
    /// until the licence is next to it.</summary>
    [Fact]
    public void TheIconOfAPkgIsReadWithItsLicense()
    {
        using var frontend = new ListingFrontend(_root);
        byte[] license = Zrif.Decode(PkgInstallTests.Zrif);
        string image = Path.Combine(_root, "image");
        PfsImageBuilder.Write(image, license.AsSpan(0x50, 16).ToArray(), [new PfsImageBuilder.Entry("sce_sys/icon0.png", [.. s_icon, .. new byte[91]], true)]);
        File.WriteAllBytes(Path.Combine(_root, "store.pkg"), PkgFixture.Build(PkgInstallTests.ContentId, "Retail",
            Directory.EnumerateFiles(image, "*", SearchOption.AllDirectories)
                .Select(file => (Path.GetRelativePath(image, file).Replace('\\', '/'), (byte[]?)File.ReadAllBytes(file))).ToArray()));
        string opened = Package("game.vpk"), picture = Path.Combine(BoxArts, "Retail.png");
        Open(opened);
        Assert.Equal(2, Games().Count);
        Assert.False(File.Exists(picture));

        File.WriteAllBytes(Path.Combine(_root, "store.rif"), license);
        Open(opened);
        Assert.Equal([.. s_icon, .. new byte[91]], File.ReadAllBytes(picture));
    }

    /// <summary>Started without a game, the core lists what is in the content folder and the folders in it, not deeper,
    /// says how many games there are and ends.</summary>
    [Fact]
    public void WithoutAGameTheCoreMakesTheListAndEnds()
    {
        using var frontend = new ListingFrontend(_root);
        string content = Path.Combine(_root, "content"), deep = Path.Combine(content, "folder", "deeper");
        Directory.CreateDirectory(deep);
        string eboot = InstallTitle();
        string first = Package(Path.Combine("content", "a.vpk"), Neighbour), second = Package(Path.Combine("content", "folder", "b.vpk"), "VSTS00003");
        Package(Path.Combine("content", "folder", "deeper", "c.vpk"), "VSTS00004");
        for (int file = 0; file < PackageFolder.NewFiles; file++)
        {
            File.WriteAllText(Path.Combine(content, $"0 another console {file}.zip"), "");
        }

        s_contentDirectory = Marshal.StringToCoTaskMemUTF8(content);
        StartWithoutAGame();
        Assert.Equal([eboot, first, second], Paths());
        Assert.Contains(s_messages, message => message.Text == Loc.Format("CoreGamesListed", 3, RetroArchGames.ListName) && message.Progress == -1);
        Assert.DoesNotContain(s_messages, message => message.Text == Loc.Get("CoreNoContentFolder"));
        Assert.Equal([TitleId], Directory.EnumerateDirectories(Path.Combine(Fs, "ux0", "app")).Select(Path.GetFileName));

        // a game opens afterwards in the same process
        Call("retro_unload_game");
        Open(eboot);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WithoutAGameTheCoreSaysWhatIsMissing(bool hasList)
    {
        using ListingFrontend? frontend = hasList ? new ListingFrontend(_root) : null;
        InstallTitle();
        StartWithoutAGame();
        Assert.Contains(s_messages, message => message.Text == Loc.Get("CoreNoContentFolder"));
        Assert.Contains(s_messages, message => message.Text == (hasList
            ? Loc.Format("CoreGamesListed", 1, RetroArchGames.ListName) : Loc.Get("CoreGamesNotListed")));
    }

    private static void StartWithoutAGame()
    {
        Call("retro_init");
        Assert.True(s_supportsNoGame);
        Assert.True(LoadGame(null), string.Join('\n', s_log));
        int frames = 0;
        while (!s_calls.Contains("shutdown"))
        {
            Assert.True(frames++ < GameSearch.ResultFrames * 2);
            Call("retro_run");
        }

        Assert.True(frames >= GameSearch.ResultFrames);
    }

    private List<string?> Paths()
    {
        return Games().Select(static game => (string?)game!["path"]).ToList();
    }

    /// <summary>A frontend that says where its lists are.</summary>
    private sealed class ListingFrontend : IDisposable
    {
        public ListingFrontend(string root)
        {
            Directory.CreateDirectory(Path.Combine(root, "playlists"));
            Directory.CreateDirectory(Path.Combine(root, "thumbnails"));
            s_playlistDirectory = Marshal.StringToCoTaskMemUTF8(Path.Combine(root, "playlists"));
            s_libretroPath = Marshal.StringToCoTaskMemUTF8(Path.Combine(root, "cores", RetroArchGames.Libraries.Core));
        }

        public void Dispose()
        {
            Marshal.FreeCoTaskMem(s_playlistDirectory);
            Marshal.FreeCoTaskMem(s_libretroPath);
            Marshal.FreeCoTaskMem(s_contentDirectory);
            s_contentDirectory = 0;
            s_playlistDirectory = 0;
            s_libretroPath = 0;
            VitaSharp.Core.Media.FFmpegLoader.LibraryFolder = null; // the tests' own copy
        }
    }
}
