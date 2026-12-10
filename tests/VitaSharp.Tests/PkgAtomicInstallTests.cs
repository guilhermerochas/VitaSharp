using VitaSharp.Core.Package;

namespace VitaSharp.Tests;

/// <summary>
/// A package or a folder that fails half way (a truncated or cancelled .pkg, a copy that stops) over an installed game
/// leaves the installed game as it was: the new version is written beside it and swapped in only when it is complete
/// (as the .vpk installer does), instead of the old folder being deleted first.
/// </summary>
public class PkgAtomicInstallTests
{
    private static readonly byte[] s_oldEboot = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
    private static readonly byte[] s_oldData = Enumerable.Range(0, 300).Select(i => (byte)(i * 3)).ToArray();

    private static string GameFolder(string ux0) => Path.Combine(ux0, "app", "PCSE00000");

    private static void InstallVersion1(string root, string ux0)
    {
        string pkg = Path.Combine(root, "v1.pkg");
        File.WriteAllBytes(pkg, PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test", ("eboot.bin", s_oldEboot), ("data", null), ("data/old.bin", s_oldData)));
        PkgInstaller.Install(pkg, PkgInstallTests.Zrif, ux0);
    }

    private static void AssertVersion1Intact(string ux0)
    {
        string game = GameFolder(ux0);
        Assert.Equal(s_oldEboot, File.ReadAllBytes(Path.Combine(game, "eboot.bin")));
        Assert.Equal(s_oldData, File.ReadAllBytes(Path.Combine(game, "data", "old.bin")));
        Assert.False(File.Exists(Path.Combine(game, "new-a.bin")), "a file of the failed version is in the installed game");
    }

    /// <summary>No half-written copy is left beside the games: the application folder holds only the title.</summary>
    private static void AssertNothingLeftBeside(string ux0)
    {
        Assert.Equal(["PCSE00000"], Directory.GetDirectories(Path.Combine(ux0, "app")).Select(directory => Path.GetFileName(directory) ?? "").ToArray());
        string temporary = Path.Combine(ux0, VpkInstaller.TemporaryFolder);
        Assert.True(!Directory.Exists(temporary) || Directory.GetFileSystemEntries(temporary).Length == 0, "the temporary folder keeps a copy of the failed install");
    }

    [Fact]
    public void ATruncatedPackageOverAnInstalledGameLeavesTheGameAsItWas()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-pkg-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            InstallVersion1(dir.FullName, ux0);

            byte[] version2 = PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test",
                ("eboot.bin", new byte[2000]), ("new-a.bin", new byte[40_000]), ("new-b.bin", new byte[40_000]));
            string pkg = Path.Combine(dir.FullName, "v2.pkg");
            File.WriteAllBytes(pkg, version2[..^30_000]); // the last file is cut short
            Assert.ThrowsAny<Exception>(() => PkgInstaller.Install(pkg, PkgInstallTests.Zrif, ux0));

            AssertVersion1Intact(ux0);
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void ACancelledPackageOverAnInstalledGameLeavesTheGameAsItWas()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-pkg-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            InstallVersion1(dir.FullName, ux0);

            string pkg = Path.Combine(dir.FullName, "v2.pkg");
            File.WriteAllBytes(pkg, PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test",
                ("eboot.bin", new byte[2000]), ("new-a.bin", new byte[40_000]), ("new-b.bin", new byte[40_000])));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel(); // before the first file: the install stops as soon as it looks
            Assert.ThrowsAny<OperationCanceledException>(() => PkgInstaller.Install(pkg, PkgInstallTests.Zrif, ux0, null, null, cancel.Token));

            AssertVersion1Intact(ux0);
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    /// <summary>The newer version over the old one still replaces it whole: nothing of the old folder is kept (the
    /// installed folder is the package's, as before).</summary>
    [Fact]
    public void AGoodPackageOverAnInstalledGameReplacesItAsBefore()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-pkg-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            InstallVersion1(dir.FullName, ux0);

            byte[] newEboot = Enumerable.Range(0, 2000).Select(i => (byte)(i + 7)).ToArray();
            string pkg = Path.Combine(dir.FullName, "v2.pkg");
            File.WriteAllBytes(pkg, PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test", ("eboot.bin", newEboot), ("new-a.bin", new byte[100])));
            PkgInstaller.Install(pkg, PkgInstallTests.Zrif, ux0);

            string game = GameFolder(ux0);
            Assert.Equal(newEboot, File.ReadAllBytes(Path.Combine(game, "eboot.bin")));
            Assert.True(File.Exists(Path.Combine(game, "new-a.bin")));
            Assert.False(File.Exists(Path.Combine(game, "data", "old.bin")), "the old version's file stays in the new install");
            Assert.True(File.Exists(Path.Combine(game, "sce_sys", "package", "work.bin")));
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static string SourceFolder(string root)
    {
        string source = Path.Combine(root, "source");
        Directory.CreateDirectory(Path.Combine(source, "sce_sys"));
        File.WriteAllBytes(Path.Combine(source, "eboot.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(source, "new-a.bin"), new byte[100]);
        File.WriteAllBytes(Path.Combine(source, "sce_sys", "param.sfo"), new byte[100]);
        return source;
    }

    [Fact]
    public void AFolderCopyThatStopsHalfWayOverAnInstalledGameLeavesTheGameAsItWas()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-folder-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            InstallVersion1(dir.FullName, ux0);
            string source = SourceFolder(dir.FullName);

            using var cancel = new CancellationTokenSource();
            int files = 0;
            Assert.ThrowsAny<OperationCanceledException>(() => AppFolderInstaller.Copy(source, GameFolder(ux0), ux0, cancel.Token, _ =>
            {
                if (++files == 1)
                {
                    cancel.Cancel(); // stops before the second file
                }
            }));

            AssertVersion1Intact(ux0);
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void AFolderCopyOverAnInstalledGameReplacesItAsBefore()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-folder-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            InstallVersion1(dir.FullName, ux0);
            string source = SourceFolder(dir.FullName);

            AppFolderInstaller.Copy(source, GameFolder(ux0), ux0, CancellationToken.None);

            string game = GameFolder(ux0);
            Assert.True(File.Exists(Path.Combine(game, "new-a.bin")));
            Assert.True(File.Exists(Path.Combine(game, "sce_sys", "param.sfo")));
            Assert.False(File.Exists(Path.Combine(game, "data", "old.bin")), "the old version's file stays in the new install");
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void AFolderCopyToANewPlaceCreatesIt()
    {
        DirectoryInfo dir = Directory.CreateTempSubdirectory("vitasharp-folder-atomic-");
        try
        {
            string ux0 = Path.Combine(dir.FullName, "ux0");
            string source = SourceFolder(dir.FullName);

            AppFolderInstaller.Copy(source, GameFolder(ux0), ux0, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(GameFolder(ux0), "eboot.bin")));
            AssertNothingLeftBeside(ux0);
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
