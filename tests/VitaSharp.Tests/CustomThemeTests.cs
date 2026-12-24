using SQLitePCL;
using VitaSharp.Core.Capture;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;
using VitaSharp.Desktop.Launcher.Ui;

namespace VitaSharp.Tests;

/// <summary>
/// Community themes (a folder with theme.xml, images and sounds, no PFS and no licence): installed in ux0:customtheme,
/// registered in the shell's tbl_theme when the shell starts, refused with a clear message when they are not a theme or
/// point outside their folder. The theme is made here.
/// </summary>
[Collection("language")]
public sealed class CustomThemeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-theme-").FullName;
    private readonly string _language = Loc.Culture.Name;

    public CustomThemeTests() => Loc.SetLanguage(Loc.English);

    private string FsRoot => Path.Combine(_root, "fs");

    public void Dispose()
    {
        Loc.SetLanguage(_language);
        Directory.Delete(_root, true);
    }

    private string MakeTheme(string image = "home\\page1.png", string name = "My Theme")
    {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(folder, "home"));
        CapturePng.Write(Path.Combine(folder, "home", "page1.png"), new byte[16 * 8 * 4], 16, 8);
        File.WriteAllText(Path.Combine(folder, "theme.xml"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <theme format-ver="01.00" package="0">
              <HomeProperty><m_bgParam><BackgroundParam><m_imageFilePath>{image}</m_imageFilePath></BackgroundParam></m_bgParam></HomeProperty>
              <InfomationProperty>
                <m_contentVer>01.20</m_contentVer>
                <m_title><m_default>Blue</m_default></m_title>
                <m_provider><m_default>Tests</m_default></m_provider>
                <m_homePreviewFilePath>home\page1.png</m_homePreviewFilePath>
              </InfomationProperty>
            </theme>
            """);
        return folder;
    }

    internal static void MakeShellDatabase(string fsRoot)
    {
        string path = FirmwareLayout.ShellDatabase.Host(fsRoot, FirmwareLayout.ShellAppDatabase);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string languages = string.Concat(Enumerable.Range(0, 26).Select(i => $",title{i} BLOB,provider{i} BLOB"));
        Batteries_V2.Init();
        Assert.Equal(raw.SQLITE_OK, raw.sqlite3_open(path, out sqlite3 database));
        using (database)
        {
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_exec(database, "CREATE TABLE tbl_theme(id TEXT PRIMARY KEY NOT NULL,packageImageFilePath TEXT,homePreviewFilePath TEXT,"
                + "startPreviewFilePath TEXT,contentVer INTEGER,lastModifiedTime TEXT,size INTEGER,type INTEGER,titleDefault BLOB,providerDefault BLOB" + languages + ")"));
        }
    }

    [Fact]
    public void InstallsWhereTheShellReadsItWithoutMountOrLicence()
    {
        string source = MakeTheme();
        Assert.Equal("Blue", CustomTheme.Install(source, FsRoot).Title);

        // the shell opens ux0:customtheme/<name> like any file, with no theme mount
        var vfs = new Vfs(FsRoot);
        string? xml = vfs.Resolve("ux0:customtheme/My_Theme/theme.xml");
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, "theme.xml")), File.ReadAllBytes(xml!));
        Assert.True(File.Exists(vfs.Resolve("ux0:customtheme/My_Theme/home/page1.png")));
        Assert.False(Directory.Exists(FirmwareLayout.Themes.Host(FsRoot)));
        Assert.False(Directory.Exists(FirmwareLayout.ThemeLicenses.Host(FsRoot)));

        // again, over itself and from the installed folder: one copy, nothing left behind
        CustomTheme.Install(source, FsRoot);
        CustomTheme.Install(CustomTheme.Destination(source, FsRoot), FsRoot);
        Assert.Single(Directory.GetFileSystemEntries(FirmwareLayout.CustomThemes.Host(FsRoot)));
    }

    [Fact]
    public void AFolderWithoutAValidThemeXmlIsRefusedWithAClearMessage()
    {
        string folder = MakeTheme();
        File.Delete(Path.Combine(folder, "theme.xml"));
        Assert.Contains("no theme.xml", Refusal(folder));
        File.WriteAllText(Path.Combine(folder, "theme.xml"), "<theme><broken></theme>");
        Assert.Contains("not valid", Refusal(folder));
        File.WriteAllText(Path.Combine(folder, "theme.xml"), "<package/>");
        Assert.Contains("does not describe", Refusal(folder));
    }

    [Theory]
    [InlineData("..\\secret.png")]
    [InlineData("home/../../secret.png")]
    [InlineData("/etc/secret.png")]
    [InlineData("ux0:data/secret.png")]
    public void PathsOutsideTheThemeAreRefused(string image) => Assert.Contains(image, Refusal(MakeTheme(image)));

    /// <summary>The start screen's element is m_filePath, not ...FilePath: it is checked too.</summary>
    [Fact]
    public void AStartScreenOutsideTheThemeIsRefused()
    {
        string theme = MakeTheme();
        string xml = Path.Combine(theme, "theme.xml");
        File.WriteAllText(xml, File.ReadAllText(xml).Replace("</theme>", "<StartScreenProperty><m_filePath>../secret.png</m_filePath></StartScreenProperty></theme>", StringComparison.Ordinal));
        Assert.Contains("../secret.png", Refusal(theme));
    }

    [Theory]
    [InlineData("sce_pfs")]
    [InlineData("sce_sys/package")]
    public void AnOfficialThemeIsSentToItsPackageAndLicence(string folder)
    {
        string theme = MakeTheme();
        Directory.CreateDirectory(Path.Combine(theme, folder));
        Assert.Contains("license", Refusal(theme));
    }

    /// <summary>The log (and the F8 capture's log) says where an installed theme went.</summary>
    [Fact]
    public void TheInstallationLogsWhereACustomThemeWent()
    {
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => CustomTheme.Install(MakeTheme(), FsRoot));
        Assert.Contains(lines, line => line.StartsWith("theme: installed custom", StringComparison.Ordinal)
            && line.Contains("ux0:customtheme/My_Theme", StringComparison.Ordinal));
    }

    private string Refusal(string folder)
    {
        string message = Assert.Throws<InvalidDataException>(() => CustomTheme.Install(folder, FsRoot)).Message;
        Assert.False(Directory.Exists(FirmwareLayout.CustomThemes.Host(FsRoot)), "nothing is installed");
        return message;
    }

    [Fact]
    public void TheShellsStartRegistersNewThemesAndForgetsRemovedOnes()
    {
        CustomTheme.Install(MakeTheme(), FsRoot);
        Assert.Equal(0, CustomTheme.Sync(FsRoot)); // the shell never ran: no database to write
        MakeShellDatabase(FsRoot);
        Assert.Equal(1, CustomTheme.Sync(FsRoot));
        Assert.Equal(0, CustomTheme.Sync(FsRoot));
        Assert.Equal(["ux0:customtheme/My_Theme"], CustomTheme.RegisteredIds(FsRoot)!);

        Directory.Delete(FirmwareLayout.CustomThemes.Host(FsRoot, "My_Theme"), true);
        Assert.Equal(1, CustomTheme.Sync(FsRoot));
        Assert.Empty(CustomTheme.RegisteredIds(FsRoot)!);
    }

    /// <summary>FW 3.74 shell.self writes the theme's row when it installs one: so does an installation here, with no
    /// shell start in between.</summary>
    [Fact]
    public void AnInstalledThemeIsListedAtOnce()
    {
        MakeShellDatabase(FsRoot);
        CustomTheme.Install(MakeTheme(), FsRoot);
        Assert.Equal(["ux0:customtheme/My_Theme"], CustomTheme.RegisteredIds(FsRoot)!);
    }

    /// <summary>The Vita System runs on the data folder, in another process of the emulator: it holds the file
    /// .vitasharp-shell.lock open. The theme is installed; its row waits for the next start.</summary>
    [Fact]
    public void AnInstallationDoesNotWriteTheDatabaseOfARunningVitaSystem()
    {
        MakeShellDatabase(FsRoot);
        string database = FirmwareLayout.ShellDatabase.Host(FsRoot, FirmwareLayout.ShellAppDatabase);
        byte[] before = File.ReadAllBytes(database);
        using (new FileStream(Path.Combine(FsRoot, ".vitasharp-shell.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            CustomTheme.Install(MakeTheme(), FsRoot);
            Assert.True(File.Exists(FirmwareLayout.CustomThemes.Host(FsRoot, "My_Theme", "theme.xml")));
            Assert.Equal(before, File.ReadAllBytes(database));
        }

        Assert.Equal(1, CustomTheme.Sync(FsRoot));
    }

    [Fact]
    public void WithoutTheShellsDatabaseTheLogSaysNothingWasListed()
    {
        CustomTheme.Install(MakeTheme(), FsRoot);
        var log = new List<string>();
        Assert.Equal(0, CustomTheme.Sync(FsRoot, log.Add));
        Assert.Contains(log, line => line.Contains("no app.db", StringComparison.Ordinal));
        Assert.False(File.Exists(FirmwareLayout.ShellDatabase.Host(FsRoot, FirmwareLayout.ShellAppDatabase)), "the shell makes its database");
    }

    [Theory]
    [InlineData("en", "close the Vita System")]
    [InlineData("pt-BR", "fechar o Sistema do Vita")]
    public void AThemeNotListedYetAsksForTheVitaSystemToBeOpenedAgain(string language, string text)
    {
        Loc.SetLanguage(language);
        string message = Loc.Format("InstalledThemeRestart", "Blue");
        Assert.Contains(text, message);
        Assert.Contains("Blue", message);
    }

    [Fact]
    public void TheCaptureListsInstalledThemesAndTheActiveOne()
    {
        Assert.Equal(["installed themes: none"], SystemTheme.InstalledLines(FsRoot));
        CustomTheme.Install(MakeTheme(), FsRoot);
        Directory.CreateDirectory(FirmwareLayout.Themes.Host(FsRoot, "EP0001-TEST"));
        MakeShellDatabase(FsRoot);
        CustomTheme.Sync(FsRoot);
        Assert.Equal(
            ["installed theme: EP0001-TEST, official, folder ux0:theme/EP0001-TEST, theme.xml MISSING, in the shell's list: NO",
             "installed theme: My_Theme, custom, folder ux0:customtheme/My_Theme, theme.xml present, in the shell's list: yes, from folder"],
            SystemTheme.InstalledLines(FsRoot));

        var registry = Registry.Open(FsRoot);
        registry.Define(SystemTheme.CurrentThemeKey, Registry.KeyType.Str, 0x100);
        Assert.True(registry.Set("/CONFIG/THEME/", "current_theme", "ux0:customtheme/My_Theme\0"u8));
        Assert.Equal("theme: custom My_Theme, folder ux0:customtheme/My_Theme, theme.xml present, from folder, images home/page1.png 16x8 RGBA", SystemTheme.CaptureLine(registry, FsRoot));
    }

    /// <summary>The F8 capture says how each image of the applied theme is stored: what tells a 256-colour image from an RGB one.</summary>
    [Theory]
    [InlineData(8, 2, "RGB", false)]
    [InlineData(8, 3, "256 colours", true)]
    [InlineData(4, 3, "16 colours", true)]
    [InlineData(8, 6, "RGBA", false)]
    public void TheCaptureSaysHowTheImagesOfAThemeAreStored(byte depth, byte colorType, string kind, bool indexed)
    {
        string folder = MakeTheme(name: "Kinds");
        byte[] header = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R',
            0, 0, 3, 0xC0, 0, 0, 2, 0, depth, colorType];
        File.WriteAllBytes(Path.Combine(folder, "home", "page1.png"), header);
        ThemeImage image = Assert.Single(ThemeImage.Read(folder));
        Assert.Equal("home/page1.png 960x512 " + kind, image.ToString());
        Assert.Equal(indexed, image.IsIndexed);
        Assert.Equal(", images home/page1.png 960x512 " + kind, ThemeImage.Describe(folder));

        File.WriteAllBytes(Path.Combine(folder, "home", "page1.png"), header[..20]);
        Assert.Equal("", ThemeImage.Describe(folder));
    }

    /// <summary>FW 3.74's shell shows a background of 256 colours and refuses the same one in RGB (0x80AF2200): installing warns,
    /// and installs. The previews are shown in any format, so they are not in the warning.</summary>
    [Theory]
    [InlineData(2, "back.png, start.png")]
    [InlineData(6, "back.png, start.png")]
    [InlineData(3, null)]
    public void InstallingWarnsAboutBackgroundsThatAreNotIn256Colors(byte colorType, string? named)
    {
        string folder = MakeTheme(name: "Backgrounds");
        File.WriteAllText(Path.Combine(folder, "theme.xml"), """
            <theme format-ver="01.00" package="0">
              <HomeProperty><m_bgParam><BackgroundParam><m_imageFilePath>back.png</m_imageFilePath><m_thumbnailFilePath>small.png</m_thumbnailFilePath></BackgroundParam></m_bgParam></HomeProperty>
              <StartScreenProperty><m_filePath>start.png</m_filePath></StartScreenProperty>
              <InfomationProperty><m_homePreviewFilePath>preview.png</m_homePreviewFilePath></InfomationProperty>
            </theme>
            """);
        foreach ((string file, byte type) in new[] { ("back.png", colorType), ("start.png", colorType), ("small.png", (byte)2), ("preview.png", (byte)2) })
        {
            File.WriteAllBytes(Path.Combine(folder, file), [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13,
                (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 3, 0xC0, 0, 0, 2, 0, 8, type]);
        }

        CustomTheme.Install(folder, FsRoot);
        string? warning = ThemeImage.InstallWarning(CustomTheme.Destination(folder, FsRoot));
        Assert.Equal(named == null ? null : Loc.Format("ThemeImagesNeed256Colors", named), warning);
    }

    [Theory]
    [InlineData("en", "PS Vita theme")]
    [InlineData("pt-BR", "Tema de PS Vita")]
    public void TheLicenceDialogSaysThePackageIsATheme(string language, string kind)
    {
        Loc.SetLanguage(language);
        Assert.Contains(kind, Strings.PkgNeedsLicense(new PkgInfo(PkgKind.VitaTheme, "EP0001-TEST", "PCSE00000", "Blue")), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Blue", Strings.InstalledTheme("Blue"));
    }
}
