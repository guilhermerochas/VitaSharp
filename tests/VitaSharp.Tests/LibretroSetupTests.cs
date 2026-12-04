using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Text;
using System.Xml.Linq;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.RetroArch;
using VitaSharp.Desktop.Launcher;
using VitaSharp.LibretroSetup;

namespace VitaSharp.Tests;

/// <summary>
/// The program that unpacks games for a libretro frontend, on made-up folders: where the games go, the licence question, which
/// originals are deleted, and the window. That the core opens those games is in <see cref="LibretroCoreTests"/>.
/// </summary>
[Collection("launcher")]
public sealed class LibretroSetupTests : IDisposable
{
    private const string PackageTitle = "Pkg: Test?", OtherId = "EP0001-PCSE00001_00-0000000000000001";
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-games-").FullName;
    private readonly LanguageScope _language = new();

    public LibretroSetupTests()
    {
        Loc.SetLanguage(Loc.English);
    }

    private string Games => Path.Combine(_root, "games");

    private string Eboot => Path.Combine(Games, "ux0", "app", "PCSE00000", "eboot.bin");

    public void Dispose()
    {
        _language.Dispose();
        Directory.Delete(_root, true);
    }

    [Fact]
    public void ThePersonIsToldWhichFileToOpen()
    {
        var installer = new GameInstaller(Games);
        string said = installer.Install(Package(), PkgInstallTests.Zrif);
        Assert.True(File.Exists(Eboot));
        Assert.Equal(Path.GetDirectoryName(Eboot), installer.GameFolder);
        Assert.Equal(Loc.Format("LibretroGameFile", PackageTitle, installer.GameFolder!, "eboot.bin"), said);
    }

    /// <summary>The package is deleted when the person asked for it, and nothing else in its folder.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void OnlyTheOriginalIsDeletedAndOnlyWhenAsked(bool archive, bool delete)
    {
        string package = archive ? Archive("game.vpk") : Package();
        string license = Path.Combine(_root, "work.bin"), other = Path.Combine(_root, "game.txt");
        File.WriteAllBytes(license, Zrif.Decode(PkgInstallTests.Zrif));
        File.WriteAllText(other, "mine");
        new GameInstaller(Games).Install(package, archive ? null : license, delete);
        Assert.Equal(!delete, File.Exists(package));
        Assert.True(File.Exists(license));
        Assert.True(File.Exists(other));
    }

    /// <summary>The original stays when the installation fails or is cancelled, and when there is no eboot.bin to prove it.</summary>
    [Theory]
    [InlineData("broken")]
    [InlineData("cancelled")]
    [InlineData("another game's licence")]
    [InlineData("no licence")]
    [InlineData("add-on")]
    public void AnIncompleteInstallationKeepsTheOriginal(string what)
    {
        string package = what switch
        {
            "broken" => Path.Combine(_root, "broken.vpk"),
            "add-on" => AddOn(),
            "another game's licence" => Package(OtherId),
            _ => Package(),
        };
        if (what == "broken")
        {
            File.WriteAllText(package, "no archive");
        }

        using var stop = new CancellationTokenSource();
        void Install()
        {
            new GameInstaller(Games).Install(package, what is "no licence" or "broken" or "add-on" ? null : PkgInstallTests.Zrif, true,
                StopWhenAsked, stop.Token);
        }

        void StopWhenAsked(SetupProgress progress)
        {
            if (what == "cancelled")
            {
                stop.Cancel();
            }
        }

        if (what == "add-on")
        {
            Install();
        }
        else
        {
            Assert.ThrowsAny<Exception>(Install);
            Assert.False(File.Exists(Eboot));
        }

        Assert.True(File.Exists(package));
    }

    /// <summary>Every form the person may have it in; one of another game is said.</summary>
    [Fact]
    public void ALicenceIsReadFromAFileOrText()
    {
        PkgInfo package = GameInstaller.Inspect(Package())!;
        byte[] license = Zrif.Decode(PkgInstallTests.Zrif);
        string binary = Path.Combine(_root, "work.bin"), text = Path.Combine(_root, "zrif.txt"), wrong = Path.Combine(_root, "wrong.rif");
        File.WriteAllBytes(binary, license);
        File.WriteAllText(text, PkgInstallTests.Zrif + "\r\n");
        File.WriteAllText(wrong, "not a licence");
        foreach (string given in new[] { binary, text, PkgInstallTests.Zrif, " " + PkgInstallTests.Zrif + "\n" })
        {
            Assert.Equal(license, GameInstaller.ReadLicense(given, package));
        }

        Assert.Equal(Loc.Get("LibretroNoLicense"), Assert.Throws<SetupException>(() => GameInstaller.ReadLicense(wrong, package)).Message);
        Assert.Equal(Loc.Format("LibretroOtherLicense", PkgInstallTests.ContentId, PackageTitle),
            Assert.Throws<SetupException>(() => GameInstaller.ReadLicense(binary, GameInstaller.Inspect(Package(OtherId))!)).Message);
    }

    [Fact]
    public void TheLogHasTheErrorAndNoLicence()
    {
        var installer = new GameInstaller(Games);
        Assert.ThrowsAny<Exception>(() => installer.Install(Package(OtherId), PkgInstallTests.Zrif));
        string log = File.ReadAllText(installer.LogFile);
        Assert.Contains("another game", log, StringComparison.Ordinal);
        Assert.DoesNotContain(PkgInstallTests.Zrif, log, StringComparison.Ordinal);
    }

    [Fact]
    public void TheCommandLineInstallsToo()
    {
        string package = Package();
        Assert.Equal(1, Program.Command(["game", package], null, PkgInstallTests.Zrif, true));
        Assert.Equal(0, Program.Command(["game", package], Games, PkgInstallTests.Zrif, true));
        Assert.True(File.Exists(Eboot));
        Assert.False(File.Exists(package));
        Assert.Equal(2, Program.Command(["core"], Games, null, false));
    }

    /// <summary>The window, drawn without a screen: every .pkg is asked for its licence before anything is installed, also with one
    /// next to it; another game's is asked for again, and a cancelled question leaves that package out.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("pt-BR")]
    public void TheWindowAsksForEachLicenceFirst(string language)
    {
        var memory = new GamesFolder(Path.Combine(_root, "settings", "folder.txt"));
        Directory.CreateDirectory(Games);
        File.WriteAllBytes(Path.Combine(_root, "work.bin"), Zrif.Decode(PkgInstallTests.Zrif));
        string mine = Package(), other = Package(OtherId), archive = Archive("second.vpk"), broken = Path.Combine(_root, "broken.zip");
        File.WriteAllText(broken, "no archive");
        LauncherApp.SetupHeadless();
        Loc.SetLanguage(language);
        // what the app's own thread has: an installation comes back to the window's thread
        SynchronizationContext? before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
        var window = new SetupWindow(memory);
        var questions = new List<string>();
        window.LicenseQuestion = (question, text, submit) =>
        {
            Assert.False(Directory.Exists(Path.Combine(Games, "ux0"))); // nothing is installed yet
            text.Text = PkgInstallTests.Zrif;
            submit();
            string[] said = Texts(question);
            questions.Add(string.Join(' ', said));
            if (question.IsVisible)
            {
                question.Close(); // another game's: it is still asked for
            }
        };
        try
        {
            window.Show();
            Draw();
            Assert.Contains(Loc.Get("LibretroGamesFolderNone"), Texts(window));
            window.UseFolder(Games);
            Run(window.AskAndInstall([other, archive, mine, broken]));
            Assert.Equal(2, questions.Count);
            Assert.Contains(Loc.Format("LibretroOtherLicense", PkgInstallTests.ContentId, PackageTitle), questions[0], StringComparison.Ordinal);
            Assert.Contains(PackageTitle, questions[1], StringComparison.Ordinal);
            Assert.True(File.Exists(Eboot));
            Assert.Equal(["PCSE00000", "VSTS00001"], Directory.GetDirectories(Path.Combine(Games, "ux0", "app")).Select(Path.GetFileName).Order());
            Assert.Contains("broken.zip: ", window.Message, StringComparison.Ordinal);
            Assert.Contains(Loc.Get("LibretroOpenFolder"), Texts(window));
            Assert.True(File.Exists(mine) && File.Exists(archive)); // deleting them is off
            Assert.Empty(LayoutAudit.Check(window));
            window.Width = window.MinWidth;
            Draw();
            Assert.Empty(LayoutAudit.Check(window));
            Assert.DoesNotContain(Texts(window), text => text.Contains("retroarch", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            window.Close();
            SynchronizationContext.SetSynchronizationContext(before);
        }

        Assert.Equal(Games, memory.Load());
        Directory.Move(Games, Games + " moved");
        Assert.Null(memory.Load());
    }

    /// <summary>The program is for every libretro frontend: none of its texts, or of the launcher's about its list, names one.</summary>
    [Theory]
    [InlineData("Texts.resx")]
    [InlineData("Texts.pt-BR.resx")]
    public void NoTextNamesOneFrontend(string file)
    {
        var texts = XDocument.Load(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", "Localization", file)).Root!.Elements("data")
            .Where(text => ((string)text.Attribute("name")!).StartsWith("Libretro", StringComparison.Ordinal)
                || ((string)text.Attribute("name")!).StartsWith("RetroArch", StringComparison.Ordinal)).Select(text => text.Value).ToList();
        Assert.True(texts.Count > 20);
        Assert.DoesNotContain([.. texts, Program.Usage], text => text.Contains("retroarch", StringComparison.OrdinalIgnoreCase));
    }

    private static string[] Texts(Window window)
    {
        return window.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text ?? "").ToArray();
    }

    private static void Run(Task work)
    {
        while (!work.IsCompleted)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Yield();
        }

        work.GetAwaiter().GetResult();
        Draw();
    }

    private static void Draw()
    {
        for (int i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private string Package(string contentId = PkgInstallTests.ContentId)
    {
        string package = Path.Combine(_root, contentId + ".pkg");
        File.WriteAllBytes(package, PkgFixture.Build(contentId, PackageTitle, ("eboot.bin", new byte[1000])));
        return package;
    }

    private string Archive(string name)
    {
        string archive = Path.Combine(_root, name);
        SyntheticTitle.WriteVpk(archive);
        return archive;
    }

    /// <summary>An add-on in an archive: it has no program.</summary>
    private string AddOn()
    {
        string archive = Path.Combine(_root, "add-on.vpk"), sfo = Path.Combine(_root, "param.sfo");
        DesktopLogicTests.WriteSfo(sfo, ("CATEGORY", "ac"), ("CONTENT_ID", "EP0001-PCSE00000_00-ADDON00000000001"), ("TITLE", "Add-on"), ("TITLE_ID", "PCSE00000"));
        using System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create, Encoding.UTF8);
        System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, sfo, "sce_sys/param.sfo");
        return archive;
    }
}
