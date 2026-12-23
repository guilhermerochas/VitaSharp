using VitaSharp.Core.Io;
using VitaSharp.Core.Package;
using VitaSharp.Core.Util;
using VitaSharp.Desktop;

namespace VitaSharp.Tests;

/// <summary>
/// The command line's <c>install game.pkg</c> treats a .pkg as the launcher and "Theme by link" do: a developer package
/// (a community theme made with the SDK's tools) opens with the installed firmware's SceNpDrm key and installs with the
/// licence it carries, none asked; without that firmware it is refused saying why; any other PS Vita package still needs
/// its licence on the command line. The packages are made in memory (<see cref="DeveloperPkgTests"/>).
/// </summary>
public sealed class CliDeveloperPkgTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vitasharp-clidevpkg-").FullName;

    public void Dispose() => TempFolder.DeleteQuietly(_root);

    private string Ux0 => Path.Combine(_root, "fs", "ux0");

    [Fact]
    public void ADeveloperPackageInstallsWithTheFirmwaresKeyAndTheLicenceItCarries()
    {
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme();
        (int code, string output, string error) = Run(package.Bytes, () => package.Key);

        Assert.True(code == 0, output + error);
        Assert.Contains($"pkg: debug package {DeveloperPkgTests.ContentId}: installed with the licence it carries, none asked", output);
        Assert.Contains("Installed ", output);
        string themeId = FirmwareLayout.ThemeId(DeveloperPkgTests.ContentId);
        string fsRoot = Path.Combine(_root, "fs");
        Assert.Equal(DeveloperPkgTests.ThemeXml, File.ReadAllText(FirmwareLayout.Themes.Host(fsRoot, themeId, "theme.xml")));
        Assert.Equal(new byte[0x200], File.ReadAllBytes(FirmwareLayout.ThemeLicenses.Host(fsRoot, themeId, PkgInstaller.AccountRifName)));
    }

    [Fact]
    public void ADeveloperPackageWithoutTheFirmwareIsRefusedSayingWhy()
    {
        DeveloperPkgTests.Package package = DeveloperPkgTests.BuildTheme();
        (int code, _, string error) = Run(package.Bytes, static () => null);

        Assert.Equal(1, code);
        Assert.Contains("developer package", error);
        Assert.Contains("no firmware", error);
    }

    [Fact]
    public void AnotherPackageStillNeedsItsLicenceAndNeverAsksForTheKey()
    {
        byte[] package = PkgFixture.Build(PkgInstallTests.ContentId, "Pkg Test", ("eboot.bin", new byte[1000]));
        Func<byte[]?> noKey = static () => throw new InvalidOperationException("no developer key is asked");

        (int refused, _, string error) = Run(package, noKey);
        Assert.Equal(1, refused);
        Assert.Contains("needs its license", error);

        (int code, string output, string errors) = Run(package, noKey, PkgInstallTests.Zrif);
        Assert.True(code == 0, output + errors);
        Assert.True(File.Exists(FirmwareLayout.Applications.Host(Path.Combine(_root, "fs"), "PCSE00000", "eboot.bin")));
        Assert.DoesNotContain("debug package", output);
    }

    private (int Code, string Output, string Error) Run(byte[] package, Func<byte[]?> key, params string[] rest)
    {
        string path = Path.Combine(_root, "game.pkg");
        File.WriteAllBytes(path, package);
        var output = new StringWriter();
        var error = new StringWriter();
        int code = Program.InstallPkgCli(path, rest, key, Ux0, output, error, static () => { });
        return (code, output.ToString(), error.ToString());
    }
}
