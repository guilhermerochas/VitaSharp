using VitaSharp.Core.Kernel;

namespace VitaSharp.Core.Package;

/// <summary>
/// Runs one import of the firmware's AvMediaService with the media database protected. A database error makes that
/// service ask for the recovery, which makes the database again and loses what the user did in the application: the
/// database is copied first, and a request that was not there before is taken back with the copy restored.
/// </summary>
internal static class MediaDatabaseGuard
{
    /// <summary>What the database's copy is called, next to it.</summary>
    internal const string BackupSuffix = ".before-import";

    private static readonly string[] s_sideFiles = ["-journal", "-wal"];

    /// <summary>The export's result, whether the firmware asked for a recovery (taken back) or the import was not tried, and
    /// what the F8 capture says about it.</summary>
    internal static (int Result, bool Stop, string Recovery) Run(string fsRoot, string database, Func<int> export)
    {
        string request = MusicLibrary.RecoveryRequestPath(fsRoot);
        byte[]? mark = ReadOrNull(database + MusicLibrary.RecoverySuffix);
        byte[]? asked = ReadOrNull(request);
        bool existed = File.Exists(database); // the first video makes its database
        try
        {
            if (existed)
            {
                CopyDatabase(database, database + BackupSuffix);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (SceError.ERROR, true, $"not tried, the database could not be copied first ({e.GetType().Name})");
        }

        int result = export();
        bool marked = Changed(mark, database + MusicLibrary.RecoverySuffix);
        bool requested = Changed(asked, request);
        if (!marked && !requested)
        {
            return (result, false, "no recovery request");
        }

        string recovery = $"NEW recovery request ({(marked ? "AVContent.db-corrupt " : "")}{(requested ? "dbr.db-err" : "")}): ";
        try
        {
            WriteBack(mark, database + MusicLibrary.RecoverySuffix);
            WriteBack(asked, request);
            if (existed)
            {
                CopyDatabase(database + BackupSuffix, database);
            }

            recovery += existed ? "taken back, the database's copy restored" : "taken back";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            recovery += $"NOT taken back ({e.GetType().Name}); the copy is AVContent.db{BackupSuffix}";
        }

        return (result, true, recovery);
    }

    private static bool Changed(byte[]? before, string path) => ReadOrNull(path) is { } now && !(before != null && before.AsSpan().SequenceEqual(now));

    private static byte[]? ReadOrNull(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;

    private static void WriteBack(byte[]? content, string path)
    {
        if (content != null)
        {
            File.WriteAllBytes(path, content);
        }
        else if (File.Exists(path)) // deleting in a folder that is not there is an error
        {
            File.Delete(path);
        }
    }

    /// <summary>Copies a database with its journals, in place: the service may hold the target open.</summary>
    private static void CopyDatabase(string from, string to)
    {
        CopyInPlace(from, to);
        foreach (string side in s_sideFiles)
        {
            if (File.Exists(from + side))
            {
                CopyInPlace(from + side, to + side);
            }
            else
            {
                File.Delete(to + side);
            }
        }
    }

    private static void CopyInPlace(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        source.CopyTo(target);
        target.SetLength(target.Position);
    }
}
