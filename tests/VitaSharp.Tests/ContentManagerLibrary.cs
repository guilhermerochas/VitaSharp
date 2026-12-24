using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// The folder of the scripted PC and the number the console knows each of its objects by: the Content Manager's fixed
/// numbers for the kinds of content, and one given to each file or folder the first time it is seen. The folders' names
/// are the ones QCMA 0.4.1 uses.
/// </summary>
internal sealed class ContentManagerLibrary(string root)
{
    public const uint Music = 1, Photos = 2, Videos = 3, Packages = 5, SystemBackups = 6, Applications = 0xA, PspApplications = 0xD, PspSaves = 0xE,
        PsOneApplications = 0x10, PsmApplications = 0x12;

    /// <summary>The kind QCMA gives each folder and file in the list the console reads: a regular one.</summary>
    private const int Regular = 1;

    private const uint FirstObject = 0x100;

    private static readonly Dictionary<uint, string> s_kinds = new()
    {
        [Music] = "MUSIC",
        [Photos] = "PHOTO",
        [Videos] = "VIDEO",
        [Packages] = "PACKAGE",
        [SystemBackups] = "SYSTEM",
        [Applications] = "APP",
        [PspApplications] = "PGAME",
        [PspSaves] = "PSAVEDATA",
        [PsOneApplications] = "PSGAME",
        [PsmApplications] = "PSM",
    };

    private readonly Dictionary<uint, string> _paths = [];

    /// <summary>The path of an object, or null when the number is not one of the PC's.</summary>
    public string? PathOf(uint number)
    {
        if (s_kinds.TryGetValue(number, out string? folder))
        {
            return Path.Combine(root, folder);
        }

        return _paths.GetValueOrDefault(number);
    }

    /// <summary>The object a path names from a folder on, as QCMA finds it: the Content Manager asks for the name of a copied
    /// application with "PCSE00001/sce_sys/param.sfo" under the applications. Null when there is none, or when the path leaves
    /// the folder.</summary>
    public string? Find(uint folder, string name)
    {
        string? path = PathOf(folder);
        string[] parts = name.Split('/');
        if (path == null || parts.Any(part => part is "" or "." or ".." || part.AsSpan().ContainsAny('\\', ':')))
        {
            return null;
        }

        path = Path.Combine([path, .. parts]);
        return Path.Exists(path) ? path : null;
    }

    public uint NumberOf(string path)
    {
        foreach ((uint known, string folder) in s_kinds)
        {
            if (Path.Combine(root, folder) == path)
            {
                return known;
            }
        }

        foreach ((uint known, string other) in _paths)
        {
            if (other == path)
            {
                return known;
            }
        }

        uint number = FirstObject + (uint)_paths.Count;
        _paths[number] = path;
        return number;
    }

    /// <summary>An object has another name from now on: it and what is in it keep their numbers.</summary>
    public void Renamed(string from, string to)
    {
        string inside = from + Path.DirectorySeparatorChar;
        foreach ((uint number, string path) in _paths.ToArray())
        {
            if (path == from)
            {
                _paths[number] = to;
            }
            else if (path.StartsWith(inside, StringComparison.Ordinal))
            {
                _paths[number] = Path.Combine(to, path[inside.Length..]);
            }
        }
    }

    /// <summary>What a folder has, in the order of the names.</summary>
    public static string[] Children(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        string[] entries = Directory.GetFileSystemEntries(folder);
        Array.Sort(entries, StringComparer.Ordinal);
        return entries;
    }

    /// <summary>Removes an object and everything in it.</summary>
    public static void Delete(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
        else
        {
            File.Delete(path);
        }
    }

    public static long SizeOf(string path) =>
        Directory.Exists(path) ? Directory.GetFiles(path, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length) : new FileInfo(path).Length;

    /// <summary>The list of objects as the console reads it: the length of the XML with its final zero, then both.</summary>
    public byte[] Describe(IEnumerable<string> paths)
    {
        var list = new XElement("objectMetadata");
        int index = 0;
        foreach (string path in paths)
        {
            bool folder = Directory.Exists(path);
            string name = Path.GetFileName(path);
            if (folder && SaveData(path, index) is { } save)
            {
                list.Add(save);
                index++;
                continue;
            }

            list.Add(new XElement(folder ? "folder" : "file",
                new XAttribute(folder ? "type" : "statusType", Regular),
                new XAttribute("name", name),
                new XAttribute("title", name),
                new XAttribute("index", index),
                new XAttribute("ohfiParent", NumberOf(Path.GetDirectoryName(path)!)),
                new XAttribute("ohfi", NumberOf(path)),
                new XAttribute("size", SizeOf(path)),
                new XAttribute("dateTimeCreated", File.GetLastWriteTimeUtc(path).ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture))));
            index++;
        }

        byte[] text = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + list.ToString(SaveOptions.DisableFormatting) + "\0");
        byte[] data = new byte[4 + text.Length];
        BinaryPrimitives.WriteInt32LittleEndian(data, text.Length);
        text.CopyTo(data, 4);
        return data;
    }

    /// <summary>A folder of the PSP saves as VitaMTP describes a save: its folder name, the TITLE, SAVEDATA_TITLE and
    /// SAVEDATA_DETAIL of its PARAM.SFO, the time it changed and a regular status. Null for any other folder, or one
    /// without a PARAM.SFO.</summary>
    private XElement? SaveData(string path, int index)
    {
        string sfoPath = Path.Combine(path, "PARAM.SFO");
        if (Path.GetDirectoryName(path) != Path.Combine(root, s_kinds[PspSaves]) || !File.Exists(sfoPath))
        {
            return null;
        }

        Sfo sfo = Sfo.Load(sfoPath);
        string updated = Time(Directory.GetLastWriteTimeUtc(path));
        return new XElement("saveData",
            new XAttribute("detail", sfo.GetString("SAVEDATA_DETAIL")),
            new XAttribute("dirName", Path.GetFileName(path)),
            new XAttribute("savedataTitle", sfo.GetString("SAVEDATA_TITLE")),
            new XAttribute("dateTimeUpdated", updated),
            new XAttribute("statusType", Regular),
            new XAttribute("title", sfo.Title),
            new XAttribute("index", index),
            new XAttribute("ohfiParent", PspSaves),
            new XAttribute("ohfi", NumberOf(path)),
            new XAttribute("size", SizeOf(path)),
            new XAttribute("dateTimeCreated", updated));
    }

    private static string Time(DateTime utc) => utc.ToString("yyyy-MM-ddTHH:mm:ss+00:00", CultureInfo.InvariantCulture);
}
