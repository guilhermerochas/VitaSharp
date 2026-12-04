using System.Collections.Concurrent;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Io;

/// <summary>
/// The titles' save data (ux0:user/00/savedata) in a host folder of its own, apart from the memory card's. A save the
/// memory card's folder still has is copied when its title opens, and never deleted there.
/// </summary>
public sealed class SaveDataFolders
{
    private static readonly EnumerationOptions s_everything = new() { RecurseSubdirectories = true, AttributesToSkip = 0 };

    private readonly string _root;
    private readonly string _memoryCard;

    /// <summary>The titles opened so far: theirs does not change while the system runs.</summary>
    private readonly ConcurrentDictionary<string, string> _opened = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="root">The folder with one folder per title.</param>
    /// <param name="fsRoot">The emulated file system's root, with the memory card.</param>
    public SaveDataFolders(string root, string fsRoot)
    {
        _root = Path.GetFullPath(root);
        _memoryCard = FirmwareLayout.SaveData.Host(fsRoot);
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_memoryCard); // the guest lists its parent
    }

    /// <summary>The host folder with the save data of <paramref name="titleId"/>, which may not exist.</summary>
    public string Of(string titleId)
    {
        SafePath.Require(titleId);
        if (_opened.TryGetValue(titleId, out string? opened))
        {
            return opened;
        }

        return OldFolder(titleId) ?? Vfs.ResolveCaseInsensitive(_root, titleId);
    }

    /// <summary>The host folder for a title that starts. Its old save data is copied first; when that fails, the title goes
    /// on with the old one.</summary>
    public string Open(string titleId) => _opened.GetOrAdd(titleId, Bring);

    /// <summary>The host path of <paramref name="relative"/> on <paramref name="device"/>, or null when it is not in the
    /// save data.</summary>
    internal string? Resolve(string device, string relative)
    {
        if (!IsSaveData(device, relative))
        {
            return null;
        }

        string[] parts = relative[FirmwareLayout.SaveData.Folder.Length..].Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => _root,
            1 => Of(parts[0]),
            _ => Vfs.ResolveCaseInsensitive(Of(parts[0]), parts[1]),
        };
    }

    /// <summary>The save data of every title, when <paramref name="relative"/> is the folder that has them; else null.</summary>
    internal string[]? Entries(string device, string relative)
    {
        if (relative.Length != FirmwareLayout.SaveData.Folder.Length || !IsSaveData(device, relative))
        {
            return null;
        }

        return Directory.GetFileSystemEntries(_root).Concat(Directory.GetFileSystemEntries(_memoryCard))
            .Select(entry => Path.GetFileName(entry))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(Of)
            .Where(Path.Exists)
            .ToArray();
    }

    private static bool IsSaveData(string device, string relative)
    {
        string folder = FirmwareLayout.SaveData.Folder;
        return relative.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            && (relative.Length == folder.Length || relative[folder.Length] == '/')
            && device.Equals(FirmwareLayout.SaveData.Device, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The title's folder on the memory card, when its save data is only there.</summary>
    private string? OldFolder(string titleId)
    {
        string old = Vfs.ResolveCaseInsensitive(_memoryCard, titleId);
        return HasFiles(old) && !HasFiles(Vfs.ResolveCaseInsensitive(_root, titleId)) ? old : null;
    }

    private static bool HasFiles(string path)
    {
        return File.Exists(path) || (Directory.Exists(path) && Directory.EnumerateFiles(path, "*", s_everything).Any());
    }

    private string Bring(string titleId)
    {
        SafePath.Require(titleId);
        if (OldFolder(titleId) is not { } old)
        {
            return Vfs.ResolveCaseInsensitive(_root, titleId);
        }

        try
        {
            string copy = Copy(old, titleId);
            Log.Info($"save data of {titleId} copied from the memory card's folder, where it stays");
            return copy;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"save data of {titleId} not copied ({failure.GetType().Name}): the memory card's folder is used");
            return old;
        }
    }

    /// <summary>Copies to a folder next to the titles' ones, which gets the title's name only when it is complete.</summary>
    private string Copy(string source, string titleId)
    {
        string copies = _root + "-copying";
        string copy = Path.Join(copies, titleId);
        if (Directory.Exists(copy))
        {
            Directory.Delete(copy, true); // an interrupted one
        }

        Directory.CreateDirectory(copy);
        foreach (string folder in Directory.EnumerateDirectories(source, "*", s_everything))
        {
            Directory.CreateDirectory(Path.Join(copy, Path.GetRelativePath(source, folder)));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", s_everything))
        {
            CopyFile(file, Path.Join(copy, Path.GetRelativePath(source, file)));
        }

        string target = Vfs.ResolveCaseInsensitive(_root, titleId);
        DeleteEmptyFolders(target);
        Directory.Move(copy, target);
        if (!Directory.EnumerateFileSystemEntries(copies).Any())
        {
            Directory.Delete(copies);
        }

        return target;
    }

    /// <summary>On the disk when it returns: the folder's new name must not get there before its files.</summary>
    private static void CopyFile(string source, string target)
    {
        using (FileStream from = new(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (FileStream to = new(target, FileMode.CreateNew, FileAccess.Write))
        {
            from.CopyTo(to);
            to.Flush(flushToDisk: true);
        }

        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    /// <summary>A folder without files is in the way of the copy. One that has got a file stays, and the copy fails.</summary>
    private static void DeleteEmptyFolders(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (string inner in Directory.GetDirectories(folder))
        {
            DeleteEmptyFolders(inner);
        }

        Directory.Delete(folder);
    }
}
