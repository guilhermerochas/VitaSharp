using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Storage;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>Keeps the frontend's list "Sony - PlayStation Vita" as the installed games are, with their pictures. A frontend
/// that does not say where its lists are has none written.</summary>
internal static class GameList
{
    /// <summary>RETRO_ENVIRONMENT_GET_PLAYLIST_DIRECTORY.</summary>
    public const uint EnvironmentGetPlaylistDirectory = 79;

    public static void Update(string systemDirectory, string fsRoot)
    {
        string? playlists = RetroCore.EnvironmentPath(EnvironmentGetPlaylistDirectory);
        string? cores = Path.GetDirectoryName(RetroCore.EnvironmentPath(RetroApi.EnvironmentGetLibretroPath));
        if (string.IsNullOrEmpty(playlists) || string.IsNullOrEmpty(cores))
        {
            return;
        }

        try
        {
            GameListUpdate update = new RetroArchGames(Folders(playlists, cores, systemDirectory), fsRoot).Update();
            Log.Info($"libretro: game list: {update.Games} games, {update.Added} added, {update.Removed} removed");
        }
        catch (Exception failure)
        {
            Log.Warn($"libretro: the game list was not updated: {SetupLog.WithoutUser(failure.Message)}");
        }
    }

    /// <summary>The API names the lists' folder but not the pictures': RetroArch's settings have it when they are where its
    /// packages put them, else it is the folder next to the lists.</summary>
    private static RetroArchFolders Folders(string playlists, string cores, string systemDirectory)
    {
        playlists = Path.TrimEndingDirectorySeparator(Path.GetFullPath(playlists));
        string root = Path.GetDirectoryName(playlists) ?? playlists;
        foreach (string candidate in new[] { root, Path.GetDirectoryName(Path.GetFullPath(cores)) ?? cores })
        {
            try
            {
                var folders = RetroArchFolders.Read(candidate);
                if (folders.Playlists is { } lists && DataFolder.IsSameOrInside(lists, playlists) && DataFolder.IsSameOrInside(playlists, lists))
                {
                    return folders with { Cores = cores, System = systemDirectory };
                }
            }
            catch (SetupException)
            {
                // not its folder
            }
        }

        string thumbnails = Path.Combine(root, "thumbnails");
        return new RetroArchFolders(root, cores, Path.Combine(root, "info"), systemDirectory, playlists,
            Directory.Exists(thumbnails) ? thumbnails : null, null);
    }
}
