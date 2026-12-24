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
    /// is set; keeps the Range header of each request, counts the bytes it sent and the bytes the client read of each
    /// answer.</summary>
    private sealed class Server(byte[] body, bool ranges = true) : HttpMessageHandler
    {
        public byte[] Body { get; set; } = body;
        public bool Ranges { get; } = ranges;
        public List<string?> Requests { get; } = [];
        public long BytesSent { get; private set; }

        /// <summary>The bytes the client read of each answer, by request.</summary>
        public List<long> BytesRead { get; } = [];

        /// <summary>Answers a ranged request with the whole file as a 206 that claims it (a range larger than asked).</summary>
        public bool WholeRanges { get; init; }

        /// <summary>The answer to a ranged request instead of the range (416, 403...).</summary>
        public HttpStatusCode? RangeStatus { get; init; }

        /// <summary>Whether the answers say their length (Content-Length).</summary>
        public bool WithLength { get; init; } = true;

        /// <summary>Called on every read of an answer, with the request's index.</summary>
        public Action<int>? OnRead { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RangeHeaderValue? range = request.Headers.Range;
            Requests.Add(range?.ToString());
            BytesRead.Add(0);
            int index = Requests.Count - 1;
            if (range != null && RangeStatus is { } status)
            {
                return Task.FromResult(new HttpResponseMessage(status) { Content = new ByteArrayContent([]) });
            }

            if (range != null && WholeRanges)
            {
                BytesSent += Body.Length;
                var whole = new CountedContent(this, index, Body, WithLength);
                whole.Headers.ContentRange = new ContentRangeHeaderValue(0, Body.Length - 1, Body.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = whole });
            }

            if (Ranges && range?.Ranges.Count == 1 && range.Ranges.First() is { From: { } from } item)
            {
                long last = Math.Min(item.To ?? Body.Length - 1, Body.Length - 1);
                byte[] part = Body[(int)from..(int)(last + 1)];
                BytesSent += part.Length;
                var content = new CountedContent(this, index, part, WithLength);
                content.Headers.ContentRange = new ContentRangeHeaderValue(from, last, Body.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
            }

            BytesSent += Body.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new CountedContent(this, index, Body, WithLength) });
        }

        /// <summary>An answer whose reads are counted in <see cref="BytesRead"/>.</summary>
        private sealed class CountedContent(Server server, int index, byte[] data, bool withLength) : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
                SerializeToStreamAsync(stream, context, CancellationToken.None);

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            {
                await using Stream source = new CountedStream(server, index, data);
                await source.CopyToAsync(stream, cancellationToken);
            }

            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new CountedStream(server, index, data));

            protected override bool TryComputeLength(out long length)
            {
                length = data.Length;
                return withLength;
            }
        }

        /// <summary>A read-only stream over <paramref name="data"/> that counts what is read of it.</summary>
        private sealed class CountedStream(Server server, int index, byte[] data) : Stream
        {
            private readonly MemoryStream _inner = new(data, writable: false);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

            public override int Read(Span<byte> buffer)
            {
                server.OnRead?.Invoke(index);
                int count = _inner.Read(buffer);
                server.BytesRead[index] += count;
                return count;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                server.OnRead?.Invoke(index);
                cancellationToken.ThrowIfCancellationRequested();
                int count = _inner.Read(buffer.Span);
                server.BytesRead[index] += count;
                return ValueTask.FromResult(count);
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }

    private static byte[] OfficialTheme(int imageBytes = ImageBytes) =>
        PkgFixture.BuildTheme(ContentId, ("theme.xml", Encoding.UTF8.GetBytes(ThemeXml)), ("home.png", new byte[imageBytes]));

    /// <summary>Installs from <paramref name="server"/>; <paramref name="asked"/> gets the titles the user was told are
    /// installed already, answered with <paramref name="again"/>.</summary>
    private async Task<string> Install(Server server, List<string> asked, bool again = false, Func<byte[]?>? developerKey = null,
        CancellationToken cancellationToken = default)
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
            cancellationToken: cancellationToken, developerKey: developerKey ?? (() => null));
    }

    /// <summary>How much of a link the check before the download reads (ThemeLink.HeadBytes).</summary>
    private const int HeadBytes = 64 * 1024;

    private string Image => FirmwareLayout.Themes.Host(_root, ThemeId, "home.png");

    /// <summary>Installs the official theme once and marks its image with an old time, to see whether it is installed
    /// again.</summary>
    private async Task<DateTime> InstallOnce()
    {
        await Install(new Server(OfficialTheme()), []);
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Image, old);
        _log.Clear();
        return old;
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

    [Fact]
    public async Task AServerThatIgnoresRangesAsksBeforeDownloadingAnInstalledTheme()
    {
        DateTime old = await InstallOnce();
        var server = new Server(OfficialTheme(), ranges: false);
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Equal(["Theme"], asked); // told before the download, as with a range
        Assert.Single(server.Requests);
        Assert.True(server.BytesRead[0] <= HeadBytes + 1, $"{server.BytesRead[0]} bytes read of the whole answer");
        Assert.Equal(old, File.GetLastWriteTimeUtc(Image)); // nothing installed again
        Assert.Contains(_log, line => line.StartsWith("theme-link: already installed title=Theme", StringComparison.Ordinal)
                                      && line.EndsWith("skipped-download (200)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerThatIgnoresRangesStillInstallsWhenAskedAgain()
    {
        DateTime old = await InstallOnce();
        byte[] theme = OfficialTheme();
        var server = new Server(theme, ranges: false);
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked, again: true));
        Assert.Equal(["Theme"], asked);
        Assert.Single(server.Requests); // the part read for the check and the rest come from the same answer
        Assert.Equal(theme.Length, server.BytesRead[0]); // read once, nothing twice
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(Image));
        Assert.Equal(ImageBytes, new FileInfo(Image).Length);
    }

    [Fact]
    public async Task ANewThemeFromAServerThatIgnoresRangesDownloadsOnceWithoutAQuestion()
    {
        byte[] theme = OfficialTheme();
        var server = new Server(theme, ranges: false);
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Empty(asked);
        Assert.Single(server.Requests);
        Assert.Equal(theme.Length, server.BytesRead[0]);
        Assert.Equal(ImageBytes, new FileInfo(Image).Length);
    }

    [Fact]
    public async Task AServerThatIgnoresRangesWithoutALengthDownloadsAsBefore()
    {
        // without a length the part read cannot be checked against the package: no question, the download decides
        DateTime old = await InstallOnce();
        var server = new Server(OfficialTheme(), ranges: false) { WithLength = false };
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Empty(asked);
        Assert.Single(server.Requests);
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(Image));
    }

    [Fact]
    public async Task ARangeAnswerLargerThanTheHeadReadsAtMostHeadBytesPlusOne()
    {
        await InstallOnce();
        var server = new Server(OfficialTheme(2_000_000)) { WholeRanges = true };
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Empty(asked); // not the part asked: the full download decides, as before
        Assert.Equal(2, server.Requests.Count);
        Assert.True(server.BytesRead[0] <= HeadBytes + 1, $"{server.BytesRead[0]} bytes read of the ranged answer");
        Assert.Equal(1, FullDownloads(server));
        Assert.Equal(2_000_000, new FileInfo(Image).Length);
    }

    [Fact]
    public async Task AHeadCheckLogSaysWhichPathRan()
    {
        await InstallOnce();
        await Install(new Server(OfficialTheme()), []);
        Assert.Contains(_log, line => line.StartsWith("theme-link: head check (range)", StringComparison.Ordinal));

        _log.Clear();
        await Install(new Server(OfficialTheme(), ranges: false), []);
        Assert.Contains(_log, line => line.StartsWith("theme-link: head check (200)", StringComparison.Ordinal));

        _log.Clear();
        await Install(new Server(OfficialTheme()) { RangeStatus = HttpStatusCode.Forbidden }, []);
        Assert.Contains(_log, line => line.StartsWith("theme-link: head check (fallback: answered 403)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task ARefusedHeadCheckFallsBackToTheWholeDownload(HttpStatusCode status)
    {
        DateTime old = await InstallOnce();
        var server = new Server(OfficialTheme()) { RangeStatus = status };
        var asked = new List<string>();
        Assert.Equal("Theme", await Install(server, asked));
        Assert.Empty(asked);
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(1, FullDownloads(server));
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(Image));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingDuringTheHeadCheckDownloadsNothing(bool ranges)
    {
        DateTime old = await InstallOnce();
        using var cancel = new CancellationTokenSource();
        var server = new Server(OfficialTheme(), ranges) { OnRead = _ => cancel.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Install(server, [], cancellationToken: cancel.Token));
        Assert.Single(server.Requests); // no full download after the cancel
        Assert.Equal(old, File.GetLastWriteTimeUtc(Image));
    }
}
