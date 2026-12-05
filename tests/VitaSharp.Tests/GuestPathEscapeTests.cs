using System.Text;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Hle.Np;
using VitaSharp.Core.Io;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Package;
using VitaSharp.Core.Shell;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// No name a guest program, a package or a theme gives reaches the host outside the folder it belongs to: a drive, a
/// network share, "..", an alternate stream or a Windows device is no such file. Everything is in temporary folders.
/// </summary>
[Collection("guest")]
public sealed class GuestPathEscapeTests : IDisposable
{
    private const int NotFound = unchecked((int)0x80010002);
    private const int BadParameter = unchecked((int)0x80802002);
    private const int MountNotFound = unchecked((int)0x80802012);
    private const int ReadOnly = 1;
    private const int ReadWriteCreate = 0x203;

    private readonly HleHarness _harness;
    private readonly DirectoryInfo _outside = Directory.CreateTempSubdirectory("vitasharp-outside-");
    private readonly string _secret;

    public GuestPathEscapeTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "pathescape");
        _secret = Path.Combine(_outside.FullName, "secret.txt");
        File.WriteAllText(_secret, "the user's");
    }

    public void Dispose()
    {
        _harness.Dispose();
        _outside.Delete(true);
    }

    private string HostOfUx0 => Path.Combine(_harness.Root, "ux0") + Path.DirectorySeparatorChar;

    [Theory]
    [InlineData("ux0:C:/x")]
    [InlineData("ux0:C:x")]
    [InlineData("UX0:c:/X")]
    [InlineData("ux0:data/C:/x")]
    [InlineData("ux0:/../x")]
    [InlineData("ux0:data/../../../x")]
    [InlineData("ux0:..\\..\\x")]
    [InlineData("ux0:data/.. /.. /.. /x")]
    [InlineData("ux0://server/share/x")]
    [InlineData("ux0:\\\\server\\share\\x")]
    [InlineData("ux0:\\\\?\\C:\\x")]
    [InlineData("ux0:\\\\.\\C:\\x")]
    [InlineData("ux0:data/NUL")]
    [InlineData("ux0:data/con.txt")]
    public void APathStaysInItsDevice(string guest)
    {
        string? host = _harness.Emu.Vfs.Resolve(guest);

        Assert.True(host == null || Path.GetFullPath(host).StartsWith(HostOfUx0, StringComparison.OrdinalIgnoreCase), host);
    }

    [Theory]
    [InlineData("data/a..b.txt")]
    [InlineData("data/..hidden")]
    [InlineData("data/console.txt")]
    [InlineData("data/com.dat")]
    [InlineData("data/./save 1.bin")]
    [InlineData("data//level1///a.gxt")]
    [InlineData("data/level1/")]
    [InlineData("data/name ending in a dot.")]
    [InlineData("data/name ending in a space ")]
    [InlineData("DATA/Level1/FILE.TXT")]
    [InlineData("data/a/b/../c.txt")]
    [InlineData("data/São João/música é.at9")]
    [InlineData("data/セーブ/データ.bin")]
    [InlineData("data/a name of more than one hundred characters, as the long ones a few games give to their localized movie files.mp4")]
    public void OrdinaryNamesAreServed(string name)
    {
        string expected = Path.TrimEndingDirectorySeparator(Path.GetFullPath(HostOfUx0 + name));

        Assert.Equal(expected, Path.GetFullPath(_harness.Emu.Vfs.Resolve("ux0:" + name)!));
    }

    [Fact]
    public void AFileOutsideIsNeitherReadWrittenListedNorRemoved()
    {
        IoFileMgr io = _harness.Module<IoFileMgr>();
        string guest = "ux0:" + _secret.Replace('\\', '/');
        string created = "ux0:" + Path.Combine(_outside.FullName, "new.txt").Replace('\\', '/');

        Assert.Equal(NotFound, Call(io, "sceIoOpen", guest, ReadOnly, 0));
        Assert.Equal(NotFound, Call(io, "sceIoOpen", created, ReadWriteCreate, 0x1FF));
        Assert.True(Call(io, "sceIoRemove", guest) < 0);
        Assert.True(Call(io, "sceIoDopen", "ux0:" + _outside.FullName.Replace('\\', '/')) < 0);

        Assert.Equal([_secret], Directory.GetFileSystemEntries(_outside.FullName));
        Assert.Equal("the user's", File.ReadAllText(_secret));
    }

    [Fact]
    public void AnAlternateStreamIsNoFile()
    {
        IoFileMgr io = _harness.Module<IoFileMgr>();
        string host = _harness.Emu.Vfs.Resolve("ux0:data/a.txt")!;
        Directory.CreateDirectory(Path.GetDirectoryName(host)!);
        File.WriteAllText(host, "a");

        Assert.Equal(NotFound, Call(io, "sceIoOpen", "ux0:data/a.txt:b", ReadWriteCreate, 0x1FF));
        Assert.Null(_harness.Emu.Vfs.Resolve("ux0:data/a.txt:b"));
    }

    [Fact]
    public void AMountByTitleIdStaysInItsFolder()
    {
        AppMgr appMgr = _harness.Module<AppMgr>();
        Directory.CreateDirectory(FirmwareLayout.SaveData.Host(_harness.Root));
        uint mountPoint = _harness.Alloc(16);
        uint id = _harness.Alloc(0x40);

        Assert.Equal(BadParameter, Call(appMgr, "sceAppMgrWorkDirMountById", 205, "../../../", mountPoint));
        GuestMemory.WriteCString(id, "../../../_..", 16);
        // 303 is the shell's (SceAppMgr 3.74 refuses anyone else before it reads the title ID)
        ProgramAccess caller = _harness.Emu.Access;
        _harness.Emu.Access = new ProgramAccess(0x2800000000000001UL, null, true);
        Assert.Equal(BadParameter, Call(appMgr, "sceAppMgrTrophyMountById", 303, id, mountPoint));
        _harness.Emu.Access = caller;
        GuestMemory.WriteCString(id, "../../../../..", 16);
        Assert.Equal(MountNotFound, Call(appMgr, "sceAppMgrSaveDataAddMount", id));
        GuestMemory.Fill(id, 0, 16);
        GuestMemory.WriteCString(id, "../../../..", 12);
        Assert.True(Call(_harness.Module<AppUtil>(), "sceAppUtilSaveDataMount", id, 0u) < 0);

        Assert.False(_harness.Emu.Vfs.IsMounted("savedata1"));
    }

    [Fact]
    public void AFolderOfTheFirmwareRefusesAPartThatLeavesIt()
    {
        Assert.Throws<InvalidDataException>(() => FirmwareLayout.SaveData.Host(_harness.Root, "../../x"));
        Assert.Throws<InvalidDataException>(() => FirmwareLayout.GuestToHost(_harness.Root, "ux0:app/../../../x"));
    }

    [Fact]
    public void ATrophySignatureIsNotWrittenOutside()
    {
        string root = Path.Combine(_outside.FullName, "fs");

        TrophyUnlocks.SaveSignature(root, "../../../../../x", new byte[TrophyUnlocks.SignatureSize]);

        Assert.False(File.Exists(Path.Combine(_outside.FullName, "x.sig")));
    }

    [Fact]
    public void AThemeNamesNoFileOutsideItsFolder()
    {
        string theme = Path.Combine(_harness.Root, "theme");
        Directory.CreateDirectory(theme);
        File.WriteAllBytes(Path.Combine(theme, "bg.png"), [1]); // a theme without a background is none
        File.WriteAllText(Path.Combine(theme, "theme.xml"),
            $"<theme><HomeProperty><m_bgmFilePath>{_secret}</m_bgmFilePath><m_bgParam><BackgroundParam>"
            + "<m_imageFilePath>bg.png</m_imageFilePath></BackgroundParam></m_bgParam></HomeProperty></theme>", Encoding.UTF8);

        Assert.Null(ShellAssets.LoadTheme(theme)!.BgmPath);
    }

    [Fact]
    public void APackageFileNameStaysInTheTitle()
    {
        string ux0 = Path.Combine(_outside.FullName, "ux0");
        string package = Path.Combine(_outside.FullName, "game.pkg");
        File.WriteAllBytes(package, PkgFixture.Build(PkgInstallTests.ContentId, "Title", ("../evil.bin", [1])));

        Assert.Throws<InvalidDataException>(() => PkgInstaller.Install(package, PkgInstallTests.Zrif, ux0));

        Assert.False(File.Exists(Path.Combine(ux0, "app", "evil.bin")));
    }

    [Fact]
    public void ThePathCheckAllocatesNothing()
    {
        SafePath.IsInside("data/level1/texture.gxt");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            SafePath.IsInside("data/level1/texture.gxt");
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
