using System.Net;
using System.Net.Http.Headers;
using System.Text;
using VitaSharp.Core.Io;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// "Theme by link" with the theme installed already: the package's header is read with a byte range, and the same
/// version with the same files is not downloaded again; the user is told and decides. A server without ranges, a new
/// theme and another version download as before.
/// </summary>
public sealed class ThemeLinkAlreadyInstalledTests : IDisposable
{
    // the fake licence of ZrifTests (content ID EP0001-PCSE00000_00-0000000000000001), as ThemeLinkTests
    private const string License = "KO5ifR1dg/Fh7nENQDbVAGy/ASowxOc/AUEhYRFRMXEJSSlpGVk5+dEYH9wAAJu/CQk=";
    private const string ContentId = "EP0001-PCSE00000_00-0000000000000001", ThemeId = "PCSE00000-0000000000000001";
    private const string ThemeXml = """
        <theme format-ver="01.00" package="0"><InfomationProperty><m_title><m_default>Blue</m_default></m_title>
        <m_homePreviewFilePath>home.png</m_homePreviewFilePath></InfomationProperty></theme>
        """;

    /// <summary>A file large enough that a byte range of the header is a small part of the package.</summary>
    private const int ImageBytes = 300_000;

    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-link-installed-").FullName;
    private readonly List<string> _log = [];

    public void Dispose() => Directory.Delete(_root, true);

    /// <summary>Answers every request with <see cref="Body"/>, a byte range of it when asked and <see cref="Ranges"/>
    /// is set; keeps the Range header of each request and counts the bytes it sent.</summary>
    private sealed class Server(byte[] body, bool ranges = true) : HttpMessageHandler
    {
        public byte[] Body { get; set; } = body;
        public bool Ranges { get; } = ranges;
        public List<string?> Requests { get; } = [];
        public long BytesSent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RangeHeaderValue? range = request.Headers.Range;
            Requests.Add(range?.ToString());
            if (Ranges && range?.Ranges.Count == 1 && range.Ranges.First() is { From: { } from } item)
            {
                long last = Math.Min(item.To ?? Body.Length - 1, Body.Length - 1);
                byte[] part = Body[(int)from..(int)(last + 1)];
                BytesSent += part.Length;
                var content = new ByteArrayContent(part);
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, last, Body.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
            }

            BytesSent += Body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) });
        }
    }

    private static byte[] OfficialTheme(int imageBytes = ImageBytes) =>
        PkgFixture.BuildTheme(ContentId, ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml)), ("home.png", new byte[imageBytes]));

    /// <summary>Installs from <paramref name="server"/>; <paramref name="asked"/> gets the titles the user was told are
    /// installed already, answered with <paramref name="again"/>.</summary>
    private async Task<string> Install(Server server, List<string> asked, bool again = false, Func<byte[]?>? developerKey = null)
    {
        using var http = new HttpClient(server);
        var questions = new ThemeLinkQuestions
        {
            License = (_, _) => Task.FromResult<string?>(License),
            Replace = _ => Task.FromResult(true),
            AlreadyInstalled = title =>
            {
                asked.Add(title);
                return Task.FromResult(again);
            },
        };
        return await ThemeLink.InstallAsync(http, new Uri("http://127.0.0.1/themes/Blue.pkg"), _root, questions, _log.Add,
            developerKey: developerKey ?? (() => null));
    }

    private static int FullDownloads(Server server) => server.Requests.Count(range => range == null);

    [Fact]
    public async Task AnInstalledOfficialThemeIsNotDownloadedAgain()
    {
        var first = new Server(OfficialTheme());
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(first, asked));
        Assert.Empty(asked); // a new theme: nothing to tell

        var second = new Server(OfficialTheme());
        _log.Clear();
        Assert.Equal("Theme", await Install(second, asked));
        Assert.Equal(["Theme"], asked);
        Assert.Equal(0, FullDownloads(second));
        Assert.True(second.BytesSent < ImageBytes, $"{second.BytesSent} bytes sent for the header");
        Assert.Contains(_log, line => line.StartsWith("theme-link: already installed title=Theme", StringComparison.Ordinal)
                                      && line.EndsWith("skipped-download (range)", StringComparison.Ordinal));
        Assert.True(File.Exists(FirmwareLayout.Themes.Host(_root, ThemeId, "theme.xml")));
    }

    [Fact]
    public async Task AnInstalledDeveloperThemeIsNotDownloadedAgain()
    {
        // a community theme made with the SDK's tools, the package the user installs most
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme(files: [("theme.xml", Encoding.UTF8.GetBytes(DeveloperPkgTests.ThemeXml)),
            ("home.png", new byte[ImageBytes])]);
        var asked = new List<string>();
        Assert.Equal("Dev", await Install(new Server(package.Bytes), asked, developerKey: () => package.Key));
        Assert.Empty(asked);

        var second = new Server(package.Bytes);
        Assert.Equal("Dev", await Install(second, asked, developerKey: () => package.Key));
        Assert.Equal(["Dev"], asked);
        Assert.Equal(0, FullDownloads(second));
        Assert.True(second.BytesSent < ImageBytes, $"{second.BytesSent} bytes sent for the header");
    }

    [Fact]
    public async Task AskingToInstallAgainDownloadsAndInstalls()
    {
        var asked = new List<string>();
        await Install(new Server(OfficialTheme()), asked);
        string image = FirmwareLayout.Themes.Host(_root, ThemeId, "home.png");
        File.WriteAllBytes(image, new byte[ImageBytes]); // same size: still "the same files"
        File.SetLastWriteTimeUtc(image, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var second = new Server(OfficialTheme());
        Assert.Equal("Theme", await Install(second, asked, again: true));
        Assert.Equal(["Theme"], asked);
        Assert.Equal(1, FullDownloads(second));
        Assert.NotEqual(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(image)); // installed again
    }

    [Fact]
    public async Task ANewThemeDownloadsAndInstallsWithoutAQuestion()
    {
        var server = new Server(OfficialTheme());
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Empty(asked);
        Assert.Equal(1, FullDownloads(server));
        Assert.Equal(ImageBytes, new FileInfo(FirmwareLayout.Themes.Host(_root, ThemeId, "home.png")).Length);
    }

    [Fact]
    public async Task AnotherVersionOfTheInstalledThemeDownloads()
    {
        var asked = new List<string>();
        await Install(new Server(OfficialTheme()), asked);

        // other files: a different size
        var other = new Server(OfficialTheme(ImageBytes + 16));
        await Install(other, asked);
        Assert.Empty(asked);
        Assert.Equal(1, FullDownloads(other));
        Assert.Equal(ImageBytes + 16, new FileInfo(FirmwareLayout.Themes.Host(_root, ThemeId, "home.png")).Length);

        // another version in the installed param.sfo
        File.WriteAllBytes(FirmwareLayout.Themes.Host(_root, ThemeId, "sce_sys/param.sfo"),
            PkgFixture.Sfo(("CATEGORY", "ac"), ("CONTENT_ID", ContentId), ("TITLE", "Theme"), ("APP_VER", "02.00")));
        var newer = new Server(OfficialTheme(ImageBytes + 16));
        await Install(newer, asked);
        Assert.Empty(asked);
        Assert.Equal(1, FullDownloads(newer));
    }

    [Fact]
    public async Task AServerWithoutRangesDownloadsOnceAsBefore()
    {
        var server = new Server(OfficialTheme(), ranges: false);
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Single(server.Requests); // the whole answer to the header's request is the download
        Assert.Equal(ImageBytes, new FileInfo(FirmwareLayout.Themes.Host(_root, ThemeId, "home.png")).Length);
    }

    [Fact]
    public async Task AZipIsDownloadedAsBefore()
    {
        byte[] zip;
        using (var stream = new MemoryStream())
        {
            using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using Stream entry = archive.CreateEntry("theme.xml").Open();
                entry.Write(Encoding.UTF8.GetBytes(ThemeXml));
            }

            zip = stream.ToArray();
        }

        var asked = new List<string>();
        Assert.Equal("Blue", await Install(new Server(zip), asked));
        Assert.Empty(asked);
        Assert.True(File.Exists(FirmwareLayout.CustomThemes.Host(_root, "Blue", "theme.xml")));
    }
}
