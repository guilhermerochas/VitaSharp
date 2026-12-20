using System.Reflection;
using System.Runtime.CompilerServices;
using VitaSharp.Core;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Io;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>Package D, second pass: SceAppMgrUser mounts, boot param and save data info.</summary>
[Collection("guest")]
public sealed class AppMgrHleTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-appmgr-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TempFolder.DeleteIgnoringIoErrors(_root);
    }

    private static T Call<T>(object module, string name, params object[] args) =>
        (T)module.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(module, args)!;

    private uint Alloc(uint size)
    {
        uint p = fixture.Memory.Alloc(size, "appmgr");
        GuestMemory.Fill(p, 0, size);
        return p;
    }

    private uint Str(string s)
    {
        uint p = Alloc((uint)s.Length + 16);
        GuestMemory.WriteCString(p, s);
        return p;
    }

    private static void SetBacking(object o, string prop, object value) =>
        typeof(Emulator).GetField($"<{prop}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(o, value);

    /// <summary>An Emulator shell with only Options, Vfs and TitleId (a real one would reserve a second guest address space).</summary>
    private (AppMgr mgr, Emulator emu) Make()
    {
        var emu = (Emulator)RuntimeHelpers.GetUninitializedObject(typeof(Emulator));
        SetBacking(emu, "Options", new EmulatorOptions { FsRoot = _root });
        SetBacking(emu, "Vfs", new Vfs(_root));
        SetBacking(emu, "TitleId", "PCSA00001");
        emu.Vfs.Mount("addcont0", Path.Combine(_root, "ux0", "addcont", "PCSA00001"));
        return (new AppMgr { Emu = emu }, emu);
    }

    /// <summary>The programs SceAppMgr 3.74 lets mount a theme: shell.self and the Settings (NPXS10015).</summary>
    private const ulong ShellAuthorityId = 0x2800000000000001UL, SettingsAuthorityId = 0x2800000000000010UL;

    private (AppMgr mgr, Emulator emu) MakeAs(ulong authorityId) => MakeAs(authorityId, true);

    /// <summary>A program with <paramref name="authorityId"/>, with the system class only when
    /// <paramref name="systemClass"/> (capability bit 1, ksceSblACMgrIsSystemProgram).</summary>
    private (AppMgr mgr, Emulator emu) MakeAs(ulong authorityId, bool systemClass)
    {
        (AppMgr mgr, Emulator emu) = Make();
        emu.Access = new ProgramAccess(authorityId, null, systemClass);
        SetBacking(emu, "AppPath", "");
        return (mgr, emu);
    }

    /// <summary>A PSM program (0x210000101CD20007..0A) and the PSM runtime package, for ksceSblACMgrIsPSMProgram.</summary>
    private const ulong PsmProgramAuthorityId = 0x210000101CD20008UL;

    /// <summary>A retail game and a safe homebrew: the game class, neither a PSM nor a system program.</summary>
    private const ulong GameAuthorityId = 0x2100000000000001UL, SafeHomebrewAuthorityId = 0x2F00000000000002UL;

    private const int ERR_NOT_ALLOWED = unchecked((int)0x80800009), ERR_INVALID_ARGUMENT = unchecked((int)0x80800001);

    /// <summary>
    /// FW 3.74 appmgr (the PSM case of its mount permission check, used by the syscall and by ksceAppMgrAppDataMountById):
    /// 106/107 ask ksceSblACMgrIsPSMProgram, then ksceSblACMgrIsSystemProgram, about the calling process, before they look
    /// at the arguments; a game or a safe homebrew gets 0x80800009, even with arguments that would mount, and nothing is
    /// made or mounted.
    /// </summary>
    [Theory]
    [InlineData(GameAuthorityId, 106)]
    [InlineData(GameAuthorityId, 107)]
    [InlineData(SafeHomebrewAuthorityId, 106)]
    [InlineData(SafeHomebrewAuthorityId, 107)]
    public void AppDataMountByIdRefusesThePsmMountsToOtherPrograms(ulong authorityId, int id)
    {
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId, false);
        uint mp = Alloc(16), tid = Str("NPXS10001");
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrAppDataMountById", id, tid, mp));
        // the caller is checked first: missing arguments do not change the answer
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrAppDataMountById", id, 0u, 0u));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "ksceAppMgrAppDataMountById", id, tid, mp));
        Assert.Equal("", GuestMemory.ReadCString(mp, 16));
        Assert.False(Directory.Exists(Path.Combine(_root, "ux0", "psm")));
        Assert.False(emu.Vfs.IsMounted($"am{id}"));
    }

    /// <summary>The programs FW 3.74 lets use the PSM mounts: the PSM runtime package and the PSM programs (by their
    /// authority), a system program (shell, NPXS apps) and a homebrew with the system class (an unsafe fake SELF).</summary>
    [Theory]
    [InlineData(ProgramAccess.PsmRuntimeAuthorityId, false)]
    [InlineData(PsmProgramAuthorityId, false)]
    [InlineData(ShellAuthorityId, true)]
    [InlineData(0x2F00000000000001UL, true)]
    public void AppDataMountByIdLetsPsmAndSystemProgramsMountThePsmFolders(ulong authorityId, bool systemClass)
    {
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId, systemClass);
        uint ro = Alloc(16), rw = Alloc(16), tid = Str("NPXS10001");
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, tid, ro));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 107, tid, rw));
        Assert.Equal("am106:", GuestMemory.ReadCString(ro, 16));
        Assert.Equal("am107:", GuestMemory.ReadCString(rw, 16));
        Assert.True(emu.Vfs.IsMounted("am106"));
        Assert.True(emu.Vfs.IsMounted("am107"));
    }

    /// <summary>A runtime a PSM title carries itself (ux0:psm/&lt;id&gt;/runtime, Unity for PSM) is a PSM program for the
    /// system: its SELF stays encrypted, so the emulator knows it by where it starts from, and its mounts work as
    /// before.</summary>
    [Fact]
    public void AppDataMountByIdLetsTheRuntimeAPsmTitleCarriesMountThePsmFolders()
    {
        (AppMgr mgr, Emulator emu) = MakeAs(GameAuthorityId, false);
        SetBacking(emu, "AppPath", FirmwareLayout.PsmTitles.Host(_root, "NPOA00239", FirmwareLayout.PsmOwnRuntime));
        uint mp = Alloc(16);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, Str("NPOA00239"), mp));
        Assert.Equal("am106:", GuestMemory.ReadCString(mp, 16));
    }

    /// <summary>The program authority ID SceAppMgr 3.74 lets mount 110 besides the shell's.</summary>
    private const ulong SecondShellAuthorityId = 0x280000000000002DUL;

    /// <summary>
    /// FW 3.74 appmgr's mount permission check (FUN_81015d88 / FUN_8101deb0 of the 3.74 module) keeps 110 (ux0:appmeta)
    /// for the shell and 0x280000000000002D, and the trophy data 302-304 for the shell alone, by the caller's program
    /// authority and before it reads the arguments: a game, a safe homebrew, another system program (the Settings) and
    /// an unsafe homebrew get 0x80800009 through the syscall and the kernel entry, even with arguments that would mount,
    /// and nothing is mounted.
    /// </summary>
    [Theory]
    [InlineData(GameAuthorityId, false)]
    [InlineData(SafeHomebrewAuthorityId, false)]
    [InlineData(SettingsAuthorityId, true)]
    [InlineData(0x2F00000000000001UL, true)]
    public void TheShellMountsAreRefusedToOtherCallers(ulong authorityId, bool systemClass)
    {
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId, systemClass);
        Directory.CreateDirectory(FirmwareLayout.ApplicationMetadata.Host(_root, "PCSA00001"));
        uint mp = Alloc(16), tid = Str("PCSA00001"), trophyId = Str("NPWR01234_00");
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, tid, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, 0u, 0u));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "ksceAppMgrAppDataMountById", 110, tid, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrTrophyMount", 302, 0, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrTrophyMount", 302, 0, 0u));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "ksceAppMgrTrophyMount", 302, 0, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrTrophyMountById", 303, trophyId, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrTrophyMountById", 304, trophyId, mp));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrTrophyMountById", 303, 0u, 0u));
        Assert.Equal("", GuestMemory.ReadCString(mp, 16));
        Assert.False(emu.Vfs.IsMounted("am110"));
        Assert.False(emu.Vfs.IsMounted("trophy_dat0"));
        Assert.False(emu.Vfs.IsMounted("trophy_dbk0"));
        Assert.False(Directory.Exists(Path.Combine(_root, "ur0", "user", "00", "trophy")));
    }

    /// <summary>The callers FW 3.74 lets mount them: the shell (its database rebuild mounts 110, its trophy server
    /// 302-304) and 0x280000000000002D for 110 only.</summary>
    [Fact]
    public void TheShellMountsStillMountForTheShell()
    {
        (AppMgr mgr, Emulator emu) = MakeAs(ShellAuthorityId);
        Directory.CreateDirectory(FirmwareLayout.ApplicationMetadata.Host(_root, "PCSA00001"));
        uint meta = Alloc(16), user = Alloc(16), data = Alloc(16), backup = Alloc(16);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, Str("PCSA00001"), meta));
        Assert.Equal("am110:", GuestMemory.ReadCString(meta, 16));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMount", 302, 0, user));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMountById", 303, Str("NPWR01234_00"), data));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMountById", 304, Str("NPWR01234_00"), backup));
        Assert.Equal("trophy_dbk0:", GuestMemory.ReadCString(backup, 16));
        Assert.True(emu.Vfs.IsMounted("trophy_dat0"));

        (AppMgr second, Emulator _) = MakeAs(SecondShellAuthorityId);
        uint secondMeta = Alloc(16);
        Assert.Equal(0, Call<int>(second, "sceAppMgrAppDataMountById", 110, Str("PCSA00001"), secondMeta));
        Assert.Equal(ERR_NOT_ALLOWED, Call<int>(second, "sceAppMgrTrophyMount", 302, 0, Alloc(16)));
    }

    /// <summary>The shell's installer writes the metadata of the application it is installing (a copy from the PC, a
    /// package) through mount 110 of "new", a folder it has just deleted: SceAppMgr 3.74 (0x81020600) takes any name and
    /// makes the folder. A name that leaves the folder is still refused, and a path of 0x40 characters is too long.</summary>
    [Fact]
    public void TheInstallerMountsTheMetadataFolderOfTheApplicationItInstalls()
    {
        (AppMgr mgr, Emulator emu) = MakeAs(ShellAuthorityId);
        string folder = FirmwareLayout.ApplicationMetadata.Host(_root, "new");
        uint mp = Alloc(16);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, Str("new"), mp));
        Assert.Equal("am110:", GuestMemory.ReadCString(mp, 16));
        Assert.True(Directory.Exists(folder));
        Assert.Equal(Path.Combine(folder, "param.sfo"), emu.Vfs.Resolve("am110:param.sfo"));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));

        Assert.True(Call<int>(mgr, "sceAppMgrAppDataMountById", 110, Str("../app"), mp) < 0);
        Assert.Equal(ERR_INVALID_ARGUMENT, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, Str(new string('A', 52)), mp));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 110, Str(new string('A', 51)), mp));
    }

    /// <summary>The mounts a game uses are not touched by the check: FW 3.74 lets anyone mount 300 (an application's
    /// trophy configuration), and the HLE leaves the ids whose rule it does not model with certainty (205 by
    /// SceSblACMgrForDriver 456DA7AC) as they were, so a game still mounts them. 112 is no longer one of them: a game is
    /// not a non-game program, see <see cref="AppDataMountBookIsOnlyForNonGameProgramsLikeTheConsole"/>.</summary>
    [Fact]
    public void AGameStillMountsTheMountsItUses()
    {
        (AppMgr mgr, Emulator emu) = MakeAs(GameAuthorityId, false);
        string app = Path.Combine(_root, "ux0", "app", "PCSA00001");
        Directory.CreateDirectory(Path.Combine(app, "sce_sys", "trophy", "NPWR01234_00"));
        emu.Vfs.Mount("app0", app);
        uint conf = Alloc(16), photo = Alloc(16), cache = Alloc(16);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMount", 300, 0, conf));
        Assert.Equal("trophy_sys0:", GuestMemory.ReadCString(conf, 16));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMount", 100, photo));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrWorkDirMountById", 205, "PCSA00001", cache));
    }

    /// <summary>SceAppMgr 3.74 (FUN_81020348, the kernel side of sceAppMgrWorkDirMountById): 205 checks the argument's
    /// form, then mounts ux0:cache/&lt;the CALLING process's title&gt; (the process entry's title, sprintf'd over the
    /// argument's path); the title passed is never the one mounted. 207 keeps the argument's title
    /// (ux0:temp/app_work/&lt;id&gt;/rec). A store game (apputil's cache0: mount calls 205 from inside a game, so the
    /// caller check 456DA7AC passes for it), a homebrew and a PSM title all get their own cache.</summary>
    [Theory]
    [InlineData(GameAuthorityId, false, "PCSA00001", null, "PCSA00001")]
    [InlineData(SafeHomebrewAuthorityId, false, "VSHB00001", null, "VSHB00001")]
    [InlineData(PsmProgramAuthorityId, false, "PCSI00011", "NPPA00120", "NPPA00120")]
    public void WorkDirMountById205MountsTheCallersOwnCache(ulong authorityId, bool systemClass, string titleId, string? psmTitleId, string ownCache)
    {
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId, systemClass);
        SetBacking(emu, "TitleId", titleId);
        typeof(Emulator).GetField("_psmLaunchTitleId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(emu, psmTitleId);
        uint cache = Alloc(16), work = Alloc(16);

        List<string> lines = LogCapture.Lines(LogLevel.Info, () => Assert.Equal(0, Call<int>(mgr, "sceAppMgrWorkDirMountById", 205, "ABCD12345", cache)));

        string device = GuestMemory.ReadCString(cache, 16);
        Assert.Equal("am205:", device);
        // appmgr makes the folder before it mounts it
        Assert.True(Directory.Exists(FirmwareLayout.ApplicationCache.Host(_root, ownCache)));
        Assert.False(Directory.Exists(FirmwareLayout.ApplicationCache.Host(_root, "ABCD12345")));
        Assert.Equal(Path.Combine(FirmwareLayout.ApplicationCache.Host(_root, ownCache), "a.bin"), emu.Vfs.Resolve(device + "a.bin"));
        Assert.Contains(lines, l => l.Contains($"sceAppMgrWorkDirMountById(205): ux0:cache/{ownCache}") && l.Contains("ABCD12345"));
        // 207 still takes the title it is given
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrWorkDirMountById", 207, "ABCD12345", work));
        Assert.Equal(Path.Combine(_root, "ux0", "temp", "app_work", "ABCD12345", "rec", "a.bin"), emu.Vfs.Resolve("am207:a.bin"));
    }

    /// <summary>FW 3.74 appmgr asks ksceSblACMgrIsNonGameProgram (capability bit 3) about the caller of the mount of 112
    /// (ux0:book) before anything else: a retail game or a safe homebrew gets 0x80800009 and nothing is mounted; the
    /// shell, the system programs and an unsafe homebrew (every capability bit) mount it. The other ids of the same call
    /// (photos, music, video...) are not asked.</summary>
    [Theory]
    [InlineData(GameAuthorityId, false, false)]
    [InlineData(SafeHomebrewAuthorityId, false, false)]
    [InlineData(ShellAuthorityId, true, true)]
    [InlineData(0x2F00000000000001UL, true, true)]
    public void AppDataMountBookIsOnlyForNonGameProgramsLikeTheConsole(ulong authorityId, bool systemClass, bool mounts)
    {
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId, systemClass);
        uint book = Alloc(16), photo = Alloc(16), video = Alloc(16);
        Assert.Equal(mounts ? 0 : ERR_NOT_ALLOWED, Call<int>(mgr, "sceAppMgrAppDataMount", 112, book));
        Assert.Equal(mounts, emu.Vfs.IsMounted("am112"));
        Assert.Equal(mounts ? "am112:" : "", GuestMemory.ReadCString(book, 16));
        // the same call's other ids are not asked who calls
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMount", 100, photo));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMount", 109, video));
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "sceAppMgrAppDataMount", 999, Alloc(16)));
    }

    private const int ERR_PARAM = unchecked((int)0x80802002), ERR_NOT_FOUND = unchecked((int)0x80802012),
        ERR_NULL_POINTER = unchecked((int)0x80802016), ERR_NULL = unchecked((int)0x80800001);

    [Fact]
    public void AppDataMountByIdMountsPsmDirectories()
    {
        // the PSM runtime asks (FW 3.74 lets only PSM and system programs use 106/107)
        (AppMgr? mgr, Emulator? emu) = MakeAs(ProgramAccess.PsmRuntimeAuthorityId, false);
        uint mp = Alloc(16), tid = Str("NPXS10001");
        // FW 3.74 appmgr: the PSM mounts take a PSM title ID (four capitals, five digits) and a mount point, else
        // 0x80800001; the PSM runtime 1.00 asks with an empty one on FW 3.74
        Assert.Equal(ERR_NULL, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, Str(""), mp));
        Assert.Equal(ERR_NULL, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, Str("npxs10001"), mp));
        Assert.Equal(ERR_NULL, Call<int>(mgr, "sceAppMgrAppDataMountById", 107, Str("NPXS1000"), mp));
        Assert.Equal(ERR_NULL, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, 0u, mp));
        Assert.Equal(ERR_NULL, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, tid, 0u));
        Assert.False(Directory.Exists(Path.Combine(_root, "ux0", "psm")));
        // a missing folder is made, as the kernel makes the path before it mounts it
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAppDataMountById", 106, tid, mp));
        Assert.True(Directory.Exists(Path.Combine(_root, "ux0", "psm", "NPXS10001", "RO")));
        string dev = GuestMemory.ReadCString(mp, 16);
        Assert.Equal("am106:", dev);
        Assert.Equal(Path.Combine(_root, "ux0", "psm", "NPXS10001", "RO", "a.bin"), emu.Vfs.Resolve(dev + "a.bin"));
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "sceAppMgrAppDataMountById", 104, tid, mp)); // target undocumented
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.False(emu.Vfs.IsMounted("am106"));
    }

    [Fact]
    public void GameDataMountMountsInstalledApp()
    {
        (AppMgr? mgr, Emulator? emu) = Make();
        uint mp = Alloc(16), opt = Alloc(0x18);
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrGameDataMount", Str("ux0:app/PCSB99999"), 0u, 0u, mp));
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "app", "PCSB00002"));
        GuestMemory.W32(opt, mp);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrGameDataMount", Str("ux0:app/PCSB00002"), 0u, 0u, opt));
        string dev = GuestMemory.ReadCString(mp, 16);
        Assert.StartsWith("gd", dev);
        Assert.Equal(Path.Combine(_root, "ux0", "app", "PCSB00002", "eboot.bin"), emu.Vfs.Resolve(dev + "eboot.bin"));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrUmount", mp));
    }

    /// <summary>SceAppMgr 3.74 sceAppMgrPspSaveDataRootMount: mount id 0xCA of ux0:pspemu, registered with the
    /// process's mounts so sceAppMgrUmount takes it away; a sandboxed program gets "ms" and 12 hex digits, one that is
    /// not sandboxed (the PSP emulator) "ms0:"; a second mount gives the same point back with 0x80800003.</summary>
    [Fact]
    public void PspSaveDataRootMountIsARegisteredMount()
    {
        (AppMgr mgr, Emulator emu) = Make();
        uint mp = Alloc(16), again = Alloc(16);
        Assert.Equal(ERR_NULL_POINTER, Call<int>(mgr, "PspSaveDataRootMount", 0u));
        Assert.Equal(0, Call<int>(mgr, "PspSaveDataRootMount", mp));
        string dev = GuestMemory.ReadCString(mp, 16);
        Assert.Matches("^ms[0-9a-f]{12}:$", dev);
        Assert.True(Directory.Exists(Path.Combine(_root, "ux0", "pspemu")));
        Assert.Equal(Path.Combine(_root, "ux0", "pspemu", "PSP", "SAVEDATA"), emu.Vfs.Resolve(dev + "PSP/SAVEDATA"));
        Assert.Equal(unchecked((int)0x80800003), Call<int>(mgr, "PspSaveDataRootMount", again));
        Assert.Equal(dev, GuestMemory.ReadCString(again, 16));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.False(emu.Vfs.IsMounted(dev.TrimEnd(':')));
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrUmount", mp));

        // the PSP emulator (not sandboxed) gets the fixed name, and can mount again after the unmount
        SetBacking(emu, "Access", new ProgramAccess(0x2800000000007009UL, null, true));
        Assert.Equal(0, Call<int>(mgr, "PspSaveDataRootMount", mp));
        Assert.Equal("ms0:", GuestMemory.ReadCString(mp, 16));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.Equal(0, Call<int>(mgr, "PspSaveDataRootMount", mp));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
    }

    // the fake licence of ZrifTests (content ID EP0001-PCSE00000_00-0000000000000001), as PkgInstallTests
    private const string ThemeZrif = "KO5ifR1dg/Fh7nENQDbVAGy/ASowxOc/AUEhYRFRMXEJSSlpGVk5+dEYH9wAAJu/CQk=";
    private const string ThemeContentId = "EP0001-PCSE00000_00-0000000000000001", ThemeId = "PCSE00000-0000000000000001";

    private static readonly byte[] s_themeXml = "<?xml version=\"1.0\" encoding=\"utf-8\"?><theme format-ver=\"01.00\"/>"u8.ToArray();

    /// <summary>A theme .pkg (content type 0x1F) installs as the firmware keeps it: the files in
    /// ux0:theme/&lt;id&gt;, the licence in ux0:license/theme/&lt;id&gt;/ with the name SceNpDrm gives (the folders FW 3.74
    /// shell.self lists and SceAppMgr checks).</summary>
    private string InstallTheme()
    {
        string pkg = Path.Combine(_root, "theme.pkg");
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(pkg, PkgFixture.BuildTheme(ThemeContentId, ("theme.xml", s_themeXml), ("bg", null), ("bg/home.png", new byte[64])));
        Core.Package.InstalledTitle installed = Core.Package.PkgInstaller.Install(pkg, ThemeZrif, Path.Combine(_root, "ux0"));
        Assert.Equal(Core.Package.PkgContentType.Theme, installed.Type);
        Assert.Equal(Core.Package.PkgKind.VitaTheme, installed.Kind);
        return installed.Path;
    }

    /// <summary>FW 3.74 shell.self applies a theme of ux0:theme with sceAppMgrThemeDataMount(folder name = content ID,
    /// NULL, NULL, char mountPoint[16]) and reads theme.xml through the mount point it gets back; the Settings'
    /// preview passes the folder itself. Before, the HLE read the second argument as the path (NULL: every apply
    /// failed with 0x80802016) and wrote no mount point.</summary>
    [Fact]
    public void ThemeDataMountMountsAnInstalledThemeByItsContentId()
    {
        string installed = InstallTheme();
        Assert.Equal(Path.Combine(_root, "ux0", "theme", ThemeId), installed);
        Assert.Equal(s_themeXml, File.ReadAllBytes(Path.Combine(installed, "theme.xml")));
        Assert.True(File.Exists(Path.Combine(_root, "ux0", "license", "theme", ThemeId, Core.Package.PkgInstaller.AccountRifName)));

        (AppMgr mgr, Emulator emu) = MakeAs(ShellAuthorityId);
        uint mp = Alloc(16), id = Str(ThemeId);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrThemeDataMount", id, 0u, 0u, mp));
        string dev = GuestMemory.ReadCString(mp, 16);
        Assert.EndsWith(":", dev);
        Assert.Equal(Path.Combine(installed, "theme.xml"), emu.Vfs.Resolve(dev + "theme.xml"));
        Assert.Equal(Path.Combine(installed, "bg", "home.png"), emu.Vfs.Resolve(dev + "bg/home.png"));

        // the preview of another folder at the same time (path given, licence given) gets its own mount point
        uint preview = Alloc(16);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrThemeDataMount", id, Str("ux0:theme/" + ThemeId),
            Str($"ux0:license/theme/{ThemeId}/{Core.Package.PkgInstaller.AccountRifName}"), preview));
        string previewDev = GuestMemory.ReadCString(preview, 16);
        Assert.NotEqual(dev, previewDev);
        Assert.Equal(Path.Combine(installed, "theme.xml"), emu.Vfs.Resolve(previewDev + "theme.xml"));

        // both are the process's mounts: sceAppMgrUmount gives them back
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.False(emu.Vfs.IsMounted(dev.TrimEnd(':')));
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrUmount", mp));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", preview));
    }

    /// <summary>F8: every sceAppMgrThemeDataMount leaves a line with the id, the folder and the code it returned (a theme
    /// the shell does not apply shows why in the capture's log, the success too).</summary>
    [Fact]
    public void EveryThemeDataMountLeavesItsResultInTheLog()
    {
        InstallTheme();
        (AppMgr mgr, _) = MakeAs(ShellAuthorityId);
        uint mp = Alloc(16), id = Str(ThemeId);

        Assert.Equal(0, Call<int>(mgr, "sceAppMgrThemeDataMount", id, 0u, 0u, mp));
        Assert.Contains($"[theme] mount {ThemeId} ux0:theme/{ThemeId} -> 0x00000000", RecentLog());
        Assert.Equal(unchecked((int)0x80010002), Call<int>(mgr, "sceAppMgrThemeDataMount", id, Str("ux0:theme/NOPE"),
            Str("ux0:license/theme/NOPE.rif"), mp));
        Assert.Contains($"[theme] mount {ThemeId} ux0:theme/NOPE -> 0x80010002", RecentLog());
    }

    private static string RecentLog()
    {
        string?[] lines = new string?[Core.Util.Log.RecentLineCount];
        int count = Core.Util.Log.CopyRecentLines(lines);
        return string.Join(Environment.NewLine, lines.Take(count));
    }

    /// <summary>The errors of sceAppMgrThemeDataMount: no content ID or no mount point 0x80800001, a theme that is not
    /// installed 0x80010002 (its param.sfo's), an id of another form or a path without a licence 0x80800001, and nothing is
    /// mounted for them.</summary>
    [Fact]
    public void ThemeDataMountRejectsMissingThemesAndPointers()
    {
        (AppMgr mgr, Emulator emu) = MakeAs(ShellAuthorityId);
        uint mp = Alloc(16), id = Str(ThemeId), rif = Str("ux0:license/theme/NOPE.rif");
        Assert.Equal(unchecked((int)0x80800001), Call<int>(mgr, "sceAppMgrThemeDataMount", 0u, 0u, 0u, mp));
        Assert.Equal(unchecked((int)0x80800001), Call<int>(mgr, "sceAppMgrThemeDataMount", id, 0u, 0u, 0u));
        Assert.Equal(unchecked((int)0x80010002), Call<int>(mgr, "sceAppMgrThemeDataMount", id, 0u, 0u, mp));
        Assert.Equal(unchecked((int)0x80010002), Call<int>(mgr, "sceAppMgrThemeDataMount", id, Str("ux0:theme/NOPE"), rif, mp));
        Assert.Equal(unchecked((int)0x80800001), Call<int>(mgr, "sceAppMgrThemeDataMount", id, Str("ux0:theme/NOPE"), 0u, mp));
        Assert.Equal(unchecked((int)0x80800001), Call<int>(mgr, "sceAppMgrThemeDataMount", Str(ThemeContentId), 0u, 0u, mp));
        Assert.Equal("", GuestMemory.ReadCString(mp, 16));
        Assert.False(emu.Vfs.IsMounted("theme0"));
    }

    /// <summary>SceAppMgr 3.74 mounts a theme only with a readable sce_sys/param.sfo of an additional content (0x80010002,
    /// 0x80800034) and its licence in ux0:license/theme/&lt;id&gt;/ (0x80800004).</summary>
    [Fact]
    public void ThemeDataMountWantsTheParamSfoAndTheLicence()
    {
        string installed = InstallTheme();
        (AppMgr mgr, Emulator emu) = MakeAs(ShellAuthorityId);
        uint mp = Alloc(16), id = Str(ThemeId);
        int Mount() => Call<int>(mgr, "sceAppMgrThemeDataMount", id, 0u, 0u, mp);

        string licence = Path.Combine(_root, "ux0", "license", "theme", ThemeId, Core.Package.PkgInstaller.AccountRifName);
        File.Move(licence, licence + ".away");
        Assert.Equal(unchecked((int)0x80800004), Mount());
        File.Move(licence + ".away", licence);

        string sfo = Path.Combine(installed, "sce_sys", "param.sfo");
        byte[] original = File.ReadAllBytes(sfo);
        File.WriteAllBytes(sfo, PkgFixture.Sfo(("CATEGORY", "gd"), ("TITLE_ID", "PCSE00000")));
        Assert.Equal(unchecked((int)0x80800034), Mount());
        File.Delete(sfo);
        Assert.Equal(unchecked((int)0x80010002), Mount());
        Assert.Equal("", GuestMemory.ReadCString(mp, 16));
        Assert.False(emu.Vfs.IsMounted("theme0"));

        File.WriteAllBytes(sfo, original);
        Assert.Equal(0, Mount());
    }

    /// <summary>SceAppMgr 3.74 mounts a theme only for the shell and the Settings; any other program, the system's own
    /// included, gets 0x80800009 and no mount, whatever its arguments are.</summary>
    [Theory]
    [InlineData(ShellAuthorityId, 0)]
    [InlineData(SettingsAuthorityId, 0)]
    [InlineData(0x2800000000000025UL, unchecked((int)0x80800009))]
    [InlineData(0x2800000000000013UL, unchecked((int)0x80800009))]
    [InlineData(0x210000101CC404D8UL, unchecked((int)0x80800009))]
    [InlineData(0x2F00000000000001UL, unchecked((int)0x80800009))]
    [InlineData(0UL, unchecked((int)0x80800009))]
    public void OnlyTheShellAndTheSettingsMountAnInstalledTheme(ulong authorityId, int expected)
    {
        InstallTheme();
        (AppMgr mgr, Emulator emu) = MakeAs(authorityId);
        uint mp = Alloc(16);
        Assert.Equal(expected, Call<int>(mgr, "sceAppMgrThemeDataMount", Str(ThemeId), 0u, 0u, mp));
        Assert.Equal(expected == 0, emu.Vfs.IsMounted("theme0"));
        Assert.Equal(expected == 0 ? 0 : expected, Call<int>(mgr, "_sceAppMgrThemeDataMount", Str(ThemeId), 0u, 0u, Alloc(16)));
        if (expected != 0)
        {
            Assert.Equal(expected, Call<int>(mgr, "sceAppMgrThemeDataMount", 0u, 0u, 0u, 0u));
        }
    }

    /// <summary>A theme an earlier version installed under its whole content ID moves to the firmware's names and mounts.</summary>
    [Fact]
    public void AThemeInstalledUnderItsContentIdMovesToTheFirmwaresNames()
    {
        string installed = InstallTheme();
        string themes = Path.Combine(_root, "ux0", "theme"), licences = Path.Combine(_root, "ux0", "license", "theme");
        Directory.Move(installed, Path.Combine(themes, ThemeContentId));
        File.Move(Path.Combine(licences, ThemeId, Core.Package.PkgInstaller.AccountRifName), Path.Combine(licences, ThemeContentId + ".rif"));
        Directory.Delete(Path.Combine(licences, ThemeId));

        Assert.Equal(1, Core.Package.OfficialThemeMigration.Run(_root));
        Assert.Equal(0, Core.Package.OfficialThemeMigration.Run(_root));
        (AppMgr mgr, Emulator _) = MakeAs(ShellAuthorityId);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrThemeDataMount", Str(ThemeId), 0u, 0u, Alloc(16)));
    }

    /// <summary>The F8 capture names the applied theme (/CONFIG/THEME/current_theme) and its folder, with whether its
    /// theme.xml and licence are where the shell opens them; guest paths only, never the host's.</summary>
    [Fact]
    public void TheCaptureNamesTheAppliedThemeAndItsFolder()
    {
        Directory.CreateDirectory(_root);
        var registry = Core.Firmware.Registry.Open(_root);
        registry.Define(Core.Firmware.SystemTheme.CurrentThemeKey, Core.Firmware.Registry.KeyType.Str, 0x100);
        Assert.Equal("theme: unknown (no system registry)", Core.Firmware.SystemTheme.CaptureLine(null, _root));
        Assert.Contains("the default", Core.Firmware.SystemTheme.CaptureLine(registry, _root));

        string folder = "ux0:theme/" + ThemeId;
        Assert.True(registry.Set("/CONFIG/THEME/", "current_theme", System.Text.Encoding.UTF8.GetBytes(folder + "\0")));
        string missing = Core.Firmware.SystemTheme.CaptureLine(registry, _root);
        Assert.Contains($"installed {ThemeId}, folder {folder}, theme.xml MISSING", missing);
        Assert.Contains("ux0:license/theme/" + ThemeId + " MISSING", missing);

        InstallTheme();
        string line = Core.Firmware.SystemTheme.CaptureLine(registry, _root);
        Assert.Equal($"theme: installed {ThemeId}, folder {folder}, theme.xml present, licence ux0:license/theme/{ThemeId} present, from pkg", line);
        Assert.DoesNotContain(_root, line);

        Assert.True(registry.Set("/CONFIG/THEME/", "current_theme", "vs0:data/internal/theme/theme_01"u8));
        Assert.Equal("theme: built-in, folder vs0:data/internal/theme/theme_01", Core.Firmware.SystemTheme.CaptureLine(registry, _root));
    }

    [Fact]
    public void GenericMountContextMounts()
    {
        (AppMgr? mgr, Emulator? emu) = Make();
        uint ctx = Alloc(0x40);
        GuestMemory.WriteCString(ctx, "DLC0001");
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrAddContMount", 0, ctx));
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "addcont", "PCSA00001", "DLC0001"));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAddContMount", 0, ctx));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrAddContAddMount", ctx, 0));
        Assert.Equal(ERR_NULL_POINTER, Call<int>(mgr, "sceAppMgrAddContAddMount", 0u, 0));

        GuestMemory.WriteCString(ctx, "PCSA00002");
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrSaveDataAddMount", ctx));
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00002"));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataAddMount", ctx));
        Assert.Equal(Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00002", "s.dat"), emu.Vfs.Resolve("savedata1:s.dat"));
    }

    [Fact]
    public void BootParamZeroesReservedWords()
    {
        (AppMgr? mgr, Emulator _) = Make();
        uint bp = Alloc(0x2C), opt = Alloc(8);
        for (uint o = 0; o < 0x2C; o += 4)
        {
            GuestMemory.W32(bp + o, 0xA5A5A5A5);
        }

        GuestMemory.W32(opt, 0x2D);
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "_sceAppMgrGetBootParam", 0u, bp, opt));
        GuestMemory.W32(opt, 0x2C);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrGetBootParam", 0u, bp, opt));
        Assert.Equal(0xA5A5A5A5u, GuestMemory.R32(bp)); // size untouched
        Assert.Equal(0u, GuestMemory.R32(bp + 4));
        Assert.Equal(0u, GuestMemory.R32(bp + 8));
        Assert.Equal(0xA5A5A5A5u, GuestMemory.R32(bp + 0xC)); // reserved_0C left as is
        // a short request only touches its own bytes
        GuestMemory.W32(bp + 8, 0x11111111);
        GuestMemory.W32(opt, 8);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrGetBootParam", 0u, bp, opt));
        Assert.Equal(0x11111111u, GuestMemory.R32(bp + 8));
    }

    [Fact]
    public void SaveDataInfoReportsSize()
    {
        (AppMgr? mgr, Emulator _) = Make();
        uint res = Alloc(0x1C), opt = Alloc(0x10);
        GuestMemory.W32(opt, res);
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "_sceAppMgrGetSaveDataInfo", 0u, Str("PCSA00001"), 0, opt));
        string dir = Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00001");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[3000]);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrGetSaveDataInfo", 0u, Str("PCSA00001"), 0, opt));
        Assert.Equal(4u, GuestMemory.R32(res));        // USER storage
        Assert.Equal(1u, GuestMemory.R32(res + 4));    // own title: mounted as savedata0:
        Assert.Equal(3u, GuestMemory.R32(res + 0x18)); // KiB, rounded up
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "_sceAppMgrGetSaveDataInfo", 0u, Str("PCSA0001"), 0, opt));
    }

    // ---- third pass: the wrappers whose layouts came from the FW 3.60 SceDriverUser/SceAppMgr/libSceAppUtil

    private const int ERR_STRUCT = unchecked((int)0x80800001), ERR_TOO_BIG = unchecked((int)0x8002710B),
        ERR_SLOT_NOT_FOUND = unchecked((int)0x8080108B), ERR_SLOT_RANGE = unchecked((int)0x80801084);

    /// <summary>Make() plus the HLE AppUtil the save data functions share, with savedata0: mounted.</summary>
    private (AppMgr mgr, AppUtil util, Emulator emu) MakeWithAppUtil()
    {
        (AppMgr? mgr, Emulator? emu) = Make();
        var hle = new VitaSharp.Core.Hle.HleRegistry(emu);
        var util = new AppUtil { Emu = emu };
        hle.Modules.Add(util);
        SetBacking(emu, "Hle", hle);
        emu.Vfs.Mount("savedata0", Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00001"));
        Directory.CreateDirectory(Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00001"));
        return (mgr, util, emu);
    }

    private uint Sized(uint size)
    {
        uint p = Alloc(size);
        GuestMemory.W32(p, size);
        return p;
    }

    [Fact]
    public void PublicWrappersOfBootParamAndSaveDataInfo()
    {
        (AppMgr? mgr, Emulator _) = Make();
        uint bp = Alloc(0x2C);
        for (uint o = 4; o < 0x2C; o += 4)
        {
            GuestMemory.W32(bp + o, 0xA5A5A5A5);
        }

        GuestMemory.W32(bp, 0x2C); // the wrapper takes the copy size from bootParam->size
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrGetBootParam", 0u, bp));
        Assert.Equal(0u, GuestMemory.R32(bp + 4));
        Assert.Equal(0xA5A5A5A5u, GuestMemory.R32(bp + 0xC));
        GuestMemory.W32(bp, 0x30);
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "sceAppMgrGetBootParam", 0u, bp));

        uint res = Alloc(0x1C);
        string dir = Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00001");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1500]);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrGetSaveDataInfo", 0u, Str("PCSA00001"), 0, res)); // result pointer, no opt
        Assert.Equal(4u, GuestMemory.R32(res));
        Assert.Equal(2u, GuestMemory.R32(res + 0x18));
    }

    [Fact]
    public void SaveDataSlotStatusQuotaAndFileGetParam()
    {
        (AppMgr? mgr, AppUtil? util, Emulator _) = MakeWithAppUtil();
        uint param = Alloc(0x34C);
        GuestMemory.W32(param, 0); // status ok
        GuestMemory.WriteCString(param + 4, "slot title");
        Assert.Equal(0, Call<int>(util, "sceAppUtilSaveDataSlotCreate", 3u, param, 0u));

        uint st = Sized(0x1C);
        GuestMemory.W32(st + 4, 3);
        GuestMemory.W32(st + 8, 0xFFFF);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataSlotGetStatus", st));
        Assert.Equal(0u, GuestMemory.R32(st + 8));
        GuestMemory.W32(st + 8, 1); // broken
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataSlotSetStatus", st));
        GuestMemory.W32(st + 8, 0);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataSlotGetStatus", st));
        Assert.Equal(1u, GuestMemory.R32(st + 8));
        GuestMemory.W32(st + 4, 4);
        Assert.Equal(ERR_SLOT_NOT_FOUND, Call<int>(mgr, "sceAppMgrSaveDataSlotGetStatus", st));
        GuestMemory.W32(st + 4, 256);
        Assert.Equal(ERR_SLOT_RANGE, Call<int>(mgr, "sceAppMgrSaveDataSlotSetStatus", st));
        GuestMemory.W32(st, 0x18);
        Assert.Equal(ERR_STRUCT, Call<int>(mgr, "sceAppMgrSaveDataSlotGetStatus", st));
        GuestMemory.W32(st, 0x20);
        Assert.Equal(ERR_TOO_BIG, Call<int>(mgr, "sceAppMgrSaveDataSlotGetStatus", st));

        // the kernel always fills a 0x400-byte buffer, the slot param (0x34C) first
        uint buf = Alloc(0x400);
        GuestMemory.Fill(buf, 0xEE, 0x400);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataSlotFileGetParam", 3u, buf));
        Assert.Equal(1u, GuestMemory.R32(buf));
        Assert.Equal("slot title", GuestMemory.ReadCString(buf + 4, 64));
        Assert.Equal(0u, GuestMemory.R32(buf + 0x3FC));
        Assert.Equal(ERR_SLOT_NOT_FOUND, Call<int>(mgr, "sceAppMgrSaveDataSlotFileGetParam", 9u, buf));

        uint quota = Sized(0x1C);
        GuestMemory.WriteCString(quota + 0xC, "savedata0:");
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataGetQuota", quota));
        Assert.Equal(1024u, GuestMemory.R32(quota + 4)); // no param.sfo: 1 MiB default
        Assert.Equal(ERR_STRUCT, Call<int>(mgr, "sceAppMgrSaveDataGetQuota", 0u));
        // the syscall form (driver_us 3.74: the struct, then a scratch struct holding its size word) behaves the same
        GuestMemory.W32(st, 0x1C);
        GuestMemory.W32(st + 4, 3);
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrSaveDataSlotGetStatus", st, Alloc(8)));
        Assert.Equal(1u, GuestMemory.R32(st + 8));
        Assert.Equal(0, Call<int>(mgr, "_sceAppMgrSaveDataGetQuota", quota, Alloc(8)));
    }

    [Fact]
    public void SaveDataMountUmountAndVariants()
    {
        (AppMgr? mgr, AppUtil? util, Emulator? emu) = MakeWithAppUtil();
        uint m = Sized(0x3C);
        GuestMemory.WriteCString(m + 0x14, "savedata0");
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataMount", m));
        uint u = Sized(0x14);
        GuestMemory.WriteCString(u + 4, "savedata0:");
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataUmount", u));
        Assert.True(emu.Vfs.IsMounted("savedata0")); // the process's own save data stays mounted
        GuestMemory.WriteCString(u + 4, "am100:");
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrSaveDataUmount", u));
        GuestMemory.W32(u, 0x18);
        Assert.Equal(ERR_TOO_BIG, Call<int>(mgr, "sceAppMgrSaveDataUmount", u));

        // DataSave2 / DataRemove2 take the same structs as the first versions
        uint name = Str("SAVE.BIN"), payload = Alloc(16), files = Alloc(0x40);
        GuestMemory.WriteCString(payload, "data");
        GuestMemory.W32(files, name);
        GuestMemory.W32(files + 4, payload);
        GuestMemory.W32(files + 8, 4); // bufSize
        uint save = Sized(0x4C);
        GuestMemory.W32(save + 0x2C, files);
        GuestMemory.W32(save + 0x30, 1);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataDataSave2", save));
        string host = Path.Combine(_root, "ux0", "user", "00", "savedata", "PCSA00001", "SAVE.BIN");
        Assert.True(File.Exists(host));
        GuestMemory.W32(save, 0x48);
        Assert.Equal(ERR_STRUCT, Call<int>(mgr, "sceAppMgrSaveDataDataSave2", save));
        // the remove items are SceAppUtilSaveDataRemoveItem (0x2C: dataPath*, mode, reserved zero; FW 3.74 SceAppMgr)
        uint removeItem = Alloc(0x2C);
        GuestMemory.Fill(removeItem, 0, 0x2C);
        GuestMemory.W32(removeItem, name);
        uint del = Sized(0x44);
        GuestMemory.W32(del + 0x2C, removeItem);
        GuestMemory.W32(del + 0x30, 1);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSaveDataDataRemove2", del));
        Assert.False(File.Exists(host));
    }

    [Fact]
    public void AppEventsArePendingFlagsTakenInKernelOrder()
    {
        (AppMgr? mgr, AppUtil _, Emulator _) = MakeWithAppUtil();
        uint num = Alloc(4), ev = Alloc(0x40);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrReceiveEventNum", new Ptr<int>(num)));
        Assert.Equal(0, (int)GuestMemory.R32(num));
        Assert.Equal(unchecked((int)0x80802020), Call<int>(mgr, "sceAppMgrReceiveEvent", ev));

        mgr.PostEvent(AppMgr.EventParamNotify);
        mgr.PostEvent(AppMgr.EventParamNotify); // a flag, not a queue
        mgr.PostEvent(AppMgr.EventResume);
        mgr.PostEvent(AppMgr.EventActivate);
        mgr.PostEvent(AppMgr.EventDeactivate); // cancels the pending activate
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrReceiveEventNum", new Ptr<int>(num)));
        Assert.Equal(2, (int)GuestMemory.R32(num));
        GuestMemory.Fill(ev, 0xEE, 0x40);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrReceiveEvent", ev));
        Assert.Equal(AppMgr.EventResume, GuestMemory.R32(ev));
        Assert.Equal(0xFFFFFFFFu, GuestMemory.R32(ev + 4));
        Assert.Equal(0u, GuestMemory.R32(ev + 0x3C));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrReceiveEvent", ev));
        Assert.Equal(AppMgr.EventParamNotify, GuestMemory.R32(ev));
        Assert.Equal(unchecked((int)0x80802020), Call<int>(mgr, "sceAppMgrReceiveEvent", ev));
    }

    [Fact]
    public void AppParam2TrophyMountsDateTimeAndMediaType()
    {
        (AppMgr? mgr, AppUtil? util, Emulator? emu) = MakeWithAppUtil();
        // the trophy data mounts 302-304 are the shell's (its trophy server mounts them)
        emu.Access = new ProgramAccess(ShellAuthorityId, null, true);
        uint p2 = Alloc(0x440);
        GuestMemory.Fill(p2, 0xEE, 0x440);
        mgr.LaunchParam = "psgm:play?titleid=PCSA00001";
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrGetAppParam2", p2));
        Assert.Equal("psgm:play?titleid=PCSA00001", GuestMemory.ReadCString(p2, 0x400));
        Assert.Equal(0u, GuestMemory.R32(p2 + 0x43C));
        Assert.Equal(unchecked((int)0x80802015), Call<int>(mgr, "sceAppMgrGetAppParam2", p2));

        uint mp = Alloc(16);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMount", 302, 0, mp));
        Assert.Equal("trophy_dat0:", GuestMemory.ReadCString(mp, 16));
        Assert.Equal(ERR_NOT_FOUND, Call<int>(mgr, "sceAppMgrTrophyMount", 300, 0, mp)); // no app0:sce_sys/trophy
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "sceAppMgrTrophyMount", 301, 0, mp));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrTrophyMountById", 304, Str("NPWR01234_00"), mp));
        Assert.Equal("trophy_dbk0:", GuestMemory.ReadCString(mp, 16));
        Assert.Equal(Path.Combine(_root, "ur0", "user", "00", "trophy", "data", "NPWR01234_00_BK", "x"), emu.Vfs.Resolve("trophy_dbk0:x"));
        Assert.Equal(ERR_PARAM, Call<int>(mgr, "sceAppMgrTrophyMountById", 303, Str("NPWR01234"), mp));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrUmount", mp));

        uint conf = Alloc(0x14);
        GuestMemory.Fill(conf, 0xEE, 0x14);
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrSystemParamDateTimeGetConf", conf));
        Assert.Equal((uint)AppUtil.SystemParamInt(4), GuestMemory.R32(conf));
        Assert.Equal((uint)AppUtil.SystemParamInt(7), GuestMemory.R32(conf + 0x10));
        Assert.Equal(unchecked((int)0x80801001), Call<int>(mgr, "sceAppMgrSystemParamDateTimeGetConf", 0u));

        uint type = Alloc(4);
        emu.Vfs.Mount("app0", Path.Combine(_root, "ux0", "app", "PCSA00001"));
        Assert.Equal(0, Call<int>(mgr, "sceAppMgrGetMediaTypeFromDrive", Str("app0:"), new Ptr<int>(type)));
        Assert.Equal(4u, GuestMemory.R32(type)); // memory card
        Assert.Equal(unchecked((int)0x80800002), Call<int>(mgr, "sceAppMgrGetMediaTypeFromDrive", Str("ux0:"), new Ptr<int>(type)));
        Assert.Equal(ERR_STRUCT, Call<int>(mgr, "sceAppMgrGetMediaTypeFromDrive", 0u, new Ptr<int>(type)));
    }
}
