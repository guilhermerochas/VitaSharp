using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// A theme installed from a link: downloaded from a server of this test, never from the internet, with themes and a
/// licence made here.
/// </summary>
[Collection("language")]
public sealed class ThemeLinkTests : IDisposable
{
    // the fake licence of ZrifTests (content ID EP0001-PCSE00000_00-0000000000000001), as AppMgrHleTests
    private const string License = "KO5ifR1dg/Fh7nENQDbVAGy/ASowxOc/AUEhYRFRMXEJSSlpGVk5+dEYH9wAAJu/CQk=";
    private const string ContentId = "EP0001-PCSE00000_00-0000000000000001", ThemeId = "PCSE00000-0000000000000001";
    private const string ThemeXml = """
        <theme format-ver="01.00" package="0"><InfomationProperty><m_title><m_default>Blue</m_default></m_title>
        <m_homePreviewFilePath>home.png</m_homePreviewFilePath></InfomationProperty></theme>
        """;

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-link-").FullName;
    private readonly string _language = Loc.Culture.Name;
    private readonly HttpClient _http = ThemeLink.CreateClient();

    public ThemeLinkTests() => Loc.SetLanguage(Loc.English);

    public void Dispose()
    {
        _http.Dispose();
        Loc.SetLanguage(_language);
        Directory.Delete(_root, true);
    }

    private static byte[] Zip(params (string Name, string Text, int Attributes)[] files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string text, int attributes) in files)
            {
                ZipArchiveEntry entry = zip.CreateEntry(name);
                entry.ExternalAttributes = attributes;
                using Stream content = entry.Open();
                content.Write(Encoding.UTF8.GetBytes(text));
            }
        }

        return stream.ToArray();
    }

    /// <summary>Serves one answer on 127.0.0.1 and installs from it.</summary>
    private async Task<string> Install(byte[] body, string? license = License, string head = "200 OK", long maxBytes = ThemeLink.MaxBytes,
        CancellationToken cancellationToken = default, int? declaredLength = null, Func<byte[]?>? developerKey = null)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(CancellationToken.None);
            NetworkStream stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[4096]);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {head}\r\nConnection: close\r\nContent-Length: {declaredLength ?? body.Length}\r\n\r\n"));
            await stream.WriteAsync(body);
        }, CancellationToken.None);
        var link = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/themes/My%20Theme.zip?user=secret");
        var questions = new ThemeLinkQuestions { License = (_, _) => Task.FromResult(license), Replace = _ => Task.FromResult(true) };
        return await ThemeLink.InstallAsync(_http, link, _root, questions, cancellationToken: cancellationToken, maxBytes: maxBytes,
            developerKey: developerKey);
    }

    private async Task<string> Refusal(byte[] body, string? license = License, string head = "200 OK", long maxBytes = ThemeLink.MaxBytes, int? declaredLength = null)
    {
        string message = (await Assert.ThrowsAsync<InvalidDataException>(() => Install(body, license, head, maxBytes, declaredLength: declaredLength))).Message;
        Assert.Empty(Directory.GetFileSystemEntries(_root)); // nothing is installed
        return message;
    }

    [Theory]
    [InlineData("", "My_Theme")]
    [InlineData("Blue Sky/", "Blue_Sky")]
    public async Task AZipInstallsAsTheThemesFolderDoes(string prefix, string installed)
    {
        Assert.Equal("Blue", await Install(Zip((prefix + "theme.xml", ThemeXml, 0), (prefix + "home.png", "image", 0))));
        Assert.Equal("image", File.ReadAllText(FirmwareLayout.CustomThemes.Host(_root, installed, "home.png")));
        Assert.Contains("from zip from a link", SystemTheme.InstalledLines(_root).Single());
        Assert.DoesNotContain("secret", SystemTheme.InstalledLines(_root).Single());
    }

    [Fact]
    public async Task AnOfficialThemeInstallsWithTheUsersLicenceAndIsInTheShellsList()
    {
        byte[] package = PkgFixture.BuildTheme(ContentId, ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml)));
        Assert.Contains("needs its license", await Refusal(package, license: null));
        Assert.Equal("Theme", await Install(package));
        Assert.True(File.Exists(FirmwareLayout.ThemeLicenses.Host(_root, ThemeId, PkgInstaller.AccountRifName)));

        CustomThemeTests.MakeShellDatabase(_root);
        Assert.Equal(1, CustomTheme.Sync(_root));
        Assert.Equal(["ux0:theme/" + ThemeId], CustomTheme.RegisteredIds(_root)!);
        Assert.Equal([$"installed theme: {ThemeId}, official, folder ux0:theme/{ThemeId}, theme.xml present, in the shell's list: yes, from pkg from a link"],
            SystemTheme.InstalledLines(_root));
        Directory.Delete(FirmwareLayout.Themes.Host(_root, ThemeId), true);
        Assert.Equal(1, CustomTheme.Sync(_root));
        Assert.Empty(CustomTheme.RegisteredIds(_root)!);
    }

    [Fact]
    public async Task AThemeFromALinkIsListedAtOnce()
    {
        CustomThemeTests.MakeShellDatabase(_root);
        await Install(Zip(("theme.xml", ThemeXml, 0), ("home.png", "image", 0)));
        Assert.Equal(["ux0:customtheme/My_Theme"], CustomTheme.RegisteredIds(_root)!);
    }

    /// <summary>The .pkg the user installs from a file, with its licence.</summary>
    [Fact]
    public void AThemePackageIsListedAtOnce()
    {
        CustomThemeTests.MakeShellDatabase(_root);
        string package = Path.Combine(_root, "theme.pkg");
        File.WriteAllBytes(package, PkgFixture.BuildTheme(ContentId, ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml))));
        PkgInstaller.Install(package, License, Path.Combine(_root, "ux0"));
        Assert.Equal(["ux0:theme/" + ThemeId], CustomTheme.RegisteredIds(_root)!);
    }

    [Fact]
    public async Task ADeveloperThemePackageInstallsWithoutAskingForALicence()
    {
        // a community theme made with the SDK's tools: SceNpDrm's key opens it, and it carries its licence
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme();
        Assert.Equal("Dev", await Install(package.Bytes, license: null, developerKey: () => package.Key));
        string themeId = FirmwareLayout.ThemeId(DeveloperPkgTests.ContentId);
        Assert.Equal(DeveloperPkgTests.ThemeXml, File.ReadAllText(FirmwareLayout.Themes.Host(_root, themeId, "theme.xml")));
        Assert.True(File.Exists(FirmwareLayout.ThemeLicenses.Host(_root, themeId, PkgInstaller.AccountRifName)));
    }

    [Theory]
    [InlineData("../evil.png")]
    [InlineData("home/..\\..\\evil.png")]
    [InlineData("/evil.png")]
    [InlineData("C:/evil.png")]
    public async Task AFileOutsideTheThemeIsRefused(string name) =>
        Assert.Contains(name, await Refusal(Zip(("theme.xml", ThemeXml, 0), (name, "x", 0))));

    [Fact]
    public async Task WhatIsNotAThemeIsRefusedWithAClearMessage()
    {
        Assert.Contains("is a link", await Refusal(Zip(("theme.xml", ThemeXml, 0), ("home.png", "/etc/passwd", unchecked((int)0xA1FF0000)))));
        Assert.Contains("no theme.xml", await Refusal(Zip(("readme.txt", "hello", 0))));
        Assert.Contains("neither a .pkg nor a .zip", await Refusal("<html>"u8.ToArray()));
        Assert.Contains("404", await Refusal([], head: "404 Not Found"));
        Assert.Contains("not an http", await Refusal([], head: "302 Found\r\nLocation: ftp://127.0.0.1/theme.zip"));
        await Refusal([], head: "302 Found\r\nLocation: file:///etc/passwd");
        Assert.Contains("download failed", await Refusal("PK"u8.ToArray(), declaredLength: 100));
        Assert.Contains("not a theme", await Refusal(PkgFixture.BuildPsm("EP0001-NPOA00001_00-0000000000000001", ("content/a", [1]))));
    }

    [Fact]
    public async Task ATooLargeThemeIsRefusedInTheDownloadAndInTheZip()
    {
        Assert.Contains("1 MB", await Refusal(new byte[(1 << 20) + 1], maxBytes: 1 << 20));
        byte[] bomb = Zip(("theme.xml", ThemeXml, 0), ("home.png", new string('0', 2 << 20), 0));
        Assert.True(bomb.Length < 1 << 20);
        Assert.Contains("1 MB", await Refusal(bomb, maxBytes: 1 << 20));
    }

    [Fact]
    public async Task CancellingInstallsNothing()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Install(Zip(("theme.xml", ThemeXml, 0)), cancellationToken: cancel.Token));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Theory]
    [InlineData("file:///C:/theme.zip")]
    [InlineData("ftp://example.org/theme.zip")]
    [InlineData("theme.zip")]
    [InlineData("")]
    public void OnlyHttpLinksAreTaken(string text) => Assert.Throws<InvalidDataException>(() => ThemeLink.Parse(text));
}
