using System.Collections;
using System.Reflection;
using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// The PS TV's own system files (the update package's vs0 archives with target 2): the installation keeps the ones that
/// differ next to vs0, the PS TV model reads them over vs0 and the handheld never sees them. A package without them, an
/// installation that stops and a firmware installed before they were kept leave the PS TV model with vs0 alone.
/// Synthetic packages and modules.
/// </summary>
[Collection("guest")]
public sealed class FirmwarePsTvTests : IDisposable
{
    private const string Folder = "vs0_pstv";
    private const string PsTvOnly = "vsh/shell/pstv_only.bin";
    private const string Both = "vsh/shell/settings.bin";
    private const string Equal = "vsh/shell/equal.bin";
    private const string ReplacedOnHandheld = "vsh/shell/board.bin";
    private const string PsTvModule = "vsh/common/pstvmod.suprx";
    private const string SystemApplication = "app/VSTS00010";
    private const string PsTvApplication = "app/VSTS00011";
    private const int ReadOnly = 1;

    private readonly GuestMemoryFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-fwpstv-" + Guid.NewGuid().ToString("N"));
    private readonly List<Emulator> _emulators = [];

    public FirmwarePsTvTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
        Directory.CreateDirectory(FsRoot);
    }

    public void Dispose()
    {
        foreach (Emulator emulator in _emulators)
        {
            emulator.Stop();
            emulator.Dispose();
        }

        FirmwareLibraries.Forget(FsRoot);
        FirmwareUserImage.Forget(FsRoot);
        TempFolder.DeleteQuietly(_root);
    }

    private string FsRoot => Path.Combine(_root, "fs");

    private static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 31 + seed)).ToArray();

    private static byte[] Module(string name, uint libraryNid)
    {
        var builder = new SceModuleBuilder(name);
        int function = builder.ReturnConstant(0);
        builder.Export("SceTest" + name, libraryNid, 0x0001, (0x62000001, function));
        return builder.Build();
    }

    /// <summary>A firmware whose files all carry <paramref name="seed"/>; <paramref name="psTv"/>: with the PS TV's archive.</summary>
    private static byte[] Package(int seed, bool psTv = true)
    {
        byte[] vs0 = FirmwareTests.BuildFat12(new Dictionary<string, byte[]>
        {
            ["sys/external/common.suprx"] = Module("common", 0x62000010),
            [Both] = Bytes(700, seed),
            [Equal] = Bytes(900, seed),
            [ReplacedOnHandheld] = Bytes(500, seed),
            [SystemApplication + "/eboot.bin"] = SyntheticTitle.Elf(),
            [SystemApplication + "/sce_sys/param.sfo"] = SyntheticTitle.ParamSfo("VSTS00010"),
            [SystemApplication + "/board.bin"] = Bytes(300, seed),
        });
        byte[] sa0 = FirmwareTests.BuildFat12(new Dictionary<string, byte[]> { ["data/font/pgf/ltn0.pgf"] = Bytes(900, seed) });
        byte[] handheld = FirmwareTests.BuildTar((ReplacedOnHandheld, Bytes(500, seed + 1)));
        byte[] dolce = FirmwareTests.BuildTar(
            (PsTvOnly, Bytes(400, seed + 2)),
            (Both, Bytes(700, seed + 3)),
            (Equal, Bytes(900, seed)),
            (PsTvModule, Module("pstvmod", 0x62000011)),
            (SystemApplication + "/board.bin", Bytes(300, seed + 4)),
            (PsTvApplication + "/eboot.bin", SyntheticTitle.Elf()),
            (PsTvApplication + "/sce_sys/param.sfo", SyntheticTitle.ParamSfo("VSTS00011")),
            ("../escape.txt", Bytes(3, 1)));
        var files = new List<(ulong Type, byte[] Data)>
        {
            (0x100, "3.74\n"u8.ToArray()),
            (0x304, FirmwareTests.BuildSpkg(SpkgType.Vs0, vs0, compress: true)),
            (0x306, FirmwareTests.BuildSpkg(SpkgType.Sa0, sa0)),
            (0x313, FirmwareTests.BuildSpkg(SpkgType.Vs0TarPatch, handheld, target: 1)),
        };
        if (psTv)
        {
            files.Add((0x314, FirmwareTests.BuildSpkg(SpkgType.Vs0TarPatch, dolce, target: 2)));
        }

        return FirmwareTests.BuildPup([.. files]);
    }

    private void Install(string fsRoot, byte[] package, IProgress<FirmwareProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        string path = Path.Combine(_root, "PSVUPDAT.PUP");
        File.WriteAllBytes(path, package);
        FirmwareInstaller.Install(path, fsRoot, progress, cancellationToken);
    }

    private Emulator NewEmulator(ConsoleModel model)
    {
        var emulator = new Emulator(new EmulatorOptions { FsRoot = FsRoot, Memory = _fixture.Memory, EnableJit = false, CpuBackend = "interp", Model = model });
        _emulators.Add(emulator);
        return emulator;
    }

    /// <summary>What the program reads at a guest path; empty when there is no such file.</summary>
    private static byte[] Read(Emulator emulator, string guest) =>
        emulator.Vfs.Resolve(guest) is { } host && File.Exists(host) ? File.ReadAllBytes(host) : [];

    private static string[] Names(Emulator emulator, string guest) =>
        (emulator.Vfs.DirectoryEntries(guest) ?? []).Select(entry => Path.GetFileName(entry)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Every file of the firmware in the data folder, with its contents, except the installation's own record.</summary>
    private Dictionary<string, string> InstalledFiles() => Directory.EnumerateFiles(FsRoot, "*", SearchOption.AllDirectories)
        .Select(file => (Name: Path.GetRelativePath(FsRoot, file).Replace('\\', '/'), File: file))
        .Where(file => file.Name.StartsWith("vs0", StringComparison.Ordinal) || file.Name.StartsWith("sa0", StringComparison.Ordinal))
        .ToDictionary(file => file.Name, file => Convert.ToHexString(File.ReadAllBytes(file.File)));

    private string[] PsTvFiles()
    {
        string folder = Path.Combine(FsRoot, Folder);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray()
            : [];
    }

    [Fact]
    public void EachModelReadsItsOwnSystemFiles()
    {
        Install(FsRoot, Package(10));

        Emulator tv = NewEmulator(ConsoleModel.PsTv);
        Assert.Equal(Bytes(400, 12), Read(tv, "vs0:" + PsTvOnly));
        Assert.Equal(Bytes(700, 13), Read(tv, "vs0:" + Both));
        Assert.Equal(Bytes(900, 10), Read(tv, "vs0:" + Equal));
        Assert.Equal(Bytes(500, 10), Read(tv, "vs0:" + ReplacedOnHandheld)); // what the handheld's archive replaced
        Assert.Equal(["board.bin", "equal.bin", "pstv_only.bin", "settings.bin"], Names(tv, "vs0:vsh/shell"));
        Assert.Equal(["VSTS00010", "VSTS00011"], Names(tv, "vs0:app"));

        Emulator handheld = NewEmulator(ConsoleModel.Handheld);
        Assert.Empty(Read(handheld, "vs0:" + PsTvOnly));
        Assert.Equal(Bytes(700, 10), Read(handheld, "vs0:" + Both));
        Assert.Equal(Bytes(900, 10), Read(handheld, "vs0:" + Equal));
        Assert.Equal(Bytes(500, 11), Read(handheld, "vs0:" + ReplacedOnHandheld));
        Assert.Equal(["board.bin", "equal.bin", "settings.bin"], Names(handheld, "vs0:vsh/shell"));
        Assert.Equal(["VSTS00010"], Names(handheld, "vs0:app"));
        Assert.Null(handheld.Vfs.DirectoryEntries("vs0:" + PsTvApplication));
    }

    /// <summary>The disk is the user's: a file equal to vs0's is not kept twice, and nothing leaves the folder.</summary>
    [Fact]
    public void OnlyWhatDiffersFromVs0IsKept()
    {
        Install(FsRoot, Package(10));

        Assert.Equal([SystemApplication + "/board.bin", PsTvApplication + "/eboot.bin", PsTvApplication + "/sce_sys/param.sfo",
            PsTvModule, ReplacedOnHandheld, PsTvOnly, Both], PsTvFiles());
        Assert.False(File.Exists(Path.Combine(FsRoot, "escape.txt")));
    }

    [Fact]
    public void AFirmwareWithoutPsTvFilesTakesThePreviousOnesAway()
    {
        Install(FsRoot, Package(10));
        Assert.NotEmpty(PsTvFiles());

        Install(FsRoot, Package(50, psTv: false));

        Assert.False(Directory.Exists(Path.Combine(FsRoot, Folder)));
        Emulator tv = NewEmulator(ConsoleModel.PsTv);
        Assert.Equal(Bytes(700, 50), Read(tv, "vs0:" + Both));
        Assert.Empty(Read(tv, "vs0:" + PsTvOnly));
    }

    private sealed class AtPsTvFiles(Action stop) : IProgress<FirmwareProgress>
    {
        public void Report(FirmwareProgress value)
        {
            if (value.Detail == Folder)
            {
                stop();
            }
        }
    }

    /// <summary>Cancelled, or the disk full, while the PS TV's files are written: the previous firmware is whole.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInstallationThatStopsInThePsTvFilesChangesNothing(bool diskFull)
    {
        Install(FsRoot, Package(10));
        Dictionary<string, string> before = InstalledFiles();
        using var cancellation = new CancellationTokenSource();
        var progress = new AtPsTvFiles(() =>
        {
            if (diskFull)
            {
                throw new IOException("There is not enough space on the disk.");
            }

            cancellation.Cancel();
        });

        Exception? stopped = Record.Exception(() => Install(FsRoot, Package(50), progress, cancellation.Token));

        Assert.NotNull(stopped);
        Assert.True(diskFull ? stopped is IOException : stopped is OperationCanceledException, stopped.ToString());
        Assert.Equal(before, InstalledFiles());
        Assert.False(Directory.Exists(Path.Combine(FsRoot, ".firmware-install")));
        Assert.Equal(Bytes(700, 13), Read(NewEmulator(ConsoleModel.PsTv), "vs0:" + Both));
    }

    /// <summary>The swap fails after vs0 (a file is where the next partition's folder goes): the new vs0 never has the
    /// previous firmware's PS TV files over it.</summary>
    [Fact]
    public void ASwapThatFailsHalfwayLeavesNoOtherFirmwaresFilesOverVs0()
    {
        Install(FsRoot, Package(10));
        Assert.NotEmpty(PsTvFiles());
        Directory.Delete(Path.Combine(FsRoot, "sa0"), recursive: true);
        File.WriteAllText(Path.Combine(FsRoot, "sa0"), "a file where the folder goes");

        Assert.ThrowsAny<IOException>(() => Install(FsRoot, Package(50)));

        File.Delete(Path.Combine(FsRoot, "sa0"));
        Emulator tv = NewEmulator(ConsoleModel.PsTv);
        Assert.Equal(Bytes(700, 50), Read(tv, "vs0:" + Both));
        Assert.Empty(Read(tv, "vs0:" + PsTvOnly));
    }

    [Fact]
    public void EachModelLoadsTheModulesItHas()
    {
        Install(FsRoot, Package(10));
        string[] asked = ["app0:sce_module/pstvmod.suprx", "vs0:" + PsTvModule];
        string[] notThere = ["app0:sce_module/pstvmod.suprx", "vs0:sys/external/pstvmod.suprx"];

        // the same process, one model after the other: neither is given what was read for the other
        Assert.Equal(notThere, Sysmodule(NewEmulator(ConsoleModel.Handheld)).SysmoduleCandidates("pstvmod"));
        SystemMisc tv = Sysmodule(NewEmulator(ConsoleModel.PsTv));
        Assert.Equal(asked, tv.SysmoduleCandidates("pstvmod"));
        Assert.True(tv.FirmwareOnly("pstvmod"));
        Assert.True(tv.FirmwareOnly("common"));
        SystemMisc handheld = Sysmodule(NewEmulator(ConsoleModel.Handheld));
        Assert.Equal(notThere, handheld.SysmoduleCandidates("pstvmod"));
        Assert.False(handheld.FirmwareOnly("pstvmod"));
        Assert.True(handheld.FirmwareOnly("common"));
    }

    private static SystemMisc Sysmodule(Emulator emulator) => emulator.Hle.Modules.OfType<SystemMisc>().Single();

    [Fact]
    public void ASystemApplicationShowsItsModelsFiles()
    {
        Install(FsRoot, Package(10));
        Emulator tv = NewEmulator(ConsoleModel.PsTv);

        tv.LoadTitle(Path.Combine(FsRoot, "vs0", "app", "VSTS00010"));

        Assert.True(tv.IsSystemProgram);
        Assert.Equal(Bytes(300, 14), Read(tv, "app0:board.bin"));
        Assert.Equal(SyntheticTitle.Elf(), Read(tv, "app0:eboot.bin"));
    }

    [Fact]
    public void ASystemApplicationOnThePortableShowsVs0s()
    {
        Install(FsRoot, Package(10));
        Emulator handheld = NewEmulator(ConsoleModel.Handheld);

        handheld.LoadTitle(Path.Combine(FsRoot, "vs0", "app", "VSTS00010"));

        Assert.True(handheld.IsSystemProgram);
        Assert.Equal(Bytes(300, 10), Read(handheld, "app0:board.bin"));
    }

    /// <summary>An application only the PS TV has is a system program, at its place in vs0.</summary>
    [Fact]
    public void AnApplicationOnlyThePsTvHasStartsFromVs0()
    {
        Install(FsRoot, Package(10));
        Emulator tv = NewEmulator(ConsoleModel.PsTv);
        string? folder = FirmwareLayout.FindApplication(guest => tv.Vfs.Resolve(guest), "VSTS00011");
        Assert.NotNull(folder);

        tv.LoadTitle(folder);

        Assert.True(tv.IsSystemProgram);
        Assert.Equal("VSTS00011", tv.TitleId);
        Assert.Equal("vs0:" + PsTvApplication, FirmwareLayout.HostToGuest(FsRoot, tv.AppPath));
    }

    private static object? StreamOf(IoFileMgr io, int descriptor)
    {
        var files = (IDictionary)typeof(IoFileMgr).GetField("_files", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(io)!;
        object file = files[descriptor]!;
        return file.GetType().GetField("Stream")!.GetValue(file);
    }

    /// <summary>A state with system files open, saved on one model and loaded on the other: each file is the model's
    /// own, and one the model does not have reads as a file that went away.</summary>
    [Theory]
    [InlineData(ConsoleModel.Handheld, ConsoleModel.PsTv)]
    [InlineData(ConsoleModel.PsTv, ConsoleModel.Handheld)]
    public void AStateOfTheOtherModelOpensThisModelsFiles(ConsoleModel savedOn, ConsoleModel loadedOn)
    {
        using var saved = new HleHarness(_fixture, "fwpstv-a", model: savedOn);
        Install(saved.Root, Package(10));
        IoFileMgr io = saved.Module<IoFileMgr>();
        int both = 0;
        int only = 0;
        saved.OnGuest(_ =>
        {
            both = io.sceIoOpen("vs0:" + Both, ReadOnly, 0);
            only = io.sceIoOpen("vs0:" + PsTvOnly, ReadOnly, 0);
        });
        Assert.True(both > 0);
        Assert.Equal(savedOn == ConsoleModel.PsTv, only > 0);
        var writer = new SnapshotWriter();
        ((ISnapshotState)io).SaveState(writer);

        using var booted = new HleHarness(_fixture, "fwpstv-b", model: loadedOn);
        Install(booted.Root, Package(10));
        IoFileMgr loaded = booted.Module<IoFileMgr>();
        ((ISnapshotState)loaded).LoadState(new SnapshotReader(writer.Data.ToArray()) { Objects = booted.Emu.Kernel.Objects });

        FileStream stream = Assert.IsType<FileStream>(StreamOf(loaded, both));
        byte[] contents = new byte[700];
        stream.Position = 0;
        stream.ReadExactly(contents);
        Assert.Equal(Bytes(700, loadedOn == ConsoleModel.PsTv ? 13 : 10), contents);
        if (only > 0)
        {
            Assert.Null(StreamOf(loaded, only));
        }
    }

    /// <summary>The F8 capture's model line: whether the PS TV's system files are there, and how to have them.</summary>
    [Fact]
    public void TheCaptureSaysWhetherThePsTvFilesAreInstalled()
    {
        Install(FsRoot, Package(10, psTv: false));
        Emulator tv = NewEmulator(ConsoleModel.PsTv);
        Assert.Contains("PS TV vs0 not installed", CaptureContext.ModelLine(tv));

        Install(FsRoot, Package(10));

        Assert.Contains("PS TV vs0 installed (7 files", CaptureContext.ModelLine(tv));
        Assert.DoesNotContain("vs0", CaptureContext.ModelLine(NewEmulator(ConsoleModel.Handheld)));
    }

    /// <summary>A firmware installed before the PS TV's files were kept: the PS TV model reads vs0, as it did.</summary>
    [Fact]
    public void WithoutItsOwnFilesThePsTvReadsVs0()
    {
        Install(FsRoot, Package(10, psTv: false));
        Dictionary<string, string> before = InstalledFiles();
        Emulator tv = NewEmulator(ConsoleModel.PsTv);

        Assert.Equal(Bytes(700, 10), Read(tv, "vs0:" + Both));
        Assert.Equal(["board.bin", "equal.bin", "settings.bin"], Names(tv, "vs0:vsh/shell"));
        Assert.True(Sysmodule(tv).FirmwareOnly("common"));
        Assert.Equal(before, InstalledFiles());
        Assert.False(Directory.Exists(Path.Combine(FsRoot, Folder)));
    }

    [Fact]
    public void ACopiedFirmwareBringsItsPsTvFilesOrTakesThePreviousOnesAway()
    {
        string source = Path.Combine(_root, "source");
        Install(source, Package(10));
        FirmwareInstaller.ImportFrom(source, FsRoot, "test");
        Assert.Equal(7, PsTvFiles().Length);

        string without = Path.Combine(_root, "without");
        Install(without, Package(50, psTv: false));
        FirmwareInstaller.ImportFrom(without, FsRoot, "test");
        Assert.False(Directory.Exists(Path.Combine(FsRoot, Folder)));
    }

    [Fact]
    public void UninstallingTakesThePsTvFilesToo()
    {
        Install(FsRoot, Package(10));
        Assert.True(Sysmodule(NewEmulator(ConsoleModel.PsTv)).FirmwareOnly("pstvmod"));
        string user = Path.Combine(FsRoot, "ux0", "data", "mine.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(user)!);
        File.WriteAllText(user, "mine");

        FirmwareInstaller.Uninstall(FsRoot);

        Assert.False(Directory.Exists(Path.Combine(FsRoot, Folder)));
        Assert.Empty(Directory.GetFiles(FsRoot, "firmware*"));
        Assert.True(File.Exists(user));
    }
}
