using System.Reflection;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Who SceRegMgr and SceRegMgrService answer (FW 3.74 SceRegistryMgr, 0x8100C5B4-0x8100D730): every syscall asks
/// ksceSblACMgrIsSystemProgram first and gives 0x80010058 to anyone else, whatever the arguments; SceRegMgrForGame and
/// SceRegMgrForSDK answer games.
/// </summary>
[Collection("guest")]
public sealed class RegMgrAccessTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int NotSystemProgram = unchecked((int)0x80010058);
    private const ulong GameAuthorityId = 0x2100001000000001UL;
    private const uint LanguageId = 0x00037502;
    private const int Korean = 9;

    private readonly HleHarness _harness = new(fixture, "regmgr-access");

    public void Dispose() => _harness.Dispose();

    private static ProgramAccess Game => ProgramAccess.Of(GameAuthorityId, fromSystemSoftware: false, retailApplication: true);

    private void DefineLanguage()
    {
        var registry = Registry.For(_harness.Root);
        registry.Define("/CONFIG/SYSTEM/language", Registry.KeyType.Int, 4);
        Assert.True(registry.SetInt("/CONFIG/SYSTEM/", "language", Korean));
    }

    private (int Result, int Value) GetLanguage()
    {
        uint value = _harness.Word(0xFFFFFFFF);
        int result = Call(_harness.Module<RegMgrSystem>(), "sceRegMgrGetKeyInt", _harness.Str("/CONFIG/SYSTEM"), _harness.Str("language"), new Ptr<int>(value));
        return (result, (int)GuestMemory.R32(value));
    }

    /// <summary>Calls <paramref name="name"/> with every argument 0.</summary>
    private static int CallWithZeros(object module, string name)
    {
        MethodInfo method = module.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
        object?[] arguments = method.GetParameters().Select(parameter => Activator.CreateInstance(parameter.ParameterType)).ToArray();
        return Call(module, name, arguments);
    }

    [Theory]
    [InlineData("sceRegMgrGetKeyInt")]
    [InlineData("sceRegMgrGetKeyStr")]
    [InlineData("sceRegMgrGetKeyBin")]
    [InlineData("sceRegMgrSetKeyInt")]
    [InlineData("sceRegMgrSetKeyStr")]
    [InlineData("sceRegMgrSetKeyBin")]
    [InlineData("sceRegMgrGetKeys")]
    [InlineData("sceRegMgrSetKeys")]
    [InlineData("sceRegMgrGetKeysInfo")]
    [InlineData("sceRegMgrGetInitVals")]
    [InlineData("sceRegMgrGetRegVersion")]
    [InlineData("sceRegMgrResetRegistryLv")]
    [InlineData("sceRegMgrDbBackup")]
    [InlineData("sceRegMgrDbRestore")]
    [InlineData("sceRegMgrRegisterCallback")]
    [InlineData("sceRegMgrAddRegistryCallback")]
    [InlineData("sceRegMgrStartCallback")]
    [InlineData("sceRegMgrStopCallback")]
    [InlineData("sceRegMgrUnregisterCallback")]
    [InlineData("sceRegMgrRegisterDrvErrCallback")]
    [InlineData("sceRegMgrUnregisterDrvErrCallback")]
    [InlineData("sceRegMgrSrvGetRegion")]
    [InlineData("sceRegMgrSrvCnvRegionInt")]
    [InlineData("sceRegMgrSrvCnvRegionPsCode")]
    [InlineData("sceRegMgrSrvGetRegionStr")]
    [InlineData("sceRegMgrSrvCnvRegionStr")]
    public void EverySyscallRefusesAGameBeforeItsArguments(string name)
    {
        object module = name.EndsWith("RegionStr", StringComparison.Ordinal) ? _harness.Module<SystemServicesVsh>() : _harness.Module<RegMgrSystem>();
        _harness.Emu.Access = Game;
        Assert.Equal(NotSystemProgram, CallWithZeros(module, name));
        _harness.Emu.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);
        Assert.NotEqual(NotSystemProgram, CallWithZeros(module, name));
    }

    [Theory]
    [InlineData(GameAuthorityId, false, true, false)]
    [InlineData(ProgramAccess.PsmRuntimeAuthorityId, false, true, false)]
    [InlineData(0x2F00000000000002UL, false, false, false)] // safe homebrew: the game class
    [InlineData(0x2F00000000000001UL, false, false, true)] // unsafe homebrew: the system class
    [InlineData(0x2800000000000025UL, true, false, true)] // the system software
    public void TheProgramsClassDecides(ulong authorityId, bool systemSoftware, bool retail, bool answered)
    {
        DefineLanguage();
        _harness.Emu.Access = ProgramAccess.Of(authorityId, systemSoftware, retail);
        Assert.Equal(answered ? (0, Korean) : (NotSystemProgram, -1), GetLanguage());
    }

    /// <summary>The calls by system parameter id have no check, and sceRegMgrIsBlueScreen masks its answer.</summary>
    [Fact]
    public void AGameStillReadsTheSystemParameters()
    {
        DefineLanguage();
        _harness.Emu.Access = Game;
        uint value = _harness.Word(0);
        Assert.Equal(0, Call(_harness.Module<RegMgrSystem>(), "sceRegMgrUtilityGetInt", LanguageId, new Ptr<int>(value)));
        Assert.Equal(Korean, (int)GuestMemory.R32(value));
        GuestMemory.W32(value, 0);
        Assert.Equal(0, Call(_harness.Module<RegMgr>(), "sceRegMgrSystemParamGetInt", LanguageId, value));
        Assert.Equal(Korean, (int)GuestMemory.R32(value));
        Assert.Equal(0, Call(_harness.Module<RegMgrSystem>(), "sceRegMgrIsBlueScreen"));
    }

    /// <summary>The kernel's exports share the syscalls' NIDs and check nobody: a kernel thread, and kernel code (a
    /// plugin) on a thread of a game.</summary>
    [Fact]
    public unsafe void KernelCodeIsNotRefusedInAGamesProcess()
    {
        DefineLanguage();
        _harness.Emu.Access = Game;
        uint kernelCode;
        using (ProcessScope.Enter(KernelSpace.KernelPid))
        {
            kernelCode = _harness.Alloc(0x1000);
        }

        Assert.True(KernelSpace.IsKernelOwned(kernelCode));
        uint userCode = _harness.Alloc(0x1000);
        _harness.OnGuest(thread =>
        {
            thread.Core.State->R[14] = userCode | 1;
            Assert.Equal((NotSystemProgram, -1), GetLanguage());
            thread.Core.State->R[14] = kernelCode | 1;
            Assert.Equal((0, Korean), GetLanguage());
            thread.Core.State->R[14] = userCode | 1;
            thread.KernelMode = true;
            Assert.Equal((0, Korean), GetLanguage());
            thread.KernelMode = false;
        });
    }

    /// <summary>A refusal is logged once per key with the code and the caller; never a value the program passed.</summary>
    [Fact]
    public void ARefusalIsLoggedOncePerKeyWithItsCodeAndCaller()
    {
        _harness.Emu.Access = Game;
        RegMgrSystem regmgr = _harness.Module<RegMgrSystem>();
        string unique = "";
        const string Secret = "the-host-name-of-someone";
        List<string> lines = LogCapture.Warnings(() =>
        {
            unique = "key" + Guid.NewGuid().ToString("N")[..12]; // a run LogCapture repeats logs its own line
            for (int i = 0; i < 3; i++)
            {
                Assert.Equal(NotSystemProgram, Call(regmgr, "sceRegMgrSetKeyStr", _harness.Str("/CONFIG/MTP/NET/00"), _harness.Str(unique), _harness.Str(Secret), Secret.Length));
            }
        });

        string line = Assert.Single(lines, l => l.Contains(unique, StringComparison.Ordinal));
        Assert.Contains($"sceRegMgrSetKeyStr(/CONFIG/MTP/NET/00/{unique}) refused with 0x80010058", line, StringComparison.Ordinal);
        Assert.Contains("called from", line, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, line, StringComparison.Ordinal);
    }

    /// <summary>The hosts libmtp keeps (/CONFIG/MTP/NET*/) name the user's computers: no log line carries their values.</summary>
    [Fact]
    public void TheMtpHostsValuesAreNeverLogged()
    {
        const string HostName = "someones-computer";
        const string Category = "/CONFIG/MTP/NET/00/";
        _harness.Emu.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);
        Registry.For(_harness.Root).Define(Category + "host_name", Registry.KeyType.Str, 0x81);
        RegMgrSystem regmgr = _harness.Module<RegMgrSystem>();
        uint read = _harness.Alloc(0x81);
        var lines = new List<string>();
        foreach (Core.Util.LogLevel level in Enum.GetValues<Core.Util.LogLevel>())
        {
            lines.AddRange(LogCapture.Lines(level, () =>
            {
                Assert.Equal(0, Call(regmgr, "sceRegMgrSetKeyStr", _harness.Str(Category), _harness.Str("host_name"), _harness.Str(HostName), HostName.Length + 1));
                Assert.Equal(0, Call(regmgr, "sceRegMgrGetKeyStr", _harness.Str(Category), _harness.Str("host_name"), read, 0x81));
            }));
        }

        Assert.Equal(HostName, GuestMemory.ReadCString(read));
        Assert.DoesNotContain(lines, l => l.Contains(HostName, StringComparison.Ordinal));
    }
}
