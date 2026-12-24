using Avalonia.Threading;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;
using VitaSharp.Desktop;
using VitaSharp.Desktop.Launcher;

namespace VitaSharp.Tests;

/// <summary>
/// A .pkg picked from the disk in the launcher ("Escolher pkg") is treated as "Theme by link" treats one: a developer
/// package (a community theme made with the SDK's tools) opens with the installed firmware's SceNpDrm key and installs
/// with the licence it carries, without asking for one; without that firmware it is refused saying why; any other
/// package still asks for its licence. The packages are made in memory (<see cref="DeveloperPkgTests"/>).
/// </summary>
[Collection(LauncherCollection.Name)]
public sealed class LauncherDeveloperPkgTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-launcherdevpkg-").FullName;
    private readonly string? _savedData = Environment.GetEnvironmentVariable(EnvVars.Data);
    private readonly SynchronizationContext? _savedContext = SynchronizationContext.Current;
    private readonly LanguageScope _language = new();

    public LauncherDeveloperPkgTests()
    {
        Loc.SetLanguage(Loc.English);
        Directory.CreateDirectory(Path.Combine(Data, "fs", "ux0"));
        File.WriteAllText(Path.Combine(Data, "launcher.json"), "{ \"CheckUpdates\": false, \"Language\": \"en\" }");
        Environment.SetEnvironmentVariable(EnvVars.Data, Data);
    }

    private string Data => Path.Combine(_root, "data");

    private string FsRoot => Path.Combine(Data, "fs");

    public void Dispose()
    {
        SynchronizationContext.SetSynchronizationContext(_savedContext);
        Environment.SetEnvironmentVariable(EnvVars.Data, _savedData);
        _language.Dispose();
        Directory.Delete(_root, true);
    }

    [Fact]
    public void ADeveloperPackagePickedFromTheDiskInstallsAsByLink()
    {
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme();
        MainWindow main = Open();
        bool asked = false;
        main.LicenseDialogForTests = (_, _, _) => asked = true;
        main.DeveloperPackageKey = () => package.Key;

        Assert.True(Pick(main, Write("theme.pkg", package.Bytes)), string.Join("\n", main.LogLines));
        Assert.False(asked);
        InstallJob job = FinishJobs(main);
        Assert.Equal(JobState.Done, job.State);

        string themeId = FirmwareLayout.ThemeId(DeveloperPkgTests.ContentId);
        Assert.Equal(DeveloperPkgTests.ThemeXml, File.ReadAllText(FirmwareLayout.Themes.Host(FsRoot, themeId, "theme.xml")));
        Assert.Equal(new byte[0x200], File.ReadAllBytes(FirmwareLayout.ThemeLicenses.Host(FsRoot, themeId, PkgInstaller.AccountRifName)));
        Assert.Contains("pkg: debug package, key from SceNpDrm (entry 0xF @0x5D0)", main.LogLines);
        Assert.Contains($"pkg: debug package {DeveloperPkgTests.ContentId}: installed with the licence it carries, none asked", main.LogLines);
    }

    [Fact]
    public void ADeveloperPackageWithoutTheFirmwareIsRefusedSayingWhy()
    {
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme();
        MainWindow main = Open();
        bool asked = false;
        main.LicenseDialogForTests = (_, _, _) => asked = true;
        main.DeveloperPackageKey = static () => null;

        Assert.False(Pick(main, Write("theme.pkg", package.Bytes)));
        Assert.False(asked);
        Assert.Empty(main.JobsForTests);
        Assert.Contains(main.LogLines, line => line.Contains("developer package") && line.Contains("no firmware"));
    }

    [Fact]
    public void AnotherPackageStillAsksForItsLicence()
    {
        byte[] package = PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test", ("eboot.bin", new byte[1000]));
        MainWindow main = Open();
        bool asked = false;
        main.LicenseDialogForTests = (_, field, submit) =>
        {
            asked = true;
            field.Text = PkgInstallTests.Zrif;
            submit();
        };
        main.DeveloperPackageKey = static () => throw new InvalidOperationException("no developer key is asked");

        Assert.True(Pick(main, Write("game.pkg", package)), string.Join("\n", main.LogLines));
        Assert.True(asked);
        InstallJob job = FinishJobs(main);
        Assert.Equal(JobState.Done, job.State);
        Assert.True(File.Exists(FirmwareLayout.Applications.Host(FsRoot, "PCSE00000", "eboot.bin")));
        Assert.DoesNotContain(main.LogLines, line => line.Contains("debug package"));
    }

    private string Write(string name, byte[] bytes)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static MainWindow Open()
    {
        LauncherApp.SetupHeadless();
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        var main = new MainWindow(LauncherSettings.Load());
        main.Show();
        Dispatcher.UIThread.RunJobs();
        return main;
    }

    /// <summary>"Escolher pkg" after the file picker; true when the package was queued.</summary>
    private static bool Pick(MainWindow main, string package)
    {
        Task<bool> queued = main.AskLicenseAndQueue(package);
        while (!queued.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Yield();
        }

        return queued.GetAwaiter().GetResult();
    }

    private static InstallJob FinishJobs(MainWindow main)
    {
        while (main.JobsForTests.Any(static job => job.State is JobState.Waiting or JobState.Running))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Yield();
        }

        Dispatcher.UIThread.RunJobs();
        return Assert.Single(main.JobsForTests);
    }
}
