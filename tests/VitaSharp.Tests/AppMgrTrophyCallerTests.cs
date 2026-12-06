using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A game's trophies never go through the shell's trophy mounts: in FW 3.74 only shell.self calls
/// sceAppMgrTrophyMount 302 and sceAppMgrTrophyMountById 303/304 (its trophy server; np_trophy.suprx, the client a game
/// loads, imports none of them), so refusing those mounts to everyone else leaves a game's own trophy calls as they were.
/// </summary>
[Collection("guest")]
public sealed class AppMgrTrophyCallerTests : IDisposable
{
    private const ulong GameAuthorityId = 0x2100000000000001UL;
    private const string CommId = "NPWR00001_00";

    private readonly HleHarness _harness;

    public AppMgrTrophyCallerTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "trophycaller");
    }

    public void Dispose() => _harness.Dispose();

    /// <summary>A retail game with a trophy set in app0:sce_sys/trophy creates its context, unlocks a trophy and reads
    /// its own unlock state and game info through SceNpTrophy, all with 0; the application mount the shell's server
    /// uses for it (300) still mounts for anyone, and none of the shell-only trophy mounts was made.</summary>
    [Fact]
    public void AGameUnlocksAndReadsItsTrophiesWithTheShellMountsRefused()
    {
        string app = Path.Combine(_harness.Root, "ux0", "app", "PCSA00001");
        string set = Path.Combine(app, "sce_sys", "trophy", CommId);
        Directory.CreateDirectory(set);
        File.WriteAllBytes(Path.Combine(set, "TROPHY.TRP"), NpLocalTests.BuildTrp(("TROP.SFM", NpLocalTests.Sfm("Game", "First"))));
        _harness.Emu.Vfs.Mount("app0", app);
        _harness.Emu.Access = new ProgramAccess(GameAuthorityId, new byte[ProgramAccess.CapabilitySize], false);

        NpTrophy trophy = _harness.Module<NpTrophy>();
        uint context = _harness.Alloc(4), handle = _harness.Alloc(4), platinum = _harness.Alloc(4);
        Assert.Equal(0, Call(trophy, "sceNpTrophyInit", 0u));
        Assert.Equal(0, Call(trophy, "sceNpTrophyCreateContext", new Ptr<int>(context), 0u, 0u, 0UL));
        Assert.Equal(0, Call(trophy, "sceNpTrophyCreateHandle", new Ptr<int>(handle)));
        int contextId = (int)GuestMemory.R32(context), handleId = (int)GuestMemory.R32(handle);
        Assert.Equal(0, Call(trophy, "sceNpTrophyUnlockTrophy", contextId, handleId, 1, new Ptr<int>(platinum)));
        uint flags = _harness.Alloc(16), count = _harness.Alloc(4);
        Assert.Equal(0, Call(trophy, "sceNpTrophyGetTrophyUnlockState", contextId, handleId, flags, new Ptr<uint>(count)));
        Assert.Equal(2u, GuestMemory.R32(flags));
        Assert.Equal(3u, GuestMemory.R32(count));

        AppMgr appMgr = _harness.Module<AppMgr>();
        uint mountPoint = _harness.Alloc(16);
        Assert.Equal(0, Call(appMgr, "sceAppMgrTrophyMount", 300, 0, mountPoint));
        Assert.Equal("trophy_sys0:", GuestMemory.ReadCString(mountPoint, 16));
        Assert.False(_harness.Emu.Vfs.IsMounted("trophy_dat0"));
        Assert.False(_harness.Emu.Vfs.IsMounted("trophy_dbk0"));
    }
}
