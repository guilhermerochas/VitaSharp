using VitaSharp.Core.Io;
using VitaSharp.Core.Package;
using VitaSharp.Core.Storage;

namespace VitaSharp.Core.RetroArch;

/// <summary>What an update of the list did.</summary>
public readonly record struct GameListUpdate(int Games, int Added, int Removed);

/// <summary>The games of a data folder in one RetroArch: its playlist "Sony - PlayStation Vita", with names, core and
/// pictures. Used by the installer and by the launcher, which keeps the list as the installed games are.</summary>
public sealed class RetroArchGames
{
    public const string ListName = RetroArchPlaylist.SystemName;
    public const string CoreInfoFile = CoreName + ".info";
    private const string CoreName = "vitasharp_libretro";

    private readonly RetroArchFolders _folders;
    private readonly string _fsRoot;
    private readonly Lazy<RetroArchDatabase> _database;
    private readonly Lazy<InstalledPackages> _packages;

    public RetroArchGames(RetroArchFolders folders, string fsRoot)
    {
        _folders = folders;
        _fsRoot = fsRoot;
        _database = new Lazy<RetroArchDatabase>(() => new RetroArchDatabase(folders.Database));
        _packages = new Lazy<InstalledPackages>(() => new InstalledPackages(folders.Data));
    }

    /// <summary>The core's library, shaderc's and SQLite's, as this operating system names them.</summary>
    public static (string Core, string Shaderc, string Sqlite) Libraries =>
        OperatingSystem.IsWindows() ? (CoreName + ".dll", "shaderc_shared.dll", "e_sqlite3.dll")
        : OperatingSystem.IsMacOS() ? (CoreName + ".dylib", "libshaderc_shared.dylib", "libe_sqlite3.dylib")
        : (CoreName + ".so", "libshaderc_shared.so", "libe_sqlite3.so");

    /// <summary>The VitaSharp core is installed.</summary>
    public bool HasCore => File.Exists(CorePath);

    private string CorePath => Path.Combine(_folders.Cores, Libraries.Core);

    private string Applications => Path.GetFullPath(FirmwareLayout.Applications.Host(_fsRoot));

    /// <summary>The data folder the core reads, chosen as the core itself does (RetroCore.DataRoot).</summary>
    public static DataFolderResolution DataOf(RetroArchFolders folders)
    {
        return DataFolder.Resolve(new DataFolderInputs(null, null, folders.DataPointer, folders.Data));
    }

    /// <summary>The list, or null when this RetroArch does not play the games of <paramref name="dataRoot"/>: without the
    /// core, or without a data-root.txt that names that folder. Writes nothing.</summary>
    public static RetroArchGames? Linked(RetroArchFolders folders, string dataRoot)
    {
        var games = new RetroArchGames(folders, Path.Combine(Path.GetFullPath(dataRoot), "fs"));
        return folders.Playlists != null && games.HasCore && DataFolder.ReadPointer(folders.DataPointer, out _) is { } named
            && DataFolder.IsSameOrInside(named, dataRoot) && DataFolder.IsSameOrInside(dataRoot, named) ? games : null;
    }

    /// <summary>Puts the installed games in the list and takes out the ones that are gone, with the pictures VitaSharp gave
    /// them. Everything else in the list stays, and a list that is right is not written.</summary>
    public GameListUpdate Update()
    {
        // "gd": the applications people start; the console's own have other categories
        var games = InstalledContent.Scan(_fsRoot)
            .Where(static title => title is { Kind: ContentKind.VitaApplication, Category: "gd" }).ToList();
        var playlist = new RetroArchPlaylist(_folders);
        var pictures = new RetroArchPictures(_folders);
        int removed = playlist.RemoveMissing(Applications);
        int before = playlist.Count;
        foreach (LibraryTitle game in games)
        {
            List(playlist, pictures, game);
        }

        Save(playlist, pictures);
        return new GameListUpdate(games.Count, playlist.Count - before, removed);
    }

    /// <summary>Puts one game in the list; returns its name there.</summary>
    public string Add(LibraryTitle game)
    {
        var playlist = new RetroArchPlaylist(_folders);
        var pictures = new RetroArchPictures(_folders);
        string name = List(playlist, pictures, game);
        Save(playlist, pictures);
        return name;
    }

    /// <summary>Takes out the games that are gone.</summary>
    public void RemoveMissing()
    {
        var playlist = new RetroArchPlaylist(_folders);
        if (playlist.RemoveMissing(Applications) > 0)
        {
            Save(playlist, new RetroArchPictures(_folders));
        }
    }

    /// <summary>A title without the trademark signs, which RetroArch's font may not have.</summary>
    private static string PlainName(string title)
    {
        string spaced = title.Replace('™', ' ').Replace('®', ' ');
        return string.Join(' ', spaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Replace(" :", ":").Replace(" ,", ",");
    }

    private static void Save(RetroArchPlaylist playlist, RetroArchPictures pictures)
    {
        playlist.Save();
        pictures.KeepOnly(playlist.Names);
        pictures.Save();
    }

    /// <summary>The game's icon is its box art and its start screen the picture of the game: RetroArch's own collection has
    /// box art of nine PS Vita games (12/2026).</summary>
    private string List(RetroArchPlaylist playlist, RetroArchPictures pictures, LibraryTitle game)
    {
        string? package = _packages.Value.PackageOf(InstalledPackages.Key(_fsRoot, game.Dir));
        string name = playlist.Add(Path.GetFullPath(Path.Combine(game.Dir, "eboot.bin")), package, game.TitleId,
            () => _database.Value.NameOf(game.TitleId, game.ContentId) ?? PlainName(game.Title), CorePath, CoreDisplayName);
        pictures.Add(game.IconPath, "Named_Boxarts", name);
        pictures.Add(Path.Combine(game.Dir, "sce_sys", "pic0.png"), "Named_Snaps", name);
        return name;
    }

    private string CoreDisplayName()
    {
        string info = Path.Combine(_folders.Info ?? "", CoreInfoFile);
        return File.Exists(info) ? RetroArchFolders.ReadSettings(File.ReadAllText(info)).GetValueOrDefault("display_name", "VitaSharp") : "VitaSharp";
    }
}
