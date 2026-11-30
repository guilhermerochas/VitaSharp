using VitaSharp.Core.Capture;
using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The user and data files read by Core (registry store, KIRK keys, title patches, zRIF text, F8 capture input) are
/// parsed without exceptions as control flow: a bad line is skipped or a false answer, never a thrown
/// FormatException, and never an OverflowException/IndexOutOfRangeException that escapes and stops the load.
/// </summary>
public sealed class ExceptionFreeParsingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vs-exfree-" + Guid.NewGuid().ToString("N"));

    [ThreadStatic]
    private static int s_throwsOnThisThread;

    public ExceptionFreeParsingTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>First-chance throws on this thread while <paramref name="action"/> runs (other tests' threads are not
    /// counted).</summary>
    private static int ThrowsDuring(Action action)
    {
        static void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
        {
            s_throwsOnThisThread++;
        }

        s_throwsOnThisThread = 0;
        AppDomain.CurrentDomain.FirstChanceException += OnThrow;
        try
        {
            action();
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnThrow;
        }

        return s_throwsOnThisThread;
    }

    public static TheoryData<string> HexNumbers => new()
    {
        "0", "+1F", "+0x1F", "++1", "+", "1F", "1f", "0x1F", "0X1f", "FFFFFFFF", "0xFFFFFFFF", "00000000FF", "100000000", "123456789", "",
        "0x", "x1", "1G", " 1F", "1F ", "-1", "+1", "1 F", "8100_0000",
    };

    [Theory]
    [MemberData(nameof(HexNumbers))]
    public void HexNumbersParseLikeConvertWithoutItsExceptions(string text)
    {
        uint expected = 0;
        bool convertOk;
        try
        {
            expected = Convert.ToUInt32(text, 16);
            convertOk = true;
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException)
        {
            convertOk = false;
        }

        bool ok = false;
        uint value = 0;
        Assert.Equal(0, ThrowsDuring(() => ok = HexText.TryParseUInt32(text, out value)));
        Assert.Equal(convertOk, ok);
        Assert.Equal(expected, value);
    }

    public static TheoryData<string> HexRuns => new() { "", "00", "0aFf", "abc", "zz", "0g", "00 11", "0x00" };

    [Theory]
    [MemberData(nameof(HexRuns))]
    public void HexRunsDecodeLikeConvertWithoutItsExceptions(string text)
    {
        byte[]? expected;
        try
        {
            expected = Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            expected = null;
        }

        bool ok = false;
        byte[] bytes = [];
        Assert.Equal(0, ThrowsDuring(() => ok = HexText.TryDecode(text, out bytes)));
        Assert.Equal(expected != null, ok);
        Assert.Equal(expected ?? [], bytes);
    }

    [Fact]
    public void ARegistryFileWithDamagedLinesKeepsTheGoodOnesAndThrowsNothing()
    {
        var registry = Registry.For(_root);
        registry.Define("/CONFIG/TEST/number", Registry.KeyType.Int, 4);
        registry.Define("/CONFIG/TEST/other", Registry.KeyType.Int, 4);
        registry.Define("/CONFIG/TEST/blob", Registry.KeyType.Bin, 2);
        registry.Define("/CONFIG/TEST/blob2", Registry.KeyType.Bin, 2);
        string file = Path.Combine(_root, "values.txt");
        File.WriteAllLines(file,
        [
            "/CONFIG/TEST/number\t0\t99999999999", // overflows an int: an OverflowException before
            "/CONFIG/TEST/blob\t2\tABC", // odd length
            "/CONFIG/TEST/blob2\t2\tZZZZ", // not hex
            "/CONFIG/TEST/other\t0\t7",
            "/CONFIG/TEST/unknown\t0\t1",
            "/CONFIG/TEST/blob\t2\t0A0B",
        ]);

        Dictionary<string, byte[]> values = [];
        Assert.Equal(0, ThrowsDuring(() => values = registry.ReadValues(file)));
        Assert.Equal(2, values.Count);
        Assert.Equal(BitConverter.GetBytes(7), values["/CONFIG/TEST/other"]);
        Assert.Equal([0x0A, 0x0B], values["/CONFIG/TEST/blob"]);
    }

    [Fact]
    public void KirkKeysSkipANonHexLineWithoutAThrow()
    {
        string good = new('1', 32);
        string text = $"kirk1={good}\nbad=ZZ{new string('0', 30)}\n# comment\nshort=00\n";
        KirkKeys keys = KirkKeys.Empty;
        Assert.Equal(0, ThrowsDuring(() => keys = KirkKeys.FromText(text)));
        Assert.Equal(Convert.FromHexString(good), keys.Kirk1);
    }

    [Fact]
    public void TitlePatchesWithBadNumbersAreWarnedNotThrown()
    {
        // an address or value past 32 bits made Convert.ToUInt32 throw OverflowException, which nothing caught: the
        // whole program load failed on one hand-written line
        File.WriteAllLines(Path.Combine(_root, "PCSX00001.txt"), ["81000000:123456789", "zz:1", ":", "81000000:"]);
        Assert.Equal(0, ThrowsDuring(() => TitlePatches.Apply("PCSX00001", _root)));
    }

    [Fact]
    public void TextThatIsNotAZrifIsAnsweredWithoutAThrow()
    {
        Assert.Equal(0, ThrowsDuring(() =>
        {
            Assert.False(Zrif.LooksLikeZrif("not a zrif, a sentence!"));
            Assert.False(Zrif.LooksLikeZrif("ux0:license/app/X/y.rif"));
            Assert.False(Zrif.LooksLikeZrif("AAAAAAAAAAAAAAAAA"));
        }));
        Assert.Throws<InvalidDataException>(() => Zrif.Decode("#### not base64 ####"));
    }

    [Fact]
    public void ZrifBase64KeepsIgnoringWhitespaceAndMissingPadding()
    {
        const string Sample = "KO5ifR1dg/Fh7nENQDbVAGy/ASowxOc/AUEhYRFRMXEJSSlpGVk5+dEYH9wAAJu/CQk=";
        Assert.True(Zrif.LooksLikeZrif(Sample.TrimEnd('=')));
        Assert.Equal(Zrif.Decode(Sample), Zrif.Decode(Sample[..20] + "  \n " + Sample[20..]));
    }

    [Fact]
    public void ADamagedFirmwareLibrariesCacheIsRebuiltNotThrown()
    {
        // an NID past 32 bits in the regenerable cache threw OverflowException out of the boot (the catch took only
        // FormatException/ArgumentException)
        File.WriteAllLines(Path.Combine(_root, FirmwareLibraries.CacheFileName),
        [
            "vs0:sys/external/a.suprx\t1\t2\tSceA\tSceALib:123456789",
            "vs0:sys/external/b.suprx\t1\t2\tSceB\tSceBLib",
        ]);
        try
        {
            Assert.Equal(0, ThrowsDuring(() => FirmwareLibraries.For(_root)));
        }
        finally
        {
            FirmwareLibraries.Forget(_root);
        }
    }

    private static Silk.NET.Vulkan.PhysicalDeviceMemoryProperties Memory(params Silk.NET.Vulkan.MemoryPropertyFlags[] types)
    {
        var properties = new Silk.NET.Vulkan.PhysicalDeviceMemoryProperties { MemoryTypeCount = (uint)types.Length };
        for (int i = 0; i < types.Length; i++)
        {
            properties.MemoryTypes[i] = new Silk.NET.Vulkan.MemoryType(types[i], 0);
        }

        return properties;
    }

    [Fact]
    public void AHostBufferOnADeviceWithoutCachedCoherentMemoryPicksCoherentWithoutAThrow()
    {
        const Silk.NET.Vulkan.MemoryPropertyFlags Local = Silk.NET.Vulkan.MemoryPropertyFlags.DeviceLocalBit;
        const Silk.NET.Vulkan.MemoryPropertyFlags Visible = Silk.NET.Vulkan.MemoryPropertyFlags.HostVisibleBit;
        const Silk.NET.Vulkan.MemoryPropertyFlags Coherent = Silk.NET.Vulkan.MemoryPropertyFlags.HostCoherentBit;
        const Silk.NET.Vulkan.MemoryPropertyFlags Cached = Silk.NET.Vulkan.MemoryPropertyFlags.HostCachedBit;

        // cached non-coherent and plain coherent (common on mobile): the coherent one, chosen without an exception
        Silk.NET.Vulkan.PhysicalDeviceMemoryProperties mobile = Memory(Local, Visible | Cached, Visible | Coherent);
        uint type = 99;
        Assert.Equal(0, ThrowsDuring(() => type = VitaSharp.Renderer.Vulkan.VkCore.HostBufferMemoryType(mobile, 0b111)));
        Assert.Equal(2u, type);

        // cached coherent present: preferred
        Silk.NET.Vulkan.PhysicalDeviceMemoryProperties desktop = Memory(Local, Visible | Coherent, Visible | Coherent | Cached);
        Assert.Equal(2u, VitaSharp.Renderer.Vulkan.VkCore.HostBufferMemoryType(desktop, 0b111));

        // the buffer's allowed types restrict the choice
        Assert.Equal(1u, VitaSharp.Renderer.Vulkan.VkCore.HostBufferMemoryType(desktop, 0b011));

        // no host-visible coherent type at all: the same error as before
        Assert.Throws<InvalidOperationException>(() => VitaSharp.Renderer.Vulkan.VkCore.HostBufferMemoryType(Memory(Local, Visible | Cached), 0b11));
    }

    [Fact]
    public void ADamagedInputProfileFileFallsBackToTheDefaultsAndSaysWhy()
    {
        string path = Path.Combine(_root, "input.json");
        File.WriteAllText(path, "{ not json");
        var store = VitaSharp.Core.Input.InputProfileStore.Load(path);
        Assert.NotNull(store.Config);
        Assert.False(string.IsNullOrEmpty(store.LoadError));

        Assert.Null(VitaSharp.Core.Input.InputProfileStore.Load(Path.Combine(_root, "missing.json")).LoadError);
    }

    [Fact]
    public void DamagedCaptureInputLinesAreSkippedAndCountedNotFatal()
    {
        InputEvent[] events =
        [
            new("pad", 0, 10, 0, "0 0 128 128 128 128"),
            new("pad", 0, 20, 0, "0 0 300 128 128 128"), // a stick past a byte: OverflowException before, uncaught
            new("touch", 0, 30, 0, "front 1:2"), // a touch without its y: IndexOutOfRangeException before, uncaught
            new("pad", 0, 40, 0, "0 zz 128 128 128 128"), // not hex: FormatException, silently dropped before
            new("touch", 0, 50, 0, "front 1:100:200"),
        ];

        var playback = new InputPlayback(events);
        Assert.Equal(2, playback.Events);
        Assert.Equal(3, playback.Skipped);
        Assert.Equal(50, playback.LastUs);
    }
}
