using System.IO.MemoryMappedFiles;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Font;

/// <summary>The groups of the console's PVF fonts, with the language codes of libpvf's font list.</summary>
internal enum HostFontGroup
{
    Japanese = 1,
    Latin = 2,
    Korean = 3,
    Chinese = 4,
}

/// <summary>A host font file that may stand in for a PVF font: its path (relative to one of the catalog's folders, or
/// absolute), the face of a collection, and what the face looks like.</summary>
internal readonly record struct HostFontCandidate(HostFontGroup Group, string File, int FaceIndex = 0, bool Bold = false,
    bool Italic = false, bool Serif = false);

/// <summary>
/// The fonts of the device VitaSharp runs on, used in place of a missing sa0:data/font/pvf file: a system update alone
/// (PSVUPDAT.PUP) carries no sa0, and without a PVF font the Vita system draws no text. Each font of the console takes
/// the first candidate that exists, that <see cref="PvfFace"/> can read and that has the letters of its group, the ones
/// with the asked style first. The files are only read, in place: each one is mapped once, however many faces or
/// fonts use it, and nothing is copied to sa0.
/// </summary>
internal sealed unsafe class HostFontCatalog : IDisposable
{
    private const int RegularWeight = 400;
    private const int BoldWeight = 700;

    /// <summary>Stroke growth per step of the 'wght' axis, in 1/1000 em: about the difference between the regular and
    /// the bold of a sans serif (50/1000 em for 300 steps).</summary>
    private const float StrokePerWeight = 1f / 6f;

    private static readonly Lazy<HostFontCatalog> s_thisDevice = new(CreateForThisDevice);

    private readonly record struct FaceKey(string Path, int FaceIndex, HostFontGroup Group, int Weight);

    private sealed class MappedFile : IDisposable
    {
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;

        public MappedFile(string path)
        {
            long length = new FileInfo(path).Length;
            if (length is 0 or > int.MaxValue)
            {
                throw new IOException("not a font file");
            }

            Length = (int)length;
            _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            try
            {
                _view = _file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
            }
            catch
            {
                _file.Dispose();
                throw;
            }

            byte* start = null;
            _view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            Data = start + _view.PointerOffset;
        }

        public byte* Data { get; }
        public int Length { get; }

        public void Dispose()
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _view.Dispose();
            _file.Dispose();
        }
    }

    private readonly IReadOnlyList<string> _folders;
    private readonly IReadOnlyList<HostFontCandidate> _candidates;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, MappedFile?> _files = [];
    private readonly Dictionary<FaceKey, PvfFace?> _faces = [];
    private readonly Dictionary<(HostFontGroup Group, bool Serif, bool Bold, bool Italic), (PvfFace Face, string File)?> _chosen = [];

    public HostFontCatalog(IReadOnlyList<string> folders, IReadOnlyList<HostFontCandidate> candidates)
    {
        _folders = folders;
        _candidates = candidates;
    }

    /// <summary>The catalog of the system VitaSharp runs on; its files stay mapped while the process lives.</summary>
    public static HostFontCatalog ThisDevice => s_thisDevice.Value;

    /// <summary>Number of font files mapped so far (each once).</summary>
    internal int MappedFileCount
    {
        get
        {
            lock (_lock)
            {
                return _files.Values.Count(file => file != null);
            }
        }
    }

    /// <summary>The face that stands in for a font of the console, owned by the catalog, and the name of its file
    /// (without the folder); null when this device has none. When no font covers the group, a Latin one is better than
    /// no text at all: the Vita system draws through the Japanese font by default.</summary>
    public PvfFace? Find(HostFontGroup group, bool serif, bool bold, bool italic, out string fileName)
    {
        lock (_lock)
        {
            (HostFontGroup, bool, bool, bool) key = (group, serif, bold, italic);
            if (!_chosen.TryGetValue(key, out (PvfFace Face, string File)? chosen))
            {
                chosen = Choose(group, group, serif, bold, italic);
                if (chosen == null && group != HostFontGroup.Latin)
                {
                    chosen = Choose(HostFontGroup.Latin, group, serif, bold, italic);
                }

                _chosen[key] = chosen;
            }

            fileName = chosen?.File ?? "";
            return chosen?.Face;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (PvfFace? face in _faces.Values)
            {
                face?.Dispose();
            }

            foreach (MappedFile? file in _files.Values)
            {
                file?.Dispose();
            }

            _faces.Clear();
            _files.Clear();
            _chosen.Clear();
        }
    }

    private (PvfFace Face, string File)? Choose(HostFontGroup letters, HostFontGroup lineGroup, bool serif, bool bold, bool italic)
    {
        // a wrong style costs less than a wrong kind of letter; OrderBy keeps the list's order between equals
        IEnumerable<HostFontCandidate> ordered = _candidates.Where(candidate => candidate.Group == letters)
            .OrderBy(candidate => (candidate.Serif != serif ? 4 : 0) + (candidate.Bold != bold ? 2 : 0) + (candidate.Italic != italic ? 1 : 0));
        foreach (HostFontCandidate candidate in ordered)
        {
            foreach (string folder in _folders)
            {
                string path = Path.Combine(folder, candidate.File);
                int weight = bold && !candidate.Bold ? BoldWeight : RegularWeight;
                var key = new FaceKey(path, candidate.FaceIndex, lineGroup, weight);
                if (!_faces.TryGetValue(key, out PvfFace? face))
                {
                    face = OpenFace(path, candidate, letters, lineGroup, weight);
                    _faces[key] = face;
                }

                if (face != null)
                {
                    return (face, Path.GetFileName(path));
                }
            }
        }

        return null;
    }

    private PvfFace? OpenFace(string path, HostFontCandidate candidate, HostFontGroup letters, HostFontGroup lineGroup, int weight)
    {
        MappedFile? file = Map(path);
        if (file == null)
        {
            return null;
        }

        PvfFace? face = PvfFace.OpenShared(file.Data, file.Length, candidate.FaceIndex);
        if (face == null || Letters(letters).Any(letter => face.GlyphIndex(letter) == 0))
        {
            face?.Dispose();
            return null;
        }

        (int ascender, int descender, int lineGap) = ConsoleLine(lineGroup);
        face.SetLineMetrics(ascender / 1000f, descender / 1000f, lineGap / 1000f);
        // only the default instance of a variable font is read: the lighter it is, the more its strokes grow
        if (face.ReadWeightAxis() is { } axis)
        {
            int growth = Math.Max(0, Math.Min(weight, axis.Max) - axis.Default);
            face.StrokeGrowth = growth * StrokePerWeight * face.UnitsPerEm / 1000f;
        }

        return face;
    }

    private MappedFile? Map(string path)
    {
        if (_files.TryGetValue(path, out MappedFile? file))
        {
            return file;
        }

        try
        {
            file = File.Exists(path) ? new MappedFile(path) : null;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"host fonts: {Path.GetFileName(path)} cannot be read ({failure.GetType().Name})");
        }

        _files[path] = file;
        return file;
    }

    /// <summary>Letters a font needs to stand in for the group: 'A' always, the console's fonts all have the Latin ones.</summary>
    private static int[] Letters(HostFontGroup group) => group switch
    {
        HostFontGroup.Japanese => ['A', 0x3042, 0x65E5],
        HostFontGroup.Korean => ['A', 0xD55C],
        HostFontGroup.Chinese => ['A', 0x4E2D],
        _ => ['A', 0xE7],
    };

    /// <summary>Ascender, descender and line gap of the console's fonts of the group, in 1/1000 em (the 'hhea' of the
    /// firmware's jpn0, ltn0, kr0 and cn0). The Vita system sizes its lines and places the baseline with them, so the
    /// stand-in reports the same and the text sits where the layouts expect it.</summary>
    private static (int Ascender, int Descender, int LineGap) ConsoleLine(HostFontGroup group) => group switch
    {
        HostFontGroup.Japanese => (880, -120, 1000),
        HostFontGroup.Korean => (792, -195, 160),
        HostFontGroup.Chinese => (859, -141, 0),
        _ => (800, -200, 200),
    };

    private static HostFontCatalog CreateForThisDevice()
    {
        if (OperatingSystem.IsAndroid())
        {
            return new HostFontCatalog(["/system/fonts"], Android);
        }

        if (OperatingSystem.IsWindows())
        {
            return new HostFontCatalog([Environment.GetFolderPath(Environment.SpecialFolder.Fonts)], Windows);
        }

        if (OperatingSystem.IsMacOS())
        {
            return new HostFontCatalog(["/System/Library/Fonts", "/System/Library/Fonts/Supplemental", "/Library/Fonts"], MacOs);
        }

        return new HostFontCatalog(["/usr/share/fonts", "/usr/local/share/fonts"], Linux);
    }

    /// <summary>Faces of the Noto CJK collections: 0 Japanese, 1 Korean, 2 simplified Chinese.</summary>
    private static IEnumerable<HostFontCandidate> NotoCjk(string file, bool bold = false, bool serif = false) =>
    [
        new(HostFontGroup.Japanese, file, 0, bold, Serif: serif),
        new(HostFontGroup.Korean, file, 1, bold, Serif: serif),
        new(HostFontGroup.Chinese, file, 2, bold, Serif: serif),
    ];

    /// <summary>The fonts of Android's own font list (AOSP fonts.xml). Roboto-Regular and, on newer versions,
    /// NotoSansCJK-Regular are variable fonts.</summary>
    internal static readonly HostFontCandidate[] Android =
    [
        new(HostFontGroup.Latin, "Roboto-Regular.ttf"),
        new(HostFontGroup.Latin, "Roboto-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "Roboto-Italic.ttf", Italic: true),
        new(HostFontGroup.Latin, "Roboto-BoldItalic.ttf", Bold: true, Italic: true),
        new(HostFontGroup.Latin, "RobotoStatic-Regular.ttf"),
        new(HostFontGroup.Latin, "NotoSerif-Regular.ttf", Serif: true),
        new(HostFontGroup.Latin, "NotoSerif-Bold.ttf", Bold: true, Serif: true),
        new(HostFontGroup.Latin, "NotoSerif-Italic.ttf", Italic: true, Serif: true),
        new(HostFontGroup.Latin, "NotoSerif-BoldItalic.ttf", Bold: true, Italic: true, Serif: true),
        new(HostFontGroup.Latin, "DroidSans.ttf"),
        .. NotoCjk("NotoSansCJK-Regular.ttc"),
        .. NotoCjk("NotoSansCJK-Bold.ttc", bold: true),
        .. NotoCjk("NotoSerifCJK-Regular.ttc", serif: true),
    ];

    internal static readonly HostFontCandidate[] Windows =
    [
        new(HostFontGroup.Latin, "segoeui.ttf"),
        new(HostFontGroup.Latin, "segoeuib.ttf", Bold: true),
        new(HostFontGroup.Latin, "segoeuii.ttf", Italic: true),
        new(HostFontGroup.Latin, "segoeuiz.ttf", Bold: true, Italic: true),
        new(HostFontGroup.Latin, "arial.ttf"),
        new(HostFontGroup.Latin, "times.ttf", Serif: true),
        new(HostFontGroup.Latin, "timesbd.ttf", Bold: true, Serif: true),
        new(HostFontGroup.Latin, "timesi.ttf", Italic: true, Serif: true),
        new(HostFontGroup.Latin, "timesbi.ttf", Bold: true, Italic: true, Serif: true),
        new(HostFontGroup.Japanese, "YuGothR.ttc"),
        new(HostFontGroup.Japanese, "YuGothM.ttc"),
        new(HostFontGroup.Japanese, "YuGothB.ttc", Bold: true),
        new(HostFontGroup.Japanese, "meiryo.ttc"),
        new(HostFontGroup.Japanese, "msgothic.ttc"),
        new(HostFontGroup.Korean, "malgun.ttf"),
        new(HostFontGroup.Korean, "malgunbd.ttf", Bold: true),
        new(HostFontGroup.Korean, "gulim.ttc"),
        new(HostFontGroup.Chinese, "msyh.ttc"),
        new(HostFontGroup.Chinese, "msyhbd.ttc", Bold: true),
        new(HostFontGroup.Chinese, "simsun.ttc", Serif: true),
    ];

    internal static readonly HostFontCandidate[] MacOs =
    [
        new(HostFontGroup.Latin, "Arial.ttf"),
        new(HostFontGroup.Latin, "Arial Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "Arial Italic.ttf", Italic: true),
        new(HostFontGroup.Latin, "Arial Bold Italic.ttf", Bold: true, Italic: true),
        new(HostFontGroup.Latin, "Helvetica.ttc"),
        new(HostFontGroup.Latin, "Times New Roman.ttf", Serif: true),
        new(HostFontGroup.Japanese, "\u30D2\u30E9\u30AE\u30CE\u89D2\u30B4\u30B7\u30C3\u30AF W3.ttc"),
        new(HostFontGroup.Japanese, "\u30D2\u30E9\u30AE\u30CE\u89D2\u30B4\u30B7\u30C3\u30AF W6.ttc", Bold: true),
        new(HostFontGroup.Japanese, "Arial Unicode.ttf"),
        new(HostFontGroup.Korean, "AppleSDGothicNeo.ttc"),
        new(HostFontGroup.Korean, "Arial Unicode.ttf"),
        new(HostFontGroup.Chinese, "PingFang.ttc"),
        new(HostFontGroup.Chinese, "Hiragino Sans GB.ttc"),
        new(HostFontGroup.Chinese, "Arial Unicode.ttf"),
    ];

    /// <summary>Where Debian/Ubuntu, Fedora, Arch and openSUSE put the usual fonts.</summary>
    internal static readonly HostFontCandidate[] Linux =
    [
        new(HostFontGroup.Latin, "truetype/noto/NotoSans-Regular.ttf"),
        new(HostFontGroup.Latin, "truetype/noto/NotoSans-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "noto/NotoSans-Regular.ttf"),
        new(HostFontGroup.Latin, "noto/NotoSans-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "google-noto/NotoSans-Regular.ttf"),
        new(HostFontGroup.Latin, "google-noto-vf/NotoSans[wght].ttf"),
        new(HostFontGroup.Latin, "truetype/liberation/LiberationSans-Regular.ttf"),
        new(HostFontGroup.Latin, "truetype/liberation/LiberationSans-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "liberation/LiberationSans-Regular.ttf"),
        new(HostFontGroup.Latin, "liberation/LiberationSans-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "liberation-sans/LiberationSans-Regular.ttf"),
        new(HostFontGroup.Latin, "liberation-sans-fonts/LiberationSans-Regular.ttf"),
        new(HostFontGroup.Latin, "truetype/dejavu/DejaVuSans.ttf"),
        new(HostFontGroup.Latin, "truetype/dejavu/DejaVuSans-Bold.ttf", Bold: true),
        new(HostFontGroup.Latin, "truetype/DejaVuSans.ttf"),
        new(HostFontGroup.Latin, "dejavu-sans-fonts/DejaVuSans.ttf"),
        new(HostFontGroup.Latin, "TTF/DejaVuSans.ttf"),
        new(HostFontGroup.Latin, "TTF/DejaVuSans-Bold.ttf", Bold: true),
        .. NotoCjk("opentype/noto/NotoSansCJK-Regular.ttc"),
        .. NotoCjk("opentype/noto/NotoSansCJK-Bold.ttc", bold: true),
        .. NotoCjk("noto-cjk/NotoSansCJK-Regular.ttc"),
        .. NotoCjk("noto-cjk/NotoSansCJK-Bold.ttc", bold: true),
        .. NotoCjk("google-noto-cjk/NotoSansCJK-Regular.ttc"),
        .. NotoCjk("google-noto-sans-cjk-fonts/NotoSansCJK-Regular.ttc"),
        .. NotoCjk("truetype/NotoSansCJK-Regular.ttc"),
        new(HostFontGroup.Japanese, "truetype/fonts-japanese-gothic.ttf"),
        new(HostFontGroup.Korean, "truetype/nanum/NanumGothic.ttf"),
        new(HostFontGroup.Chinese, "truetype/wqy/wqy-microhei.ttc"),
        new(HostFontGroup.Chinese, "truetype/wqy/wqy-zenhei.ttc"),
    ];
}
