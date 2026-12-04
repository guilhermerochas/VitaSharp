using System.Buffers.Binary;
using System.Text;

namespace VitaSharp.Core.RetroArch;

/// <summary>
/// The names RetroArch itself gives to PS Vita games: its own game database, on the person's disk. The file is "RARCHDB\0",
/// the big-endian offset of its end, and one MessagePack map per game (libretro-db, libretrodb.c and rmsgpack.c).
/// </summary>
internal sealed class RetroArchDatabase
{
    private const int HeaderSize = 16;

    private readonly Dictionary<string, (string Name, string File)> _games = [];
    private readonly byte[] _data;
    private int _position = HeaderSize;

    /// <summary>The database in <paramref name="folder"/>; without one, or with one that cannot be read, no game has a name.</summary>
    public RetroArchDatabase(string? folder)
    {
        string file = Path.Combine(folder ?? "", RetroArchPlaylist.SystemName + ".rdb");
        _data = folder != null && File.Exists(file) ? File.ReadAllBytes(file) : [];
        if (!_data.AsSpan().StartsWith("RARCHDB\0"u8))
        {
            return;
        }

        try
        {
            long end = BinaryPrimitives.ReadInt64BigEndian(_data.AsSpan(8));
            while (_position < end && Value() is Dictionary<string, object> game)
            {
                if (Text(game, "serial") is { Length: > 0 } serial)
                {
                    _games.TryAdd(serial, (Text(game, "name"), Text(game, "rom_name")));
                }
            }
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            _games.Clear();
        }
    }

    /// <summary>The game's name, or null. A title ID's entry can be one of its themes or add-ons: a package has to be of the
    /// same content; a card's dump is named after the game.</summary>
    public string? NameOf(string titleId, string contentId)
    {
        return titleId.Length == 9 && _games.TryGetValue($"{titleId[..4]}-{titleId[4..]}", out (string Name, string File) game)
            && game.Name.Length > 0 && (game.File.StartsWith(game.Name, StringComparison.Ordinal)
                || (contentId.Length > 0 && game.File.StartsWith(contentId, StringComparison.Ordinal)))
            ? game.Name : null;
    }

    private static string Text(Dictionary<string, object> game, string name)
    {
        return game.GetValueOrDefault(name) switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => "",
        };
    }

    /// <summary>The next MessagePack value, of the kinds RetroArch writes; a number is only passed over.</summary>
    private object Value()
    {
        byte type = _data[_position++];
        return type switch
        {
            < 0x80 or >= 0xE0 or 0xC0 or 0xC2 or 0xC3 => 0,
            < 0x90 => Map(type & 0xF),
            >= 0xA0 and < 0xC0 => Encoding.UTF8.GetString(Bytes(type & 0x1F)),
            0xC4 or 0xC5 or 0xC6 => Bytes(Length(1 << (type - 0xC4))).ToArray(),
            0xCC or 0xCD or 0xCE or 0xCF => Bytes(1 << (type - 0xCC)).Length,
            0xD0 or 0xD1 or 0xD2 or 0xD3 => Bytes(1 << (type - 0xD0)).Length,
            0xD9 or 0xDA or 0xDB => Encoding.UTF8.GetString(Bytes(Length(1 << (type - 0xD9)))),
            0xDE or 0xDF => Map(Length(2 << (type - 0xDE))),
            _ => throw new InvalidDataException($"MessagePack type 0x{type:X2}"),
        };
    }

    private Dictionary<string, object> Map(int count)
    {
        var map = new Dictionary<string, object>();
        for (int i = 0; i < count; i++)
        {
            string key = Value() as string ?? throw new InvalidDataException("a key is not a text");
            map[key] = Value();
        }

        return map;
    }

    private int Length(int size)
    {
        int length = 0;
        foreach (byte part in Bytes(size))
        {
            length = (length << 8) | part;
        }

        return length;
    }

    private ReadOnlySpan<byte> Bytes(int count)
    {
        ReadOnlySpan<byte> bytes = _data.AsSpan(_position, count);
        _position += count;
        return bytes;
    }
}
