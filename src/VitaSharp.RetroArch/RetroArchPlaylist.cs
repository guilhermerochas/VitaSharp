using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using VitaSharp.Core.Localization;

namespace VitaSharp.RetroArch;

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

    public RetroArchPlaylist(RetroArchFolders folders)
    {
        _root = folders.Root;
        _file = Path.Combine(folders.Playlists, SystemName + ".lpl");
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

    /// <summary>Puts the game in the list, or only its missing core when it is there. Returns its name in the list.</summary>
    public string Add(string eboot, string titleId, string title, string corePath, string coreName)
    {
        JsonObject? game = Find(eboot);
        if (game == null)
        {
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
                ["path"] = eboot,
                ["label"] = title,
                ["core_path"] = corePath,
                ["core_name"] = coreName,
                ["crc32"] = Detect,
                ["db_name"] = SystemName + ".lpl",
            };
            _items.Add((JsonNode)game);
        }
        else if (Text(game, "core_path") is "" or Detect)
        {
            game["core_path"] = corePath;
            game["core_name"] = coreName;
        }

        return Text(game, "label") is { Length: > 0 } label ? label : title;
    }

    /// <summary>Takes out a game that is no longer there.</summary>
    public bool Remove(string eboot)
    {
        return Find(eboot) is { } game && _items.Remove(game);
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        string written = _file + ".new";
        using (FileStream stream = File.Create(written))
        using (var writer = new Utf8JsonWriter(stream, s_format))
        {
            _content.WriteTo(writer);
        }

        File.Move(written, _file, overwrite: true);
    }

    private JsonObject? Find(string eboot)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return _items.OfType<JsonObject>().FirstOrDefault(item =>
            Text(item, "path") is { Length: > 0 } path && RetroArchFolders.Expand(path, _root).Equals(eboot, comparison));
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
        throw new SetupException(Loc.Format("RaPlaylistFormat", SystemName));
    }
}
