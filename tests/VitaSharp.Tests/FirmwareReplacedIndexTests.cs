using VitaSharp.Core.Firmware;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// A firmware installed while the process goes on (a RetroArch session that ran a game before, the launcher) is the one
/// the next game finds: what was read of the previous firmware, or of none, is forgotten with the swap of its
/// partitions (<see cref="FirmwareInstaller"/>), also when the swap fails halfway. Synthetic modules.
/// </summary>
public sealed class FirmwareReplacedIndexTests : IDisposable
{
    private const string Shared = "vs0/sys/external/shared.suprx";
    private const string SharedVita = "vs0:sys/external/shared.suprx";
    private const uint OldNid = 0x61000001;
    private const uint NewNid = 0x61000002;
    private const uint Function = 0x61000003;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-fwreplaced-" + Guid.NewGuid().ToString("N"));

    public FirmwareReplacedIndexTests()
    {
        Directory.CreateDirectory(FsRoot);
    }

    public void Dispose()
    {
        FirmwareLibraries.Forget(FsRoot);
        FirmwareUserImage.Forget(FsRoot);
        FirmwareInstaller.DeleteTree(_root);
    }

    private string FsRoot => Path.Combine(_root, "fs");

    /// <summary>A firmware in a folder of its own with one module, whose file has the same name in every firmware.</summary>
    private string Firmware(string name, string library, uint libraryNid)
    {
        string source = Path.Combine(_root, name);
        var builder = new SceModuleBuilder(name);
        int function = builder.ReturnConstant(0);
        builder.Export(library, libraryNid, 0x0001, (Function, function));
        string path = Path.Combine(source, Shared.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, builder.Build());
        // the index file tells the modules of two firmwares apart by size and date
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(libraryNid & 0xFF));
        return source;
    }

    private string? ModuleOf(string library) => FirmwareLibraries.For(FsRoot).Provider(library)?.VitaPath;

    [Fact]
    public void AFirmwareInstalledAfterAGameRanWithoutOneIsFound()
    {
        Assert.Empty(FirmwareLibraries.For(FsRoot).Modules); // the game that ran without a firmware

        FirmwareInstaller.ImportFrom(Firmware("new", "SceTestNew", NewNid), FsRoot, "test");

        Assert.Equal(SharedVita, ModuleOf("SceTestNew"));
    }

    [Fact]
    public void AFirmwareInstalledOverAnotherReplacesItsIndexAndTables()
    {
        FirmwareInstaller.ImportFrom(Firmware("old", "SceTestOld", OldNid), FsRoot, "test");
        Assert.Equal(SharedVita, ModuleOf("SceTestOld"));
        Assert.NotNull(FirmwareUserImage.For(FsRoot).Exporting("SceTestOld", OldNid));

        FirmwareInstaller.ImportFrom(Firmware("new", "SceTestNew", NewNid), FsRoot, "test");

        Assert.Null(ModuleOf("SceTestOld"));
        Assert.Equal(SharedVita, ModuleOf("SceTestNew"));
        Assert.Null(FirmwareUserImage.For(FsRoot).Exporting("SceTestOld", OldNid));
        Assert.NotNull(FirmwareUserImage.For(FsRoot).Exporting("SceTestNew", NewNid));
    }

    /// <summary>Whoever asks while the installation runs keeps nothing of the previous firmware after it, and at the
    /// last report of progress the new one is already there.</summary>
    [Fact]
    public void AskingDuringTheInstallationKeepsNothingOld()
    {
        FirmwareInstaller.ImportFrom(Firmware("old", "SceTestOld", OldNid), FsRoot, "test");
        var asked = new List<bool>();
        var progress = new Asking(() => asked.Add(ModuleOf("SceTestNew") != null));

        FirmwareInstaller.ImportFrom(Firmware("new", "SceTestNew", NewNid), FsRoot, "test", progress);

        Assert.Equal([false, true], asked); // before the swap, at the end
        Assert.Equal(SharedVita, ModuleOf("SceTestNew"));
    }

    private sealed class Asking(Action ask) : IProgress<FirmwareProgress>
    {
        public void Report(FirmwareProgress value) => ask();
    }

    /// <summary>The swap fails after vs0 (a file is where the folder of the next partition goes): vs0 is the new one.</summary>
    [Fact]
    public void ASwapThatFailsHalfwayLeavesNoOldIndex()
    {
        FirmwareInstaller.ImportFrom(Firmware("old", "SceTestOld", OldNid), FsRoot, "test");
        Assert.Equal(SharedVita, ModuleOf("SceTestOld"));
        string source = Firmware("new", "SceTestNew", NewNid);
        Directory.CreateDirectory(Path.Combine(source, "pd0", "data"));
        File.WriteAllText(Path.Combine(source, "pd0", "data", "x.bin"), "x");
        File.WriteAllText(Path.Combine(FsRoot, "pd0"), "a file where the folder goes");

        Assert.ThrowsAny<IOException>(() => FirmwareInstaller.ImportFrom(source, FsRoot, "test"));

        Assert.Equal(File.ReadAllBytes(Path.Combine(source, Shared)), File.ReadAllBytes(Path.Combine(FsRoot, Shared)));
        Assert.Equal(SharedVita, ModuleOf("SceTestNew"));
    }

    /// <summary>An installation that does not reach the swap changes nothing: the index is the same one.</summary>
    [Fact]
    public void ACancelledInstallationKeepsTheIndex()
    {
        FirmwareInstaller.ImportFrom(Firmware("old", "SceTestOld", OldNid), FsRoot, "test");
        var index = FirmwareLibraries.For(FsRoot);
        string source = Firmware("new", "SceTestNew", NewNid);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => FirmwareInstaller.ImportFrom(source, FsRoot, "test", null, cancelled.Token));

        Assert.Same(index, FirmwareLibraries.For(FsRoot));
    }

    /// <summary>The F8 capture's line: how many modules are known, and whether they were read before the firmware there
    /// now was installed.</summary>
    [Fact]
    public void TheCaptureSaysWhetherTheIndexIsOfTheInstalledFirmware()
    {
        Assert.Contains(" 0 modules", FirmwareLibraries.CaptureLine(FsRoot), StringComparison.Ordinal);

        FirmwareInstaller.ImportFrom(Firmware("new", "SceTestNew", NewNid), FsRoot, "test");
        string line = FirmwareLibraries.CaptureLine(FsRoot);
        Assert.Contains(" 1 modules", line, StringComparison.Ordinal);
        Assert.DoesNotContain("BEFORE", line, StringComparison.Ordinal);
        Assert.DoesNotContain(_root, line, StringComparison.Ordinal);

        // a later installation's firmware.json, with the index still the previous one's
        (FirmwareInfo.Read(FsRoot)! with { InstalledUtc = DateTime.UtcNow.AddDays(1) }).Write(FsRoot);
        Assert.Contains("read BEFORE the installed firmware", FirmwareLibraries.CaptureLine(FsRoot), StringComparison.Ordinal);
    }
}
