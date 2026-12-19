using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Host.Mtp;

namespace VitaSharp.Tests;

/// <summary>The scripted console's memory card: files and folders by handle, as the PC's MTP operations see them.</summary>
internal sealed class ContentManagerStorage
{
    private readonly Dictionary<uint, Entry> _entries = [];
    private uint _lastHandle = 0x100;

    private sealed record Entry(uint Parent, string Name, byte[]? Content);

    /// <summary>The space left for new files.</summary>
    public long Free { get; set; } = long.MaxValue;

    /// <summary>Adds a file, or a folder (null content). Returns its handle.</summary>
    public uint Add(uint parent, string name, byte[]? content = null)
    {
        uint handle = ++_lastHandle;
        _entries[handle] = new Entry(parent, name, content);
        return handle;
    }

    public byte[] Content(uint handle) => _entries[handle].Content!;

    public void SetContent(uint handle, byte[] content) => _entries[handle] = _entries[handle] with { Content = content };

    /// <summary>An MTP property of an object.</summary>
    public byte[] Property(uint handle, uint property)
    {
        Entry entry = _entries[handle];
        return property switch
        {
            MtpInitiator.FormatProperty => BitConverter.GetBytes(entry.Content == null ? MtpObject.Folder : MtpObject.Undefined),
            MtpInitiator.SizeProperty => BitConverter.GetBytes((ulong)(entry.Content?.Length ?? 0)),
            MtpInitiator.NameProperty => [(byte)(entry.Name.Length + 1), .. Encoding.Unicode.GetBytes(entry.Name + '\0')],
            _ => throw new ArgumentOutOfRangeException(nameof(property)),
        };
    }

    /// <summary>The handles of a folder's entries: how many, then each one.</summary>
    public byte[] Handles(uint folder)
    {
        uint[] handles = [.. _entries.Where(entry => entry.Value.Parent == folder).Select(entry => entry.Key).Order()];
        byte[] data = new byte[4 + (handles.Length * 4)];
        BinaryPrimitives.WriteInt32LittleEndian(data, handles.Length);
        for (int i = 0; i < handles.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4 + (i * 4)), handles[i]);
        }

        return data;
    }

    /// <summary>Every object under a folder by its path: the content in hexadecimal, or "folder".</summary>
    public SortedDictionary<string, string> Tree(uint folder = 0)
    {
        var tree = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach ((uint handle, Entry entry) in _entries)
        {
            if (entry.Parent != folder)
            {
                continue;
            }

            tree[entry.Name] = entry.Content == null ? "folder" : Convert.ToHexString(entry.Content);
            foreach ((string path, string content) in Tree(handle))
            {
                tree[entry.Name + "/" + path] = content;
            }
        }

        return tree;
    }

    /// <summary>The same for a folder of the PC.</summary>
    public static SortedDictionary<string, string> Tree(string folder)
    {
        var tree = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string path in Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            string name = Path.GetRelativePath(folder, path).Replace('\\', '/');
            tree[name] = Directory.Exists(path) ? "folder" : Convert.ToHexString(File.ReadAllBytes(path));
        }

        return tree;
    }
}
