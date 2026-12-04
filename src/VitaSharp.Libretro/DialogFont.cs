using System.Text;
using VitaSharp.Core.Hle.Font;
using VitaSharp.Core.Hle.Modules;

namespace VitaSharp.Libretro;

/// <summary>
/// The letters of the dialogs: the Vita's own fonts where they are installed, and the one in the core, which has the Latin,
/// Greek and Cyrillic letters and the symbols. Each file is read when a letter needs it.
/// </summary>
internal sealed class DialogFont : IDisposable
{
    private const string OwnFont = "Inter-Regular.ttf";

    private readonly Queue<Func<byte[]?>> _files = new();
    private readonly List<PvfFace> _faces = [];

    /// <param name="fsRoot">The folder with the Vita's partitions.</param>
    public DialogFont(string fsRoot)
    {
        string folder = Path.Combine(fsRoot, Pvf.SystemFontDir.Replace(':', '/'));
        // the regular face of each language, the Latin one first
        string[] system = [.. Pvf.SystemFonts.Where(font => font is { Family: 1, Style: 1 }).OrderByDescending(font => font.Language == 2)
            .Select(font => Path.Combine(folder, font.File))];
        _files.Enqueue(() => Read(system[0]));
        _files.Enqueue(ReadOwn);
        foreach (string file in system.Skip(1))
        {
            _files.Enqueue(() => Read(file));
        }
    }

    /// <summary>The letter at <paramref name="size"/> pixels per em; null when no font has it.</summary>
    public PvfGlyph? Glyph(Rune letter, float size)
    {
        for (int i = 0; i < _faces.Count || ReadNext(); i++)
        {
            int glyph = _faces[i].GlyphIndex(letter.Value);
            if (glyph != 0)
            {
                return _faces[i].Load(glyph, new PvfStyle(size, size, 0, 0, 0), false, true);
            }
        }

        return null;
    }

    public void Dispose()
    {
        _files.Clear();
        foreach (PvfFace face in _faces)
        {
            face.Dispose();
        }

        _faces.Clear();
    }

    /// <summary>One more font; false when there is none left.</summary>
    private bool ReadNext()
    {
        while (_files.TryDequeue(out Func<byte[]?>? read))
        {
            if (read() is { } file && PvfFace.Open(file, 0) is { } face)
            {
                _faces.Add(face);
                return true;
            }
        }

        return false;
    }

    private static byte[]? Read(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static byte[]? ReadOwn()
    {
        using Stream? file = typeof(DialogFont).Assembly.GetManifestResourceStream(OwnFont);
        if (file == null)
        {
            return null;
        }

        byte[] font = new byte[file.Length];
        file.ReadExactly(font);
        return font;
    }
}
