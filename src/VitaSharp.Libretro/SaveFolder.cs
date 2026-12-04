using VitaSharp.Core.Io;
using VitaSharp.Core.RetroArch;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>The games' save data in the frontend's save folder, where the other cores have theirs.</summary>
internal static class SaveFolder
{
    public const uint EnvironmentGetSaveDirectory = 31;

    /// <summary>The core's folder in the frontend's save folder.</summary>
    private const string OwnName = "VitaSharp";

    /// <summary>The save data's own folder, or null when it stays on the memory card; the log says which.</summary>
    /// <param name="fsRoot">The folder with the Vita's partitions.</param>
    /// <param name="ownFolder">The core's folder in the frontend's system folder.</param>
    public static SaveDataFolders? Open(string fsRoot, string ownFolder)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(fsRoot)) != Path.GetFullPath(ownFolder))
        {
            Log.Info("libretro: save data: shared with the installed VitaSharp");
            return null;
        }

        string? directory = RetroCore.EnvironmentPath(EnvironmentGetSaveDirectory);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return Stay("the frontend has no save folder");
        }

        // a frontend that keeps saves next to the game: installing the game again would delete them
        if (FirmwareLayout.HostToGuest(fsRoot, directory) != null)
        {
            return Stay("the frontend's save folder is the game's own");
        }

        try
        {
            string own = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            if (Path.GetFileName(own) != OwnName) // RetroArch can have one folder per core, with the core's name
            {
                own = Path.Combine(own, OwnName);
            }

            Directory.CreateDirectory(own);
            using (new FileStream(Path.Combine(own, Path.GetRandomFileName()), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                // it can be written
            }

            string titles = Path.Combine(own, "savedata");
            var folders = new SaveDataFolders(titles, fsRoot);
            Log.Info($"libretro: save data: {SetupLog.WithoutUser(titles)}");
            return folders;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return Stay($"the frontend's save folder cannot be written ({failure.GetType().Name})");
        }
    }

    private static SaveDataFolders? Stay(string why)
    {
        Log.Warn($"libretro: save data: in the system folder, because {why}");
        return null;
    }
}
