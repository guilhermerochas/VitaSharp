using System.Reflection;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;

namespace VitaSharp.Tests;

/// <summary>
/// The emulated CPU cost of an HLE call comes from what the function is on the Vita, declared on its [Hle] attribute
/// (<see cref="HleAttribute.Cost"/>) or its module (<see cref="HleModule.DefaultCost"/>), never from its name:
/// user-mode code (TLS, atomics, lwmutex, Clib, libgxm, libngs, librtc, libfiber), a kernel entry (a syscall that does
/// not go through the scheduler) or a wait in the scheduler. The class sets the guest cycles a call charges to the
/// calling thread, which guest clocks and the CPU pacing see, so each declaration is a guest-time contract.
/// </summary>
[Collection("guest")]
public sealed class HleCostTests : IDisposable
{
    private readonly HleHarness _harness;

    private readonly GuestMemoryFixture _fixture;

    public HleCostTests(GuestMemoryFixture fixture)
    {
        _fixture = fixture;
        _harness = new HleHarness(fixture, "hlecost");
    }

    public void Dispose() => _harness.Dispose();

    /// <summary>The registry's function for an implemented export.</summary>
    private HleFunction Function(string name)
    {
        HleRegistry hle = _harness.Emu.Hle;
        NidInfo? info = NidDatabase.LookupName(name).FirstOrDefault(n => hle.Implements(n.Nid));
        if (info == null)
        {
            // an export registered by its NID only (NID_9967EBCB, sceNpCommerce2_984036CB): the NID ends the name
            uint nid = uint.Parse(name[^8..], System.Globalization.NumberStyles.HexNumber);
            Assert.True(hle.Implements(nid), name);
            return hle.GetFunction(hle.GetHleFunctionIndex(nid, 0, NidDatabase.Lookup(nid)?.Library ?? ""));
        }

        return hle.GetFunction(hle.GetHleFunctionIndex(info.Nid, 0, info.Library));
    }

    [Theory]
    // user-mode code with no kernel entry
    [InlineData("sceKernelGetTLSAddr", HleCost.UserInline)]
    [InlineData("sceKernelGetThreadId", HleCost.UserInline)]
    [InlineData("sceKernelAtomicAddAndGet32", HleCost.UserInline)]
    [InlineData("sceKernelLockLwMutex", HleCost.UserCall)]
    [InlineData("sceKernelUnlockLwMutex", HleCost.UserCall)]
    [InlineData("sceClibMemcpy", HleCost.UserCall)]
    [InlineData("sceGxmSetFragmentTexture", HleCost.UserCall)]
    [InlineData("sceGxmTextureGetType", HleCost.UserCall)]
    [InlineData("sceGxmDraw", HleCost.UserLibrary)]
    [InlineData("sceNgsSystemUpdate", HleCost.UserLibrary)]
    [InlineData("sceRtcGetCurrentTick", HleCost.UserLibrary)]
    [InlineData("sceFiberSwitch", HleCost.UserLibrary)]
    // syscalls that do not go through the scheduler
    [InlineData("_sceRtcGetCurrentTick", HleCost.KernelEntry)]
    [InlineData("sceKernelLockMutex", HleCost.KernelEntry)]
    [InlineData("sceKernelUnlockMutex", HleCost.KernelEntry)]
    [InlineData("sceKernelCreateSema", HleCost.KernelEntry)]
    [InlineData("_sceIoOpen", HleCost.KernelEntry)]
    // the display's getters and setters are a kernel entry; a vcount polling loop (Wipeout 2048's flip callback)
    // paid a wait's 12,000 cycles for every poll when they were charged like the waits
    [InlineData("sceDisplayGetVcount", HleCost.KernelEntry)]
    [InlineData("sceDisplayGetFrameBuf", HleCost.KernelEntry)]
    [InlineData("sceDisplaySetFrameBuf", HleCost.KernelEntry)]
    [InlineData("sceDisplayGetRefreshRate", HleCost.KernelEntry)]
    // waits in the scheduler
    [InlineData("sceDisplayWaitVblankStart", HleCost.SchedulerWait)]
    [InlineData("sceDisplayWaitVblankStartMultiCB", HleCost.SchedulerWait)]
    [InlineData("sceDisplayWaitSetFrameBuf", HleCost.SchedulerWait)]
    [InlineData("sceKernelWaitSema", HleCost.ObjectWait)]
    [InlineData("sceKernelWaitSemaCB", HleCost.ObjectWait)]
    [InlineData("sceKernelSignalSema", HleCost.ObjectWait)]
    [InlineData("sceKernelWaitEventFlag", HleCost.ObjectWait)]
    [InlineData("sceKernelSetEventFlag", HleCost.ObjectWait)]
    [InlineData("sceKernelPollSema", HleCost.ObjectWait)]
    [InlineData("sceKernelWaitCond", HleCost.SchedulerWait)]
    [InlineData("sceKernelSignalCond", HleCost.SchedulerWait)]
    [InlineData("sceKernelWaitLwCond", HleCost.SchedulerWait)]
    [InlineData("sceKernelSignalLwCond", HleCost.SchedulerWait)]
    [InlineData("sceKernelSendMsgPipe", HleCost.SchedulerWait)]
    [InlineData("sceKernelReceiveMsgPipe", HleCost.SchedulerWait)]
    [InlineData("sceKernelTrySendMsgPipe", HleCost.KernelEntry)]
    [InlineData("sceKernelWaitThreadEnd", HleCost.SchedulerWait)]
    // IPC requests to a system service (the firmware library is a SceIpmi client): the caller waits for the reply
    [InlineData("sceNpTrophyGetTrophyInfo", HleCost.ServiceCall)]
    [InlineData("sceNpTrophyCreateContext", HleCost.ServiceCall)]
    [InlineData("sceNpTrophyUnlockTrophy", HleCost.ServiceCall)]
    [InlineData("sceIoRead", HleCost.SchedulerWait)]
    [InlineData("sceCtrlReadBufferPositive", HleCost.SchedulerWait)]
    [InlineData("sceCtrlReadBufferNegative2", HleCost.SchedulerWait)]
    [InlineData("sceTouchRead", HleCost.SchedulerWait)]
    [InlineData("sceTouchReadRegion", HleCost.SchedulerWait)]
    // SceCtrl/SceTouch (FW 3.74): only the reads wait on the driver's sampling event flag; Peek, the modes, the light
    // bar and the regions take the driver mutex and copy or store
    [InlineData("sceCtrlPeekBufferPositive", HleCost.KernelEntry)]
    [InlineData("sceCtrlPeekBufferPositiveExt2", HleCost.KernelEntry)]
    [InlineData("sceCtrlSetSamplingMode", HleCost.KernelEntry)]
    [InlineData("sceCtrlGetSamplingModeExt", HleCost.KernelEntry)]
    [InlineData("sceCtrlSetLightBar", HleCost.KernelEntry)]
    [InlineData("sceCtrlGetProcessStatus", HleCost.KernelEntry)]
    [InlineData("sceTouchPeek", HleCost.KernelEntry)]
    [InlineData("sceTouchPeekRegion", HleCost.KernelEntry)]
    [InlineData("sceTouchSetSamplingState", HleCost.KernelEntry)]
    [InlineData("sceTouchGetSamplingState", HleCost.KernelEntry)]
    // the I/O priority getters and setters store a value, no blocking I/O
    [InlineData("sceIoGetPriority", HleCost.KernelEntry)]
    [InlineData("sceIoSetThreadDefaultPriority", HleCost.KernelEntry)]
    [InlineData("sceIoGetProcessDefaultPriority", HleCost.KernelEntry)]
    // SceRtabi: user-mode code in libkernel (the exports branch straight into the routine, no syscall)
    [InlineData("__rtabi_uidiv", HleCost.UserCall)]
    [InlineData("__rtabi_ldivmod", HleCost.UserCall)]
    [InlineData("__rtabi_lmul", HleCost.UserCall)]
    public void DeclaredClass(string name, HleCost expected)
    {
        HleFunction function = Function(name);
        Assert.Equal(expected, function.CostClass);
        Assert.Equal(HleCosts.Cycles(expected), function.Cost);
    }

    /// <summary>The other firmware libraries that are SceIpmi clients of a system service (FW 3.74, studied decompiled):
    /// an export whose code reaches the SceIpmi client (connect, request) blocks the caller until the server replies,
    /// one that answers from the library's own state (a getter, a stored flag) stays a kernel entry. One export of each
    /// kind per library; np_message's exports all answer locally (its IPC runs on the library's own thread).</summary>
    [Theory]
    [InlineData("sceNpBasicCheckIfPlayerIsBlocked", HleCost.ServiceCall)]
    [InlineData("sceNpAuthCreateOAuthRequest", HleCost.ServiceCall)]
    [InlineData("sceNpGetServiceState", HleCost.ServiceCall)]
    [InlineData("sceNpCheckCallback", HleCost.KernelEntry)]
    [InlineData("sceNpMessageAbort", HleCost.KernelEntry)]
    [InlineData("sceNpPartyGetGameSessionReadyState", HleCost.ServiceCall)]
    [InlineData("sceNpScoreCensorComment", HleCost.ServiceCall)]
    [InlineData("sceNpSignalingGetPeerNetInfo", HleCost.ServiceCall)]
    [InlineData("sceNpSignalingActivateConnection", HleCost.KernelEntry)]
    [InlineData("sceNpTssGetData", HleCost.ServiceCall)]
    [InlineData("sceNpSnsFacebookCreateRequest", HleCost.ServiceCall)]
    [InlineData("sceLocationClose", HleCost.ServiceCall)]
    [InlineData("sceLocationConfirmGetStatus", HleCost.KernelEntry)]
    [InlineData("sceScreenShotCapture", HleCost.ServiceCall)]
    [InlineData("sceScreenShotGetParam", HleCost.KernelEntry)]
    [InlineData("scePhotoExportFromFile", HleCost.ServiceCall)]
    [InlineData("scePhotoExportIsAvailableFromFile", HleCost.KernelEntry)]
    [InlineData("sceMusicExportFromFile", HleCost.ServiceCall)]
    [InlineData("sceShellSvcGetSvcObj", HleCost.KernelEntry)]
    [InlineData("sceShellUtilLock", HleCost.KernelEntry)]
    [InlineData("NID_8F2F143D", HleCost.ServiceCall)]
    public void ServiceClientLibraries(string name, HleCost expected)
    {
        Assert.Equal(expected, Function(name).CostClass);
    }

    /// <summary>A delay is a scheduler wait like the others: threadmgr (FW 3.74) computes the deadline, queues the
    /// thread on its timer list and switches it out, the same path as a wait with a timeout. Charging it a kernel entry
    /// alone (perf/desktop-24) would make it the only blocking syscall below the class, without a hardware
    /// reference.</summary>
    [Theory]
    [InlineData("sceKernelDelayThread")]
    [InlineData("sceKernelDelayThreadCB")]
    [InlineData("sceKernelDelayThread200")]
    [InlineData("sceKernelDelayThreadCB200")]
    public void DelaysAreSchedulerWaits(string name)
    {
        Assert.Equal(HleCost.SchedulerWait, Function(name).CostClass);
    }

    /// <summary>The callback-processing waits are declared (<see cref="HleAttribute.CallbackWait"/>), including the
    /// firmware 0.89x and 200 us minimum variants whose names do not end in "CB"; an export whose NID only ends in the hex
    /// digits C, B is no wait (the name rule made SceWebKit's NID_9967EBCB and sceNpCommerce2_984036CB callback
    /// waits).</summary>
    [Theory]
    [InlineData("sceKernelWaitSemaCB", true)]
    [InlineData("sceKernelDelayThreadCB", true)]
    [InlineData("sceDisplayWaitVblankStartCB", true)]
    [InlineData("sceKernelDelayThreadCB200", true)]
    [InlineData("sceKernelWaitThreadEndCB_089", true)]
    [InlineData("sceKernelWaitSema", false)]
    [InlineData("sceKernelDelayThread", false)]
    [InlineData("sceKernelDelayThread200", false)]
    [InlineData("sceDisplayWaitVblankStart", false)]
    [InlineData("NID_9967EBCB", false)]
    [InlineData("sceNpCommerce2_984036CB", false)]
    public void CallbackWaitsAreDeclared(string name, bool callbackWait)
    {
        Assert.Equal(callbackWait, Function(name).IsCallbackWait);
    }

    /// <summary>Every callback variant of a wait is declared one: in the firmware's NID database a "CB" export is the
    /// callback-processing twin of the wait without the suffix (sceKernelWaitSema / sceKernelWaitSemaCB), so the twin
    /// is the reference here; a wait that forgot the declaration would never run its callbacks. Exports whose NID merely
    /// ends in the hex digits C, B (NID_9967EBCB, sceNpCommerce2_984036CB) have no twin and are no wait. An unnamed
    /// export (NID_xxxxxxxx) declares its twin (<see cref="HleAttribute.CallbackTwinOf"/>): an implemented wait that is
    /// not itself a callback wait.</summary>
    [Fact]
    public void EveryCallbackTwinOfAWaitIsDeclared()
    {
        HleRegistry hle = _harness.Emu.Hle;
        var missing = new List<string>();
        var stray = new List<string>();
        var badTwins = new List<string>();
        int twins = 0;
        Dictionary<uint, uint> declaredTwins = DeclaredCallbackTwins();
        foreach (NidInfo info in NidDatabase.All)
        {
            if (!hle.Implements(info.Nid))
            {
                continue;
            }

            HleFunction function = hle.GetFunction(hle.GetHleFunctionIndex(info.Nid, 0, info.Library));
            bool hasWaitTwin = function.Name.EndsWith("CB", StringComparison.Ordinal)
                && NidDatabase.LookupName(function.Name[..^2]).Any(n => hle.Implements(n.Nid));
            if (declaredTwins.TryGetValue(info.Nid, out uint twin))
            {
                bool twinIsAWait = twin != info.Nid && hle.Implements(twin)
                    && !hle.GetFunction(hle.GetHleFunctionIndex(twin, 0, NidDatabase.Lookup(twin)?.Library ?? "")).IsCallbackWait;
                if (!twinIsAWait || !function.IsCallbackWait)
                {
                    badTwins.Add(function.Name);
                }

                hasWaitTwin |= twinIsAWait;
            }
            if (hasWaitTwin)
            {
                twins++;
            }

            if (hasWaitTwin && !function.IsCallbackWait)
            {
                missing.Add(function.Name);
            }
            else if (function.IsCallbackWait && !hasWaitTwin && !function.Name.Contains("CB", StringComparison.Ordinal))
            {
                stray.Add(function.Name);
            }
        }
        Assert.Empty(missing);
        Assert.Empty(stray);
        Assert.Empty(badTwins);
        Assert.True(twins > 30, $"only {twins} callback twins");
    }

    /// <summary>The <see cref="HleAttribute.CallbackTwinOf"/> declarations of every HLE module, by NID.</summary>
    private static Dictionary<uint, uint> DeclaredCallbackTwins()
    {
        var twins = new Dictionary<uint, uint>();
        foreach (HleModuleEntry entry in HleBindings.Modules)
        {
            foreach (System.Reflection.MethodInfo method in entry.Type.GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
            {
                foreach (HleAttribute attribute in method.GetCustomAttributes<HleAttribute>())
                {
                    if (attribute.CallbackTwinOf != 0 && attribute.Nid != 0)
                    {
                        twins[attribute.Nid] = attribute.CallbackTwinOf;
                    }
                }
            }
        }

        return twins;
    }

    /// <summary>The name decides nothing: a function registered without a declaration is a kernel entry and no
    /// callback wait, whatever it is called.</summary>
    [Fact]
    public void UndeclaredFunctionsAreAKernelEntryWhateverTheirName()
    {
        HleRegistry hle = _harness.Emu.Hle;
        HleFunction host = hle.GetFunction(hle.RegisterHostFunction("sceKernelWaitSemaCB", _ => { }));
        Assert.Equal(HleCost.KernelEntry, host.CostClass);
        Assert.Equal(2_000, host.Cost);
        Assert.False(host.IsCallbackWait);

        // a NID of a kernel service library the HLE does not implement: a syscall
        NidInfo unimplemented = NidDatabase.All.First(n => !hle.Implements(n.Nid) && n.Library == "SceLibKernel");
        HleFunction function = hle.GetFunction(hle.GetHleFunctionIndex(unimplemented.Nid, 0, unimplemented.Library));
        Assert.Equal(HleCost.KernelEntry, function.CostClass);
    }

    /// <summary>A save state's function table, loaded into a session that never indexed those NIDs: the records the
    /// load makes have the same declarations as the ones the import resolution makes (they were all kernel entries,
    /// a wait in the scheduler included).</summary>
    [Fact]
    public void FunctionsALoadAddKeepTheirDeclaration()
    {
        HleRegistry saved = _harness.Emu.Hle;
        NidInfo wait = NidDatabase.LookupName("sceDisplayWaitVblankStart").First(n => saved.Implements(n.Nid));
        NidInfo gxm = NidDatabase.All.First(n => n.Library == "SceGxm" && !saved.Implements(n.Nid));
        saved.GetHleFunctionIndex(wait.Nid, 0, wait.Library);
        saved.GetHleFunctionIndex(gxm.Nid, 0, gxm.Library);
        var writer = new VitaSharp.Core.SaveState.SnapshotWriter();
        saved.SaveState(writer);

        using var other = new HleHarness(_fixture, "hlecost-load");
        HleRegistry loaded = other.Emu.Hle;
        Assert.DoesNotContain(loaded.Functions, f => f.Nid == wait.Nid || f.Nid == gxm.Nid);
        loaded.LoadState(new VitaSharp.Core.SaveState.SnapshotReader(writer.Data.ToArray()));
        Assert.Equal(HleCost.SchedulerWait, loaded.Functions.Single(f => f.Nid == wait.Nid).CostClass);
        Assert.Equal(HleCost.UserLibrary, loaded.Functions.Single(f => f.Nid == gxm.Nid).CostClass);
    }

    /// <summary>A NID the HLE does not implement is what its library is on the Vita: a function of a user-mode library
    /// (libgxm, librtc, libngs, libfiber; the library's module declares a user-mode class) is user code, not a kernel
    /// entry; one of a service library (the thread manager, I/O, display) keeps the syscall's kernel entry, without
    /// being assumed to wait.</summary>
    [Theory]
    [InlineData("SceGxm", HleCost.UserLibrary)]
    [InlineData("SceRtc", HleCost.UserLibrary)]
    [InlineData("SceNgs", HleCost.UserLibrary)]
    [InlineData("SceLibKernel", HleCost.KernelEntry)]
    [InlineData("SceIofilemgr", HleCost.KernelEntry)]
    [InlineData("SceDisplay", HleCost.KernelEntry)]
    public void UnimplementedFunctionsTakeTheirLibrarysClass(string library, HleCost expected)
    {
        HleRegistry hle = _harness.Emu.Hle;
        // a NID the database does not know (every NID of some of these libraries is implemented): the importing
        // stub's library decides
        Assert.Equal(expected, hle.UnimplementedCost(0xFFFFFFF0, library));
        HleFunction unknown = hle.GetFunction(hle.GetHleFunctionIndex(0xFFFFFFF0 - (uint)library.Length, 0, library));
        Assert.Equal(expected, unknown.CostClass);
        Assert.Equal(HleCosts.Cycles(expected), unknown.Cost);
        Assert.False(unknown.IsCallbackWait);
        // a NID the database has and the HLE does not implement, where the library has one
        if (NidDatabase.All.FirstOrDefault(n => n.Library == library && !hle.Implements(n.Nid)) is { } unimplemented)
        {
            HleFunction function = hle.GetFunction(hle.GetHleFunctionIndex(unimplemented.Nid, 0, unimplemented.Library));
            Assert.Equal(expected, function.CostClass);
            Assert.Equal(expected, hle.UnimplementedCost(unimplemented.Nid, ""));
        }
        else
        {
            Assert.NotEqual("SceGxm", library); // libgxm still has NIDs the HLE does not implement
        }
    }

    [Fact]
    public void ClassesChargeInOrder()
    {
        Assert.Equal(20, HleCosts.Cycles(HleCost.UserInline));
        Assert.Equal(50, HleCosts.Cycles(HleCost.UserCall));
        Assert.Equal(200, HleCosts.Cycles(HleCost.UserLibrary));
        Assert.Equal(2_000, HleCosts.Cycles(HleCost.KernelEntry));
        Assert.Equal(12_000, HleCosts.Cycles(HleCost.SchedulerWait));
        Assert.Equal(HleCosts.Cycles(HleCost.KernelEntry), HleCosts.Cycles(HleCost.Module));
    }

    /// <summary>Guest time: a call through its import stub charges the calling thread exactly its class's cycles
    /// (nothing else is charged for these, so a change of class or of the dispatcher's charge shows here).</summary>
    [Theory]
    [InlineData("sceKernelGetThreadId", 20)]
    [InlineData("sceKernelGetProcessTimeWide", 200)]
    [InlineData("sceKernelGetSystemTimeWide", 200)]
    [InlineData("sceDisplayGetVcount", 2_000)]
    [InlineData("sceKernelDelayThread", 12_000)]
    [InlineData("sceCtrlPeekBufferPositive", 2_000)]
    [InlineData("sceTouchPeek", 2_000)]
    [InlineData("__rtabi_lmul", 50)]
    public void ACallChargesItsClassToTheCallingThread(string name, long cycles)
    {
        HleRegistry hle = _harness.Emu.Hle;
        NidInfo info = NidDatabase.LookupName(name).First(n => hle.Implements(n.Nid));
        uint stub = _harness.Alloc(16);
        Linker.WriteHleStub(stub, hle.GetHleFunctionIndex(info.Nid, 0, info.Library), info.Nid);
        long charged = -1;
        _harness.OnGuest(t =>
        {
            long before = t.Core.ChargedCycles;
            t.CallGuest(stub, 0);
            t.CallGuest(stub, 0);
            charged = t.Core.ChargedCycles - before;
        });
        Assert.Equal(2 * cycles, charged);
    }

    /// <summary>A callback wait runs the thread's notified callbacks; any other call leaves them pending (the firmware
    /// runs callbacks only in the CB waits and sceKernelCheckCallback). The name rule ran them in five exports whose NID
    /// only ends in the hex digits C, B (SceWebKit, ScePaf and SceNpCommerce2 functions that wait for nothing).</summary>
    [Theory]
    [InlineData("sceKernelDelayThreadCB200", true)]
    [InlineData("sceKernelDelayThread200", false)]
    [InlineData("NID_9967EBCB", false)]
    [InlineData("NID_EFFCB2CB", false)]
    [InlineData("NID_BE315CCB", false)]
    [InlineData("NID_00714ACB", false)]
    [InlineData("sceNpCommerce2_984036CB", false)]
    public void OnlyCallbackWaitsRunNotifiedCallbacks(string name, bool runs)
    {
        HleRegistry hle = _harness.Emu.Hle;
        HleFunction function = Function(name);
        uint stub = _harness.Alloc(16);
        Linker.WriteHleStub(stub, hle.GetHleFunctionIndex(function.Nid, 0, NidDatabase.Lookup(function.Nid)?.Library ?? ""), function.Nid);
        int callbackRuns = 0;
        uint callback = _harness.Alloc(16);
        Linker.WriteHleStub(callback, hle.RegisterHostFunction("test callback", c =>
        {
            callbackRuns++;
            c.Return(0);
        }), 0);
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        _harness.OnGuest(t =>
        {
            int uid = HleHarness.Call(threadMgr, "sceKernelCreateCallback", "cb", 0u, callback, 0u);
            Assert.True(uid > 0);
            Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelNotifyCallback", uid, 1));
            Assert.Equal(1, t.PendingCallbacks);
            t.CallGuest(stub, 0, 0, 0, 0);
        });
        Assert.Equal(runs ? 1 : 0, callbackRuns);
    }

    /// <summary>An import stub for <paramref name="name"/> (the call goes through the dispatcher, which charges it).</summary>
    private uint Stub(string name)
    {
        HleRegistry hle = _harness.Emu.Hle;
        NidInfo info = NidDatabase.LookupName(name).First(n => hle.Implements(n.Nid));
        uint stub = _harness.Alloc(16);
        Linker.WriteHleStub(stub, hle.GetHleFunctionIndex(info.Nid, 0, info.Library), info.Nid);
        return stub;
    }

    /// <summary>
    /// A wait whose condition already holds and a signal nobody waits for are a kernel entry, not a pass through the
    /// scheduler (threadmgr 3.74: the object's lock, the count or pattern, return). The PSM runtime's Mono takes and gives
    /// a semaphore around its runtime calls: ~210,000 uncontended pairs to its first frame, each charged a whole
    /// scheduler pass (12,000 cycles) before, paced 15 s of the 22 s boot of a PSM title at 333 MHz.
    /// </summary>
    [Fact]
    public void AnUncontendedSemaphoreWaitAndSignalChargeAKernelEntryEach()
    {
        uint wait = Stub("sceKernelWaitSema");
        uint signal = Stub("sceKernelSignalSema");
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        long charged = -1;
        _harness.OnGuest(t =>
        {
            int uid = HleHarness.Call(threadMgr, "sceKernelCreateSema", "lock", 0u, 1, 1, 0u);
            Assert.True(uid > 0);
            long before = t.Core.ChargedCycles;
            Assert.Equal(0u, t.CallGuest(wait, (uint)uid, 1, 0));
            Assert.Equal(0u, t.CallGuest(signal, (uint)uid, 1));
            charged = t.Core.ChargedCycles - before;
        });
        Assert.Equal(2 * HleCosts.Cycles(HleCost.KernelEntry), charged);
    }

    /// <summary>The same for an event flag: setting bits nobody waits for, and a wait whose bits are already set.</summary>
    [Fact]
    public void AnEventFlagSetWithNoWaiterAndASatisfiedWaitChargeAKernelEntryEach()
    {
        uint set = Stub("sceKernelSetEventFlag");
        uint wait = Stub("sceKernelWaitEventFlag");
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        long charged = -1;
        _harness.OnGuest(t =>
        {
            int uid = HleHarness.Call(threadMgr, "sceKernelCreateEventFlag", "flag", 0u, 0u, 0u);
            Assert.True(uid > 0);
            long before = t.Core.ChargedCycles;
            Assert.Equal(0u, t.CallGuest(set, (uint)uid, 1));
            Assert.Equal(0u, t.CallGuest(wait, (uint)uid, 1, 1, 0, 0)); // OR wait on a bit already set
            charged = t.Core.ChargedCycles - before;
        });
        Assert.Equal(2 * HleCosts.Cycles(HleCost.KernelEntry), charged);
    }

    /// <summary>
    /// The neighbouring contract: a wait that blocks and the signal that wakes it do go through the scheduler and pay
    /// the whole class, charged before the waiter's emulated position is settled for the block (the order is forced:
    /// the signal is sent once the waiter is queued on the semaphore). A callback the wait runs first (the CB variant)
    /// makes its own calls and does not change what the wait owes.
    /// </summary>
    [Theory]
    [InlineData("sceKernelWaitSema", false)]
    [InlineData("sceKernelWaitSemaCB", true)]
    public void ABlockingWaitAndTheSignalThatWakesItPayTheWholeClass(string waitName, bool callbackFirst)
    {
        uint wait = Stub(waitName);
        HleRegistry hle = _harness.Emu.Hle;
        int callbackRuns = 0;
        uint callbackIndex = hle.RegisterHostFunction("test callback", c =>
        {
            callbackRuns++;
            c.Return(0);
        });
        uint callback = _harness.Alloc(16);
        Linker.WriteHleStub(callback, callbackIndex, 0);
        uint signal = Stub("sceKernelSignalSema");
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        int uid = 0;
        _harness.OnGuest(_ =>
        {
            uid = HleHarness.Call(threadMgr, "sceKernelCreateSema", "event", 0u, 0, 1, 0u);
        });
        Assert.True(uid > 0);
        long waiterCharged = -1;
        HleHarness.GuestRun waiter = _harness.Start(t =>
        {
            if (callbackFirst)
            {
                int callbackUid = HleHarness.Call(threadMgr, "sceKernelCreateCallback", "cb", 0u, callback, 0u);
                Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelNotifyCallback", callbackUid, 1));
            }

            long before = t.Core.ChargedCycles;
            Assert.Equal(0u, t.CallGuest(wait, (uint)uid, 1, 0));
            waiterCharged = t.Core.ChargedCycles - before;
        }, "waiter");
        long signallerCharged = -1;
        _harness.OnGuest(t =>
        {
            uint info = _harness.Alloc(0x3C);
            HleHarness.Until(() =>
            {
                Core.Memory.GuestMemory.W32(info, 0x3C);
                Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelGetSemaInfo", uid, info));
                return Core.Memory.GuestMemory.R32(info + 0x38) == 1; // numWaitThreads
            }, "the waiter queued on the semaphore");
            long before = t.Core.ChargedCycles;
            Assert.Equal(0u, t.CallGuest(signal, (uint)uid, 1));
            signallerCharged = t.Core.ChargedCycles - before;
        }, "signaller");
        _harness.Join(waiter);
        Assert.Equal(HleCosts.Cycles(HleCost.SchedulerWait), signallerCharged);
        Assert.Equal(callbackFirst ? 1 : 0, callbackRuns);
        long callbackCharged = callbackRuns * hle.GetFunction(callbackIndex).Cost;
        Assert.Equal(HleCosts.Cycles(HleCost.SchedulerWait) + callbackCharged, waiterCharged);
    }

    /// <summary>Creates the objects of the waits below, all of them unavailable to a caller that is not the holder: the
    /// semaphore and the flag empty, the mutexes held by the calling thread, the pipe with nothing in it.</summary>
    private (int Sema, int Flag, int Mutex, uint LwMutex, int Pipe) CreateUnavailableObjects(Core.Hle.Modules.ThreadMgr threadMgr)
    {
        uint lwMutex = _harness.Alloc(32);
        int sema = HleHarness.Call(threadMgr, "sceKernelCreateSema", "sema", 0u, 0, 1, 0u);
        int flag = HleHarness.Call(threadMgr, "sceKernelCreateEventFlag", "flag", 0u, 0u, 0u);
        int mutex = HleHarness.Call(threadMgr, "sceKernelCreateMutex", "mutex", 0u, 1, 0u);
        Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelCreateLwMutex", lwMutex, "lwmutex", 0u, 1, 0u));
        int pipe = HleHarness.Call(threadMgr, "sceKernelCreateMsgPipe", "pipe", 0x40u, 0u, 0x1000u, 0u);
        Assert.True(sema > 0 && flag > 0 && mutex > 0 && pipe > 0);
        return (sema, flag, mutex, lwMutex, pipe);
    }

    /// <summary>More than the guest time a wait may start ahead of the clock by (the call's own charge, and the pacing lead
    /// a delay adds, up to 5 ms): the clock moved by the wait's length and this is past its deadline.</summary>
    private const long LeadUs = 20_000;

    /// <summary>
    /// A wait that runs out of time, for each kind of object: its deadline is the timeout it was given, on guest time,
    /// the time left is 0, and the thread is charged its class (a wait on a mutex the kernel entry, on a lightweight one
    /// the user call, the others the whole scheduler pass). The guest clock only moves when the test moves it.
    /// </summary>
    [Theory]
    [InlineData("sceKernelWaitSema", 12_000)]
    [InlineData("sceKernelWaitEventFlag", 12_000)]
    [InlineData("sceKernelLockMutex", 2_000)]
    [InlineData("sceKernelLockLwMutex", 50)]
    [InlineData("sceKernelWaitCond", 12_000)]
    [InlineData("sceKernelWaitLwCond", 12_000)]
    [InlineData("sceKernelReceiveMsgPipe", 12_000)]
    public void AWaitThatTimesOutTakesItsTimeoutAndChargesItsClass(string name, long cycles)
    {
        const uint TimeoutUs = 5_000;
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        uint wait = Stub(name);
        uint timeout = _harness.Word(TimeoutUs);
        uint buffer = _harness.Alloc(16);
        uint lwCond = _harness.Alloc(32);
        using var release = new ManualResetEventSlim();
        using var created = new ManualResetEventSlim();
        (int Sema, int Flag, int Mutex, uint LwMutex, int Pipe) objects = default;
        HleHarness.GuestRun holder = _harness.Start(_ =>
        {
            objects = CreateUnavailableObjects(threadMgr);
            created.Set();
            release.Wait();
        }, "holder");
        HleHarness.Until(() => created.IsSet || holder.Failure != null, "the objects");
        Assert.Null(holder.Failure);
        using var clock = ControlledGuestClock.Stop();
        uint result = 0;
        long charged = -1;
        // the host holds the waiter where its wait is armed and it has not blocked yet (a thread preempted on a loaded
        // machine): the clock moves only once it has blocked, or the wait ends without the scheduler and charges less
        GuestThread? waiting = null;
        using var armed = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        Wait.ArmedForTest = thread =>
        {
            if (thread == Volatile.Read(ref waiting))
            {
                armed.Set();
                go.Wait();
            }
        };
        HleHarness.GuestRun waiter;
        try
        {
            waiter = _harness.Start(t =>
            {
                Volatile.Write(ref waiting, t);
                uint[] arguments = [];
                switch (name)
                {
                    case "sceKernelWaitSema":
                        arguments = [(uint)objects.Sema, 1, timeout];
                        break;
                    case "sceKernelWaitEventFlag":
                        arguments = [(uint)objects.Flag, 1, 1, 0, timeout];
                        break;
                    case "sceKernelLockMutex":
                        arguments = [(uint)objects.Mutex, 1, timeout];
                        break;
                    case "sceKernelLockLwMutex":
                        arguments = [objects.LwMutex, 1, timeout];
                        break;
                    case "sceKernelWaitCond":
                        int own = HleHarness.Call(threadMgr, "sceKernelCreateMutex", "own", 0u, 1, 0u);
                        arguments = [(uint)HleHarness.Call(threadMgr, "sceKernelCreateCond", "cond", 0u, own, 0u), timeout];
                        break;
                    case "sceKernelWaitLwCond":
                        uint ownLight = _harness.Alloc(32);
                        Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelCreateLwMutex", ownLight, "own", 0u, 1, 0u));
                        Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelCreateLwCond", lwCond, "cond", 0u, ownLight, 0u));
                        arguments = [lwCond, timeout];
                        break;
                    case "sceKernelReceiveMsgPipe":
                        arguments = [(uint)objects.Pipe, buffer, 4, 0, 0, timeout];
                        break;
                }

                long before = t.Core.ChargedCycles;
                result = t.CallGuest(wait, arguments);
                charged = t.Core.ChargedCycles - before;
            }, "waiter");
            HleHarness.Until(() => armed.IsSet || waiter.Failure != null, "the wait to be armed");
            Assert.Null(waiter.Failure);
            Assert.Equal(TimeoutUs, waiter.Thread.WaitLimitUs);
            Assert.False(HleHarness.Blocked(waiter.Thread)); // armed, not blocked: moving the clock here was the race
            go.Set();
            HleHarness.UntilBlocked(waiter, "the wait to block");
            Assert.Null(waiter.Failure);
            clock.Advance(TimeoutUs + LeadUs);
        }
        finally
        {
            Wait.ArmedForTest = null;
            go.Set();
        }

        _harness.Join(waiter);
        release.Set();
        _harness.Join(holder);
        Assert.Equal(unchecked((uint)SceError.WAIT_TIMEOUT), result);
        Assert.Equal(0u, Core.Memory.GuestMemory.R32(timeout));
        Assert.Equal(cycles, charged);
    }

    /// <summary>
    /// Calls that find the object free, or signal nobody: a mutex pays a kernel entry per call, a lightweight one a user
    /// call; a cond signal and a message pipe transfer the whole scheduler pass, their Try variants a kernel entry.
    /// </summary>
    [Fact]
    public void CallsWithoutContentionChargeTheirClass()
    {
        Core.Hle.Modules.ThreadMgr threadMgr = _harness.Module<Core.Hle.Modules.ThreadMgr>();
        string[] names =
        [
            "sceKernelLockMutex", "sceKernelUnlockMutex", "sceKernelLockLwMutex", "sceKernelUnlockLwMutex",
            "sceKernelSignalCond", "sceKernelSignalLwCond", "sceKernelSendMsgPipe", "sceKernelReceiveMsgPipe",
            "sceKernelTrySendMsgPipe", "sceKernelTryReceiveMsgPipe",
        ];
        uint[] stubs = [.. names.Select(Stub)];
        var charged = new Dictionary<string, long>();
        _harness.OnGuest(t =>
        {
            uint lwMutex = _harness.Alloc(32);
            uint lwCond = _harness.Alloc(32);
            uint buffer = _harness.Alloc(16);
            uint mutex = (uint)HleHarness.Call(threadMgr, "sceKernelCreateMutex", "mutex", 0u, 0, 0u);
            uint cond = (uint)HleHarness.Call(threadMgr, "sceKernelCreateCond", "cond", 0u, (int)mutex, 0u);
            uint pipe = (uint)HleHarness.Call(threadMgr, "sceKernelCreateMsgPipe", "pipe", 0x40u, 0u, 0x1000u, 0u);
            Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelCreateLwMutex", lwMutex, "lwmutex", 0u, 0, 0u));
            Assert.Equal(0, HleHarness.Call(threadMgr, "sceKernelCreateLwCond", lwCond, "lwcond", 0u, lwMutex, 0u));
            uint[][] arguments =
            [
                [mutex, 1, 0], [mutex, 1], [lwMutex, 1, 0], [lwMutex, 1],
                [cond], [lwCond], [pipe, buffer, 4, 0, 0, 0], [pipe, buffer, 4, 0, 0, 0],
                [pipe, buffer, 4, 0, 0], [pipe, buffer, 4, 0, 0],
            ];
            for (int i = 0; i < names.Length; i++)
            {
                long before = t.Core.ChargedCycles;
                Assert.Equal(0u, t.CallGuest(stubs[i], arguments[i]));
                charged[names[i]] = t.Core.ChargedCycles - before;
            }
        });
        Assert.Equal([2_000, 2_000, 50, 50, 12_000, 12_000, 12_000, 12_000, 2_000, 2_000], names.Select(n => charged[n]));
    }

    /// <summary>A delay charges one scheduler pass whatever its length: the time asleep is not CPU time.</summary>
    [Theory]
    [InlineData("sceKernelDelayThread", 200)]
    [InlineData("sceKernelDelayThread", 50_000)]
    [InlineData("sceKernelDelayThreadCB", 50_000)]
    public void ADelayChargesTheSameWhateverItsLength(string name, int delayUs)
    {
        uint delay = Stub(name);
        using var clock = ControlledGuestClock.Stop();
        long charged = -1;
        HleHarness.GuestRun sleeper = _harness.Start(t =>
        {
            long before = t.Core.ChargedCycles;
            Assert.Equal(0u, t.CallGuest(delay, (uint)delayUs));
            charged = t.Core.ChargedCycles - before;
        }, "sleeper");
        HleHarness.Until(() => sleeper.Thread.WaitLimitUs >= 0 || sleeper.Failure != null, "the delay to be armed");
        Assert.Null(sleeper.Failure);
        Assert.Equal(delayUs, sleeper.Thread.WaitLimitUs);
        clock.Advance(delayUs + LeadUs);
        _harness.Join(sleeper);
        Assert.Equal(12_000, charged);
    }
}
