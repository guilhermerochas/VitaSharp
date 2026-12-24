using System.Text;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The folder of an official theme (a dump: theme.xml, sce_sys/param.sfo of an additional content "ac" with the theme's
/// content ID, sce_sys/package/work.bin, and the files stored as a PFS image or already decrypted) installs where the
/// firmware keeps an official theme, as its .pkg does (<see cref="PkgInstaller"/>): the files in
/// ux0:theme/&lt;TITLEID-LABEL&gt; (the only form of name SceAppMgr mounts), decrypted, and the licence in
/// ux0:license/theme/&lt;id&gt;/ with the name SceNpDrm opens. Before, the folder was refused ("install its .pkg"), so a
/// theme the user's Vita installs from its dump could not be installed at all. A folder with a PFS image or a package
/// folder but nothing that says which official theme it is stays refused, and a community theme still goes to
/// ux0:customtheme (<see cref="CustomThemeTests"/>).
/// </summary>
[Collection("language")]
public sealed class OfficialThemeFolderTests : IDisposable
{
    private const string ContentId = "EP0001-PCSE00787_00-0000000000000007";
    private const string ThemeId = "PCSE00787-0000000000000007";
    private static readonly byte[] s_titleKey = Encoding.ASCII.GetBytes("official-theme-k");

    private static readonly byte[] s_themeXml = Encoding.UTF8.GetBytes("""
        <?xml version="1.0" encoding="utf-8"?>
        <theme format-ver="01.00" package="1">
          <HomeProperty><m_bgParam><BackgroundParam><m_imageFilePath>home\page1.png</m_imageFilePath></BackgroundParam></m_bgParam></HomeProperty>
          <InfomationProperty>
            <m_contentVer>01.00</m_contentVer>
            <m_title><m_default>Official Blue</m_default></m_title>
            <m_provider><m_default>Tests</m_default></m_provider>
          </InfomationProperty>
        </theme>
        """);

    private static readonly byte[] s_page = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-official-theme-").FullName;
    private readonly string _language = Loc.Culture.Name;

    public OfficialThemeFolderTests() => Loc.SetLanguage(Loc.English);

    private string FsRoot => Path.Combine(_root, "fs");

    public void Dispose()
    {
        Loc.SetLanguage(_language);
        Directory.Delete(_root, true);
    }

    /// <summary>A theme licence (work.bin / .rif): the content ID at 0x10, the title key at 0x50.</summary>
    private static byte[] License()
    {
        byte[] license = new byte[0x200];
        Encoding.ASCII.GetBytes(ContentId).CopyTo(license, 0x10);
        s_titleKey.CopyTo(license, 0x50);
        return license;
    }

    /// <summary>The dump of the theme: with <paramref name="pfs"/> theme.xml and the image are a PFS image encrypted with
    /// the licence's key, otherwise they are already decrypted.</summary>
    private string Dump(bool pfs, bool withParamSfo = true, bool withWorkBin = true)
    {
        string folder = Path.Combine(_root, "dump-" + Guid.NewGuid().ToString("N"));
        if (pfs)
        {
            PfsImageBuilder.Write(folder, s_titleKey,
            [
                new PfsImageBuilder.Entry("theme.xml", s_themeXml, true),
                new PfsImageBuilder.Entry("home/page1.png", s_page, true),
            ]);
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(folder, "home"));
            File.WriteAllBytes(Path.Combine(folder, "theme.xml"), s_themeXml);
            File.WriteAllBytes(Path.Combine(folder, "home", "page1.png"), s_page);
        }

        Directory.CreateDirectory(Path.Combine(folder, "sce_sys", "package"));
        if (withParamSfo)
        {
            File.WriteAllBytes(Path.Combine(folder, "sce_sys", "param.sfo"), SfoWriter.Make("PCSE00787", "ac", "Official Blue", ContentId));
        }

        if (withWorkBin)
        {
            File.WriteAllBytes(Path.Combine(folder, "sce_sys", "package", "work.bin"), License());
        }

        return folder;
    }

    private void AssertInstalledAsTheFirmwareKeepsIt()
    {
        string installed = FirmwareLayout.Themes.Host(FsRoot, ThemeId);
        Assert.Equal(s_themeXml, File.ReadAllBytes(Path.Combine(installed, "theme.xml")));
        Assert.Equal(s_page, File.ReadAllBytes(Path.Combine(installed, "home", "page1.png")));
        Assert.False(Directory.Exists(Path.Combine(installed, "sce_pfs")), "the PFS image's tables were installed");
        Assert.Equal(License(), File.ReadAllBytes(FirmwareLayout.ThemeLicenses.Host(FsRoot, ThemeId, PkgInstaller.AccountRifName)));
        Assert.False(Directory.Exists(FirmwareLayout.CustomThemes.Host(FsRoot)), "an official theme went to ux0:customtheme");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFolderOfAnOfficialThemeInstallsInUx0ThemeWithItsLicence(bool pfs)
    {
        string dump = Dump(pfs);

        Assert.Equal(FirmwareLayout.Themes.Host(FsRoot, ThemeId), CustomTheme.Destination(dump, FsRoot));
        Exception? refused = Record.Exception(() => CustomTheme.Install(dump, FsRoot));

        Assert.True(refused == null, $"the official theme was refused: {refused?.Message}");
        AssertInstalledAsTheFirmwareKeepsIt();
    }

    /// <summary>The log (and the F8 capture's log) says where the official theme and its licence went.</summary>
    [Fact]
    public void TheInstallationLogsWhereAnOfficialThemeWent()
    {
        string dump = Dump(pfs: false);
        List<string> lines = LogCapture.Lines(LogLevel.Info, () => CustomTheme.Install(dump, FsRoot));
        Assert.Contains(lines, line => line.StartsWith("theme: installed official", StringComparison.Ordinal)
            && line.Contains("ux0:theme/" + ThemeId, StringComparison.Ordinal)
            && line.Contains("ux0:license/theme/" + ThemeId, StringComparison.Ordinal));
    }

    /// <summary>A dump whose param.sfo is part of the encrypted image: the licence's content ID names the theme.</summary>
    [Fact]
    public void WithoutAReadableParamSfoTheLicenceNamesTheTheme()
    {
        string dump = Dump(pfs: false, withParamSfo: false);

        Exception? refused = Record.Exception(() => CustomTheme.Install(dump, FsRoot));

        Assert.True(refused == null, $"the official theme was refused: {refused?.Message}");
        AssertInstalledAsTheFirmwareKeepsIt();
    }

    [Fact]
    public void TheShellsStartListsTheInstalledOfficialTheme()
    {
        CustomThemeTests.MakeShellDatabase(FsRoot);
        Record.Exception(() => CustomTheme.Install(Dump(pfs: true), FsRoot));

        CustomTheme.Sync(FsRoot);

        Assert.Contains(FirmwareLayout.Themes.Guest(ThemeId), CustomTheme.RegisteredIds(FsRoot) ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnInstalledOfficialThemeIsListedAtOnce(bool pfs)
    {
        CustomThemeTests.MakeShellDatabase(FsRoot);
        CustomTheme.Install(Dump(pfs), FsRoot);
        Assert.Equal([FirmwareLayout.Themes.Guest(ThemeId)], CustomTheme.RegisteredIds(FsRoot)!);
    }

    /// <summary>The licence came after the shell had started without it: the next time the list is updated has the theme,
    /// with no new installation.</summary>
    [Fact]
    public void AThemeWhoseLicenceComesLaterIsListedTheNextTime()
    {
        CustomThemeTests.MakeShellDatabase(FsRoot);
        CustomTheme.Install(Dump(pfs: false, withWorkBin: false), FsRoot);
        Assert.Equal(0, CustomTheme.Sync(FsRoot));
        Assert.Empty(CustomTheme.RegisteredIds(FsRoot)!);

        string licence = FirmwareLayout.ThemeLicenses.Host(FsRoot, ThemeId, PkgInstaller.AccountRifName);
        Directory.CreateDirectory(Path.GetDirectoryName(licence)!);
        File.WriteAllBytes(licence, License());

        Assert.Equal(1, CustomTheme.Sync(FsRoot));
        Assert.Equal([FirmwareLayout.Themes.Guest(ThemeId)], CustomTheme.RegisteredIds(FsRoot)!);
    }

    /// <summary>Installing it again (a newer dump of the same theme) replaces the copy and keeps one.</summary>
    [Fact]
    public void InstallingItAgainReplacesTheCopy()
    {
        Record.Exception(() => CustomTheme.Install(Dump(pfs: true), FsRoot));
        Exception? again = Record.Exception(() => CustomTheme.Install(Dump(pfs: false), FsRoot));

        Assert.True(again == null, $"the official theme was refused: {again?.Message}");
        AssertInstalledAsTheFirmwareKeepsIt();
        Assert.Single(Directory.GetDirectories(FirmwareLayout.Themes.Host(FsRoot)));
    }

    /// <summary>An encrypted dump without any licence cannot be decrypted: refused with the message, nothing installed.</summary>
    [Fact]
    public void AnEncryptedDumpWithoutALicenceIsRefused()
    {
        string dump = Dump(pfs: true, withWorkBin: false);

        string message = Assert.Throws<InvalidDataException>(() => CustomTheme.Install(dump, FsRoot)).Message;

        Assert.Contains("license", message);
        Assert.False(Directory.Exists(FirmwareLayout.Themes.Host(FsRoot, ThemeId)));
        Assert.False(Directory.Exists(FirmwareLayout.CustomThemes.Host(FsRoot)));
    }
}
