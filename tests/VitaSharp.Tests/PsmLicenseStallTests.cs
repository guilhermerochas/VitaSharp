using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// A PSM title whose license is not under the name the runtime opens (Merum, NPPA00120, 05/12/2026): psmkdc answers
/// 0x808F040D, the runtime asks the system for settings_dlg:recover_psm_license and waits, and with no system shell
/// nothing opens, so the title sits at 0 fps. The log, the watchdog's hang cause and F8 must say so: which file the
/// runtime opened, the files RO/License has and whose account each name is (SceNpDrm's names are the AES of the
/// account, so the name gives it back), the console's account as a relation only (an account number is personal
/// data), and the screen asked for that never opened.
/// </summary>
[Collection("guest")]
public sealed class PsmLicenseStallTests(GuestMemoryFixture fixture) : IDisposable
{
    private const ulong AskedAccount = 0x0123456789ABCDEFUL;
    private const ulong ConsoleAccount = 0x21191D6D5DE7C6DBUL;
    private const ulong OtherAccount = 0x1122334455667788UL;

    private static readonly byte[] s_key = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xA9, 0xBA, 0xCB, 0xDC, 0xED, 0xFE, 0x0F];

    private readonly HleHarness _h = new(fixture, "psm-license-stall");

    public void Dispose() => _h.Dispose();

    private static string NameFor(ulong account) => SystemServicesVsh.RifFileName(s_key, 0, account)!;

    [Fact]
    public void ALicenseNameGivesBackWhoseAccountItIs()
    {
        Assert.Equal("for the account asked", SystemServicesVsh.LicenseNameAccount(NameFor(AskedAccount), s_key, AskedAccount, ConsoleAccount));
        Assert.Equal("for the console's account", SystemServicesVsh.LicenseNameAccount(NameFor(ConsoleAccount), s_key, AskedAccount, ConsoleAccount));
        Assert.Equal("for account 0", SystemServicesVsh.LicenseNameAccount(NameFor(0), s_key, AskedAccount, ConsoleAccount));
        Assert.Equal("for another account", SystemServicesVsh.LicenseNameAccount(NameFor(OtherAccount), s_key, AskedAccount, ConsoleAccount));
        Assert.Equal("fixed name for the account asked",
            SystemServicesVsh.LicenseNameAccount(SystemServicesVsh.RifFileName(s_key, 1, AskedAccount)!, s_key, AskedAccount, ConsoleAccount));
    }

    [Theory]
    [InlineData("FAKE.rif")]
    [InlineData("zz000000000000000000000000000000.rif")]
    [InlineData("00000000000000000000000000000000.dat")]
    public void AFileThatIsNoAccountNameIsSaidSo(string file)
    {
        string result = SystemServicesVsh.LicenseNameAccount(file, s_key, AskedAccount, ConsoleAccount);
        Assert.True(result is "not an account license name" or "for another account", result);
        Assert.Equal("account unknown: no firmware key", SystemServicesVsh.LicenseNameAccount(file, null, AskedAccount, ConsoleAccount));
    }

    /// <summary>The Merum case: the runtime asks for the license plugin's account, RO/License has a license named for
    /// account 0 and no plugin file; the line names all of it and never prints the console's account.</summary>
    [Fact]
    public void TheMissingLicenseLineNamesTheFilesTheirAccountsAndTheRecoveryScreen()
    {
        string asked = NameFor(AskedAccount);
        string line = SystemServicesVsh.DescribeMissingLicense("NPPA00120", "ux0:psm/NPPA00120/RO/License/" + asked,
            [NameFor(0), NameFor(OtherAccount)], s_key, AskedAccount, ConsoleAccount);

        Assert.StartsWith("PSM license: title NPPA00120: the runtime opens ux0:psm/NPPA00120/RO/License/" + asked, line);
        Assert.Contains($"named for account 0x{AskedAccount:X16}: MISSING (license not accepted: 0x808F040D)", line);
        Assert.Contains($"{NameFor(0)} (for account 0)", line);
        Assert.Contains($"{NameFor(OtherAccount)} (for another account)", line);
        Assert.Contains("the console's account (registry /CONFIG/NP/account_id) is not the one asked", line);
        Assert.Contains("settings_dlg:recover_psm_license", line);
        Assert.DoesNotContain(ConsoleAccount.ToString("X16"), line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(OtherAccount.ToString("X16"), line, StringComparison.OrdinalIgnoreCase);

        string none = SystemServicesVsh.DescribeMissingLicense("NPPA00120", "ux0:psm/NPPA00120/RO/License/" + asked, [], s_key, AskedAccount, 0);
        Assert.Contains("RO/License has: none", none);
        Assert.Contains("the console has no account", none);
        string same = SystemServicesVsh.DescribeMissingLicense("NPPA00120", "ux0:psm/NPPA00120/RO/License/" + asked, [], s_key, AskedAccount, AskedAccount);
        Assert.Contains("is the one asked", same);
    }

    /// <summary>With no system shell, a screen the title asks for does not open: the call still answers 0 as the
    /// request is accepted, and the hang cause (watchdog STALL, F8 context.txt) names the screen and the license.</summary>
    [Fact]
    public void AScreenAskedForWithNoShellAndTheMissingLicenseAreInTheHangCause()
    {
        Assert.Null(_h.Emu.Vita.Shell);
        _h.Emu.PsmLicenseProblem = "PSM license: title NPPA00120: the runtime opens x: MISSING";

        Assert.Equal(0, _h.Module<AppMgr>().LaunchUri("sceAppMgrLaunchAppByUri2", 0, "settings_dlg:recover_psm_license"));

        List<string> lines = HangCause.Lines(_h.Emu);
        Assert.Contains("  system screen not opened: settings_dlg:recover_psm_license (no system shell runs; the title waits for it)", lines);
        Assert.Contains("  PSM license: title NPPA00120: the runtime opens x: MISSING", lines);
        Assert.Equal("settings_dlg:recover_psm_license", _h.Emu.UnansweredSystemRequest);
    }

    private const uint SyntheticEntry = 0x81000001;

    /// <summary>SceAppMgr 3.74's notification of a launch parameter whose entry went away (0x810121fc).</summary>
    private const int EntryDiscarded = unchecked((int)0x8080201B);

    /// <summary>A SceAppMgrLaunchParam as the PSM runtime (PCSI00011 2.01 eboot) fills it before
    /// settings_dlg:recover_psm_license: size 0x40, flags 0x60000, -1 at +8/+0xC/+0x14, the callback it then waits for
    /// (sceKernelCheckCallback + DelayThread until the callback ran) at +0x10.</summary>
    private uint LaunchParam(int callback)
    {
        uint param = _h.Alloc(0x40);
        GuestMemory.Fill(param, 0, 0x40);
        GuestMemory.W32(param, 0x40);
        GuestMemory.W32(param + 4, 0x60000);
        GuestMemory.W32(param + 8, 0xFFFFFFFF);
        GuestMemory.W32(param + 0xC, 0xFFFFFFFF);
        GuestMemory.W32(param + 0x10, (uint)callback);
        GuestMemory.W32(param + 0x14, 0xFFFFFFFF);
        return param;
    }

    private uint Uri(string uri)
    {
        uint address = _h.Alloc(0x100);
        GuestMemory.WriteCString(address, uri, 0x100);
        return address;
    }

    /// <summary>The Merum stall (05/12/2026): with no system shell, the entry of the screen the PSM runtime asks for
    /// never starts, and SceAppMgr 3.74 tells the launch parameter's callback 0x8080201B when such an entry goes away
    /// (0x810121fc). The runtime's callback only raises its flag, so it leaves its DelayThread loop, checks the license
    /// again and shows its own error ("Cannot start this application...") instead of waiting forever. Without the
    /// notification the callback count stays 0 (the 0 fps stall).</summary>
    [Theory]
    [InlineData("settings_dlg:recover_psm_license")]
    [InlineData("settings_dlg:psn::activation::psm")]
    public void WithNoShellTheLaunchParameterCallbackIsToldTheEntryIsGone(string screen)
    {
        Assert.Null(_h.Emu.Vita.Shell);
        ThreadMgr threads = _h.Module<ThreadMgr>();
        uint uri = Uri(screen);
        _h.OnGuest(_ =>
        {
            int callback = Call(threads, "sceKernelCreateCallback", "ScePsmBootCheckLicenseDownLoad", 0u, SyntheticEntry, 0u);
            Assert.True(callback > 0);

            Assert.Equal(0, Call(_h.Module<AppMgr>(), "sceAppMgrLaunchAppByUri2", uri, LaunchParam(callback)));

            Assert.Equal(1, Call(threads, "sceKernelGetCallbackCount", callback));
            Assert.Equal(EntryDiscarded, _h.Emu.Kernel.Objects.Get<Callback>(callback)!.NotifyArg);
        });

        Assert.Equal(screen, _h.Emu.UnansweredSystemRequest);
        Assert.Contains($"  system screen not opened: {screen} (no system shell runs; the request was discarded and the title's "
            + "launch parameter callback told 0x8080201B)", HangCause.Lines(_h.Emu));
    }

    /// <summary>The neighbours stay as they were: a request without a parameter (sceAppMgrLaunchAppByUri, other URIs),
    /// or with a parameter whose callback is -1, notifies nothing and still waits; a callback UID that is no callback is
    /// ignored.</summary>
    [Fact]
    public void RequestsWithoutAParameterCallbackNotifyNothing()
    {
        ThreadMgr threads = _h.Module<ThreadMgr>();
        uint store = Uri("psgm:play?titleid=NPXS10015");
        uint settings = Uri("settings_dlg:recover_psm_license");
        _h.OnGuest(_ =>
        {
            int callback = Call(threads, "sceKernelCreateCallback", "other", 0u, SyntheticEntry, 0u);
            Assert.Equal(0, Call(_h.Module<AppMgr>(), "sceAppMgrLaunchAppByUri", 0x20000, store));
            Assert.Equal(0, Call(_h.Module<AppMgr>(), "sceAppMgrLaunchAppByUri2", store, 0u));
            Assert.Equal(0, Call(_h.Module<AppMgr>(), "sceAppMgrLaunchAppByUri2", settings, LaunchParam(-1)));
            Assert.Equal(0, Call(_h.Module<AppMgr>(), "sceAppMgrLaunchAppByUri2", settings, LaunchParam(0x7FFF0001)));
            Assert.Equal(0, Call(threads, "sceKernelGetCallbackCount", callback));
        });

        Assert.Contains("  system screen not opened: settings_dlg:recover_psm_license (no system shell runs; the title waits for it)",
            HangCause.Lines(_h.Emu));
    }

    /// <summary>The console's account is the one the user's registry holds (/CONFIG/NP/account_id, what a sign-in
    /// writes and what a license plugin and ksceNpDrmGetRifName(0) read), so a configured account names the license
    /// the runtime opens; with none configured the name is the one of the registry's default, as before.</summary>
    [Fact]
    public void TheConfiguredAccountNamesTheLicense()
    {
        var registry = Core.Firmware.Registry.For(_h.Root);
        registry.Define("/CONFIG/NP/account_id", Core.Firmware.Registry.KeyType.Bin, 8);
        Assert.Equal(0UL, SystemServicesVsh.RegistryAccountId(_h.Root));
        Assert.Equal(NameFor(0), SystemServicesVsh.RifFileName(s_key, 0, SystemServicesVsh.RegistryAccountId(_h.Root)));

        Assert.True(registry.Set("/CONFIG/NP/", "account_id", BitConverter.GetBytes(OtherAccount)));
        Assert.Equal(OtherAccount, SystemServicesVsh.RegistryAccountId(_h.Root));
        Assert.Equal(NameFor(OtherAccount), SystemServicesVsh.RifFileName(s_key, 0, SystemServicesVsh.RegistryAccountId(_h.Root)));
    }

    /// <summary>A process that asked for nothing has no such lines.</summary>
    [Fact]
    public void NoRequestNoLines()
    {
        List<string> lines = HangCause.Lines(_h.Emu);
        Assert.DoesNotContain(lines, l => l.Contains("system screen not opened", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("PSM license:", StringComparison.Ordinal));
    }

    /// <summary>A Unity PSM title's own runtime (Cave Squid, NPOA00239, 05/12/2026) is a PFS image with a licence whose
    /// key only the secure processor gives: the log says that the Vita runs this runtime for the title, and which
    /// decrypted folder (or licence) opens it here.</summary>
    [Fact]
    public void TheMissingKeyLineSaysWhatOpensTheTitleAndWhichRuntimeTheVitaRuns()
    {
        const string Runtime = "ux0:psm/NPOA00239/runtime";
        const string Licence = "ux0:license/app/NPOA00239/6488b73b912a753a492e2714e9b38bc7.rif";

        string own = Core.Emulator.App0KeyRemedy(Runtime, Licence, "NPOA00239");
        Assert.StartsWith($"{Runtime} is the own runtime of the PSM title NPOA00239 (a Unity title: the Vita starts this runtime for it, "
            + "not the installed PSM Runtime Package); ", own);
        Assert.Contains($"put the decrypted files of {Runtime} there", own);
        Assert.Contains($"a licence at {Licence} whose key a plugin loaded in the kernel gives", own);

        string app = Core.Emulator.App0KeyRemedy("ux0:app/ABCD00001", "ux0:license/app/ABCD00001/x.rif", null);
        Assert.StartsWith("to run it here, put the decrypted files of ux0:app/ABCD00001 there", app);
        Assert.DoesNotContain("own runtime", app);
    }
}
