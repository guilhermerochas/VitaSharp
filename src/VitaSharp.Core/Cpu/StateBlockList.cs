using System.Globalization;
using System.IO.Hashing;
using System.Text;

namespace VitaSharp.Core.Cpu;

/// <summary>A block of a <see cref="StateBlockList"/>: the module image it is in, and where.</summary>
public readonly record struct StateBlock(ulong ImageHash, CodeCacheEntry Entry);

/// <summary>
/// The file with the blocks a game ran in the first seconds after a save state was loaded, in the order it reached them:
/// the next load of the state translates them before the game goes on (<see cref="StateWarmup"/>). It is in the code
/// cache's folder, named by two hashes (the game and the state), and holds positions in module images: nothing of the
/// player. Layout (little endian): magic "VSJS", format version, configuration key
/// (<see cref="CodeCacheFile.ConfigurationKey"/>), the number of images and their hashes, the number of blocks, then per
/// block the image (u8), segment (u8), instruction set (u8, 1 = Thumb) and offset (u32), and last the XxHash64 of all of
/// it. A file that is damaged or of another configuration is no file; blocks of an image the game does not have (another
/// version of it) find no module.
/// </summary>
public static class StateBlockList
{
    private const uint Magic = 0x534A5356; // "VSJS"
    private const int FormatVersion = 1;
    private const int HashSize = 8;

    /// <summary>The lists kept per game: the ones written last.</summary>
    internal const int KeptPerGame = 16;

    /// <summary>The name of a game or state in the file names.</summary>
    public static ulong KeyOf(string identity) => XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(identity));

    /// <summary>The file of a state's list.</summary>
    public static string PathFor(string directory, ulong game, ulong state) => Path.Combine(directory, $"{game:x16}-{state:x16}.vsjs");

    /// <summary>The list of <paramref name="state"/>, or the newest one of the game when the state has none (a state saved
    /// a moment ago is most often near the last one loaded); empty without any.</summary>
    public static List<StateBlock> Read(string directory, ulong game, ulong state, ulong configurationKey)
    {
        try
        {
            string own = PathFor(directory, game, state);
            string? path = File.Exists(own) ? own : FilesOf(directory, game).FirstOrDefault();
            return path == null ? [] : Deserialize(File.ReadAllBytes(path), configurationKey) ?? [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Writes a state's list (through a temporary file) and removes the oldest ones of the game.</summary>
    public static void Write(string directory, ulong game, ulong state, ulong configurationKey, IReadOnlyCollection<StateBlock> blocks)
    {
        Directory.CreateDirectory(directory);
        string path = PathFor(directory, game, state);
        string temporary = path + ".tmp";
        File.WriteAllBytes(temporary, Serialize(configurationKey, blocks));
        File.Move(temporary, path, overwrite: true);
        foreach (string old in FilesOf(directory, game).Skip(KeptPerGame))
        {
            File.Delete(old);
        }
    }

    /// <summary>The lists of a game, newest first.</summary>
    private static IEnumerable<string> FilesOf(string directory, ulong game) => !Directory.Exists(directory) ? [] :
        Directory.GetFiles(directory, string.Create(CultureInfo.InvariantCulture, $"{game:x16}-*.vsjs")).OrderByDescending(File.GetLastWriteTimeUtc);

    public static byte[] Serialize(ulong configurationKey, IReadOnlyCollection<StateBlock> blocks)
    {
        List<ulong> images = [.. blocks.Select(static block => block.ImageHash).Distinct().Take(byte.MaxValue + 1)];
        var indexOf = new Dictionary<ulong, byte>(images.Count);
        foreach (ulong image in images)
        {
            indexOf.Add(image, (byte)indexOf.Count);
        }

        List<StateBlock> written = [.. blocks.Where(block => indexOf.ContainsKey(block.ImageHash))];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        writer.Write(configurationKey);
        writer.Write(images.Count);
        foreach (ulong image in images)
        {
            writer.Write(image);
        }

        writer.Write(written.Count);
        foreach (StateBlock block in written)
        {
            writer.Write(indexOf[block.ImageHash]);
            writer.Write((byte)block.Entry.Segment);
            writer.Write(block.Entry.Thumb);
            writer.Write(block.Entry.Offset);
        }

        writer.Flush();
        writer.Write(XxHash64.HashToUInt64(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        writer.Flush();
        return stream.ToArray();
    }

    /// <summary>The blocks of a file's bytes, or null when they are not a whole file of this configuration.</summary>
    public static List<StateBlock>? Deserialize(byte[] data, ulong configurationKey)
    {
        int end = data.Length - HashSize;
        if (end < 0 || XxHash64.HashToUInt64(data.AsSpan(0, end)) != BitConverter.ToUInt64(data, end))
        {
            return null;
        }

        try
        {
            using var reader = new BinaryReader(new MemoryStream(data, 0, end));
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != FormatVersion || reader.ReadUInt64() != configurationKey)
            {
                return null;
            }

            ulong[] images = new ulong[reader.ReadInt32()];
            for (int i = 0; i < images.Length; i++)
            {
                images[i] = reader.ReadUInt64();
            }

            int count = reader.ReadInt32();
            var blocks = new List<StateBlock>(count);
            for (int i = 0; i < count; i++)
            {
                ulong image = images[reader.ReadByte()];
                int segment = reader.ReadByte();
                bool thumb = reader.ReadBoolean();
                blocks.Add(new StateBlock(image, new CodeCacheEntry(segment, reader.ReadUInt32(), thumb)));
            }

            return blocks;
        }
        catch (Exception e) when (e is EndOfStreamException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }
}
