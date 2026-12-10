using System.Diagnostics;
using System.IO.Compression;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Package.Pfs;

namespace VitaSharp.Core.Package;

/// <summary>Where a piece of content from a VPK/zip goes in ux0, decided by its param.sfo CATEGORY.</summary>
public enum VpkContentKind
{
    /// <summary>"gd" (and any other non patch/add-on category): ux0:app/TITLEID.</summary>
    App,
    /// <summary>"gp": ux0:patch/TITLEID.</summary>
    Patch,
    /// <summary>"ac": ux0:addcont/TITLEID/&lt;content label&gt;.</summary>
    AddCont,
}

/// <summary>One installable content found inside an archive (a folder holding sce_sys/param.sfo).</summary>
public sealed record VpkContentInfo(
    string TitleId, string Title, string Category, string Version, VpkContentKind Kind,
    string ArchivePrefix, string DestinationPath)
{
    public bool AlreadyInstalled => Directory.Exists(DestinationPath);
}

public sealed record VpkInstallResult(VpkContentInfo Content, bool Installed, bool Replaced)
{
    /// <summary>Not installed because the same version with the same files is already there (see <see cref="VpkInstallOptions.Reinstall"/>).</summary>
    public bool SameVersion { get; init; }
    public string TitleId => Content.TitleId;
    public string InstallPath => Content.DestinationPath;
}

public sealed class VpkInstallOptions
{
    /// <summary>
    /// Called (on the installing thread) when the destination already exists. Return true to replace it,
    /// false to skip this content. When null, existing content is replaced.
    /// </summary>
    public Func<VpkContentInfo, bool>? ConfirmOverwrite { get; init; }
    /// <summary>Called on the installing threads, at most every 100 ms.</summary>
    public Action<InstallProgress>? Progress { get; init; }
    public Action<string>? Log { get; init; }
    /// <summary>Install even when the same version with the same files is already installed (the explicit reinstall).</summary>
    public bool Reinstall { get; init; }
    /// <summary>Optional license (work.bin / .rif) for encrypted content that does not ship sce_sys/package/work.bin.</summary>
    public string? LicensePath { get; init; }
}

/// <summary>The archive (or one of its contents) is encrypted and no license to decrypt it was found.</summary>
public sealed class VpkLicenseException(string message) : Exception(message);

/// <summary>
/// Installs a .vpk (or any .zip) holding PS Vita content into the virtual ux0, following Vita3K's archive install:
/// every folder containing sce_sys/param.sfo is a content (the root, a nested subfolder, or a TITLEID folder
/// inside a "content" zip), routed by CATEGORY to ux0:app, ux0:patch or ux0:addcont. Each content is extracted
/// into a temporary folder under ux0 and moved into place only once complete.
/// </summary>
public static class VpkInstaller
{
    /// <summary>The folder in ux0 where contents are extracted before they are moved into place.</summary>
    public const string TemporaryFolder = ".vpk-tmp";

    private const string SfoSuffix = "sce_sys/param.sfo";

    /// <summary>Lists the contents of an archive and where they would be installed, without extracting anything.</summary>
    public static IReadOnlyList<VpkContentInfo> Inspect(string archivePath, string ux0Root)
    {
        using ZipArchive zip = ZipFile.OpenRead(archivePath);
        return Inspect(zip, ux0Root);
    }

    public static IReadOnlyList<VpkContentInfo> Inspect(ZipArchive zip, string ux0Root)
    {
        ValidateEntryNames(zip);
        var sfoEntries = zip.Entries
            .Select(e => (entry: e, name: Normalize(e.FullName)))
            .Where(x => x.name.EndsWith(SfoSuffix, StringComparison.OrdinalIgnoreCase)
                        && (x.name.Length == SfoSuffix.Length || x.name[^(SfoSuffix.Length + 1)] == '/'))
            .Select(x => (x.entry, prefix: x.name[..^SfoSuffix.Length]))
            .OrderBy(x => x.prefix.Length)
            .ToList();

        var contents = new List<VpkContentInfo>();
        foreach ((ZipArchiveEntry? entry, string? prefix) in sfoEntries)
        {
            // a param.sfo nested inside content we already picked belongs to that content
            if (contents.Any(c => prefix.StartsWith(c.ArchivePrefix, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            Sfo sfo;
            try
            {
                sfo = new Sfo(ReadAll(entry));
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                throw new InvalidDataException($"{entry.FullName} is not a valid PARAM.SFO", e);
            }
            contents.Add(Describe(sfo, prefix, ux0Root));
        }
        if (contents.Count == 0)
        {
            throw new InvalidDataException("No sce_sys/param.sfo found in the archive: this is not a PS Vita VPK/content zip");
        }

        foreach (VpkContentInfo? vpkContentInfo in contents.Where(c => c.Kind == VpkContentKind.App))
        {
            if (!zip.Entries.Any(e => Normalize(e.FullName).Equals(vpkContentInfo.ArchivePrefix + "eboot.bin", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException($"{vpkContentInfo.TitleId}: the application has no eboot.bin");
            }
        }

        return contents;
    }

    private static VpkContentInfo Describe(Sfo sfo, string prefix, string ux0Root)
    {
        string titleId = sfo.TitleId.Trim();
        if (!IsSafeName(titleId))
        {
            throw new InvalidDataException($"param.sfo has an invalid TITLE_ID \"{titleId}\"");
        }

        string category = sfo.Category.Trim();
        VpkContentKind kind = category.Contains("gp", StringComparison.OrdinalIgnoreCase) ? VpkContentKind.Patch
                 : category.Contains("ac", StringComparison.OrdinalIgnoreCase) ? VpkContentKind.AddCont
                 : VpkContentKind.App;
        string dest = kind switch
        {
            VpkContentKind.Patch => Io.FirmwareLayout.Patches.OnDevice(ux0Root, titleId),
            VpkContentKind.AddCont => Io.FirmwareLayout.AddCont.OnDevice(ux0Root, titleId, AddContDir(sfo, prefix)),
            _ => Io.FirmwareLayout.Applications.OnDevice(ux0Root, titleId),
        };
        string version = (kind == VpkContentKind.App ? sfo.AppVersion : sfo.GetString("APP_VER", sfo.GetString("VERSION"))).Trim();
        return new VpkContentInfo(titleId, sfo.Title.Replace('\n', ' '), category, version, kind, prefix, Path.GetFullPath(dest));
    }

    /// <summary>Add-on content lives in a folder named after the content label (CONTENT_ID minus "XXYYYY-TITLEID_00-").</summary>
    private static string AddContDir(Sfo sfo, string prefix)
    {
        string cid = sfo.ContentId.Trim();
        if (cid.Length > 20 && IsSafeName(cid[20..]))
        {
            return cid[20..];
        }

        string folder = prefix.TrimEnd('/');
        folder = folder[(folder.LastIndexOf('/') + 1)..];
        if (IsSafeName(folder))
        {
            return folder;
        }

        throw new InvalidDataException($"Add-on content has no usable CONTENT_ID (\"{cid}\")");
    }

    private static bool IsSafeName(string s) => s.Length is > 0 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    private static string Normalize(string zipName) => zipName.Replace('\\', '/').TrimStart('/');

    /// <summary>Rejects the whole archive when any entry would escape its target folder (zip-slip).</summary>
    private static void ValidateEntryNames(ZipArchive zip)
    {
        foreach (ZipArchiveEntry e in zip.Entries)
        {
            string raw = e.FullName.Replace('\\', '/');
            if (raw.StartsWith('/') || raw.Contains(':') || raw.Contains('\0')
                || raw.Split('/').Any(seg => seg == ".."))
            {
                throw new InvalidDataException($"Unsafe path in archive: \"{e.FullName}\"");
            }
        }
    }

    private static byte[] ReadAll(ZipArchiveEntry e)
    {
        if (e.Length > 16 << 20)
        {
            throw new InvalidDataException($"{e.FullName} is too large");
        }

        using Stream stream = e.Open();
        using var ms = new MemoryStream((int)e.Length);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ install

    public static IReadOnlyList<VpkInstallResult> Install(string archivePath, string ux0Root,
        VpkInstallOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return Install(fs, ux0Root, options, cancellationToken);
    }

    public static IReadOnlyList<VpkInstallResult> Install(Stream archive, string ux0Root,
        VpkInstallOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new VpkInstallOptions();
        ux0Root = Path.GetFullPath(ux0Root);
        long inspectStarted = Stopwatch.GetTimestamp();
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        IReadOnlyList<VpkContentInfo> contents = Inspect(zip, ux0Root);

        // decide what to install before touching the disk
        var plan = new List<(VpkContentInfo info, bool replace)>();
        var results = new List<VpkInstallResult>();
        foreach (VpkContentInfo vpkContentInfo in contents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool exists = vpkContentInfo.AlreadyInstalled;
            if (exists && !options.Reinstall && IsSameAsInstalled(zip, vpkContentInfo))
            {
                options.Log?.Invoke($"install: skipped, same version {vpkContentInfo.TitleId} {vpkContentInfo.Version} ({vpkContentInfo.Kind})");
                results.Add(new VpkInstallResult(vpkContentInfo, false, false) { SameVersion = true });
                continue;
            }

            if (exists)
            {
                LogVersionChange(vpkContentInfo, options.Log);
            }

            if (exists && options.ConfirmOverwrite != null && !options.ConfirmOverwrite(vpkContentInfo))
            {
                results.Add(new VpkInstallResult(vpkContentInfo, false, false));
                continue;
            }
            plan.Add((vpkContentInfo, exists));
        }

        options.Log?.Invoke($"install: inspect {Ms(inspectStarted)} ms ({contents.Count} contents, {plan.Count} to install)");
        var entriesOf = plan.ToDictionary(p => p.info, p => EntriesUnder(zip, p.info.ArchivePrefix));
        long total = entriesOf.Values.SelectMany(x => x).Sum(e => e.Length);
        var reporter = new InstallProgressReporter(options.Progress, total);
        reporter.Flush();

        Thread thread = Thread.CurrentThread;
        ThreadPriority priority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal; // inflating; the writer thread is below normal too
        try
        {
            InstallPlan(plan, entriesOf, ux0Root, options, reporter, results, cancellationToken);
        }
        finally
        {
            thread.Priority = priority;
        }
        reporter.Finish();
        return results;
    }

    /// <summary>
    /// True when the installed content has the same version and exactly the files the archive would write (same relative
    /// names and sizes, nothing more): copying it again would change nothing. Any doubt (unreadable param.sfo, an extra
    /// or missing file, a different size or version) is "not the same" and the normal install runs.
    /// </summary>
    private static bool IsSameAsInstalled(ZipArchive zip, VpkContentInfo info)
    {
        string? installedVersion = InstalledVersion(info);
        if (installedVersion == null || !string.Equals(installedVersion, info.Version, StringComparison.Ordinal))
        {
            return false;
        }

        var expected = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry e in EntriesUnder(zip, info.ArchivePrefix))
        {
            string rel = Normalize(e.FullName)[info.ArchivePrefix.Length..];
            if (!rel.EndsWith('/'))
            {
                expected[rel] = e.Length;
            }
        }

        string root = info.DestinationPath;
        int count = 0;
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (!expected.TryGetValue(rel, out long length) || new FileInfo(file).Length != length)
            {
                return false;
            }

            count++;
        }

        return count == expected.Count;
    }

    private static string? InstalledVersion(VpkContentInfo info)
    {
        try
        {
            string sfoPath = Path.Combine(info.DestinationPath, "sce_sys", "param.sfo");
            if (!File.Exists(sfoPath))
            {
                return null;
            }

            var sfo = new Sfo(File.ReadAllBytes(sfoPath));
            return (info.Kind == VpkContentKind.App ? sfo.AppVersion : sfo.GetString("APP_VER", sfo.GetString("VERSION"))).Trim();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void LogVersionChange(VpkContentInfo info, Action<string>? log)
    {
        string? installed = InstalledVersion(info);
        if (installed == null || string.Equals(installed, info.Version, StringComparison.Ordinal))
        {
            return;
        }

        int order = string.Compare(installed, info.Version, StringComparison.Ordinal);
        string kind = order < 0 ? "update" : "downgrade";
        log?.Invoke($"install: {kind} {info.TitleId} installed {installed}, new {info.Version} ({info.Kind})");
    }

    private static void InstallPlan(List<(VpkContentInfo info, bool replace)> plan, Dictionary<VpkContentInfo, List<ZipArchiveEntry>> entriesOf,
                            string ux0Root, VpkInstallOptions options, InstallProgressReporter reporter,
                            List<VpkInstallResult> results, CancellationToken cancellationToken)
    {
        foreach ((VpkContentInfo? info, bool replace) in plan)
        {
            string tmpRoot = Path.Combine(ux0Root, TemporaryFolder);
            string tmp = Path.Combine(tmpRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmp);
            try
            {
                long step = Stopwatch.GetTimestamp();
                PfsPlan? pfs = PlanPfs(info, entriesOf[info], tmp, ux0Root, options);
                long licenseTicks = Stopwatch.GetTimestamp() - step;
                Extract(entriesOf[info], info.ArchivePrefix, tmp, reporter, pfs, options.Log, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                step = Stopwatch.GetTimestamp();
                PrepareLicense(info, tmp, ux0Root, options);
                licenseTicks += Stopwatch.GetTimestamp() - step;
                options.Log?.Invoke($"install: license {licenseTicks * 1000 / Stopwatch.Frequency} ms");
                cancellationToken.ThrowIfCancellationRequested();
                MoveIntoPlace(tmp, info.DestinationPath, tmpRoot, options.Log);
                if (info.Kind != VpkContentKind.AddCont)
                {
                    step = Stopwatch.GetTimestamp();
                    AppMeta.Installed(ux0Root, info.TitleId, options.Log);
                    options.Log?.Invoke($"install: library {Ms(step)} ms");
                }

                results.Add(new VpkInstallResult(info, true, replace));
            }
            finally
            {
                TryDelete(tmp);
                TryDeleteIfEmpty(tmpRoot);
            }
        }
    }

    private static List<ZipArchiveEntry> EntriesUnder(ZipArchive zip, string prefix)
        => zip.Entries.Where(e =>
        {
            string n = Normalize(e.FullName);
            return n.Length > prefix.Length && n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }).ToList();

    private static long Ms(long since) => (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;

    private static ZipArchiveEntry? EntryOf(List<ZipArchiveEntry> entries, string prefix, string relPath) =>
        entries.FirstOrDefault(e => Normalize(e.FullName)[prefix.Length..].Equals(relPath, StringComparison.OrdinalIgnoreCase));

    private static byte[] ReadEntryHead(ZipArchiveEntry e, int max)
    {
        using Stream stream = e.Open();
        byte[] head = new byte[(int)Math.Min(max, e.Length)];
        int n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return head[..n];
    }

    private static byte[] ReadEntry(ZipArchiveEntry e)
    {
        using Stream stream = e.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// The content is a PFS image whose files are still encrypted (sce_pfs/files.db + unicv.db, an eboot.bin that is
    /// neither a SELF nor an ELF): reads the image's tables and the license before anything is extracted, so the files
    /// are decrypted while they are written (as the .pkg installer does) instead of extracted and then read and written
    /// a second time. Null for anything else, which keeps the previous path (<see cref="PrepareLicense"/>).
    /// </summary>
    private static PfsPlan? PlanPfs(VpkContentInfo info, List<ZipArchiveEntry> entries, string dir, string ux0Root,
                            VpkInstallOptions options)
    {
        string prefix = info.ArchivePrefix;
        ZipArchiveEntry? filesDb = EntryOf(entries, prefix, "sce_pfs/files.db");
        ZipArchiveEntry? unicvDb = EntryOf(entries, prefix, "sce_pfs/unicv.db");
        if (filesDb == null || unicvDb == null)
        {
            return null;
        }

        ZipArchiveEntry? eboot = EntryOf(entries, prefix, "eboot.bin");
        if (eboot != null && !LooksEncrypted(ReadEntryHead(eboot, 16)))
        {
            return null;
        }

        // the same order as FindLicense: the user's license, the archive's work.bin, then the installed ones
        ZipArchiveEntry? workBin = EntryOf(entries, prefix, "sce_sys/package/work.bin");
        byte[]? klicensee = null;
        string? licenseName = null;
        if (options.LicensePath == null && workBin != null && workBin.Length >= 0x60)
        {
            klicensee = ReadEntryHead(workBin, 0x60).AsSpan(0x50, 16).ToArray();
            licenseName = Path.GetFileName(Normalize(workBin.FullName));
        }
        else if (FindLicense(info, dir, ux0Root, options.LicensePath) is { } license)
        {
            klicensee = PkgInstaller.ReadKlicensee(license);
            licenseName = Path.GetFileName(license);
        }

        if (klicensee == null)
        {
            throw new VpkLicenseException(
                $"{info.TitleId} is PFS-encrypted and no license was found. Include sce_sys/package/work.bin in the VPK " +
                "(dump) or provide the work.bin/.rif license (--license=<file>).");
        }

        options.Log?.Invoke($"{info.TitleId}: decrypting PFS with {licenseName}");
        return new PfsDecryptor(klicensee) { Log = options.Log }.Plan(ReadEntry(filesDb), ReadEntry(unicvDb));
    }

    /// <summary>
    /// Inflates the entries into <paramref name="dest"/>; the files are written on a second thread meanwhile. With a
    /// <paramref name="pfs"/> plan the image's files are decrypted on the way and trimmed to their size in files.db, and
    /// sce_pfs/ is not extracted (what <see cref="PfsDecryptor.DecryptInPlace"/> leaves).
    /// </summary>
    private static void Extract(List<ZipArchiveEntry> entries, string prefix, string dest, InstallProgressReporter reporter,
                        PfsPlan? pfs, Action<string>? log, CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        TimeSpan pfsTime = default;
        int decrypted = 0;
        int plain = 0;
        string root = Path.GetFullPath(dest) + Path.DirectorySeparatorChar;
        using var writer = new FileWritePipeline(pfs != null ? PfsPlan.ChunkBytes : 1 << 20, 4, n => reporter.Add(n), ct);
        foreach (ZipArchiveEntry e in entries)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Normalize(e.FullName)[prefix.Length..];
            string target = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Unsafe path in archive: \"{e.FullName}\"");
            }

            if (pfs != null && rel.StartsWith("sce_pfs/", StringComparison.OrdinalIgnoreCase))
            {
                reporter.Add(e.Length);
                continue;
            }

            if (rel.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }
            using (Stream input = e.Open())
            {
                byte[] buf = writer.Rent();
                int n = input.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
                PfsNode? node = null;
                PfsSectorCipher? cipher = null;
                if (pfs != null && n > 0 && pfs.HeadBytes > 0 && PfsPlan.IsCandidatePath(rel)
                    && pfs.Match(e.Length, buf.AsSpan(0, n)) is { } table)
                {
                    node = pfs.Node(rel);
                    if (node.Encrypted)
                    {
                        cipher = pfs.Cipher(table);
                        if (cipher.ChunkSize(writer.BufferSize) != writer.BufferSize)
                        {
                            throw new NotSupportedException($"PFS sector size {table.SectorSize} is not supported");
                        }

                        decrypted++;
                        log?.Invoke($"decrypt {rel}");
                    }
                    else
                    {
                        plain++;
                        log?.Invoke($"plain   {rel}");
                    }
                }

                // Trim the sector padding of PFS files back to their logical size (files.db).
                long keep = node != null ? Math.Min(e.Length, node.Size) : e.Length;
                writer.Open(target, keep);
                long pos = 0;
                while (true)
                {
                    int write = (int)Math.Clamp(keep - pos, 0, n);
                    if (cipher != null && n > 0)
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        cipher.Decrypt(buf.AsSpan(0, n), pos);
                        pfsTime += Stopwatch.GetElapsedTime(t0);
                    }

                    if (write > 0)
                    {
                        writer.Write(buf, write);
                    }
                    else
                    {
                        writer.Return(buf);
                    }

                    if (n > write)
                    {
                        reporter.Add(n - write);
                    }

                    pos += n;
                    if (n < buf.Length)
                    {
                        break;
                    }

                    ct.ThrowIfCancellationRequested();
                    buf = writer.Rent();
                    n = input.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
                }
                writer.Close(length: node?.Size, lastWrite: e.LastWriteTime.Year > 1980 ? e.LastWriteTime.DateTime : null);
            }
        }
        pfs?.EnsureAllMatched();
        writer.Complete();

        TimeSpan elapsed = Stopwatch.GetElapsedTime(started);
        double mb = writer.BytesWritten / (1024.0 * 1024);
        log?.Invoke($"install: extract {(long)elapsed.TotalMilliseconds} ms ({mb:N1} MB, {mb / Math.Max(elapsed.TotalSeconds, 0.001):N0} MB/s; " +
                    $"write {(long)writer.WriteTime.TotalMilliseconds} ms" +
                    (pfs != null ? $"; PFS {decrypted} decrypted, {plain} plain, {(long)pfsTime.TotalMilliseconds} ms)" : ")"));
    }

    /// <summary>
    /// Makes sure encrypted content can be used: PFS-encrypted files are decrypted with the license (without one they
    /// cannot be, <see cref="VpkLicenseException"/>). An encrypted NPDRM eboot.bin without a license still installs,
    /// as the console's installer copies a package whose license comes later: the warning says it will not start until
    /// its license is installed (<see cref="TitleLicense"/>), and the library marks it.
    /// </summary>
    private static void PrepareLicense(VpkContentInfo info, string dir, string ux0Root, VpkInstallOptions options)
    {
        string workBin = Io.Vfs.ResolveCaseInsensitive(dir, "sce_sys/package/work.bin");
        string? license = FindLicense(info, dir, ux0Root, options.LicensePath);

        string eboot = Path.Combine(dir, "eboot.bin");
        if (PfsDecryptor.HasPfs(dir))
        {
            if (File.Exists(eboot) && !LooksEncrypted(eboot))
            {
                options.Log?.Invoke($"{info.TitleId}: sce_pfs present but files are already decrypted");
            }
            else if (license == null)
            {
                throw new VpkLicenseException(
                    $"{info.TitleId} is PFS-encrypted and no license was found. Include sce_sys/package/work.bin in the VPK " +
                    "(dump) or provide the work.bin/.rif license (--license=<file>).");
            }
            else
            {
                options.Log?.Invoke($"{info.TitleId}: decrypting PFS with {Path.GetFileName(license)}");
                new PfsDecryptor(dir, PkgInstaller.ReadKlicensee(license)) { Log = options.Log }.DecryptInPlace();
            }
        }

        if (File.Exists(eboot) && EbootNeedsLicense(eboot) && license == null)
        {
            string msg = $"{info.TitleId}: eboot.bin is an encrypted NPDRM executable and no license was found. " +
                         "Use a dump that includes sce_sys/package/work.bin, or provide the work.bin/.rif license (--license=<file>).";
            options.Log?.Invoke("Warning: " + msg + (info.Kind == VpkContentKind.App
                ? " It is installed, but it will not start until its license is installed."
                : " The base game's license will be used when it is installed."));
        }

        // keep a user-supplied license where the loader looks for it (app0:sce_sys/package/work.bin)
        if (license != null && options.LicensePath != null && license == options.LicensePath && !File.Exists(workBin)
            && info.Kind != VpkContentKind.AddCont)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(workBin)!);
            File.Copy(license, workBin);
        }
    }

    private static string? FindLicense(VpkContentInfo info, string dir, string ux0Root, string? userLicense)
    {
        if (userLicense != null)
        {
            if (!File.Exists(userLicense))
            {
                throw new FileNotFoundException("License file not found", userLicense);
            }

            return userLicense;
        }
        var candidates = new List<string> { Io.Vfs.ResolveCaseInsensitive(dir, "sce_sys/package/work.bin") };
        if (info.Kind != VpkContentKind.App)
        {
            candidates.Add(Io.Vfs.ResolveCaseInsensitive(Io.FirmwareLayout.Applications.OnDevice(ux0Root, info.TitleId), "sce_sys/package/work.bin"));
        }

        string licDir = Io.FirmwareLayout.ApplicationLicenses.OnDevice(ux0Root, info.TitleId);
        if (Directory.Exists(licDir))
        {
            candidates.AddRange(Directory.GetFiles(licDir, "*.rif"));
        }

        return candidates.FirstOrDefault(p => File.Exists(p) && new FileInfo(p).Length >= 0x60);
    }

    private static byte[] ReadHead(string path, int max)
    {
        using FileStream fs = File.OpenRead(path);
        byte[] buf = new byte[(int)Math.Min(max, fs.Length)];
        fs.ReadExactly(buf);
        return buf;
    }

    /// <summary>A PFS-encrypted eboot.bin is neither a SELF nor an ELF.</summary>
    private static bool LooksEncrypted(string eboot) => LooksEncrypted(ReadHead(eboot, 16));

    private static bool LooksEncrypted(ReadOnlySpan<byte> head) => !SelfDecryptor.IsSelf(head) && !SelfDecryptor.IsElf(head);

    private static bool EbootNeedsLicense(string eboot) => SelfDecryptor.RequiresKlicensee(ReadHead(eboot, 0x10000));

    /// <summary>Swaps the freshly extracted folder in; the previous install is kept until the move succeeded.</summary>
    internal static void MoveIntoPlace(string tmp, string dest, string tmpRoot, Action<string>? log)
    {
        long started = Stopwatch.GetTimestamp();
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        string? backup = null;
        if (Directory.Exists(dest))
        {
            backup = Path.Combine(tmpRoot, Guid.NewGuid().ToString("N") + "-old");
            Directory.Move(dest, backup);
        }
        try
        {
            Directory.Move(tmp, dest);
        }
        catch
        {
            if (backup != null)
            {
                Directory.Move(backup, dest);
            }

            throw;
        }
        log?.Invoke($"install: move {Ms(started)} ms");
        if (backup != null)
        {
            started = Stopwatch.GetTimestamp();
            if (!TryDelete(backup))
            {
                log?.Invoke($"Could not remove the previous version at {backup}");
            }

            log?.Invoke($"install: old copy removed {Ms(started)} ms");
        }
    }

    internal static bool TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static void TryDeleteIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
