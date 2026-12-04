using System.Security.Cryptography;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// The thumbnails of the games in RetroArch's playlist. The ones VitaSharp put there are written down with their hash
/// (retroarch-pictures.txt, beside the core's data), so only those are ever deleted, and not after the person changed them.
/// </summary>
internal sealed class RetroArchPictures
{
    private const string FileName = "retroarch-pictures.txt";
    private static readonly byte[] s_png = [0x89, 0x50, 0x4E, 0x47];

    private readonly string? _folder;
    private readonly string _record;
    private readonly Dictionary<string, string> _own = [];
    private bool _changed;

    public RetroArchPictures(RetroArchFolders folders)
    {
        _folder = folders.Thumbnails == null ? null : Path.Combine(folders.Thumbnails, RetroArchPlaylist.SystemName);
        _record = Path.Combine(folders.Data, FileName);
        foreach (string line in File.Exists(_record) ? File.ReadAllLines(_record) : [])
        {
            if (line.Split(' ', 2) is [string hash, string thumbnail])
            {
                _own[thumbnail] = hash;
            }
        }
    }

    /// <summary>Gives the game a picture. One that is already there stays: the person may have chosen it.</summary>
    public void Add(string? picture, string kind, string name)
    {
        if (File.Exists(picture) && (Misses(kind, name) || !_own.ContainsKey(kind + "/" + ThumbnailName(name))))
        {
            Add(File.ReadAllBytes(picture), kind, name);
        }
    }

    /// <summary>Whether a picture can be given to the game, which has none.</summary>
    public bool Misses(string kind, string name)
    {
        return _folder != null && !File.Exists(Path.Combine(_folder, kind, ThumbnailName(name)));
    }

    /// <summary>The same with the content of a picture's file.</summary>
    public void Add(byte[]? content, string kind, string name)
    {
        string thumbnail = kind + "/" + ThumbnailName(name);
        if (_folder == null || content == null)
        {
            return;
        }

        string target = Path.Combine(_folder, thumbnail);
        bool there = File.Exists(target);
        if (there && _own.ContainsKey(thumbnail))
        {
            return;
        }

        if (there ? !content.AsSpan().SequenceEqual(File.ReadAllBytes(target)) : !content.AsSpan().StartsWith(s_png))
        {
            return;
        }

        if (!there)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, content);
        }

        _own[thumbnail] = Hash(content);
        _changed = true;
    }

    /// <summary>Deletes VitaSharp's pictures of the games that are no longer in the list.</summary>
    public void KeepOnly(IEnumerable<string> names)
    {
        if (_folder == null)
        {
            return;
        }

        var kept = names.Select(ThumbnailName).ToHashSet();
        foreach ((string thumbnail, string hash) in _own.Where(own => !kept.Contains(Path.GetFileName(own.Key))).ToList())
        {
            string target = Path.Combine(_folder, thumbnail);
            if (File.Exists(target) && Hash(File.ReadAllBytes(target)) == hash)
            {
                File.Delete(target);
            }

            _own.Remove(thumbnail);
            _changed = true;
        }
    }

    public void Save()
    {
        if (_changed)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_record)!);
            File.WriteAllLines(_record, _own.Select(static own => own.Value + " " + own.Key));
            _changed = false;
        }
    }

    /// <summary>The thumbnail's file for a game's name (gfx_thumbnail_fill_content_img).</summary>
    internal static string ThumbnailName(string name)
    {
        return string.Concat(name.Select(static letter => "&*/:`\"<>?\\|".Contains(letter) ? '_' : letter)) + ".png";
    }

    private static string Hash(byte[] content)
    {
        return Convert.ToHexString(SHA256.HashData(content));
    }
}
