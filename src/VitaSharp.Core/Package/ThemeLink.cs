using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using VitaSharp.Core.Io;
using VitaSharp.Core.Localization;

namespace VitaSharp.Core.Package;

/// <summary>What the user is asked while a theme is installed from a link.</summary>
public sealed class ThemeLinkQuestions
{
    /// <summary>The licence of the downloaded package (a .rif/work.bin path or a zRIF), null when the user has none.</summary>
    public required Func<string, PkgInfo, Task<string?>> License { get; init; }

    /// <summary>Whether to replace the installed theme with this title.</summary>
    public required Func<string, Task<bool>> Replace { get; init; }

    /// <summary>Told that the link's theme is installed already, the same version with the same files, before anything
    /// is downloaded; true downloads and installs it again. Null: no check before the download.</summary>
    public Func<string, Task<bool>>? AlreadyInstalled { get; init; }

    /// <summary>Told what the Vita System will not show of the theme just installed.</summary>
    public Action<string>? Warn { get; init; }

    /// <summary>Told the folder the theme was installed in (<see cref="CustomTheme.IsListed"/>).</summary>
    public Action<string>? Installed { get; init; }
}

/// <summary>
/// Installs a theme from a link the user pasted: an official theme's .pkg, by <see cref="PkgInstaller"/> with the licence
/// the user gives, or a community theme's .zip, by <see cref="CustomTheme"/>. The file is downloaded to a temporary folder
/// and what it is comes from its first bytes. Every refusal is an <see cref="InvalidDataException"/> with a message for the
/// user.
/// </summary>
public static class ThemeLink
{
    /// <summary>The largest download, and the largest theme once extracted.</summary>
    public const long MaxBytes = 256L * 1024 * 1024;

    /// <summary>The most files a theme's zip may have.</summary>
    public const int MaxFiles = 2000;

    private const int MaxRedirects = 5;

    /// <summary>How much of a link is read to tell whether its theme package is installed already: the header, the
    /// param.sfo and the list of files of a theme's package.</summary>
    private const int HeadBytes = 64 * 1024;

    /// <summary>The Unix file type bits of a zip entry's attributes, and their value for a symbolic link.</summary>
    private const int UnixTypeMask = 0xF000, UnixLink = 0xA000;

    /// <summary>The address in <paramref name="text"/>: http or https only.</summary>
    public static Uri Parse(string? text) =>
        Uri.TryCreate(text?.Trim(), UriKind.Absolute, out Uri? link) && (link.Scheme == Uri.UriSchemeHttp || link.Scheme == Uri.UriSchemeHttps)
            ? link : throw new InvalidDataException(Loc.Get("ThemeLinkInvalid"));

    /// <summary>A name for what <paramref name="link"/> gives: the file's, without the rest of the address.</summary>
    public static string Name(Uri link) => CustomTheme.SafeName(Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(link.Segments[^1])));

    /// <summary>The client of <see cref="InstallAsync"/>: it follows no redirect by itself, so each one's address is
    /// checked first.</summary>
    public static HttpClient CreateClient() => new(new HttpClientHandler { AllowAutoRedirect = false });

    /// <summary>Downloads and installs the theme at <paramref name="link"/>; returns its title.</summary>
    /// <remarks>A developer package opens with <paramref name="developerKey"/>, by default the installed firmware's
    /// (<see cref="PkgDeveloperKey.FromFirmware"/>).</remarks>
    public static async Task<string> InstallAsync(HttpClient http, Uri link, string fsRoot, ThemeLinkQuestions questions, Action<string>? log = null,
        Action<InstallProgress>? progress = null, CancellationToken cancellationToken = default, long maxBytes = MaxBytes,
        Func<byte[]?>? developerKey = null)
    {
        string work = Directory.CreateTempSubdirectory("vitasharp-theme-link-").FullName;
        OpenedDownload? opened = null;
        try
        {
            string file = Path.Combine(work, "download");
            if (questions.AlreadyInstalled != null)
            {
                Func<byte[]?> key = developerKey ?? PkgDeveloperKey.FromFirmware(fsRoot);
                (InstalledPackage? same, opened, string checkPath) = await CheckInstalledAsync(http, link, fsRoot, key, log, cancellationToken).ConfigureAwait(false);
                if (same != null)
                {
                    if (!await questions.AlreadyInstalled(same.Title).ConfigureAwait(false))
                    {
                        // a server that sent the whole file: closing its answer stops the download (finally)
                        log?.Invoke($"theme-link: already installed title={same.Title} version={same.Version} skipped-download ({checkPath})");
                        return same.Title;
                    }

                    log?.Invoke($"theme-link: already installed title={same.Title} version={same.Version} downloading again (asked)");
                }
            }

            await DownloadAsync(http, link, file, progress, maxBytes, cancellationToken, opened).ConfigureAwait(false);
            byte[] head = new byte[4];
            await using (FileStream stream = File.OpenRead(file))
            {
                await stream.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            }

            if (head.AsSpan().SequenceEqual("\u007FPKG"u8))
            {
                return await InstallPackageAsync(file, fsRoot, questions, log, progress, cancellationToken,
                    developerKey ?? PkgDeveloperKey.FromFirmware(fsRoot)).ConfigureAwait(false);
            }

            if (!head.AsSpan().SequenceEqual("PK\u0003\u0004"u8))
            {
                throw new InvalidDataException(Loc.Get("ThemeLinkUnknown"));
            }

            string folder = Extract(file, Path.Combine(work, "theme"), Name(link), maxBytes, cancellationToken);
            var theme = CustomTheme.Read(folder);
            if (Directory.Exists(CustomTheme.Destination(folder, fsRoot)) && !await questions.Replace(theme.Title).ConfigureAwait(false))
            {
                throw new OperationCanceledException();
            }

            CustomTheme.Install(folder, fsRoot, cancellationToken, ThemeOrigin.LinkedArchive);
            questions.Installed?.Invoke(CustomTheme.Destination(folder, fsRoot));
            if (ThemeImage.InstallWarning(folder) is { } warning)
            {
                questions.Warn?.Invoke(warning);
            }

            return theme.Title;
        }
        finally
        {
            opened?.Dispose();
            Directory.Delete(work, true);
        }
    }

    private static async Task<string> InstallPackageAsync(string file, string fsRoot, ThemeLinkQuestions questions, Action<string>? log,
        Action<InstallProgress>? progress, CancellationToken cancellationToken, Func<byte[]?> developerKey)
    {
        PkgInfo info = PkgInstaller.Inspect(file, developerKey);
        if (info.Kind != PkgKind.VitaTheme)
        {
            throw new InvalidDataException(Loc.Get("ThemeLinkOtherPackage"));
        }

        // a developer package carries its licence: none is asked
        string? answer = info.AsksForLicense
            ? await questions.License(file, info).ConfigureAwait(false) ?? throw new InvalidDataException(Loc.Get("ThemeLinkNoLicense"))
            : null;
        byte[] license = PkgInstaller.LicenseFor(info, answer);
        string ux0 = FirmwareLayout.Themes.DeviceRoot(fsRoot);
        InstalledTitle installed = PkgInstaller.Install(file, license, ux0, log, progress, cancellationToken, developerKey);
        ThemeOrigin.Write(installed.Path, ThemeOrigin.LinkedPackage);
        questions.Installed?.Invoke(installed.Path);
        return installed.Title;
    }

    /// <summary>The theme package installed already with the same version and files as the link's.</summary>
    private sealed record InstalledPackage(string Title, string Version);

    /// <summary>
    /// Reads the first <see cref="HeadBytes"/> of the link with a byte range: when they are a theme package's header
    /// (content ID, param.sfo, the list of its files) and that theme is installed with the same version and files, the
    /// installed one. A server that sends the whole file instead (200) is checked by its first <see cref="HeadBytes"/>
    /// too, and its answer is given back with them, to download the rest from without a new request; without its length
    /// it is downloaded as before. Any other doubt (a refused range, a range answer larger than asked, not a package,
    /// an item list past the part read, a network error) is "not installed" and the download runs as before. Path says
    /// which of them ran: range, 200 or fallback.
    /// </summary>
    private static async Task<(InstalledPackage? Same, OpenedDownload? Whole, string Path)> CheckInstalledAsync(HttpClient http, Uri link,
        string fsRoot, Func<byte[]?> developerKey, Action<string>? log, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await GetAsync(http, link, cancellationToken, new RangeHeaderValue(0, HeadBytes - 1)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            log?.Invoke($"theme-link: head check (fallback: failed {e.Message}), full download");
            return (null, null, "fallback");
        }

        if (response.StatusCode == HttpStatusCode.OK)
        {
            return await CheckWholeAnswerAsync(response, fsRoot, developerKey, log, cancellationToken).ConfigureAwait(false);
        }

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange is not { From: 0, Length: { } total })
            {
                log?.Invoke($"theme-link: head check (fallback: answered {(int)response.StatusCode}), full download");
                return (null, null, "fallback");
            }

            // one byte past the part asked tells an answer larger than it, without reading the rest
            byte[] buffer = new byte[HeadBytes + 1];
            int read;
            try
            {
                await using Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or IOException)
            {
                log?.Invoke($"theme-link: head check (fallback: failed {e.Message}), full download");
                return (null, null, "fallback");
            }

            if (read > HeadBytes || read > total || !buffer.AsSpan(0, read).StartsWith("\u007FPKG"u8))
            {
                log?.Invoke(read > HeadBytes
                    ? "theme-link: head check (range): the answer is larger than the part asked, full download"
                    : "theme-link: head check (range): not a package, full download");
                return (null, null, "range");
            }

            InstalledPackage? same = SameAsInstalled(buffer[..read], total, fsRoot, developerKey);
            log?.Invoke(same == null
                ? "theme-link: head check (range): not installed with the same version and files, full download"
                : $"theme-link: head check (range): installed already, title={same.Title} version={same.Version}");
            return (same, null, "range");
        }
    }

    /// <summary>
    /// The check of <see cref="CheckInstalledAsync"/> on a server that sent the whole file for the byte range: its first
    /// <see cref="HeadBytes"/> are read and the answer is kept open with them, so that the download goes on from there
    /// and nothing is read twice; closing it (the theme is installed and the user does not want it again) stops the
    /// download. Without the file's length the package cannot be checked: the answer is downloaded as before.
    /// </summary>
    private static async Task<(InstalledPackage? Same, OpenedDownload? Whole, string Path)> CheckWholeAnswerAsync(HttpResponseMessage response,
        string fsRoot, Func<byte[]?> developerKey, Action<string>? log, CancellationToken cancellationToken)
    {
        const string WholePath = "200";
        if (response.Content.Headers.ContentLength is not { } total)
        {
            log?.Invoke("theme-link: head check (200): the server sent the whole file without its length, full download");
            return (null, new OpenedDownload(response), WholePath);
        }

        byte[] buffer = new byte[HeadBytes];
        Stream? body = null;
        int read;
        bool kept = false;
        try
        {
            body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            read = await body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            kept = true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            log?.Invoke($"theme-link: head check (fallback: failed {e.Message}), full download");
            return (null, null, "fallback");
        }
        finally
        {
            if (!kept)
            {
                body?.Dispose();
                response.Dispose();
            }
        }

        var opened = new OpenedDownload(response, body, buffer, read);
        if (read > total || !buffer.AsSpan(0, read).StartsWith("\u007FPKG"u8))
        {
            log?.Invoke("theme-link: head check (200): not a package, full download");
            return (null, opened, WholePath);
        }

        InstalledPackage? same = SameAsInstalled(read == buffer.Length ? buffer : buffer[..read], total, fsRoot, developerKey);
        log?.Invoke(same == null
            ? "theme-link: head check (200): not installed with the same version and files, full download"
            : $"theme-link: head check (200): installed already, title={same.Title} version={same.Version}");
        return (same, opened, WholePath);
    }

    /// <summary>An answer the check before the download opened: the bytes read of it already and the rest to read.</summary>
    private sealed class OpenedDownload(HttpResponseMessage response, Stream? body = null, byte[]? prefix = null, int prefixLength = 0) : IDisposable
    {
        private Stream? _body = body;

        public HttpResponseMessage Response => response;

        /// <summary>The first bytes of the answer, read by the check.</summary>
        public ReadOnlyMemory<byte> Prefix => prefix == null ? ReadOnlyMemory<byte>.Empty : prefix.AsMemory(0, prefixLength);

        /// <summary>The rest of the answer, after <see cref="Prefix"/>.</summary>
        public async Task<Stream> BodyAsync(CancellationToken cancellationToken) =>
            _body ??= await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        public void Dispose()
        {
            _body?.Dispose();
            response.Dispose();
        }
    }

    /// <summary>
    /// The theme of the package whose first bytes are <paramref name="head"/>, when it is installed with the same version
    /// (param.sfo's APP_VER, else VERSION) and every file of the package is there (with the same size, unless the files
    /// are decrypted from a PFS image when installed): the comparison of the .vpk installer
    /// (VpkInstaller.IsSameAsInstalled). The installer's own files beside them (the licence, the origin) do not count.
    /// </summary>
    private static InstalledPackage? SameAsInstalled(byte[] head, long total, string fsRoot, Func<byte[]?> developerKey)
    {
        try
        {
            using var reader = new PkgReader(new HeadStream(head, total), developerKey);
            if (reader.ContentType != PkgContentType.Theme || reader.ContentId.Length < 36)
            {
                return null;
            }

            string themeId = FirmwareLayout.ThemeId(reader.ContentId);
            string installed = FirmwareLayout.Themes.OnDevice(FirmwareLayout.Themes.DeviceRoot(fsRoot), themeId);
            string installedSfo = Path.Combine(installed, "sce_sys", "param.sfo");
            if (!SafePath.IsName(themeId) || !File.Exists(installedSfo))
            {
                return null;
            }

            var sfo = new Sfo(reader.ParamSfo);
            string version = Version(sfo);
            if (!string.Equals(version, Version(new Sfo(File.ReadAllBytes(installedSfo))), StringComparison.Ordinal))
            {
                return null;
            }

            bool decrypted = !reader.IsDeveloperPackage && reader.Entries.Any(e => e.Name.Equals("sce_pfs/files.db", StringComparison.OrdinalIgnoreCase));
            bool skipsPfs = decrypted || reader.IsDeveloperPackage; // as PkgInstaller.Extract
            foreach (PkgEntry entry in reader.Entries)
            {
                if (entry.IsDirectory || (skipsPfs && entry.Name.StartsWith("sce_pfs", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!SafePath.IsInside(entry.Name))
                {
                    return null;
                }

                var file = new FileInfo(Path.Combine(installed, entry.Name));
                if (!file.Exists || (!decrypted && (ulong)file.Length != entry.DataSize))
                {
                    return null;
                }
            }

            string title = sfo.Title.Length > 0 ? sfo.Title : reader.TitleId;
            return new InstalledPackage(title, version.Length > 0 ? version : "-");
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException or IndexOutOfRangeException
                                      or System.Security.Cryptography.CryptographicException or UnauthorizedAccessException)
        {
            return null; // not a package this check can read from its first bytes: the full download decides
        }
    }

    private static string Version(Sfo sfo) => sfo.AppVersion.Length > 0 ? sfo.AppVersion : sfo.GetString("VERSION");

    /// <summary>The first bytes of a package of <paramref name="length"/> bytes: a read past them fails.</summary>
    private sealed class HeadStream(byte[] head, long length) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_position + buffer.Length > head.Length)
            {
                throw new IOException("past the part of the package read");
            }

            head.AsSpan((int)_position, buffer.Length).CopyTo(buffer);
            _position += buffer.Length;
            return buffer.Length;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => length + offset,
            };
            return _position;
        }

        public override void Flush()
        {
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Downloads <paramref name="link"/> to <paramref name="file"/>, or the rest of <paramref name="opened"/>
    /// after the bytes the check read of it.</summary>
    private static async Task DownloadAsync(HttpClient http, Uri link, string file, Action<InstallProgress>? progress, long maxBytes, CancellationToken cancellationToken,
        OpenedDownload? opened = null)
    {
        try
        {
            using OpenedDownload download = opened ?? new OpenedDownload(await GetAsync(http, link, cancellationToken).ConfigureAwait(false));
            HttpResponseMessage response = download.Response;
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidDataException(Loc.Format("ThemeLinkStatus", (int)response.StatusCode));
            }

            long total = response.Content.Headers.ContentLength ?? 0;
            RejectSize(total, maxBytes);
            Stream source = await download.BodyAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream target = File.Create(file);
            var reporter = new InstallProgressReporter(progress, total);
            byte[] buffer = new byte[1 << 16];
            long done = 0;
            ReadOnlyMemory<byte> prefix = download.Prefix;
            if (!prefix.IsEmpty)
            {
                done = prefix.Length;
                RejectSize(done, maxBytes);
                await target.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
                reporter.Add(prefix.Length);
            }

            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                done += count;
                RejectSize(done, maxBytes);
                await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                reporter.Add(count);
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UriFormatException || (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new InvalidDataException(Loc.Format("ThemeLinkNetwork", e.Message), e);
        }
    }

    /// <summary>The answer of <paramref name="link"/>, or of where it redirects: http and https only, and never from https
    /// to http.</summary>
    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, Uri link, CancellationToken cancellationToken, RangeHeaderValue? range = null)
    {
        for (int redirects = 0; ; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.Range = range;
            HttpResponseMessage response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or > 399 || response.Headers.Location is not { } location || redirects == MaxRedirects)
            {
                return response;
            }

            response.Dispose();
            Uri next = Parse(new Uri(link, location).AbsoluteUri);
            if (link.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidDataException(Loc.Get("ThemeLinkInvalid"));
            }

            link = next;
        }
    }

    /// <summary>Extracts the folder of <paramref name="archive"/> that has theme.xml; returns the extracted folder, named
    /// after it, or <paramref name="name"/> when theme.xml is at the archive's top.</summary>
    private static string Extract(string archive, string destination, string name, long maxBytes, CancellationToken cancellationToken)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > MaxFiles)
        {
            throw new InvalidDataException(Loc.Format("ThemeLinkManyFiles", MaxFiles));
        }

        var entries = new List<(string Path, ZipArchiveEntry Entry)>();
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            string path = entry.FullName.Replace('\\', '/');
            if (path.StartsWith('/') || path.Contains(':') || path.Split('/').Any(part => part.Trim(' ', '.').Length == 0 && part.Length > 0))
            {
                throw new InvalidDataException(Loc.Format("ThemeLinkPath", entry.FullName));
            }

            if (((entry.ExternalAttributes >> 16) & UnixTypeMask) == UnixLink)
            {
                throw new InvalidDataException(Loc.Format("ThemeHasLink", entry.FullName));
            }

            entries.Add((path, entry));
        }

        string description = entries.Select(item => item.Path)
            .Where(path => Path.GetFileName(path) == CustomTheme.Description).MinBy(path => path.Count(c => c == '/'))
            ?? throw new InvalidDataException(Loc.Get("ThemeLinkNoTheme"));
        string prefix = description[..^CustomTheme.Description.Length];
        string folder = Path.Combine(destination, prefix.Length == 0 ? name : CustomTheme.SafeName(Path.GetFileName(prefix.TrimEnd('/'))));
        Directory.CreateDirectory(folder);
        byte[] buffer = new byte[1 << 16];
        long written = 0;
        foreach ((string path, ZipArchiveEntry entry) in entries)
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal) || path.EndsWith('/'))
            {
                continue;
            }

            string target = Path.Combine(folder, path[prefix.Length..]);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream source = entry.Open();
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write);
            int count;
            while ((count = source.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                written += count; // what comes out, not what the archive declares
                RejectSize(written, maxBytes);
                output.Write(buffer, 0, count);
            }
        }

        return folder;
    }

    private static void RejectSize(long bytes, long maxBytes)
    {
        if (bytes > maxBytes)
        {
            throw new InvalidDataException(Loc.Format("ThemeLinkTooLarge", maxBytes / (1024 * 1024)));
        }
    }
}
