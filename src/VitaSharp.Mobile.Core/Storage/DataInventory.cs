using VitaSharp.Core.Firmware;

namespace VitaSharp.Mobile.Core.Storage;

/// <summary>What a data folder holds, for the choice between two folders (<see cref="StorageQuestion.ChooseBetweenFolders"/>).</summary>
/// <param name="Folder">The folder.</param>
/// <param name="Games">Installed titles (folders in fs/ux0/app).</param>
/// <param name="FirmwareVersion">The installed firmware's version, "" when installed without a known version, null
/// when there is none.</param>
/// <param name="Saves">Titles with saves (folders in fs/ux0/user/00/savedata).</param>
/// <param name="SaveStateTitles">Titles with save states (folders in savestates).</param>
/// <param name="Files">Files in the whole folder.</param>
/// <param name="Bytes">Their size.</param>
public readonly record struct DataSummary(
    string Folder,
    int Games,
    string? FirmwareVersion,
    int Saves,
    int SaveStateTitles,
    long Files,
    long Bytes);

/// <summary>
/// Looks at a data folder (<see cref="DataLayout"/>) without changing it: whether it holds VitaSharp data at all, whether
/// it holds anything the user made, and a summary of what is there.
/// </summary>
public static class DataInventory
{
    /// <summary>The top-level folder that holds only what the app writes by itself on every start (its own log).</summary>
    public const string LogsFolder = "logs";

    /// <summary>
    /// The folder holds VitaSharp data worth going back to: anything beyond the empty layout every start creates
    /// (<see cref="DataLayout.EnsureCreated"/>: fs/ux0/app, the savedata folder, config/games, logs) and the app's own
    /// log, such as a game's or a save's folder, the firmware's partitions, a save state, or the journal of a move.
    /// Folder entries are enough on purpose: without "All files access" Android 11+ still lists the folders of the
    /// shared storage, but hides the files another install wrote (firmware.json, the saves' files), so a file marker
    /// would not be seen exactly when it matters (after a reinstall). A folder with only that empty layout (the user
    /// emptied it, or an install that never got further) is not data, nor is a file where the folder should be.
    /// </summary>
    public static bool LooksLikeData(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return false;
            }

            var layout = new DataLayout(folder);
            HashSet<string> emptyLayout = EmptyLayout(layout);
            var pending = new Stack<string>();
            pending.Push(Path.GetFullPath(folder));
            while (pending.Count > 0)
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
                {
                    string full = Path.GetFullPath(entry);
                    if (string.Equals(full, Path.GetFullPath(layout.Logs), StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (!emptyLayout.Contains(full) || !Directory.Exists(full))
                    {
                        return true;
                    }

                    pending.Push(full);
                }
            }

            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The folders a start creates in an empty data folder, with the ones between them and the root.</summary>
    private static HashSet<string> EmptyLayout(DataLayout layout)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(layout.Root));
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (string created in new[] { layout.Fs, layout.Ux0, layout.Apps, layout.SaveData, layout.Config, layout.GameSettingsDir })
        {
            string? current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(created));
            while (current != null && current.Length > root.Length && current.StartsWith(root, StringComparison.Ordinal))
            {
                folders.Add(current);
                current = Path.GetDirectoryName(current);
            }
        }

        return folders;
    }

    /// <summary>
    /// The folder holds a file the user made or the emulator wrote for a game (games, firmware, saves, states, settings,
    /// caches...): anything but empty folders and the app's own log, which every start writes. A folder the app only
    /// started in (after a reinstall, say) has none.
    /// </summary>
    public static bool HasUserData(string folder)
    {
        try
        {
            if (!Directory.Exists(folder))
            {
                return false;
            }

            foreach (string entry in Directory.EnumerateDirectories(folder))
            {
                if (Path.GetFileName(entry) != LogsFolder && Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Any())
                {
                    return true;
                }
            }

            return Directory.EnumerateFiles(folder).Any(file => Path.GetFileName(file) != DataMigration.JournalFileName);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // unreadable: taken as the user's, so that nothing is merged over it without asking
            return true;
        }
    }

    /// <summary>What <paramref name="folder"/> holds (counts that cannot be read stay 0).</summary>
    public static DataSummary Summarize(string folder)
    {
        var layout = new DataLayout(folder);
        long files = 0;
        long bytes = 0;
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    files++;
                    bytes += new FileInfo(file).Length;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // what was counted so far
        }

        string? firmware = null;
        try
        {
            if (FirmwareInfo.Read(layout.Fs) is { } installed)
            {
                firmware = installed.Version ?? "";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException)
        {
            firmware = null;
        }

        return new DataSummary(layout.Root, CountFolders(layout.Apps), firmware, CountFolders(layout.SaveData),
            CountFolders(layout.SaveStates), files, bytes);
    }

    private static int CountFolders(string folder)
    {
        try
        {
            return Directory.Exists(folder) ? Directory.EnumerateDirectories(folder).Count() : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
