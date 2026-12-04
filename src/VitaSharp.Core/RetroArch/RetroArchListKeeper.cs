namespace VitaSharp.Core.RetroArch;

/// <summary>
/// Keeps the game list of every RetroArch that plays the games of a data folder as the installed games are. An open
/// RetroArch writes a list only when the person changes it there, with what it had read (playlist.c): what that undoes is
/// put back by the next update. A failure goes to the log beside the core's data, never to the screen.
/// </summary>
public static class RetroArchListKeeper
{
    private const string ResultFile = "retroarch-list.txt";

    /// <summary>Updates the lists, or only looks for them when not <paramref name="enabled"/>. Returns whether there is one.</summary>
    public static bool Update(RetroArchSearch search, string dataRoot, bool enabled)
    {
        string resultFile = Path.Combine(dataRoot, ResultFile);
        string before = File.Exists(resultFile) ? File.ReadAllText(resultFile) : "";
        var results = new List<string>();
        foreach (string retroArch in search.All())
        {
            if (Read(retroArch) is { } folders && RetroArchGames.Linked(folders, dataRoot) is { } games)
            {
                results.Add(enabled ? Update(games, folders, before) : "off in the settings");
            }
        }

        if (results.Count > 0)
        {
            File.WriteAllText(resultFile, string.Join("; ", results));
        }
        else if (before.Length > 0)
        {
            File.Delete(resultFile);
        }

        return results.Count > 0;
    }

    /// <summary>The F8 capture's line: whether a RetroArch list is kept, and the last result (no path in it).</summary>
    public static string CaptureLine(string dataRoot)
    {
        string resultFile = Path.Combine(dataRoot, ResultFile);
        try
        {
            return "retroarch list: " + (File.Exists(resultFile)
                ? $"{File.ReadAllText(resultFile)} (last update {File.GetLastWriteTimeUtc(resultFile):yyyy-MM-dd HH:mm:ss}Z)" : "none");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "retroarch list: " + e.GetType().Name;
        }
    }

    /// <summary>Null for a RetroArch without the folders a list needs: the installer says what to do about it.</summary>
    private static RetroArchFolders? Read(string retroArch)
    {
        try
        {
            return RetroArchFolders.Read(retroArch);
        }
        catch (Exception e) when (e is SetupException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Update(RetroArchGames games, RetroArchFolders folders, string before)
    {
        string result, detail;
        try
        {
            GameListUpdate update = games.Update();
            result = detail = $"{update.Games} games, {update.Added} added, {update.Removed} removed";
            if (update is { Added: 0, Removed: 0 })
            {
                return result;
            }
        }
        catch (Exception e)
        {
            // the message may have a path: it stays in the log
            result = "failed: " + e.GetType().Name;
            detail = e.ToString();
            if (before.Contains(result, StringComparison.Ordinal))
            {
                return result; // already in the log
            }
        }

        try
        {
            new SetupLog(Path.Combine(folders.Data, SetupLog.FileName)).Write("launcher list: " + detail);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            result += ", no log: " + e.GetType().Name;
        }

        return result;
    }
}
