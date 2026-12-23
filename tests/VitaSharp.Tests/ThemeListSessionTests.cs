using VitaSharp.Core;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// The list of themes (tbl_theme of the shell's database) around a running shell: an installation never writes the
/// database the shell has open, the end of the system registers what was installed meanwhile, and the F8 capture says
/// when each theme came, what the shell's start found and what the list has. The shell is a synthetic program at the
/// shell's place in vs0; it is loaded, not started.
/// </summary>
[Collection("guest")]
public sealed class ThemeListSessionTests : IDisposable
{
    private const string ThemeGuestId = "ux0:customtheme/Session";

    private readonly GuestMemoryFixture _fixture;
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-theme-session-").FullName;
    private readonly List<Emulator> _emulators = [];

    public ThemeListSessionTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
    }

    private string FsRoot => Path.Combine(_root, "fs");

    public void Dispose()
    {
        foreach (Emulator emulator in _emulators)
        {
            emulator.Dispose();
        }

        TempFolder.DeleteQuietly(_root);
    }

    private Emulator LoadShell()
    {
        string folder = Path.Combine(FsRoot, "vs0", "vsh", "shell");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, Emulator.ShellSelf), SyntheticTitle.Elf());
        var emulator = new Emulator(new EmulatorOptions { FsRoot = FsRoot, Memory = _fixture.Memory, EnableJit = false, CpuBackend = "interp" });
        _emulators.Add(emulator);
        emulator.LoadTitle(folder, Emulator.ShellSelf);
        Assert.True(emulator.RunsOnSystemCore);
        return emulator;
    }

    private string InstallTheme()
    {
        string source = Path.Combine(_root, "Session");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "theme.xml"), """
            <theme format-ver="01.00" package="0"><InfomationProperty><m_contentVer>01.20</m_contentVer><m_title><m_default>Blue</m_default></m_title>
            <m_homePreviewFilePath>home.png</m_homePreviewFilePath></InfomationProperty></theme>
            """);
        CustomTheme.Install(source, FsRoot);
        return CustomTheme.Destination(source, FsRoot);
    }

    [Fact]
    public void AThemeInstalledWhileTheShellRunsIsListedWhenTheSystemEnds()
    {
        CustomThemeTests.MakeShellDatabase(FsRoot);
        Emulator shell = LoadShell();

        InstallTheme();
        Assert.Empty(CustomTheme.RegisteredIds(FsRoot)!); // the running shell has the database open: nothing else writes it

        shell.Dispose();
        Assert.Equal([ThemeGuestId], CustomTheme.RegisteredIds(FsRoot)!);
    }

    [Fact]
    public void AfterTheSystemEndedAnInstallationListsTheThemeAtOnce()
    {
        CustomThemeTests.MakeShellDatabase(FsRoot);
        LoadShell().Dispose();

        InstallTheme();

        Assert.Equal([ThemeGuestId], CustomTheme.RegisteredIds(FsRoot)!);
    }

    [Fact]
    public void TheShellsStartListsWhatWasInstalledBeforeItsDatabase()
    {
        InstallTheme();
        CustomThemeTests.MakeShellDatabase(FsRoot);

        LoadShell();

        Assert.Equal([ThemeGuestId], CustomTheme.RegisteredIds(FsRoot)!);
    }

    [Fact]
    public void TheCaptureSaysTheShellStartedWithoutADatabase()
    {
        string folder = InstallTheme();
        File.SetLastWriteTimeUtc(Path.Combine(folder, ".vitasharp-origin"), new DateTime(2001, 2, 3, 12, 0, 0, DateTimeKind.Utc));

        string capture = CaptureContext.Describe(LoadShell(), "stop");

        Assert.Contains("not updated (no app.db yet)", capture);
        Assert.Contains($"theme installed: {ThemeGuestId}, 2001-02-03", capture);
        Assert.Contains(", before the Vita System started", capture);
        Assert.Contains("theme row: none (no app.db with a list of themes)", capture);
    }

    [Fact]
    public void TheCaptureShowsTheRowsAndAThemeInstalledAfterTheShellStarted()
    {
        InstallTheme();
        CustomThemeTests.MakeShellDatabase(FsRoot);
        Emulator shell = LoadShell();
        File.SetLastWriteTimeUtc(Path.Combine(FirmwareLayout.CustomThemes.Host(FsRoot, "Session"), ".vitasharp-origin"),
            new DateTime(2099, 2, 3, 12, 0, 0, DateTimeKind.Utc));

        string capture = CaptureContext.Describe(shell, "stop");

        Assert.Contains("1 changed, 1 listed", capture);
        Assert.Contains($"theme installed: {ThemeGuestId}, 2099-02-03", capture);
        Assert.Contains(", AFTER the Vita System started", capture);
        Assert.Contains($"theme row: {ThemeGuestId}, title \"Blue\", type 100, version 120,", capture);
        Assert.Contains("home preview home.png, start preview none", capture);
    }
}
