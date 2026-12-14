using VitaSharp.Core;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Loader;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The index of the firmware's modules is checked against vs0 (every folder listed, every module's size and date) once
/// per process. On a phone that took about half a second, with the boot waiting for it at the first firmware module of
/// the game. <see cref="FirmwareLibraries.Prepare"/> checks it on its own thread while the boot does other work. The
/// modules, their order and what the index answers are the same; a check in progress is waited for, and one that runs
/// while the firmware is removed leaves nothing behind. Synthetic modules and title; the threads meet at events.
/// </summary>
[Collection("guest")]
public sealed class FirmwareLibrariesPrepareTests : IDisposable
{
    private const uint Ft2LibraryNid = 0x5A11F7E2;
    private const uint Ft2Function = 0x2C7D0E15;
    private const uint OtherLibraryNid = 0x5A11F7E3;
    private const uint OtherFunction = 0x2C7D0E16;
    private const string Ft2Path = "vs0:sys/external/libSceFt2.suprx";

    /// <summary>Only guards against a hang: no test passes because of it.</summary>
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(2);

    private readonly GuestMemoryFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-fwprepare-" + Guid.NewGuid().ToString("N"));

    public FirmwareLibrariesPrepareTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        // the title's segment is fixed at the start of user memory: blocks other tests of the shared memory left there
        for (uint address = SyntheticTitle.Base; address < SyntheticTitle.Base + 0x0010_0000; address += 0x1000)
        {
            if (fixture.Memory.FindBlock(address) is { } leftover)
            {
                fixture.Memory.Free(leftover.Address);
            }
        }

        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        FirmwareLibraries.CheckedForTest = null;
        FirmwareLibraries.Forget(_root);
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string CacheFile => Path.Combine(_root, FirmwareLibraries.CacheFileName);

    private void InstallModule(string file, string name, string library, uint libraryNid, uint function)
    {
        var module = new SceModuleBuilder(name);
        int body = module.ReturnConstant(0);
        module.Export(library, libraryNid, 0x0001, (function, body));
        string path = Path.Combine(_root, "vs0", file.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, module.Build());
    }

    private void InstallFt2()
    {
        InstallModule("sys/external/libSceFt2.suprx", "SceLibft2", "SceFt2Synthetic", Ft2LibraryNid, Ft2Function);
    }

    /// <summary>Runs <paramref name="action"/> when this test's index was checked (other tests may check theirs).</summary>
    private void WhenChecked(Action action)
    {
        FirmwareLibraries.CheckedForTest = root =>
        {
            if (string.Equals(root, Path.GetFullPath(_root), StringComparison.Ordinal))
            {
                action();
            }
        };
    }

    [Fact]
    public void APreparedIndexIsCheckedOnceOnItsOwnThread()
    {
        InstallFt2();
        var checkedOn = new List<int>();
        WhenChecked(() => checkedOn.Add(Environment.CurrentManagedThreadId));

        Thread? thread = FirmwareLibraries.Prepare(_root);

        Assert.NotNull(thread);
        int preparing = thread.ManagedThreadId;
        Assert.True(thread.Join(s_limit));
        Assert.Null(FirmwareLibraries.Prepare(_root)); // checked already
        Assert.Equal(Ft2Path, FirmwareLibraries.For(_root).Provider("SceFt2Synthetic")?.VitaPath);
        Assert.Equal([preparing], checkedOn);
    }

    /// <summary>A renderer whose title step ends when the index was checked: as a phone's shader cache, which takes
    /// longer than the check.</summary>
    private sealed class WaitingBackend(ManualResetEventSlim indexChecked) : IGpuBackend
    {
        public bool CheckedDuringTheStep { get; private set; }

        public void Execute(GpuCommand command)
        {
        }

        public void BeginTitle(string titleId)
        {
            CheckedDuringTheStep = indexChecked.Wait(TimeSpan.FromSeconds(20));
        }

        public void Dispose()
        {
        }
    }

    /// <summary>The boot does not stop for the index: it is checked while the title's shader cache is read, before the
    /// executable is loaded, and the game still gets its module, after the executable.</summary>
    [Fact]
    public void LoadingATitleChecksTheIndexWhileItsShaderCacheIsRead()
    {
        InstallFt2();
        using var indexChecked = new ManualResetEventSlim();
        int checkedOn = 0;
        WhenChecked(() =>
        {
            checkedOn = Environment.CurrentManagedThreadId;
            indexChecked.Set();
        });
        string app = SyntheticTitle.Install(_root, "VSTS00005");
        using var emu = new Emulator(new EmulatorOptions { FsRoot = _root, Memory = _fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        var backend = new WaitingBackend(indexChecked);
        emu.Gpu.Backend = backend;
        try
        {
            emu.LoadTitle(app);

            Assert.True(backend.CheckedDuringTheStep);
            Assert.NotEqual(Environment.CurrentManagedThreadId, checkedOn);
            LoadedModule preload = Assert.Single(emu.Kernel.Modules.Values, module => module.Path == Ft2Path);
            Assert.True(preload.LoaderPreload);
            Assert.True(preload.Uid > emu.MainModule!.Uid, "the firmware's module loads after the executable");
        }
        finally
        {
            emu.Stop();
        }
    }

    /// <summary>Whoever needs the index while it is checked (a save state loaded right at the start compares its modules
    /// with it) waits for the whole of it, and it is checked once.</summary>
    [Fact]
    public void AnIndexAskedForWhileItIsCheckedIsTheWholeOne()
    {
        InstallFt2();
        InstallModule("app/NPXS19999/last.suprx", "SceTestLast", "SceTestLastLib", OtherLibraryNid, OtherFunction);
        using var checking = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        int checks = 0;
        WhenChecked(() =>
        {
            Interlocked.Increment(ref checks);
            checking.Set();
            Assert.True(goOn.Wait(s_limit));
        });
        FirmwareLibraries? first = null;
        FirmwareLibraries? second = null;
        var asking = new Thread(() => first = FirmwareLibraries.For(_root));
        var askingToo = new Thread(() => second = FirmwareLibraries.For(_root));
        Thread? preparing = FirmwareLibraries.Prepare(_root);
        if (preparing != null)
        {
            Assert.True(checking.Wait(s_limit));
        }

        asking.Start();
        askingToo.Start();
        Assert.True(checking.Wait(s_limit));
        Thread.Sleep(50); // time to go wrong in: a second check would start now
        goOn.Set();
        Assert.True(asking.Join(s_limit));
        Assert.True(askingToo.Join(s_limit));

        Assert.Equal(1, checks);
        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal("vs0:app/NPXS19999/last.suprx", first.Provider("SceTestLastLib")?.VitaPath);
        Assert.Equal(Ft2Path, first.Provider("SceFt2Synthetic")?.VitaPath);
    }

    [Fact]
    public void WithoutAFirmwareNothingIsPreparedAndOneInstalledLaterIsFound()
    {
        Assert.Null(FirmwareLibraries.Prepare(_root));
        Assert.Empty(FirmwareLibraries.For(_root).Modules);
        Assert.False(File.Exists(CacheFile));

        InstallFt2();
        FirmwareLibraries.Forget(_root);
        FirmwareLibraries.Prepare(_root)?.Join(s_limit);

        Assert.Equal(Ft2Path, FirmwareLibraries.For(_root).Provider("SceFt2Synthetic")?.VitaPath);
    }

    /// <summary>Another firmware in the same folder: the modules whose size or date changed are read again, prepared or
    /// not, and the index file of the old one is not believed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReplacedFirmwareIsReadAgain(bool prepared)
    {
        InstallFt2();
        Assert.NotNull(FirmwareLibraries.For(_root).Provider("SceFt2Synthetic"));
        Assert.True(File.Exists(CacheFile));

        InstallModule("sys/external/libSceFt2.suprx", "SceLibft2", "SceOtherFt2", OtherLibraryNid, OtherFunction);
        File.SetLastWriteTimeUtc(Path.Combine(_root, "vs0", "sys", "external", "libSceFt2.suprx"), new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        FirmwareLibraries.Forget(_root);
        if (prepared)
        {
            FirmwareLibraries.Prepare(_root)?.Join(s_limit);
        }

        FirmwareLibraries index = FirmwareLibraries.For(_root);
        Assert.Null(index.Provider("SceFt2Synthetic"));
        Assert.Equal(Ft2Path, index.Provider("SceOtherFt2")?.VitaPath);
    }

    /// <summary>The firmware is uninstalled while its index is checked: the check ends first, so it does not write the
    /// index file back into a folder without a firmware.</summary>
    [Fact]
    public void AFirmwareRemovedDuringTheCheckLeavesNoIndexBehind()
    {
        InstallFt2();
        using var checking = new ManualResetEventSlim();
        using var goOn = new ManualResetEventSlim();
        WhenChecked(() =>
        {
            checking.Set();
            Assert.True(goOn.Wait(s_limit));
        });
        var asking = new Thread(() => FirmwareLibraries.For(_root));
        asking.Start();
        Assert.True(checking.Wait(s_limit));

        var uninstalling = new Thread(() => FirmwareInstaller.Uninstall(_root));
        uninstalling.Start();
        uninstalling.Join(1000); // without the wait for the check it has removed everything by now
        goOn.Set();
        Assert.True(uninstalling.Join(s_limit));
        Assert.True(asking.Join(s_limit));

        Assert.False(File.Exists(CacheFile));
        FirmwareLibraries.CheckedForTest = null;
        Assert.Empty(FirmwareLibraries.For(_root).Modules);
    }

    /// <summary>Two VitaSharp processes on one data folder: one rewrites the index file while the other reads it, and the
    /// reader gets the file it opened, whole. Nothing but the index file stays in the folder.</summary>
    [Fact]
    public void AnIndexFileBeingReadIsNotRewrittenUnderItsReader()
    {
        InstallFt2();
        FirmwareLibraries.For(_root);
        string old = File.ReadAllText(CacheFile);
        Assert.Contains("SceFt2Synthetic:", old, StringComparison.Ordinal);

        string read;
        using (var stream = new FileStream(CacheFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
        {
            InstallModule("sys/external/another.suprx", "SceTestAnother", "SceTestAnotherLib", OtherLibraryNid, OtherFunction);
            FirmwareLibraries.Forget(_root); // the other process
            Assert.NotNull(FirmwareLibraries.For(_root).Provider("SceTestAnotherLib"));
            using var reader = new StreamReader(stream);
            read = reader.ReadToEnd();
        }

        Assert.Equal(old, read);
        FirmwareLibraries.Forget(_root);
        Assert.NotNull(FirmwareLibraries.For(_root).Provider("SceTestAnotherLib"));
        Assert.Equal([FirmwareLibraries.CacheFileName], Directory.GetFiles(_root).Select(Path.GetFileName));
    }
}
