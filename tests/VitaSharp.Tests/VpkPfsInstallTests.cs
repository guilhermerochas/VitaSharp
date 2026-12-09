using System.IO.Compression;
using System.Text;
using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// Installing a VPK whose content is a PFS image (a dump of a retail game: sce_pfs/files.db + unicv.db and the files
/// stored encrypted): the installed files are the decrypted ones, byte for byte, trimmed to their size in files.db,
/// with sce_pfs/ gone; plain files of the image and files outside it are copied as they are. The files are decrypted
/// while they are extracted, as the .pkg installer does, not extracted first and then read and written a second time
/// (the whole game twice through the disk). Without a license the install is refused as before, an image whose files
/// are already decrypted is kept as it is, and the log names the time of each step of the install.
/// </summary>
public sealed class VpkPfsInstallTests : IDisposable
{
    private static readonly byte[] s_titleKey = Encoding.ASCII.GetBytes("vpk-pfs-titlekey");
    private static readonly DateTimeOffset s_archiveTime = new(new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Local));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "VitaSharpVpkPfsTests", Guid.NewGuid().ToString("N"));

    private string Ux0 => Path.Combine(_root, "ux0");

    public VpkPfsInstallTests()
    {
        Directory.CreateDirectory(Ux0);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A license (work.bin / .rif) carrying <see cref="s_titleKey"/> at 0x50, where the installer reads it.</summary>
    private static byte[] License()
    {
        byte[] license = new byte[0x200];
        s_titleKey.CopyTo(license, 0x50);
        return license;
    }

    private static byte[] Bytes(int length, int seed)
    {
        byte[] data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    /// <summary>The files of the test image: an encrypted eboot.bin (not a SELF once stored), an encrypted file of
    /// three sectors and a part, an encrypted one smaller than a sector and a plain (NENC) one.</summary>
    private static IReadOnlyList<PfsImageBuilder.Entry> ImageFiles() =>
    [
        new PfsImageBuilder.Entry("eboot.bin", Bytes(0x9123, 1), true),
        new PfsImageBuilder.Entry("data/level.bin", Bytes(3 * 0x8000 + 123, 2), true),
        new PfsImageBuilder.Entry("data/small.bin", Bytes(1000, 3), true),
        new PfsImageBuilder.Entry("data/readme.txt", Encoding.ASCII.GetBytes("plain file of the image"), false),
    ];

    /// <summary>A VPK of the image folder plus param.sfo (outside the image) and, when given, the license as
    /// sce_sys/package/work.bin.</summary>
    private MemoryStream PfsVpk(string titleId, string category, byte[]? workBin, IReadOnlyList<PfsImageBuilder.Entry>? files = null,
        string prefix = "")
    {
        string image = Path.Combine(_root, "image-" + Guid.NewGuid().ToString("N"));
        PfsImageBuilder.Write(image, s_titleKey, files ?? ImageFiles());
        Directory.CreateDirectory(Path.Combine(image, "sce_sys", "package"));
        File.WriteAllBytes(Path.Combine(image, "sce_sys", "param.sfo"), SfoWriter.Make(titleId, category));
        if (workBin != null)
        {
            File.WriteAllBytes(Path.Combine(image, "sce_sys", "package", "work.bin"), workBin);
        }

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string file in Directory.EnumerateFiles(image, "*", SearchOption.AllDirectories))
            {
                string name = prefix + Path.GetRelativePath(image, file).Replace(Path.DirectorySeparatorChar, '/');
                ZipArchiveEntry entry = zip.CreateEntry(name);
                entry.LastWriteTime = s_archiveTime;
                using Stream stream = entry.Open();
                stream.Write(File.ReadAllBytes(file));
            }
        }

        ms.Position = 0;
        return ms;
    }

    private static void AssertDecrypted(string installed, IReadOnlyList<PfsImageBuilder.Entry> files)
    {
        foreach (PfsImageBuilder.Entry entry in files)
        {
            string path = Path.Combine(installed, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(entry.Data.AsSpan().SequenceEqual(File.ReadAllBytes(path)), $"{entry.RelPath} is not the decrypted file");
        }

        Assert.False(Directory.Exists(Path.Combine(installed, "sce_pfs")), "sce_pfs/ was installed");
    }

    /// <summary>Every file of the image was written once, when it was extracted: it still has the archive's date. A file
    /// extracted and then decrypted in place (read and written a second time) has the date of that second write.</summary>
    private static void AssertWrittenOnce(string installed, IReadOnlyList<PfsImageBuilder.Entry> files)
    {
        var rewritten = new List<string>();
        foreach (PfsImageBuilder.Entry entry in files)
        {
            string path = Path.Combine(installed, entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.GetLastWriteTime(path).Year != s_archiveTime.Year)
            {
                rewritten.Add(entry.RelPath);
            }
        }

        Assert.True(rewritten.Count == 0, $"read and written a second time after the extraction: {string.Join(", ", rewritten)}");
    }

    [Fact]
    public void APfsVpkIsDecryptedWhileExtractedNotReadAndWrittenAgain()
    {
        MemoryStream vpk = PfsVpk("PCSE00501", "gd", License());
        var log = new List<string>();

        VpkInstallResult result = Assert.Single(VpkInstaller.Install(vpk, Ux0, new VpkInstallOptions { Log = log.Add }));

        Assert.True(result.Installed);
        string installed = Path.Combine(Ux0, "app", "PCSE00501");
        AssertDecrypted(installed, ImageFiles());
        Assert.Equal(License(), File.ReadAllBytes(Path.Combine(installed, "sce_sys", "package", "work.bin")));
        Assert.Contains(log, line => line.Contains("decrypting PFS with work.bin", StringComparison.Ordinal));
        AssertWrittenOnce(installed, ImageFiles());
    }

    [Fact]
    public void APfsVpkWithTheUsersLicenseIsDecryptedWhileExtracted()
    {
        string license = Path.Combine(_root, "license.rif");
        File.WriteAllBytes(license, License());
        MemoryStream vpk = PfsVpk("PCSE00502", "gd", workBin: null);

        Assert.True(Assert.Single(VpkInstaller.Install(vpk, Ux0, new VpkInstallOptions { LicensePath = license })).Installed);

        string installed = Path.Combine(Ux0, "app", "PCSE00502");
        AssertDecrypted(installed, ImageFiles());
        Assert.Equal(License(), File.ReadAllBytes(Path.Combine(installed, "sce_sys", "package", "work.bin")));
        AssertWrittenOnce(installed, ImageFiles());
    }

    [Fact]
    public void AnAddOnIsDecryptedWithTheInstalledGamesLicense()
    {
        MemoryStream game = PfsVpk("PCSE00503", "gd", License());
        Assert.True(Assert.Single(VpkInstaller.Install(game, Ux0)).Installed);
        IReadOnlyList<PfsImageBuilder.Entry> addOnFiles =
        [
            new PfsImageBuilder.Entry("dlc/costume.bin", Bytes(0x8000 + 7, 4), true),
            new PfsImageBuilder.Entry("dlc/info.txt", Encoding.ASCII.GetBytes("add-on"), false),
        ];
        MemoryStream addOn = PfsVpk("PCSE00503", "ac", workBin: null, addOnFiles);

        VpkInstallResult result = Assert.Single(VpkInstaller.Install(addOn, Ux0));

        Assert.True(result.Installed);
        AssertDecrypted(result.InstallPath, addOnFiles);
        AssertWrittenOnce(result.InstallPath, addOnFiles);
    }

    [Fact]
    public void APfsVpkWithoutALicenseIsRefusedAndNothingIsInstalled()
    {
        MemoryStream vpk = PfsVpk("PCSE00504", "gd", workBin: null);

        Assert.Throws<VpkLicenseException>(() => VpkInstaller.Install(vpk, Ux0));

        Assert.False(Directory.Exists(Path.Combine(Ux0, "app", "PCSE00504")));
        Assert.False(Directory.Exists(Path.Combine(Ux0, VpkInstaller.TemporaryFolder)));
    }

    [Fact]
    public void AnImageWhoseFilesAreAlreadyDecryptedIsInstalledAsItIs()
    {
        // the files.db/unicv.db of an image whose files a dump tool already decrypted: the eboot.bin is a plain ELF
        byte[] elf = [0x7F, (byte)'E', (byte)'L', (byte)'F', .. Bytes(0x2000, 5)];
        IReadOnlyList<PfsImageBuilder.Entry> decrypted =
        [
            new PfsImageBuilder.Entry("eboot.bin", elf, false),
            new PfsImageBuilder.Entry("data/level.bin", Bytes(0x8000 + 9, 6), false),
        ];
        MemoryStream vpk = PfsVpk("PCSE00505", "gd", License(), decrypted);
        var log = new List<string>();

        Assert.True(Assert.Single(VpkInstaller.Install(vpk, Ux0, new VpkInstallOptions { Log = log.Add })).Installed);

        string installed = Path.Combine(Ux0, "app", "PCSE00505");
        Assert.Equal(elf, File.ReadAllBytes(Path.Combine(installed, "eboot.bin")));
        Assert.True(File.Exists(Path.Combine(installed, "sce_pfs", "files.db")), "the image's sce_pfs/ is kept as before");
        Assert.Contains(log, line => line.Contains("already decrypted", StringComparison.Ordinal));
    }

    [Fact]
    public void ReinstallingTheSamePfsVpkIsSkippedAndAForcedReinstallGivesTheSameFiles()
    {
        Assert.True(Assert.Single(VpkInstaller.Install(PfsVpk("PCSE00506", "gd", License()), Ux0)).Installed);
        string installed = Path.Combine(Ux0, "app", "PCSE00506");
        AssertDecrypted(installed, ImageFiles());

        VpkInstallResult forced = Assert.Single(VpkInstaller.Install(PfsVpk("PCSE00506", "gd", License()), Ux0,
            new VpkInstallOptions { Reinstall = true }));

        Assert.True(forced.Installed);
        Assert.True(forced.Replaced);
        AssertDecrypted(installed, ImageFiles());
    }

    /// <summary>F8/log: each step of a VPK install says how long it took ("install: &lt;step&gt; &lt;ms&gt; ms"), as the
    /// .pkg installer's summary does, so a slow install shows which step to look at.</summary>
    [Fact]
    public void TheLogNamesTheTimeOfEachStep()
    {
        var log = new List<string>();
        Assert.True(Assert.Single(VpkInstaller.Install(PfsVpk("PCSE00507", "gd", License()), Ux0, new VpkInstallOptions { Log = log.Add })).Installed);
        Assert.True(Assert.Single(VpkInstaller.Install(PfsVpk("PCSE00507", "gd", License()), Ux0,
            new VpkInstallOptions { Log = log.Add, Reinstall = true })).Installed);

        foreach (string step in new[] { "inspect", "extract", "license", "move", "old copy removed", "library" })
        {
            Assert.Contains(log, line => line.StartsWith($"install: {step} ", StringComparison.Ordinal) && line.Contains(" ms", StringComparison.Ordinal));
        }

        Assert.Contains(log, line => line.StartsWith("install: extract ", StringComparison.Ordinal) && line.Contains("MB/s", StringComparison.Ordinal));
    }
}
