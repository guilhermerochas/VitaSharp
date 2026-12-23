using System.IO.Compression;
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
        try
        {
            string file = Path.Combine(work, "download");
            await DownloadAsync(http, link, file, progress, maxBytes, cancellationToken).ConfigureAwait(false);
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

    private static async Task DownloadAsync(HttpClient http, Uri link, string file, Action<InstallProgress>? progress, long maxBytes, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await GetAsync(http, link, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidDataException(Loc.Format("ThemeLinkStatus", (int)response.StatusCode));
            }

            long total = response.Content.Headers.ContentLength ?? 0;
            RejectSize(total, maxBytes);
            await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using FileStream target = File.Create(file);
            var reporter = new InstallProgressReporter(progress, total);
            byte[] buffer = new byte[1 << 16];
            long done = 0;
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
    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, Uri link, CancellationToken cancellationToken)
    {
        for (int redirects = 0; ; redirects++)
        {
            HttpResponseMessage response = await http.GetAsync(link, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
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
