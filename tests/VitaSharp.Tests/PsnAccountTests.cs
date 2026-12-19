using System.Reflection;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The emulated PSN account (<see cref="PsnAccount"/>): NetCheckDialog results, NP service state, NpId and region, and
/// the errors of server requests, signed in and signed out.
/// </summary>
[Collection("guest")]
public sealed class PsnAccountTests(GuestMemoryFixture fx)
{
    private const int USER_CANCELED = 1, OK = 0, NP_SIGNED_OUT = unchecked((int)0x80550006), HTTP_NETWORK = unchecked((int)0x80431063);

    private static int Call<T>(T module, string name, params object[] args) =>
        Convert.ToInt32(typeof(T).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.Invoke(module, args)!);

    private uint Alloc(uint size, byte fill = 0)
    {
        uint p = fx.Memory.Alloc(size, "psn test");
        GuestMemory.Fill(p, fill, size);
        return p;
    }

    private static void With(PsnAccount account, Action body)
    {
        PsnAccount saved = PsnAccount.Current;
        PsnAccount.Current = account;
        try
        {
            body();
        }
        finally
        {
            PsnAccount.Current = saved;
        }
    }

    /// <summary>Runs one NetCheckDialog of <paramref name="mode"/> and returns (result, psnModeSucceeded).</summary>
    private (uint Result, uint PsnSucceeded) NetCheck(CommonDialog d, int mode)
    {
        uint param = Alloc(0xE0);
        GuestMemory.W32(param + 0x50, (uint)mode);
        Assert.Equal(0, Call(d, "sceNetCheckDialogInit", param));
        Assert.Equal(2, Call(d, "sceNetCheckDialogGetStatus")); // FINISHED
        uint res = Alloc(0x100, 0xCC);
        Assert.Equal(0, Call(d, "sceNetCheckDialogGetResult", res));
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(res + 0x84)); // SceNetCheckDialogResult is 0x84 bytes
        Assert.Equal(0, Call(d, "sceNetCheckDialogTerm"));
        return (GuestMemory.R32(res), GuestMemory.R32(res + 4));
    }

    [Fact]
    public void DefaultAccountIsSignedOut()
    {
        Assert.False(PsnAccount.Default.SignedIn); // no network for everyone, like Vita3K (08/11/2026)
        Assert.True(PsnAccount.SignedInAccount.SignedIn);
        Assert.Equal("VitaSharp", PsnAccount.SignedInAccount.OnlineId);
        Assert.False(PsnAccount.Offline.SignedIn);
        Assert.Equal(HTTP_NETWORK, PsnAccount.SignedInAccount.ServerError);
        Assert.Equal(NP_SIGNED_OUT, PsnAccount.Offline.ServerError);
    }

    [Theory]
    [InlineData("VitaSharp", true)]
    [InlineData("a_b-c9", true)]
    [InlineData("abc", true)]
    [InlineData("ab", false)]                  // too short
    [InlineData("abcdefghijklmnopq", false)]   // 17 characters
    [InlineData("9lives", false)]              // must start with a letter
    [InlineData("has space", false)]
    [InlineData("ação", false)]                // ASCII only
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlineIdValidation(string? id, bool valid)
    {
        Assert.Equal(valid, PsnAccount.IsValidOnlineId(id));
        Assert.Equal(valid ? id : PsnAccount.DefaultOnlineId, PsnAccount.Create(true, id).OnlineId);
    }

    [Fact]
    public void NetCheckDialogPsnModesSucceedWhenSignedIn() => With(PsnAccount.SignedInAccount, () =>
    {
        var d = new CommonDialog();
        Assert.Equal((0u, 1u), NetCheck(d, 2));  // PSN: sign-in check
        Assert.Equal((0u, 1u), NetCheck(d, 3));  // PSN_ONLINE: sign-in + connection check
        Assert.Equal(((uint)USER_CANCELED, 0u), NetCheck(d, 1)); // ADHOC_CONN: nobody to connect to
        Assert.Equal(((uint)USER_CANCELED, 0u), NetCheck(d, 4)); // PS3_CONNECT: no PS3
    });

    [Fact]
    public void NetCheckDialogIsCanceledWhenSignedOut() => With(PsnAccount.Offline, () =>
    {
        var d = new CommonDialog();
        Assert.Equal(((uint)USER_CANCELED, 0u), NetCheck(d, 2));
        Assert.Equal(((uint)USER_CANCELED, 0u), NetCheck(d, 3));
    });

    [Fact]
    public void NetCheckDialogAbortAfterFinishKeepsResult() => With(PsnAccount.SignedInAccount, () =>
    {
        var d = new CommonDialog();
        uint param = Alloc(0xE0);
        GuestMemory.W32(param + 0x50, 3);
        Assert.Equal(0, Call(d, "sceNetCheckDialogInit", param));
        Assert.Equal(0, Call(d, "sceNetCheckDialogAbort")); // already finished: keeps OK
        uint res = Alloc(0x84);
        Assert.Equal(0, Call(d, "sceNetCheckDialogGetResult", res));
        Assert.Equal((uint)OK, GuestMemory.R32(res));
        Assert.Equal(1u, GuestMemory.R32(res + 4));
        Assert.Equal(0, Call(d, "sceNetCheckDialogTerm"));
    });

    /// <summary>Servers unreachable (--psn-local=off): SIGNED_IN until the PSN_ONLINE NetCheckDialog connects the console,
    /// then ONLINE (WRC 4 runs that dialog after its title screen and waits for ONLINE).</summary>
    [Fact]
    public void NpServiceStateGoesOnlineAfterThePsnOnlineCheck() => With(PsnAccount.Create(true, "Tester_01", localServices: false), () =>
    {
        var np = new NpManager();
        uint state = Alloc(4, 0xFF);
        Assert.Equal(0, Call(np, "sceNpGetServiceState", new Ptr<int>(state)));
        Assert.Equal(2u, GuestMemory.R32(state)); // SIGNED_IN
        np.OnPsnOnlineCheckSucceeded();
        Assert.Equal(0, Call(np, "sceNpGetServiceState", new Ptr<int>(state)));
        Assert.Equal(3u, GuestMemory.R32(state)); // ONLINE
    });

    [Fact]
    public void NpServiceStateSignedOutIgnoresTheConnection() => With(PsnAccount.Offline, () =>
    {
        var np = new NpManager();
        np.OnPsnOnlineCheckSucceeded();
        uint state = Alloc(4, 0xFF);
        Assert.Equal(0, Call(np, "sceNpGetServiceState", new Ptr<int>(state)));
        Assert.Equal(1u, GuestMemory.R32(state)); // SIGNED_OUT
    });

    [Fact]
    public void NpManagerReportsTheSignedInAccount() => With(PsnAccount.Create(true, "Tester_01"), () =>
    {
        var np = new NpManager();
        uint state = Alloc(4, 0xFF);
        Assert.Equal(0, Call(np, "sceNpGetServiceState", new Ptr<int>(state)));
        Assert.Equal(3u, GuestMemory.R32(state)); // SCE_NP_SERVICE_STATE_ONLINE (the local PSN services answer)

        uint id = Alloc(0x28, 0xCC);
        Assert.Equal(0, Call(np, "sceNpManagerGetNpId", id));
        Assert.Equal("Tester_01", GuestMemory.ReadCString(id, 16));
        Assert.Equal(0, GuestMemory.Read<byte>(id + 0x10));                 // onlineId terminator
        Assert.Equal(NpIdUtil.PlatformVita, NpIdUtil.GetPlatformType(id)); // "psp2"
        Assert.Equal(1, GuestMemory.Read<byte>(id + 0x1C));                 // valid
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(id + 0x24));              // 0x24-byte SceNpId
        Assert.Equal(0, NpIdUtil.Compare(id, id));

        // the cached parameters (np_manager.suprx: SceNpId at +0, avatar URL at +0x24, 0xA4 bytes)
        uint cached = Alloc(0xA8, 0xCC);
        Assert.Equal(0, Call(np, "sceNpManagerGetCachedParam", cached));
        Assert.Equal("Tester_01", GuestMemory.ReadCString(cached, 16));
        Assert.Equal(1, GuestMemory.Read<byte>(cached + 0x1C));
        Assert.Equal(0u, GuestMemory.R32(cached + 0x24));                   // no avatar URL
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(cached + 0xA4));

        uint country = Alloc(4, 0xCC), lang = Alloc(4, 0xCC);
        Assert.Equal(0, Call(np, "sceNpManagerGetAccountRegion", country, lang));
        Assert.Equal("us", GuestMemory.ReadCString(country, 4));
        Assert.Equal((uint)VitaSharp.Core.Firmware.SystemLanguage.Host, GuestMemory.R32(lang)); // the system language

        // a server request: the ticket never arrives
        Assert.Equal(HTTP_NETWORK, Call(np, "sceNpAuthGetTicket", 1, Alloc(16), 16u));
        Assert.Equal(HTTP_NETWORK, NpCommunity.OfflineResult);
    });

    [Fact]
    public void NpManagerSignedOut() => With(PsnAccount.Offline, () =>
    {
        var np = new NpManager();
        uint state = Alloc(4);
        Assert.Equal(0, Call(np, "sceNpGetServiceState", new Ptr<int>(state)));
        Assert.Equal(1u, GuestMemory.R32(state)); // SIGNED_OUT
        uint id = Alloc(0x24, 0xCC);
        Assert.Equal(NP_SIGNED_OUT, Call(np, "sceNpManagerGetNpId", id));
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(id));                     // untouched
        Assert.Equal(NP_SIGNED_OUT, Call(np, "sceNpManagerGetAccountRegion", Alloc(4), Alloc(4)));
        uint cached = Alloc(0xA4, 0xCC);
        Assert.Equal(0, Call(np, "sceNpManagerGetCachedParam", cached)); // no account: an all-zero record
        Assert.Equal(0u, GuestMemory.R32(cached));
        Assert.Equal(0u, GuestMemory.R32(cached + 0xA0));
        // the system account ids (NID_DDF30B0E, the shell's trophy server writes the account id to TRPUSER.DAT): zero
        uint info = Alloc(0x48, 0xCC), npId = Alloc(0x28, 0xCC), accountId = Alloc(12, 0xCC);
        Assert.Equal(0, Call(np, "sceNpManagerSysGetAccountIds", info, npId, accountId));
        Assert.Equal(0u, GuestMemory.R32(info + 0x40));
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(info + 0x44));
        Assert.Equal(0u, GuestMemory.R32(npId + 0x20));
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(npId + 0x24));
        Assert.Equal(0u, GuestMemory.R32(accountId + 4));
        Assert.Equal(0xCCCCCCCCu, GuestMemory.R32(accountId + 8));
        Assert.Equal(0, Call(np, "sceNpManagerSysGetAccountIds", 0u, 0u, accountId));
        Assert.Equal(NP_SIGNED_OUT, Call(np, "sceNpAuthGetTicket", 1, Alloc(16), 16u));
        Assert.Equal(NpCommunity.NO_LOGIN, NpCommunity.OfflineResult);
    });

    private const uint Untouched = 0xCCCCCCCC;
    private const string SignInIdKey = "/CONFIG/NP/login_id", PasswordKey = "/CONFIG/NP/password", AccountIdKey = "/CONFIG/NP/account_id";

    /// <summary>An emulated console of its own (its registry), with <paramref name="account"/> as its account.</summary>
    private void OnConsole(PsnAccount account, Action<HleHarness, NpManager> body)
    {
        PsnAccount saved = PsnAccount.Current; // the harness's emulator sets its own options' account
        using var harness = new HleHarness(fx, "psnaccount");
        try
        {
            PsnAccount.Current = account;
            body(harness, harness.Module<NpManager>());
        }
        finally
        {
            PsnAccount.Current = saved;
        }
    }

    /// <summary>np_manager 3.74 NID_B24FC028 (Content Manager's log names it sceNpUtilIsAccountBound): 1 with an account.
    /// With 0, Content Manager shows its sign-up page in place of the PC's connection.</summary>
    [Theory]
    [InlineData(true, 1u)]
    [InlineData(false, 0u)]
    public void TheSystemSoftwareKnowsWhetherThereIsAnAccount(bool signedIn, uint bound) => OnConsole(PsnAccount.Create(signedIn, "Tester_01"), (harness, np) =>
    {
        uint isBound = Alloc(8, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_B24FC028", isBound));
        Assert.Equal(bound, GuestMemory.R32(isBound));
        Assert.Equal(Untouched, GuestMemory.R32(isBound + 4));
        Assert.Equal(unchecked((int)0x80550503), HleHarness.Call(np, "sceNpManager_B24FC028", 0u));
    });

    /// <summary>NID_DDF30B0E: the account's sign-in id (0x44 bytes), password (0x24) and account id (8), each one
    /// optional. The password stays empty: there is none, and the programs that read it would only send it away.</summary>
    [Fact]
    public void TheSystemSoftwareReadsTheSignedInAccount() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        uint signInId = Alloc(0x48, 0xCC), password = Alloc(0x28, 0xCC), accountId = Alloc(12, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", signInId, password, accountId));
        Assert.Equal("Tester_01", GuestMemory.ReadCString(signInId, 0x41));
        Assert.Equal(0u, GuestMemory.R32(signInId + 0x40));
        Assert.Equal(Untouched, GuestMemory.R32(signInId + 0x44));
        Assert.Equal(new byte[0x24], GuestMemory.Span(password, 0x24).ToArray());
        Assert.Equal(Untouched, GuestMemory.R32(password + 0x24));
        // the same account as the one in the tickets the local PSN services give
        ulong id = GuestMemory.Read<ulong>(accountId);
        Assert.Equal(VitaSharp.Core.Hle.Np.NpTicket.AccountIdOf("Tester_01"), id);
        Assert.Equal(Untouched, GuestMemory.R32(accountId + 8));

        uint alone = Alloc(8, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", 0u, 0u, alone));
        Assert.Equal(id, GuestMemory.Read<ulong>(alone));
    });

    /// <summary>The service answers from the registry (shell.self 3.74 0x81327004), so an account the system software
    /// stored there is the one reported, except for its password.</summary>
    [Fact]
    public void AnAccountInTheRegistryIsTheOneReported() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        StoreAccount(harness);
        uint signInId = Alloc(0x44, 0xCC), password = Alloc(0x24, 0xCC), accountId = Alloc(8, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", signInId, password, accountId));
        Assert.Equal("stored@example.invalid", GuestMemory.ReadCString(signInId, 0x41));
        Assert.Equal(new byte[0x24], GuestMemory.Span(password, 0x24).ToArray());
        Assert.Equal(0x1122334455667788ul, GuestMemory.Read<ulong>(accountId));
    });

    /// <summary>The neighbour: signed out (the default) the records stay empty, whatever the registry holds.</summary>
    [Fact]
    public void SignedOutTheAccountRecordsStayEmpty() => OnConsole(PsnAccount.Offline, (harness, np) =>
    {
        StoreAccount(harness);
        uint signInId = Alloc(0x44, 0xCC), password = Alloc(0x24, 0xCC), accountId = Alloc(8, 0xCC), isBound = Alloc(4, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_B24FC028", isBound));
        Assert.Equal(0u, GuestMemory.R32(isBound));
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", signInId, password, accountId));
        Assert.Equal(new byte[0x44], GuestMemory.Span(signInId, 0x44).ToArray());
        Assert.Equal(new byte[0x24], GuestMemory.Span(password, 0x24).ToArray());
        Assert.Equal(0ul, GuestMemory.Read<ulong>(accountId));
    });

    /// <summary>NID_E45E4003: the account's cached profile (0x148 bytes), whose first member is the SceNpId that np_webapi
    /// makes its requests with; signed out it stays empty.</summary>
    [Theory]
    [InlineData(true, "Tester_01")]
    [InlineData(false, "")]
    public void TheProfileHoldsTheSignedInNpId(bool signedIn, string onlineId) => OnConsole(PsnAccount.Create(signedIn, "Tester_01"), (harness, np) =>
    {
        uint profile = Alloc(0x14C, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_E45E4003", profile));
        Assert.Equal(onlineId, GuestMemory.ReadCString(profile, 16));
        Assert.Equal(new byte[0x148 - 0x24], GuestMemory.Span(profile + 0x24, 0x148 - 0x24).ToArray());
        Assert.Equal(Untouched, GuestMemory.R32(profile + 0x148));
    });

    /// <summary>The F8 capture tells whether there is an account and whether the console keeps an account id, and not
    /// whose account it is nor the id.</summary>
    [Theory]
    [InlineData(true, false, "PSN account: yes; account id kept: no")]
    [InlineData(true, true, "PSN account: yes; account id kept: yes")]
    [InlineData(false, false, "PSN account: no (--psn=on turns it on); account id kept: no")]
    [InlineData(false, true, "PSN account: no (--psn=on turns it on); account id kept: yes")]
    public void TheCaptureTellsWhetherThereIsAnAccount(bool signedIn, bool idReadWhileSignedIn, string expected) => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        if (idReadWhileSignedIn)
        {
            ReadAccountId(np);
        }

        PsnAccount.Current = PsnAccount.Create(signedIn, "Tester_01");
        string context = VitaSharp.Core.Capture.CaptureContext.Describe(harness.Emu, "start");
        Assert.Equal(expected, Assert.Single(context.Split('\n').Select(line => line.TrimEnd('\r')), line => line.StartsWith("PSN account:", StringComparison.Ordinal)));
        Assert.DoesNotContain("Tester_01", context);
        Assert.DoesNotContain(IdOf("Tester_01").ToString("X16"), context, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(IdOf("Tester_01").ToString(), context, StringComparison.Ordinal);
    });

    // ---- the account id of a console that had an account (shell.self 3.74: signing out, 0x81328CB0, only clears
    // /CONFIG/NP enable_np; its trophy server, 0x812EA6B8, refuses a trophy file of another account with 0x80551611)

    /// <summary>The shell's trophy server marks the trophy files with the account id and later compares them with it:
    /// signed out, the id is still the same. Everything else of the account is empty.</summary>
    [Fact]
    public void TheAccountIdStaysAfterSigningOut() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        ulong signedInId = ReadAccountId(np);
        Assert.Equal(IdOf("Tester_01"), signedInId);

        PsnAccount.Current = PsnAccount.Create(false, "Tester_01");
        uint signInId = Alloc(0x44, 0xCC), password = Alloc(0x24, 0xCC), accountId = Alloc(12, 0xCC), isBound = Alloc(4, 0xCC), profile = Alloc(0x148, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", signInId, password, accountId));
        Assert.Equal(signedInId, GuestMemory.Read<ulong>(accountId));
        Assert.Equal(Untouched, GuestMemory.R32(accountId + 8));
        Assert.Equal(new byte[0x44], GuestMemory.Span(signInId, 0x44).ToArray());
        Assert.Equal(new byte[0x24], GuestMemory.Span(password, 0x24).ToArray());
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_B24FC028", isBound));
        Assert.Equal(0u, GuestMemory.R32(isBound));
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_E45E4003", profile));
        Assert.Equal(new byte[0x148], GuestMemory.Span(profile, 0x148).ToArray());

        PsnAccount.Current = PsnAccount.Create(true, "Tester_01");
        Assert.Equal(signedInId, ReadAccountId(np));
    });

    /// <summary>A console has one account: another online id (--psn-id) is the same account renamed.</summary>
    [Fact]
    public void TheAccountIdStaysWithAnotherOnlineId() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        ulong firstId = ReadAccountId(np);
        PsnAccount.Current = PsnAccount.Create(true, "Other_02");
        Assert.Equal(firstId, ReadAccountId(np));
        PsnAccount.Current = PsnAccount.Create(false, "Other_02");
        Assert.Equal(firstId, ReadAccountId(np));
        // the name is the new one
        PsnAccount.Current = PsnAccount.Create(true, "Other_02");
        uint signInId = Alloc(0x44, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", signInId, 0u, 0u));
        Assert.Equal("Other_02", GuestMemory.ReadCString(signInId, 0x41));
    });

    /// <summary>The id is in the emulator's data: another run with the same data answers with it.</summary>
    [Fact]
    public void AnotherRunOfTheSameConsoleHasTheSameId()
    {
        byte[]? kept = null;
        OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
        {
            ReadAccountId(np);
            string path = AccountIdFile(harness);
            Assert.True(File.Exists(path), "the id is not in the data folder");
            kept = File.ReadAllBytes(path);
        });
        OnConsole(PsnAccount.Create(false, "Other_02"), (harness, np) =>
        {
            Directory.CreateDirectory(harness.NpRoot);
            File.WriteAllBytes(AccountIdFile(harness), kept!);
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
        });
    }

    /// <summary>The neighbour: a console that never had an account has no id, and reading it leaves nothing behind.</summary>
    [Fact]
    public void AConsoleThatNeverHadAnAccountHasNoId() => OnConsole(PsnAccount.Offline, (harness, np) =>
    {
        Assert.Equal(0ul, ReadAccountId(np));
        Assert.Equal(0ul, ReadAccountId(np));
        Assert.False(Directory.Exists(harness.NpRoot));
    });

    /// <summary>An id in the registry is the console's, signed in or out, also after an emulated one was given.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRegistrysIdComesFirstSignedInAndOut(bool emulatedIdFirst) => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
    {
        if (emulatedIdFirst)
        {
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
        }

        StoreAccount(harness);
        Assert.Equal(0x1122334455667788ul, ReadAccountId(np));
        PsnAccount.Current = PsnAccount.Create(false, "Tester_01");
        Assert.Equal(0x1122334455667788ul, ReadAccountId(np));
    });

    /// <summary>A damaged file means there was an account: the id is the one calculated from the online id, with one
    /// warning that tells neither of them. Signed in, the file is written again.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("not an account id")]
    [InlineData("0000000000000000")]
    [InlineData("11223344556677889900")]
    public void ADamagedFileGivesTheCalculatedId(string content)
    {
        List<string> warnings = LogCapture.Warnings(() => OnConsole(PsnAccount.Create(false, "Tester_01"), (harness, np) =>
        {
            Directory.CreateDirectory(harness.NpRoot);
            File.WriteAllText(AccountIdFile(harness), content);
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
            Assert.Equal(content, File.ReadAllText(AccountIdFile(harness)));

            PsnAccount.Current = PsnAccount.Create(true, "Tester_01");
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
            PsnAccount.Current = PsnAccount.Create(false, "Other_02");
            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
        }));
        AssertOneAccountIdWarning(warnings);
    }

    /// <summary>A file that cannot be read now (another program holds it) is not replaced: it may hold a good id.</summary>
    [Fact]
    public void AFileThatCannotBeReadIsLeftAlone()
    {
        List<string> warnings = LogCapture.Warnings(() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
        {
            ReadAccountId(np);
            string path = AccountIdFile(harness);
            Assert.True(File.Exists(path), "the id is not in the data folder");
            PsnAccount.Current = PsnAccount.Create(true, "Other_02");
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(IdOf("Other_02"), ReadAccountId(np));
                Assert.Equal(IdOf("Other_02"), ReadAccountId(np));
            }

            Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
        }));
        AssertOneAccountIdWarning(warnings);
    }

    /// <summary>Data that cannot be written: the account works with the calculated id.</summary>
    [Fact]
    public void AFolderThatCannotBeWrittenGivesTheCalculatedId()
    {
        List<string> warnings = LogCapture.Warnings(() => OnConsole(PsnAccount.Create(true, "Tester_01"), (harness, np) =>
        {
            File.WriteAllText(harness.NpRoot, ""); // a file where the folder goes: refused on every system
            try
            {
                Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
                Assert.Equal(IdOf("Tester_01"), ReadAccountId(np));
            }
            finally
            {
                File.Delete(harness.NpRoot);
            }
        }));
        AssertOneAccountIdWarning(warnings);
    }

    /// <summary>The neighbour, PSM: the runtime names its license by the registry's account id, which the emulated account
    /// never sets, so signed in, signed out and never signed in look for the same file.</summary>
    [Fact]
    public void PsmLooksForTheSameLicenseWithTheAccountOnAndOff() => OnConsole(PsnAccount.Offline, (harness, np) =>
    {
        byte[] nameKey = [0x10, 0x21, 0x32, 0x43, 0x54, 0x65, 0x76, 0x87, 0x98, 0xA9, 0xBA, 0xCB, 0xDC, 0xED, 0xFE, 0x0F];
        string? LicenseName() => SystemServicesVsh.RifFileName(nameKey, 0, SystemServicesVsh.RegistryAccountId(harness.Root));

        VitaSharp.Core.Firmware.Registry.For(harness.Root).Define(AccountIdKey, VitaSharp.Core.Firmware.Registry.KeyType.Bin, 8);
        string? never = LicenseName();
        Assert.NotNull(never);
        Assert.Equal(SystemServicesVsh.RifFileName(nameKey, 0, 0), never);
        foreach (bool signedIn in (bool[])[true, false])
        {
            PsnAccount.Current = PsnAccount.Create(signedIn, "Tester_01");
            ReadAccountId(np);
            Assert.Equal(0ul, SystemServicesVsh.RegistryAccountId(harness.Root));
            Assert.Equal(never, LicenseName());
        }
    });

    /// <summary>The neighbour, every game without --psn=on: what it asks about the account has the same answer whether
    /// or not the console keeps an id.</summary>
    [Fact]
    public void SignedOutAGameSeesNoDifferenceWithAnIdKept() => OnConsole(PsnAccount.Offline, (harness, np) =>
    {
        List<string> never = GameAnswers(np);
        PsnAccount.Current = PsnAccount.Create(true, "Tester_01");
        ReadAccountId(np);
        Assert.NotEqual(never, GameAnswers(np));
        PsnAccount.Current = PsnAccount.Offline;
        Assert.Equal(never, GameAnswers(np));
    });

    /// <summary>What a game can ask np_manager about the account: each result with the bytes it wrote.</summary>
    private List<string> GameAnswers(NpManager np)
    {
        uint state = Alloc(4, 0xCC), npId = Alloc(0x28, 0xCC), cached = Alloc(0xA8, 0xCC), country = Alloc(4, 0xCC), language = Alloc(4, 0xCC);
        return
        [
            Answer(HleHarness.Call(np, "sceNpGetServiceState", new Ptr<int>(state)), state, 4),
            Answer(HleHarness.Call(np, "sceNpManagerGetNpId", npId), npId, 0x28),
            Answer(HleHarness.Call(np, "sceNpManagerGetCachedParam", cached), cached, 0xA8),
            Answer(HleHarness.Call(np, "sceNpManagerGetAccountRegion", country, language), country, 4),
            Answer(HleHarness.Call(np, "sceNpAuthGetTicket", 1, Alloc(16), 16u), language, 4),
        ];
    }

    private static string Answer(int result, uint address, int size) => $"0x{result:X8} {Convert.ToHexString(GuestMemory.Span(address, size))}";

    private static ulong IdOf(string onlineId) => VitaSharp.Core.Hle.Np.NpTicket.AccountIdOf(onlineId);

    private static string AccountIdFile(HleHarness harness) => Path.Combine(harness.NpRoot, "account_id");

    /// <summary>The account id as the shell's trophy server asks for it: that output alone.</summary>
    private ulong ReadAccountId(NpManager np)
    {
        uint accountId = Alloc(8, 0xCC);
        Assert.Equal(0, HleHarness.Call(np, "sceNpManager_DDF30B0E", 0u, 0u, accountId));
        return GuestMemory.Read<ulong>(accountId);
    }

    private static void AssertOneAccountIdWarning(List<string> warnings)
    {
        string warning = Assert.Single(warnings, line => line.Contains("account id", StringComparison.Ordinal));
        foreach (string onlineId in (string[])["Tester_01", "Other_02"])
        {
            Assert.DoesNotContain(onlineId, warning);
            Assert.DoesNotContain(IdOf(onlineId).ToString("X16"), warning, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void StoreAccount(HleHarness harness)
    {
        var registry = VitaSharp.Core.Firmware.Registry.For(harness.Emu.Options.FsRoot);
        registry.Define(SignInIdKey, VitaSharp.Core.Firmware.Registry.KeyType.Str, 0x41);
        registry.Define(PasswordKey, VitaSharp.Core.Firmware.Registry.KeyType.Str, 0x21);
        registry.Define(AccountIdKey, VitaSharp.Core.Firmware.Registry.KeyType.Bin, 8);
        Assert.True(registry.Set("/CONFIG/NP", "login_id", "stored@example.invalid"u8));
        Assert.True(registry.Set("/CONFIG/NP", "password", "not-to-be-told"u8));
        Assert.True(registry.Set("/CONFIG/NP", "account_id", BitConverter.GetBytes(0x1122334455667788ul)));
    }
}
