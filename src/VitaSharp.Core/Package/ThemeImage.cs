using System.Buffers.Binary;
using System.Xml;
using System.Xml.Linq;
using VitaSharp.Core.Localization;

namespace VitaSharp.Core.Package;

/// <summary>
/// An image a theme's theme.xml names, as its PNG header describes it. <paramref name="FillsScreen"/>: a home page's or the
/// start screen's background. FW 3.74 shell.self loads those into the surface pool of its applauncher_plugin, 0xC0000 bytes:
/// 960x512 in 256 colours fits, in RGB it does not, the load ends with 0x80AF2200 and the default background stays.
/// </summary>
public sealed record ThemeImage(string File, int Width, int Height, int BitDepth, int ColorType, bool FillsScreen)
{
    private const int IndexedColor = 3;
    private const int HeaderSize = 26;

    /// <summary>Elements of the firmware's theme format: a home page's background, and the start screen's.</summary>
    private const string HomeBackground = "m_imageFilePath", StartBackground = "m_filePath", StartScreen = "StartScreenProperty";

    private static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Colours from a palette (at most 256), what Sony's theme tools write.</summary>
    public bool IsIndexed => ColorType == IndexedColor;

    public override string ToString() => $"{File} {Width}x{Height} {Kind}";

    private string Kind => ColorType switch
    {
        0 => "grey",
        2 => "RGB",
        IndexedColor => $"{1 << BitDepth} colours",
        4 => "grey+alpha",
        6 => "RGBA",
        _ => $"colour type {ColorType}",
    };

    /// <summary>The PNG images the theme in <paramref name="directory"/> names, once each, in theme.xml's order. Files
    /// that are missing or are not PNG (the music) are not listed.</summary>
    public static IReadOnlyList<ThemeImage> Read(string directory)
    {
        var images = new List<ThemeImage>();
        try
        {
            using var reader = XmlReader.Create(Path.Combine(directory, CustomTheme.Description),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            foreach (XElement element in XDocument.Load(reader).Descendants())
            {
                string name = element.Value.Trim().Replace('\\', '/');
                if (!CustomTheme.NamesAFile(element) || name.Length == 0
                    || !CustomTheme.StaysInside(name) || images.Exists(image => image.File == name))
                {
                    continue;
                }

                string tag = element.Name.LocalName;
                bool fillsScreen = tag == HomeBackground || (tag == StartBackground && element.Parent?.Name.LocalName == StartScreen);
                if (ReadHeader(Path.Combine(directory, name), name, fillsScreen) is { } found)
                {
                    images.Add(found);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or XmlException)
        {
            // the rest of the capture says what is wrong with theme.xml
        }

        return images;
    }

    /// <summary>The text the F8 capture's theme line ends with: each image's size and colour kind.</summary>
    public static string Describe(string directory)
    {
        IReadOnlyList<ThemeImage> images = Read(directory);
        return images.Count == 0 ? "" : ", images " + string.Join(", ", images);
    }

    /// <summary>What to tell the user after the theme in <paramref name="directory"/> is installed: the backgrounds the Vita
    /// System will not show because they are not in 256 colours; null when there is none.</summary>
    public static string? InstallWarning(string directory)
    {
        string[] refused = [.. Read(directory).Where(image => image.FillsScreen && !image.IsIndexed).Select(image => image.File)];
        return refused.Length == 0 ? null : Loc.Format("ThemeImagesNeed256Colors", string.Join(", ", refused));
    }

    private static ThemeImage? ReadHeader(string path, string name, bool fillsScreen)
    {
        if (!System.IO.File.Exists(path))
        {
            return null;
        }

        Span<byte> header = stackalloc byte[HeaderSize];
        using FileStream file = System.IO.File.OpenRead(path);
        if (file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize || !header.StartsWith(Signature))
        {
            return null;
        }

        return new ThemeImage(name, BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]),
            header[24], header[25], fillsScreen);
    }
}
