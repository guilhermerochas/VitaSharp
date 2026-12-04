using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Storage;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// RetroArch's playlist of PS Vita games (playlist.c: JSON, one item per game). What is in it stays as it is: the settings,
/// the other games, and the name and core the person gave to a game.
/// </summary>
internal sealed class RetroArchPlaylist
{
    /// <summary>RetroArch's name for the console: of the playlist, its icon and the thumbnails' folder.</summary>
    public const string SystemName = "Sony - PlayStation Vita";

    private const string Detect = "DETECT";
    private static readonly JsonWriterOptions s_format = new() { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly string _file;
    private readonly string _root;
    private readonly JsonObject _content;
    private readonly JsonArray _items;
    private bool _changed;

    /// <param name="folders">Those of a frontend that has playlists.</param>
    public RetroArchPlaylist(RetroArchFolders folders)
    {
        _root = folders.Root;
        _file = Path.Combine(folders.Playlists!, SystemName + ".lpl");
        _content = File.Exists(_file) ? Parse(File.ReadAllText(_file)) : new JsonObject { ["version"] = "1.5" };
        if (_content["items"] is JsonArray items)
        {
            _items = items;
        }
        else
        {
            _items = [];
            _content["items"] = _items;
        }
    }

    public int Count => _items.Count;

    /// <summary>The names in the list.</summary>
    public IEnumerable<string> Names => _items.OfType<JsonObject>().Select(static item => Text(item, "label"));

    /// <summary>Puts the game in the list, or only its missing core when it is there. Returns its name in the list. A game
    /// the core installed is in it by its <paramref name="package"/> while that file exists, as when RetroArch scans the
    /// folder, so it is there once.</summary>
    public string Add(string eboot, string? package, string titleId, Func<string> name, string corePath, Func<string> coreName)
    {
        (string path, string? other) = File.Exists(package) ? (package, eboot) : (eboot, package);
        JsonObject? game = Find(path);
        if (game == null && other != null && Find(other) is { } installed)
        {
            game = installed;
            game["path"] = path;
            _changed = true;
        }

        if (game == null)
        {
            string title = name();
            if (title.Length == 0)
            {
                title = titleId;
            }
            else if (_items.OfType<JsonObject>().Any(item => Text(item, "label") == title))
            {
                title = $"{title} ({titleId})"; // another version of the game: the name also names the pictures
            }

            game = new JsonObject
            {
                ["path"] = path,
                ["label"] = title,
                ["core_path"] = corePath,
                ["core_name"] = coreName(),
                ["crc32"] = Detect,
                ["db_name"] = SystemName + ".lpl",
            };
            _items.Add((JsonNode)game);
            _changed = true;
        }
        else if (Text(game, "core_path") is "" or Detect)
        {
            game["core_path"] = corePath;
            game["core_name"] = coreName();
            _changed = true;
        }

        return Text(game, "label") is { Length: > 0 } label ? label : titleId;
    }

    public bool Contains(string path)
    {
        return Find(path) != null;
    }

    /// <summary>The name of the game with that file, "" when it is not in the list.</summary>
    public string NameOf(string path)
    {
        return Find(path) is { } game ? Text(game, "label") : "";
    }

    /// <summary>Takes out the game with that file; returns whether it was in the list.</summary>
    public bool Remove(string path)
    {
        bool removed = Find(path) is { } game && _items.Remove(game);
        _changed |= removed;
        return removed;
    }

    /// <summary>Takes out the games of the folder <paramref name="applications"/> that are no longer there; returns how many.</summary>
    public int RemoveMissing(string applications)
    {
        var missing = _items.OfType<JsonObject>().Where(item => PathOf(item) is { } path
            && DataFolder.IsSameOrInside(path, applications) && !File.Exists(path)).ToList();
        foreach (JsonObject game in missing)
        {
            _changed |= _items.Remove(game);
        }

        return missing.Count;
    }

    /// <summary>Writes the list, when something in it changed.</summary>
    public void Save()
    {
        if (!_changed)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string written = _file + ".new";
        using (FileStream stream = File.Create(written))
        using (var writer = new Utf8JsonWriter(stream, s_format))
        {
            _content.WriteTo(writer);
        }

        File.Move(written, _file, overwrite: true);
        _changed = false;
    }

    private JsonObject? Find(string path)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _items.OfType<JsonObject>().FirstOrDefault(item => path.Equals(PathOf(item), comparison));
    }

    private string? PathOf(JsonObject item)
    {
        return Text(item, "path") is { Length: > 0 } path ? RetroArchFolders.Expand(path, _root) : null;
    }

    private static string Text(JsonObject item, string name)
    {
        return item[name] is JsonValue value && value.TryGetValue(out string? text) ? text : "";
    }

    private static JsonObject Parse(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject content)
            {
                return content;
            }
        }
        catch (JsonException)
        {
        }

        // the old line format or a compressed list: RetroArch writes it again as JSON with these two settings off
        throw new SetupException(Loc.Format("LibretroPlaylistFormat", SystemName));
    }
}
