using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The stats of a PlayStation Mobile title's mounts: the kernel mounts its content (sceAppMgrAppDataMountById 106,
/// ux0:psm/&lt;id&gt;/RO) read-only, so sceIoGetstat, sceIoGetstatByFd and sceIoDread report no write permission there
/// (the PSM runtime 2.01 reads <c>(st_mode &amp; 0x180) != 0x180</c> as a read-only file) and writes fail with
/// EROFS; its data (107, RW) keeps rwx. The size is the file's own size: the PSM runtime decrypts PSSE files itself.
/// </summary>
[Collection("guest")]
public sealed class PsmMountStatTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint OwnerReadWrite = 0x180, AnyWrite = 0x92, ModeTypeMask = 0xF000, Directory_ = 0x1000, Regular = 0x2000;
    private const int Erofs = unchecked((int)0x8001001E);

    private readonly HleHarness _harness = CreateHarness(fixture);

    /// <summary>The harness, run as the PSM runtime: FW 3.74 lets only PSM and system programs use 106/107.</summary>
    private static HleHarness CreateHarness(GuestMemoryFixture fixture)
    {
        var harness = new HleHarness(fixture, "psmstat");
        harness.Emu.Access = new ProgramAccess(ProgramAccess.PsmRuntimeAuthorityId, null, false);
        return harness;
    }

    public void Dispose() => _harness.Dispose();

    private IoFileMgr Io => _harness.Module<IoFileMgr>();

    private string Mount(int id, string titleId)
    {
        uint mountPoint = _harness.Alloc(16);
        Assert.Equal(0, Call(_harness.Module<AppMgr>(), "sceAppMgrAppDataMountById", id, _harness.Str(titleId), mountPoint));
        return GuestMemory.ReadCString(mountPoint, 16);
    }

    [Fact]
    public void TheContentMountReportsNoWritePermission()
    {
        string ro = Path.Combine(_harness.Root, "ux0", "psm", "NPXS19999", "RO", "Application", "Documents");
        string rw = Path.Combine(_harness.Root, "ux0", "psm", "NPXS19999", "RW", "Documents");
        Directory.CreateDirectory(ro);
        Directory.CreateDirectory(rw);
        File.WriteAllText(Path.Combine(ro, "Save.xml"), "1234567");
        File.WriteAllText(Path.Combine(rw, "save.xml"), "12");
        _harness.OnGuest(_ =>
        {
            string content = Mount(106, "NPXS19999");
            string data = Mount(107, "NPXS19999");
            uint stat = _harness.Alloc(0x58);

            Assert.Equal(0, Call(Io, "sceIoGetstat", content + "Application/Documents/Save.xml", stat));
            uint mode = GuestMemory.R32(stat);
            Assert.Equal(Regular, mode & ModeTypeMask);
            Assert.Equal(0u, mode & AnyWrite);
            Assert.NotEqual(OwnerReadWrite, mode & OwnerReadWrite);
            Assert.Equal(0x16Du, mode & 0x1FF);
            Assert.Equal(7ul, GuestMemory.Read<ulong>(stat + 8));

            Assert.Equal(0, Call(Io, "sceIoGetstat", content + "Application/Documents", stat));
            Assert.Equal(Directory_, GuestMemory.R32(stat) & ModeTypeMask);
            Assert.Equal(0u, GuestMemory.R32(stat) & AnyWrite);

            int fd = Call(Io, "sceIoOpen", content + "Application/Documents/Save.xml", 1, 0);
            Assert.True(fd > 0);
            Assert.Equal(0, Call(Io, "sceIoGetstatByFd", fd, stat));
            Assert.Equal(0u, GuestMemory.R32(stat) & AnyWrite);
            Assert.Equal(0, Call(Io, "sceIoClose", fd));

            int dir = Call(Io, "sceIoDopen", content + "Application/Documents");
            Assert.True(dir > 0);
            uint dirent = _harness.Alloc(0x160);
            Assert.True(Call(Io, "sceIoDread", dir, dirent) > 0);
            Assert.Equal(0u, GuestMemory.R32(dirent) & AnyWrite);
            Assert.Equal(0, Call(Io, "sceIoDclose", dir));

            Assert.Equal(Erofs, Call(Io, "sceIoOpen", content + "Application/Documents/New.xml", 0x602, 0x180));

            Assert.Equal(0, Call(Io, "sceIoGetstat", data + "Documents/save.xml", stat));
            Assert.Equal(OwnerReadWrite, GuestMemory.R32(stat) & OwnerReadWrite);
            Assert.Equal(0x1FFu, GuestMemory.R32(stat) & 0x1FF);
            Assert.Equal(2ul, GuestMemory.Read<ulong>(stat + 8));
        });
    }
}
