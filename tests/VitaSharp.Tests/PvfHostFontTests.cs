using System.Reflection;
using VitaSharp.Core.Hle.Font;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// ScePvf without the firmware font package: a system update alone has no sa0:data/font/pvf, every open failed and the
/// Vita system drew no text. The fonts of the device stand in for the missing files, and only for those. The "device"
/// here is a folder with synthetic fonts, so nothing depends on the fonts of the machine that runs the tests.
/// </summary>
[Collection("guest")]
public sealed class PvfHostFontTests : IDisposable
{
    private const uint AllocFn = 0x100;
    private const uint FreeFn = 0x200;
    private const int Jpn0 = 0;
    private const int Ltn0 = 4;
    private const int Kr0 = 12;
    private const int Cn0 = 16;
    private const ushort Cedilla = 0xE7;
    private const ushort Kana = 0x3042;
    private const ushort Hanzi = 0x4E2D;
    private const ushort Kanji = 0x65E5;
    private const ushort Hangul = 0xD55C;

    private static readonly byte[] s_latin = FontTestData.Ttf(['A', Cedilla]);
    private static readonly byte[] s_collection = FontTestData.Collection(FontTestData.Ttf(['A', Kana, Hanzi, Kanji]),
        FontTestData.Ttf(['A', Hangul]), FontTestData.Ttf(['A', Hanzi]));

    private static readonly HostFontCandidate[] s_candidates =
    [
        new(HostFontGroup.Latin, "absent.ttf"),
        new(HostFontGroup.Latin, "latin.ttf"),
        new(HostFontGroup.Latin, "latin-bold.ttf", Bold: true),
        new(HostFontGroup.Japanese, "cjk.ttc", 0),
        new(HostFontGroup.Korean, "cjk.ttc", 1),
        new(HostFontGroup.Chinese, "cjk.ttc", 2),
    ];

    private readonly GuestMemoryFixture _guest;
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "vitasharp-hostfont-" + Guid.NewGuid().ToString("N"));
    private readonly List<HostFontCatalog> _catalogs = [];

    public PvfHostFontTests(GuestMemoryFixture guest)
    {
        _guest = guest;
        Directory.CreateDirectory(_folder);
    }

    public void Dispose()
    {
        foreach (HostFontCatalog catalog in _catalogs)
        {
            catalog.Dispose(); // the files stay mapped until here
        }

        Directory.Delete(_folder, true);
    }

    private HostFontCatalog Device(params (string Name, byte[] Data)[] files)
    {
        foreach ((string name, byte[] data) in files)
        {
            File.WriteAllBytes(Path.Combine(_folder, name), data);
        }

        var catalog = new HostFontCatalog([_folder], s_candidates);
        _catalogs.Add(catalog);
        return catalog;
    }

    private uint Guest(uint function, uint[] arguments)
    {
        if (function == AllocFn)
        {
            return _guest.Memory.Alloc(Math.Max(arguments[1], 4u), "pvf-host-test", MemoryRegion.User, 16);
        }

        _guest.Memory.Free(arguments[1]);
        return 0;
    }

    /// <summary>A libpvf whose sa0 holds only <paramref name="systemFonts"/>.</summary>
    private Pvf Module(HostFontCatalog? device, params (string Name, byte[] Data)[] systemFonts) => new()
    {
        GuestCallOverride = Guest,
        SystemFontOverride = name => systemFonts.FirstOrDefault(font => font.Name == name).Data,
        HostFontsOverride = device,
    };

    private static object Invoke(Pvf module, string name, params object[] arguments) =>
        typeof(Pvf).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(module, arguments)!;

    private uint Buffer(uint size)
    {
        uint address = _guest.Memory.Alloc(size, "pvf-host-buffer", MemoryRegion.User, 16);
        GuestMemory.Fill(address, 0, size);
        return address;
    }

    private uint NewLib(Pvf module)
    {
        uint init = Buffer(0x20);
        GuestMemory.W32(init + 4, 8);
        GuestMemory.W32(init + 0x10, AllocFn);
        GuestMemory.W32(init + 0x14, 0x180);
        GuestMemory.W32(init + 0x18, FreeFn);
        uint lib = (uint)Invoke(module, "scePvfNewLib", init, new Ptr<int>(Buffer(16)));
        Assert.NotEqual(0u, lib);
        return lib;
    }

    private (uint Font, int Error) Open(Pvf module, uint lib, int index)
    {
        uint error = Buffer(16);
        uint font = (uint)Invoke(module, "scePvfOpen", lib, index, 0u, new Ptr<int>(error));
        return (font, GuestMemory.Read<int>(error));
    }

    private static bool Has(Pvf module, uint font, ushort letter) => (int)Invoke(module, "scePvfIsElement", font, letter) == 1;

    [Fact]
    public void WithoutTheSystemFontsTheDevicesFontsDrawTheText()
    {
        Pvf module = Module(Device(("latin.ttf", s_latin), ("cjk.ttc", s_collection)));
        uint lib = NewLib(module);
        foreach ((int index, ushort letter) in new[] { (Jpn0, Kana), (Ltn0, Cedilla), (Kr0, Hangul), (Cn0, Hanzi) })
        {
            (uint font, int error) = Open(module, lib, index);
            Assert.Equal(0, error);
            Assert.NotEqual(0u, font);
            Assert.True(Has(module, font, 'A'));
            Assert.True(Has(module, font, letter), $"font {index} has no U+{letter:X4}");
            uint rect = Buffer(4);
            Assert.Equal(0, (int)Invoke(module, "scePvfGetCharImageRect", font, (ushort)'A', rect));
            Assert.Equal((ushort)13, GuestMemory.Read<ushort>(rect + 2)); // 700/1000 of 18 pixels per em
        }

        foreach (string name in new[] { "scePvfOpenDefaultJapaneseFontOnSharedMemory", "scePvfOpenDefaultLatinFontOnSharedMemory" })
        {
            uint error = Buffer(16);
            Assert.NotEqual(0u, (uint)Invoke(module, name, lib, new Ptr<int>(error)));
            Assert.Equal(0, GuestMemory.Read<int>(error));
        }
    }

    [Fact]
    public void TheSystemFontIsUsedWhereItIsInstalled()
    {
        // the installed ltn0 has no cedilla and the device's font has: the installed one answers
        Pvf module = Module(Device(("latin.ttf", s_latin), ("cjk.ttc", s_collection)), ("ltn0.pvf", FontTestData.Ttf()));
        uint lib = NewLib(module);
        (uint installed, int error) = Open(module, lib, Ltn0);
        Assert.Equal(0, error);
        Assert.True(Has(module, installed, 'V'));
        Assert.False(Has(module, installed, Cedilla));

        // an installed file that is not a font keeps its own error
        Pvf broken = Module(Device(("latin.ttf", s_latin)), ("ltn0.pvf", new byte[64]));
        Assert.Equal((0u, Pvf.ERR_ILLEGALVERSION), Open(broken, NewLib(broken), Ltn0));
    }

    [Fact]
    public void WithoutAnyFontTheOpenFailsAsBefore()
    {
        Pvf module = Module(Device(("latin.ttf", new byte[64]))); // there, but not a font
        Assert.Equal((0u, Pvf.ERR_FILEOPEN), Open(module, NewLib(module), Ltn0));
        Pvf none = Module(null);
        Assert.Equal((0u, Pvf.ERR_FILEOPEN), Open(none, NewLib(none), Jpn0));
    }

    [Fact]
    public void ALatinFontStandsInWhereNoFontCoversTheLanguage()
    {
        // the Vita system draws through the Japanese font by default: Latin text is better than none
        Pvf module = Module(Device(("latin.ttf", s_latin), ("cjk.ttc", s_latin)));
        (uint font, int error) = Open(module, NewLib(module), Jpn0);
        Assert.Equal(0, error);
        Assert.True(Has(module, font, Cedilla));
        Assert.False(Has(module, font, Kana));
    }

    [Fact]
    public void TheLineIsTheConsoleFonts()
    {
        Pvf module = Module(Device(("latin.ttf", s_latin), ("cjk.ttc", s_collection)));
        uint lib = NewLib(module);
        Assert.Equal(0, (int)Invoke(module, "scePvfSetEM", lib, 1f / 64f));
        uint info = Buffer(0x130);
        // jpn0: 880 / -120 / gap 1000 of 1000 units, at 64 pixels per em in 26.6 (4096 per em), rounded away from zero
        Assert.Equal(0, (int)Invoke(module, "scePvfGetFontInfo", Open(module, lib, Jpn0).Font, info));
        Assert.Equal((8192, 3605, -492), (GuestMemory.Read<int>(info + 4), GuestMemory.Read<int>(info + 8), GuestMemory.Read<int>(info + 0xC)));
        Assert.Equal("jpn0.pvf", GuestMemory.ReadCString(info + 0x54 + 0x90));
        // ltn0: 800 / -200 / gap 200
        Assert.Equal(0, (int)Invoke(module, "scePvfGetFontInfo", Open(module, lib, Ltn0).Font, info));
        Assert.Equal((4916, 3277, -820), (GuestMemory.Read<int>(info + 4), GuestMemory.Read<int>(info + 8), GuestMemory.Read<int>(info + 0xC)));
    }

    [Fact]
    public void ACollectionIsMappedOnce()
    {
        HostFontCatalog device = Device(("cjk.ttc", s_collection));
        PvfFace japanese = device.Find(HostFontGroup.Japanese, false, false, false, out string file)!;
        PvfFace korean = device.Find(HostFontGroup.Korean, false, false, false, out _)!;
        PvfFace chinese = device.Find(HostFontGroup.Chinese, false, true, false, out _)!;
        Assert.Equal("cjk.ttc", file); // the name for the log, never the folder
        Assert.Equal(1, device.MappedFileCount);
        Assert.Equal((0, 1, 2), (japanese.SubIndex, korean.SubIndex, chinese.SubIndex));
        Assert.Same(japanese, device.Find(HostFontGroup.Japanese, false, false, false, out _));
    }

    [Fact]
    public void TheAskedStyleComesFirst()
    {
        HostFontCatalog device = Device(("latin.ttf", s_latin), ("latin-bold.ttf", s_latin));
        device.Find(HostFontGroup.Latin, false, false, false, out string regular);
        device.Find(HostFontGroup.Latin, false, true, false, out string bold);
        device.Find(HostFontGroup.Latin, true, false, true, out string serifItalic);
        Assert.Equal(("latin.ttf", "latin-bold.ttf", "latin.ttf"), (regular, bold, serifItalic));
    }

    [Fact]
    public void AThinVariableFontGetsTheStrokesOfTheRegularWeight()
    {
        // newer systems ship one variable file whose default instance, the only one read, may be the thinnest
        HostFontCatalog device = Device(("latin.ttf", FontTestData.Ttf(['A', Cedilla], defaultWeight: 100)));
        PvfFace regular = device.Find(HostFontGroup.Latin, false, false, false, out _)!;
        PvfFace bold = device.Find(HostFontGroup.Latin, false, true, false, out _)!;
        Assert.Equal((100, 900), regular.ReadWeightAxis());
        Assert.Equal(50f, regular.StrokeGrowth);
        Assert.Equal(100f, bold.StrokeGrowth);

        var style = new PvfStyle(1000, 1000, 0, 0, 0);
        PvfGlyph glyph = regular.Load(regular.GlyphIndex('A'), style, false, false);
        // the square 100..500 x 0..700 grows 25 on each side; the advance stays
        Assert.Equal((75 * 64, 725 * 64), (glyph.HoriBearingX, glyph.HoriBearingY));
        Assert.Equal((450 * 64, 750 * 64), (glyph.Width, glyph.Height));
        Assert.Equal(600 * 64, glyph.HoriAdvance);

        using PvfFace plain = PvfFace.Open(s_latin, 0)!;
        Assert.Null(plain.ReadWeightAxis());
        Assert.Equal(400 * 64, plain.Load(plain.GlyphIndex('A'), style, false, false).Width);
    }

    /// <summary>A save state keeps a system font by its index, not its file, so the font package can be installed (or
    /// removed) between the save and the load.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SaveStatesLoadWithAndWithoutTheFontPackage(bool packageWhenSaving)
    {
        Pvf Create(bool package) => package
            ? Module(null, ("ltn0.pvf", FontTestData.Ttf()))
            : Module(Device(("latin.ttf", s_latin)));
        Pvf saved = Create(packageWhenSaving);
        (uint font, int error) = Open(saved, NewLib(saved), Ltn0);
        Assert.Equal(0, error);
        Assert.Equal(0, (int)Invoke(saved, "scePvfSetCharSize", font, 20f, 20f));
        var writer = new SnapshotWriter();
        ((ISnapshotState)saved).SaveState(writer);

        Pvf loaded = Create(!packageWhenSaving);
        var reader = new SnapshotReader(writer.Data.ToArray());
        ((ISnapshotState)loaded).LoadState(reader);
        Assert.True(reader.AtEnd);
        Assert.Equal(packageWhenSaving, Has(loaded, font, Cedilla)); // the font of the machine that loads
        Assert.Equal(0, (int)Invoke(loaded, "scePvfClose", font));
    }

    /// <summary>The list of this system names files it has: Windows always ships its Latin font. Elsewhere a machine
    /// may have no font at all (a server), and then there is nothing to check.</summary>
    [Fact]
    public void ThisDevicesFontsAreReadable()
    {
        foreach (HostFontGroup group in Enum.GetValues<HostFontGroup>())
        {
            PvfFace? face = HostFontCatalog.ThisDevice.Find(group, false, false, false, out string file);
            if (face != null)
            {
                Assert.NotEqual(0, face.GlyphIndex('A'));
                Assert.Equal(Path.GetFileName(file), file);
            }
            else
            {
                Assert.False(OperatingSystem.IsWindows(), $"no {group} font on Windows");
            }
        }
    }
}
