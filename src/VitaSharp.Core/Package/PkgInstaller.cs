using VitaSharp.Core.Crypto;
using VitaSharp.Core.Package.Pfs;

namespace VitaSharp.Core.Package;

public sealed record InstalledTitle(string TitleId, string Title, string Path, PkgContentType Type)
{
    /// <summary>The kind of package installed (null for VPKs).</summary>
    public PkgKind? Kind { get; init; }
}

/// <summary>What a .pkg is, read from its header before installing (the UIs ask for a license only when it needs one).</summary>
public sealed record PkgInfo(PkgKind Kind, string ContentId, string TitleId, string Title)
{
    /// <summary>A developer package (<see cref="PkgReader.IsDeveloperPackage"/>): installed with the licence it carries,
    /// none is asked.</summary>
    public bool IsDeveloperPackage { get; init; }

    public bool NeedsLicense => Kind.NeedsLicense();

    /// <summary>The person is asked for the licence ("Theme by link", a .pkg picked from the disk): a PS Vita package
    /// other than a developer one, which carries its own.</summary>
    public bool AsksForLicense => NeedsLicense && !IsDeveloperPackage;

    public string Description => Kind.Describe();
}

/// <summary>A PS Vita package was given without its license.</summary>
public sealed class LicenseRequiredException(string message) : InvalidOperationException(message);

/// <summary>Installs a retail .pkg into the virtual ux0: a PS Vita package with its license (work.bin / .rif /
/// zRIF), a PlayStation Mobile package with its PSM license (<see cref="PsmPkgInstaller"/>), or a PSP/PSone package,
/// which needs none (<see cref="PspPkgInstaller"/>).</summary>
public static class PkgInstaller
{
    /// <summary>The license file name of the emulated unit's account (account 0), as sceNpDrmGetRifName and
    /// scePsmDrmGetRifName give it: the name a license is installed under where the console names it by account
    /// (ux0:psm/&lt;id&gt;/RO/License, ux0:license/app/&lt;id&gt;).</summary>
    public const string AccountRifName = "6488b73b912a753a492e2714e9b38bc7.rif";

    /// <summary>Reads what <paramref name="pkgPath"/> is (kind, IDs, title) without installing it.</summary>
    public static PkgInfo Inspect(string pkgPath, Func<byte[]?>? developerKey = null) =>
        Inspect(new FileStream(pkgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), developerKey);

    /// <summary>Reads what the package in <paramref name="pkgStream"/> is (seekable; disposed here);
    /// <paramref name="developerKey"/> as <see cref="PkgReader"/>'s.</summary>
    public static PkgInfo Inspect(Stream pkgStream, Func<byte[]?>? developerKey = null)
    {
        using var pkg = new PkgReader(pkgStream, developerKey);
        PkgKind kind = pkg.Kind;
        Sfo? sfo = pkg.ParamSfo.Length > 0 ? new Sfo(pkg.ParamSfo) : kind.IsPspEmu() ? PspPkgInstaller.EbootSfo(pkg) : null;
        string titleId = sfo?.TitleId is { Length: > 0 } t ? t : pkg.TitleId;
        return new PkgInfo(kind, pkg.ContentId, titleId, sfo?.Title is { Length: > 0 } title ? title : pkg.ContentId)
        {
            IsDeveloperPackage = pkg.IsDeveloperPackage,
        };
    }

    /// <summary>Installs a PSP/PSone package, which needs no license (a Vita package is refused with
    /// <see cref="LicenseRequiredException"/>).</summary>
    public static InstalledTitle InstallWithoutLicense(string pkgPath, string ux0Root, PspInstallOptions? options = null,
                                                       Action<string>? log = null, Action<InstallProgress>? progress = null,
                                                       CancellationToken cancellationToken = default) =>
        InstallWithoutLicense(new FileStream(pkgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20), ux0Root, options, log, progress, cancellationToken);

    /// <summary>Installs the PSP/PSone package read from <paramref name="pkgStream"/> (seekable; disposed here).</summary>
    public static InstalledTitle InstallWithoutLicense(Stream pkgStream, string ux0Root, PspInstallOptions? options = null,
                                                       Action<string>? log = null, Action<InstallProgress>? progress = null,
                                                       CancellationToken cancellationToken = default)
    {
        var pkg = new PkgReader(pkgStream);
        PkgKind kind;
        try
        {
            kind = pkg.Kind;
        }
        catch
        {
            pkg.Dispose();
            throw;
        }
        if (kind.NeedsLicense())
        {
            pkg.Dispose();
            throw new LicenseRequiredException($"This is a {kind.Describe()} package ({pkg.ContentId}): it needs its license (work.bin, .rif or zRIF)");
        }
        return PspPkgInstaller.Install(pkg, ux0Root, options, log, progress, cancellationToken);
    }

    public static byte[] ReadKlicensee(string licensePath)
    {
        byte[] rif = File.ReadAllBytes(licensePath);
        if (rif.Length < 0x60)
        {
            throw new InvalidDataException("License file is too small");
        }

        return rif.AsSpan(0x50, 16).ToArray();
    }

    /// <summary>Reads a license given as a .rif/work.bin path or as a zRIF string.</summary>
    public static byte[] ReadLicense(string licenseOrZrif)
    {
        if (File.Exists(licenseOrZrif))
        {
            return File.ReadAllBytes(licenseOrZrif);
        }

        if (Zrif.LooksLikeZrif(licenseOrZrif))
        {
            return Zrif.Decode(licenseOrZrif);
        }

        throw new FileNotFoundException($"License not found (not a file nor a zRIF): {licenseOrZrif}");
    }

    /// <summary>The licence bytes a package described by <paramref name="info"/> is installed with ("Theme by link" and
    /// a .pkg picked from the disk): none when none is asked (a developer package is installed with the one it
    /// carries), else <paramref name="licenseOrZrif"/> as <see cref="ReadLicense"/> reads it.</summary>
    public static byte[] LicenseFor(PkgInfo info, string? licenseOrZrif)
    {
        if (!info.AsksForLicense)
        {
            return [];
        }

        return ReadLicense(licenseOrZrif
            ?? throw new LicenseRequiredException($"This is a {info.Description} package ({info.ContentId}): it needs its license (work.bin, .rif or zRIF)"));
    }

    public static InstalledTitle Install(string pkgPath, string licensePath, string ux0Root,
                                         Action<string>? log = null, Action<InstallProgress>? progress = null,
                                         CancellationToken cancellationToken = default) =>
        Install(pkgPath, ReadLicense(licensePath), ux0Root, log, progress, cancellationToken);

    /// <summary>Installs <paramref name="pkgPath"/> with the license bytes (.rif/work.bin contents or a decoded zRIF).</summary>
    public static InstalledTitle Install(string pkgPath, byte[] license, string ux0Root,
                                         Action<string>? log = null, Action<InstallProgress>? progress = null,
                                         CancellationToken cancellationToken = default, Func<byte[]?>? developerKey = null) =>
        Install(new FileStream(pkgPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20), license, ux0Root, log, progress, cancellationToken,
            developerKey);

    /// <summary>
    /// Installs the package read from <paramref name="pkgStream"/> (seekable; disposed here). Each file is read,
    /// decrypted (the package's AES-CTR layer, then the PFS layer with the license's klicensee) and written once; the
    /// writes run on a second thread while the next chunk is read, both below normal priority.
    /// </summary>
    public static InstalledTitle Install(Stream pkgStream, byte[] license, string ux0Root,
                                         Action<string>? log = null, Action<InstallProgress>? progress = null,
                                         CancellationToken cancellationToken = default, Func<byte[]?>? developerKey = null)
    {
        var reader = new PkgReader(pkgStream, developerKey);
        PkgKind kind;
        try
        {
            kind = reader.Kind;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
        if (kind.IsPspEmu())
        {
            log?.Invoke($"{kind.Describe()} package: it needs no license, the one given is not used");
            return PspPkgInstaller.Install(reader, ux0Root, null, log, progress, cancellationToken);
        }
        if (kind == PkgKind.VitaPsm)
        {
            return PsmPkgInstaller.Install(reader, license, ux0Root, log, progress, cancellationToken);
        }
        if (reader.IsDeveloperPackage)
        {
            log?.Invoke($"pkg: debug package, key from SceNpDrm (entry 0xF @0x{reader.DeveloperKeyOffset:X})");
            if (license.Length == 0)
            {
                license = DeveloperLicense(reader);
            }
        }
        if (license.Length < 0x60)
        {
            reader.Dispose();
            throw new InvalidDataException("License file is too small");
        }
        using PkgReader pkg = reader;
        string licContent = Zrif.ContentId(license);
        if (licContent.Length == 36 && licContent != pkg.ContentId)
        {
            throw new InvalidDataException($"The license is for {licContent}, the package is {pkg.ContentId}");
        }

        var sfo = new Sfo(pkg.ParamSfo);
        PkgContentType type = pkg.ContentType;
        if (type == PkgContentType.App && sfo.Category == "gp")
        {
            type = PkgContentType.Patch;
        }

        string titleId = sfo.TitleId.Length > 0 ? sfo.TitleId : pkg.TitleId;
        // both name the folder that is replaced below
        if (!Io.SafePath.IsName(titleId) || !Io.SafePath.IsName(pkg.ContentId)
            || (type == PkgContentType.Dlc && !Io.SafePath.IsName(pkg.ContentId[20..])))
        {
            throw new InvalidDataException($"The package has no usable title ID (\"{titleId}\", {pkg.ContentId})");
        }

        string dest = type switch
        {
            PkgContentType.App => Io.FirmwareLayout.Applications.OnDevice(ux0Root, titleId),
            PkgContentType.Patch => Io.FirmwareLayout.Patches.OnDevice(ux0Root, titleId),
            PkgContentType.Dlc => Io.FirmwareLayout.AddCont.OnDevice(ux0Root, titleId, pkg.ContentId[20..]),
            _ => Io.FirmwareLayout.Themes.OnDevice(ux0Root, Io.FirmwareLayout.ThemeId(pkg.ContentId)),
        };
        // the licence goes where the firmware keeps it (the promoter: ux0:license/app/<title id>, addcont/<title
        // id>/<content folder>, theme/<theme id>)
        string licDir = type switch
        {
            PkgContentType.App or PkgContentType.Patch => Io.FirmwareLayout.ApplicationLicenses.OnDevice(ux0Root, titleId),
            PkgContentType.Dlc => Io.FirmwareLayout.AddContLicenses.OnDevice(ux0Root, titleId, pkg.ContentId[20..]),
            _ => Io.FirmwareLayout.ThemeLicenses.OnDevice(ux0Root, Io.FirmwareLayout.ThemeId(pkg.ContentId)),
        };

        Thread thread = Thread.CurrentThread;
        ThreadPriority priority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal; // the reader/decryptor; the writer thread is below normal too
        try
        {
            // The package is extracted beside the installed folder and swapped in when it is complete (as the .vpk
            // installer does, VpkInstaller.MoveIntoPlace): a corrupt or cancelled package over an installed game leaves
            // the game as it was. What was installed is replaced whole, as before.
            string temporaryRoot = Path.Combine(ux0Root, VpkInstaller.TemporaryFolder);
            string temporary = Path.Combine(temporaryRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                Extract(pkg, license.AsSpan(0x50, 16).ToArray(), temporary, log, progress, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                VpkInstaller.MoveIntoPlace(temporary, dest, temporaryRoot, log);
            }
            finally
            {
                VpkInstaller.TryDelete(temporary);
                VpkInstaller.TryDeleteIfEmpty(temporaryRoot);
            }
        }
        finally
        {
            thread.Priority = priority;
        }

        Directory.CreateDirectory(licDir);
        // a theme's has the name the firmware asks SceNpDrm for, the only one it opens
        File.WriteAllBytes(Path.Combine(licDir, type == PkgContentType.Theme ? AccountRifName : pkg.ContentId + ".rif"), license);
        Directory.CreateDirectory(Path.Combine(dest, "sce_sys", "package"));
        File.WriteAllBytes(Path.Combine(dest, "sce_sys", "package", "work.bin"), license);
        if (type is PkgContentType.App or PkgContentType.Patch)
        {
            AppMeta.Installed(ux0Root, titleId, log);
        }
        else if (type == PkgContentType.Theme)
        {
            ThemeOrigin.Write(dest, ThemeOrigin.Package);
            if (Path.GetDirectoryName(Path.GetFullPath(Path.TrimEndingDirectorySeparator(ux0Root))) is { } fsRoot)
            {
                CustomTheme.Register(fsRoot, dest, log);
            }
        }

        return new InstalledTitle(titleId, sfo.Title, dest, type) { Kind = kind };
    }

    /// <summary>The licence a developer package carries (sce_sys/package/temp.bin, zeroed as the SDK's tools write it;
    /// the console installs it as the package's work.bin), or a zeroed one when it has none.</summary>
    private static byte[] DeveloperLicense(PkgReader pkg) =>
        FindEntry(pkg, "sce_sys/package/temp.bin") is { DataSize: >= 0x60 and <= 0x1000 } temp ? ReadEntry(pkg, temp) : new byte[0x200];

    private static PkgEntry? FindEntry(PkgReader pkg, string name) =>
        pkg.Entries.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static byte[] ReadEntry(PkgReader pkg, PkgEntry pkgEntry)
    {
        var ms = new MemoryStream((int)pkgEntry.DataSize);
        pkg.Extract(pkgEntry, ms);
        return ms.ToArray();
    }

    private static void Extract(PkgReader pkg, byte[] klicensee, string dest, Action<string>? log,
                        Action<InstallProgress>? progress, CancellationToken ct)
    {
        // The PFS image (sce_pfs/files.db + unicv.db) is read first, so the files can be decrypted as they are written.
        // A developer package keeps its files in the clear (the SDK's tools; the PFS description beside them is the one
        // the console opens with its developer key): they are installed as stored, without the description.
        PfsPlan? pfsPlan = null;
        if (pkg.IsDeveloperPackage)
        {
            log?.Invoke("pkg: debug package, files installed as stored (sce_pfs left out)");
        }
        else if (FindEntry(pkg, "sce_pfs/files.db") is { } filesDb)
        {
            PkgEntry unicv = FindEntry(pkg, "sce_pfs/unicv.db")
                ?? throw new InvalidDataException("PFS: the package has sce_pfs/files.db but no sce_pfs/unicv.db");
            pfsPlan = new PfsDecryptor(klicensee).Plan(ReadEntry(pkg, filesDb), ReadEntry(pkg, unicv));
        }

        bool Skipped(PkgEntry e) => (pfsPlan != null || pkg.IsDeveloperPackage) && (e.Name.StartsWith("sce_pfs/", StringComparison.OrdinalIgnoreCase)
                                                   || e.Name.Equals("sce_pfs", StringComparison.OrdinalIgnoreCase));
        var files = pkg.Entries.Where(e => !e.IsDirectory && !Skipped(e)).ToList();
        long total = files.Sum(e => (long)e.DataSize);
        var reporter = new InstallProgressReporter(progress, total);
        reporter.Flush();

        TimeSpan readTime = default, ctrTime = default, pfsTime = default;
        int decrypted = 0, plain = 0;
        using AesUtil.Ctr ctr = pkg.CreateCipher();
        using (var writer = new FileWritePipeline(PfsPlan.ChunkBytes, 4, n => reporter.Add(n), ct))
        {
            foreach (PkgEntry e in pkg.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (Skipped(e))
                {
                    continue;
                }

                if (!Io.SafePath.IsInside(e.Name))
                {
                    throw new InvalidDataException($"The package has an invalid file name: {e.Name}");
                }

                string target = Path.Join(dest, e.Name.Replace('/', Path.DirectorySeparatorChar));
                if (e.IsDirectory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }

                long size = (long)e.DataSize;
                PfsTable? table = null;
                PfsNode? node = null;
                if (pfsPlan != null && size > 0 && PfsPlan.IsCandidatePath(e.Name) && pfsPlan.HeadBytes > 0)
                {
                    byte[] head = writer.Rent();
                    try
                    {
                        Span<byte> h = head.AsSpan(0, (int)Math.Min(size, Math.Min(pfsPlan.HeadBytes, head.Length)));
                        (TimeSpan r, TimeSpan d) = pkg.ReadData(e, 0, h, ctr);
                        readTime += r;
                        ctrTime += d;
                        table = pfsPlan.Match(size, h);
                    }
                    finally
                    {
                        writer.Return(head);
                    }
                    if (table != null)
                    {
                        node = pfsPlan.Node(e.Name);
                    }
                }
                PfsSectorCipher? cipher = table != null && node!.Encrypted ? pfsPlan!.Cipher(table) : null;
                if (cipher != null)
                {
                    decrypted++;
                    log?.Invoke($"decrypt {e.Name}");
                }
                else if (table != null)
                {
                    plain++;
                    log?.Invoke($"plain   {e.Name}");
                }

                // Trim the sector padding of PFS files back to their logical size (files.db).
                long keep = node != null ? Math.Min(size, node.Size) : size;
                writer.Open(target, keep);
                int chunk = cipher?.ChunkSize(writer.BufferSize) ?? writer.BufferSize;
                if (chunk > writer.BufferSize)
                {
                    throw new NotSupportedException($"PFS sector size {table!.SectorSize} is too large");
                }

                for (long pos = 0; pos < size; pos += chunk)
                {
                    int n = (int)Math.Min(chunk, size - pos);
                    byte[] buf = writer.Rent();
                    Span<byte> span = buf.AsSpan(0, n);
                    (TimeSpan r, TimeSpan d) = pkg.ReadData(e, pos, span, ctr);
                    readTime += r;
                    ctrTime += d;
                    if (cipher != null)
                    {
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        cipher.Decrypt(span, pos);
                        pfsTime += System.Diagnostics.Stopwatch.GetElapsedTime(t0);
                    }
                    int write = (int)Math.Clamp(keep - pos, 0, n);
                    if (write > 0)
                    {
                        writer.Write(buf, write);
                    }
                    else
                    {
                        writer.Return(buf);
                    }

                    ct.ThrowIfCancellationRequested();
                }
                writer.Close(node?.Size);
            }
            pfsPlan?.EnsureAllMatched();
            writer.Complete();

            double mb = writer.BytesWritten / (1024.0 * 1024);
            string Rate(TimeSpan t) => t.TotalSeconds > 0 ? $"{mb / t.TotalSeconds:N0} MB/s" : "-";
            log?.Invoke($"Extracted {pkg.Entries.Count} entries to {dest}" +
                        (pfsPlan != null ? $" ({decrypted} PFS-decrypted, {plain} plain)" : ""));
            log?.Invoke($"Install: {mb:N0} MB in {reporter.Elapsed.TotalSeconds:N1} s ({Rate(reporter.Elapsed)}); " +
                        $"read {readTime.TotalSeconds:N1} s ({Rate(readTime)}), AES-CTR {ctrTime.TotalSeconds:N1} s ({Rate(ctrTime)}), " +
                        $"PFS {pfsTime.TotalSeconds:N1} s ({Rate(pfsTime)}), write {writer.WriteTime.TotalSeconds:N1} s ({Rate(writer.WriteTime)})");
        }
        reporter.Finish();
    }
}
