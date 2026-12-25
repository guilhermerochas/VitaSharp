using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace VitaSharp.Tests;

/// <summary>
/// Writes small resource files in the console's format (RCOF, and RCSF for the string table of one language) for the
/// tests of what reads them: no byte of a real firmware file. Wide strings are written as the firmware's are: the
/// offset in characters, the size in bytes with the closing zero.
/// </summary>
internal static class SyntheticRco
{
    public const uint Rcof = 0x464F4352;
    public const uint Rcsf = 0x46534352;

    internal sealed record Node(string Name, (string Name, object Value)[] Attributes, params Node[] Children);

    /// <summary>A wide string value.</summary>
    internal sealed record Wide(string Text);

    /// <summary>An id kept as its hash.</summary>
    internal sealed record IdHash(uint Hash);

    /// <summary>An id kept as text.</summary>
    internal sealed record IdText(string Text);

    /// <summary>A file of the file table.</summary>
    internal sealed record FileData(byte[] Data);

    /// <summary>A resource file with one string table: for each language, its texts by id hash, each language a zlib
    /// compressed RCSF document as in the firmware.</summary>
    public static byte[] StringTable(params (string Locale, (uint Id, string Text)[] Texts)[] languages) =>
        Build(new Node("resource", [], new Node("stringtable", [], [.. languages.Select(Locale)])), Rcof);

    private static Node Locale((string Locale, (uint Id, string Text)[] Texts) language)
    {
        Node[] strings = language.Texts.Select(t => new Node("string", [("src", new Wide(t.Text)), ("id", new IdHash(t.Id))])).ToArray();
        byte[] document = Build(new Node("stringset", [], strings), Rcsf);
        var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(document);
        }

        return new Node("locale", [("origsize", document.Length), ("src", new FileData(compressed.ToArray())), ("compress", "on"), ("id", new IdText(language.Locale))]);
    }

    public static byte[] Build(Node root, uint magic)
    {
        var tree = new List<byte>();
        var idStrings = new List<byte>();
        var idHashes = new List<byte>();
        var strings = new List<byte>();
        var wide = new List<byte>();
        var files = new List<byte>();

        void Word(List<byte> table, int value)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            table.AddRange(bytes);
        }

        int Text(List<byte> table, string text)
        {
            int at = table.Count;
            table.AddRange(Encoding.UTF8.GetBytes(text));
            table.Add(0);
            return at;
        }

        void Patch(int at, int value)
        {
            byte[] bytes = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
            for (int i = 0; i < 4; i++)
            {
                tree[at + i] = bytes[i];
            }
        }

        (int Type, int A, int B) Value(object value, int element)
        {
            switch (value)
            {
                case int number:
                    return (1, number, 0);
                case string text:
                    return (3, Text(strings, text), Encoding.UTF8.GetByteCount(text) + 1);
                case Wide text:
                    int character = wide.Count / 2;
                    byte[] characters = Encoding.Unicode.GetBytes(text.Text + "\0");
                    wide.AddRange(characters);
                    return (4, character, characters.Length);
                case FileData file:
                    int offset = files.Count;
                    files.AddRange(file.Data);
                    return (8, offset, file.Data.Length);
                case IdText id:
                    int name = idStrings.Count;
                    Word(idStrings, element);
                    Text(idStrings, id.Text);
                    while (idStrings.Count % 4 != 0)
                    {
                        idStrings.Add(0);
                    }

                    return (9, name, 0);
                case IdHash id:
                    int hash = idHashes.Count;
                    Word(idHashes, element);
                    Word(idHashes, unchecked((int)id.Hash));
                    return (11, hash, 0);
                default:
                    throw new ArgumentException($"no attribute type for {value}");
            }
        }

        int Write(Node node, int parent, int previous)
        {
            int at = tree.Count;
            foreach (int word in new[] { Text(strings, node.Name), node.Attributes.Length, parent, previous, -1, -1, -1 })
            {
                Word(tree, word);
            }

            foreach ((string name, object value) in node.Attributes)
            {
                (int type, int a, int b) = Value(value, at);
                Word(tree, Text(strings, name));
                Word(tree, type);
                Word(tree, a);
                Word(tree, b);
            }

            int last = -1;
            foreach (Node child in node.Children)
            {
                int written = Write(child, at, last);
                Patch(last < 0 ? at + 20 : last + 16, written); // the first child, or the next sibling
                last = written;
            }

            Patch(at + 24, last);
            return at;
        }

        Write(root, -1, -1);
        List<byte>[] tables = [tree, idStrings, idHashes, strings, wide, [], [], [], files];
        var output = new List<byte>();
        Word(output, unchecked((int)magic));
        Word(output, 0x110);
        int position = 0x50;
        foreach (List<byte> table in tables)
        {
            Word(output, position);
            Word(output, table.Count);
            position += (table.Count + 15) / 16 * 16;
        }

        foreach (List<byte> table in tables)
        {
            output.AddRange(table);
            while (output.Count % 16 != 0)
            {
                output.Add(0);
            }
        }

        return [.. output];
    }
}
