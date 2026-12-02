using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Package;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// ScePsmDrmForDriver and the user library's way to it, as on the console: the scePsmDrm* syscalls call the kernel
/// exports kscePsmDrm*, so a kernel plugin that hooks an export sees the user's call (here a synthetic firmware
/// SceNpDrm exporting ScePsmDrmForDriver and a plugin whose code is written over the export entry); without a hook
/// the result is the firmware's. The kernel functions read the installed license as the PSM support does and refuse
/// what the secure processor decides (a signed license's key set, the activation data).
/// </summary>
[Collection("guest")]
public sealed class PsmDrmKernelTests : IDisposable
{
    private const uint PsmDrmForDriver = 0x9F4924F2, GetRifKey = 0x8C8CFD01, GetRifInfo = 0x984F9017,
        GetActInfo = 0xB09003A7;
    private const uint LdrPcMinus4 = 0xE51FF004;
    private const int Unsupported = unchecked((int)0x80020004), Invalid = unchecked((int)0x808F0101);
    private const int NotActivated = unchecked((int)0x808F0106), NotPsmRuntime = unchecked((int)0x80010058);
    private const uint LdrR0SpThenBxLr = 0xE59D0000, BxLr = 0xE12FFF1E;

    private readonly HleHarness _harness;

    public PsmDrmKernelTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "psmdrmk", kernelPlugins: true);
        SceModuleBuilder npdrm = new SceModuleBuilder("SceNpDrm").SegmentSizes(0x1000, 0x100);
        int body = npdrm.ReturnConstant(0);
        npdrm.Export("ScePsmDrmForDriver", PsmDrmForDriver, 0x0001, (GetRifKey, body), (GetRifInfo, body), (GetActInfo, body));
        string kd = Path.Combine(_harness.Root, "os0", "kd");
        Directory.CreateDirectory(kd);
        File.WriteAllBytes(Path.Combine(kd, "npdrm.skprx"), npdrm.Build());
        FirmwareKernelImage.Forget(_harness.Root);
    }

    public void Dispose()
    {
        FirmwareKernelImage.Forget(_harness.Root);
        _harness.Dispose();
    }

    private SystemServicesVsh Services => _harness.Module<SystemServicesVsh>();

    /// <summary>Loads a kernel plugin with one function answering <paramref name="answer"/>; returns its address.</summary>
    private uint LoadHookPlugin(byte answer) => LoadHookPlugin(b => b.ReturnConstant(answer));

    /// <summary>Loads a kernel plugin with the function <paramref name="function"/> adds; returns its address.</summary>
    private uint LoadHookPlugin(Func<SceModuleBuilder, int> function)
    {
        SceModuleBuilder hooker = new SceModuleBuilder("PsmHookPlugin").Start(0);
        int hook = function(hooker);
        string dir = Path.Combine(_harness.Root, "ur0", "tai");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "psmhook.skprx"), hooker.Build());
        File.WriteAllText(Path.Combine(dir, "config.txt"), "*KERNEL\nur0:tai/psmhook.skprx\n");
        List<string> results = _harness.Emu.LoadPlugins();
        Assert.Contains(": loaded and started (", Assert.Single(results));
        LoadedModule loaded = HleHarness.KernelModules(_harness.Emu).Values.Single(m => m.Path == "ur0:tai/psmhook.skprx");
        return hooker.AddressOf(loaded.Segments[0].Address, hook);
    }

    /// <summary>Writes a jump to <paramref name="hook"/> over an export entry, as kernel code does.</summary>
    private void WriteJump(uint at, uint hook)
    {
        SysmemKernel sysmem = _harness.Module<SysmemKernel>();
        uint patch = _harness.Alloc(8);
        GuestMemory.W32(patch, LdrPcMinus4);
        GuestMemory.W32(patch + 4, hook);
        Assert.Equal(0, Call(sysmem, "ksceKernelCpuUnrestrictedMemcpy", at, patch, 8u));
        Invoke(sysmem, "ksceKernelCpuDcacheWritebackInvalidateRange", at, 8u);
        Invoke(sysmem, "ksceKernelCpuIcacheAndL2WritebackInvalidateRange", at, 8u);
    }

    private (uint License, uint Keys, uint Times) SignedLicense()
    {
        uint license = _harness.Alloc(PsmLicense.Size);
        uint keys = _harness.Alloc(PsmLicense.KeySetSize);
        uint times = _harness.Alloc(0x10);
        GuestMemory.W32(times, _harness.Alloc(8));
        GuestMemory.W32(times + 4, _harness.Alloc(8));
        // a license whose signature area is not empty: the store's, its key set encrypted for the account
        GuestMemory.Fill(license + (uint)PsmLicense.Size - 0x100, 0x5A, 0x100);
        return (license, keys, times);
    }

    /// <summary>The caller is the PSM runtime (the only program scePsmDrmGetRifKey serves).</summary>
    private void AsPsmRuntime() =>
        _harness.Emu.Access = new ProgramAccess(ProgramAccess.PsmRuntimeAuthorityId, new byte[ProgramAccess.CapabilitySize], false);

    private int UserCallOnGuest(string name, params object[] args)
    {
        int result = 0;
        _harness.OnGuest(_ => result = Call(Services, name, args));
        return result;
    }

    [Fact]
    public void Without_a_hook_the_user_call_gets_the_firmware_answer()
    {
        LoadHookPlugin(0x55);
        (uint license, uint keys, uint times) = SignedLicense();
        Assert.False(_harness.Emu.FirmwareKernel.IsPatched(PsmDrmForDriver, GetRifKey));
        Assert.Equal(NotPsmRuntime, UserCallOnGuest("PsmDrmGetRifKey", license, keys, 0u, times, 0u));
        AsPsmRuntime();
        Assert.Equal(NotActivated, UserCallOnGuest("PsmDrmGetRifKey", license, keys, 0u, times, 0u));
    }

    [Fact]
    public void A_kernel_plugin_hook_on_the_export_sees_the_user_call()
    {
        uint hook = LoadHookPlugin(0x55);
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetRifKey), hook);
        Assert.True(_harness.Emu.FirmwareKernel.IsPatched(PsmDrmForDriver, GetRifKey));
        (uint license, uint keys, uint times) = SignedLicense();
        AsPsmRuntime();
        // the hook decides, before the firmware's activation check (none here)
        Assert.Equal(0x55, UserCallOnGuest("PsmDrmGetRifKey", license, keys, 0u, times, 0u));
        // the other export is not hooked: the firmware's answer (this synthetic module has no license key)
        uint content = _harness.Alloc(0x30);
        Assert.Equal(Unsupported, UserCallOnGuest("PsmDrmGetRifInfo", license, content, 0u, times));
    }

    [Fact]
    public void The_kernel_functions_follow_the_firmware()
    {
        (uint license, uint keys, uint times) = SignedLicense();
        Assert.Equal(Invalid, Call(Services, "kscePsmDrmGetRifKey", 0u, keys, 0u, times, 0u));
        Assert.Equal(Invalid, Call(Services, "kscePsmDrmGetRifKey", license, 0u, 0u, times, 0u));
        Assert.Equal(NotActivated, Call(Services, "kscePsmDrmGetRifKey", license, keys, 0u, times, 0u));
        Assert.Equal(new byte[PsmLicense.KeySetSize], GuestMemory.ReadSpan(keys, PsmLicense.KeySetSize).ToArray());
        Assert.Equal(Invalid, Call(Services, "kscePsmDrmGetRifInfo", 0u, 0u, 0u, 0u, 0u));
        Assert.Equal(NotActivated, Call(Services, "kscePsmDrmGetActInfo", _harness.Alloc(8), 0u, 0u, 0u, 0u));
        Assert.Equal(NotActivated, Call(Services, "kscePsmDrmReadActData"));
        Assert.Equal(Invalid, Call(Services, "kscePsmDrmWriteActData", 0u, 0u));
        Assert.Equal(Unsupported, Call(Services, "kscePsmDrmWriteActData", _harness.Alloc(0x400), 0u));
        uint account = _harness.Word(0xFFFF);
        Assert.Equal(0, Call(Services, "kscePsmDrmRemoveActData", account));
        Assert.Equal(0u, GuestMemory.R32(account));
        // the user call of the removal goes to the kernel export (no twin of it forwards back)
        Assert.Equal(0, UserCallOnGuest("PsmDrmRemoveActData", account));
    }

    /// <summary>The syscalls pass all five arguments to the export (the fifth on the stack): a hook that answers its
    /// fifth argument sees the expiration time pointer of both calls (scePsmDrmGetRifInfo's from its times block).</summary>
    [Fact]
    public void The_fifth_argument_reaches_the_hooked_export()
    {
        uint hook = LoadHookPlugin(b => b.Arm(LdrR0SpThenBxLr, BxLr));
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetRifKey), hook);
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetRifInfo), hook);
        AsPsmRuntime();
        (uint license, uint keys, uint times) = SignedLicense();
        uint expiration = _harness.Alloc(8);
        Assert.Equal((int)expiration, UserCallOnGuest("PsmDrmGetRifKey", license, keys, 0u, times, expiration));
        Assert.Equal((int)expiration, UserCallOnGuest("PsmDrmGetRifInfo", license, 0u, 0u, TimesBlock(0, expiration)));
    }

    /// <summary>The block a scePsmDrmGetActInfo/scePsmDrmGetRifInfo caller passes as its fourth argument: the start
    /// and expiration time pointers, then two unused words (0xCC, as a caller's stack leaves them).</summary>
    private uint TimesBlock(uint start, uint expiration)
    {
        uint block = _harness.Alloc(0x10);
        GuestMemory.Fill(block, 0xCC, 0x10);
        GuestMemory.W32(block, start);
        GuestMemory.W32(block + 4, expiration);
        return block;
    }

    /// <summary>scePsmDrmGetActInfo has four arguments (SceNpDrm 3.74's syscall): the fourth points to the start and
    /// expiration time pointers, which reach the export as its fourth and fifth (on the stack): a license plugin's
    /// hook that fills the fifth (the activation's expiration time) writes into the caller's expiration buffer, and
    /// the call answers what the hook answers.</summary>
    [Fact]
    public void GetActInfo_passes_the_fifth_output_to_the_hooked_export()
    {
        // ldr r0, [sp] (the fifth argument); mov r1, #0x77; str r1, [r0]; mov r0, #0; bx lr
        uint hook = LoadHookPlugin(b => b.Arm(LdrR0SpThenBxLr, 0xE3A01077, 0xE5801000, 0xE3A00000, BxLr));
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetActInfo), hook);
        uint expiration = _harness.Word(0xFFFFFFFF);
        Assert.Equal(0, UserCallOnGuest("PsmDrmGetActInfo", 0u, 0u, 0u, TimesBlock(0, expiration)));
        Assert.Equal(0x77u, GuestMemory.R32(expiration));
    }

    /// <summary>
    /// The PSM runtime's DRM module (psmkdc) asks the activation with its five outputs packed as the library does
    /// (start and expiration pointers in a block passed as the fourth argument) and refuses an expiration before the
    /// secure clock (0x808F0405). A license plugin's hook answers success with start 0 and expiration
    /// 0x7FFFFFFFFFFFFFFF: those must land in the caller's start and expiration buffers, and the block itself must
    /// stay as it was. Read as five plain arguments, the block was zeroed as a "start time" and the expiration
    /// buffer never written (garbage, so the runtime showed 0x808F0405).
    /// </summary>
    [Fact]
    public void GetActInfo_fills_the_callers_time_buffers_through_its_times_block()
    {
        // ldr r0, [sp] (the fifth argument: expiration); mvn r1, #0; str r1, [r0]; mvn r1, #0x80000000;
        // str r1, [r0, #4]; mov r0, #0; bx lr
        uint hook = LoadHookPlugin(b => b.Arm(LdrR0SpThenBxLr, 0xE3E01000, 0xE5801000, 0xE3E01102, 0xE5801004,
            0xE3A00000, BxLr));
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetActInfo), hook);
        uint words = _harness.Alloc(8);
        uint account = _harness.Alloc(8);
        uint start = _harness.Alloc(8);
        uint expiration = _harness.Alloc(8);
        GuestMemory.Fill(words, 0xEE, 8);
        GuestMemory.Fill(account, 0xEE, 8);
        GuestMemory.Fill(start, 0xEE, 8);
        GuestMemory.Fill(expiration, 0xEE, 8);
        uint block = TimesBlock(start, expiration);
        Assert.Equal(0, UserCallOnGuest("PsmDrmGetActInfo", words, words + 4, account, block));
        Assert.Equal(0x7FFFFFFFFFFFFFFFUL, GuestMemory.Read<ulong>(expiration));
        Assert.Equal(0UL, GuestMemory.Read<ulong>(start));
        Assert.Equal(0UL, GuestMemory.Read<ulong>(account));
        Assert.Equal(0UL, GuestMemory.Read<ulong>(words));
        Assert.Equal(start, GuestMemory.R32(block));
        Assert.Equal(expiration, GuestMemory.R32(block + 4));
        Assert.Equal(0xCCCCCCCCCCCCCCCCUL, GuestMemory.Read<ulong>(block + 8));
    }

    /// <summary>The times block is copied in before anything else: NULL or unreadable is the copy's error, and no
    /// output is touched; NULL time pointers inside it are skipped.</summary>
    [Fact]
    public void GetActInfo_and_GetRifInfo_copy_their_times_block_first()
    {
        uint word0 = _harness.Word(0xFFFFFFFF);
        Assert.Equal(Core.Kernel.KernelSpace.UserCopyFault, UserCallOnGuest("PsmDrmGetActInfo", word0, 0u, 0u, 0u));
        Assert.Equal(0xFFFFFFFFu, GuestMemory.R32(word0));
        Assert.Equal(NotActivated, UserCallOnGuest("PsmDrmGetActInfo", word0, 0u, 0u, TimesBlock(0, 0)));
        Assert.Equal(0u, GuestMemory.R32(word0));
        (uint license, _, _) = SignedLicense();
        uint content = _harness.Alloc(0x30);
        GuestMemory.Fill(content, 0xEE, 0x30);
        Assert.Equal(Core.Kernel.KernelSpace.UserCopyFault, UserCallOnGuest("PsmDrmGetRifInfo", license, content, 0u, 0u));
        Assert.Equal(0xEEEEEEEEu, GuestMemory.R32(content));
    }

    /// <summary>Without a hook and without activation data: the outputs are NULL-tolerant and come back zeroed (the
    /// syscall copies out its zeroed kernel buffers), the answer is the kernel's 0x808F0106.</summary>
    [Fact]
    public void GetActInfo_without_activation_zeroes_its_outputs()
    {
        uint word0 = _harness.Word(0xFFFFFFFF);
        uint word1 = _harness.Word(0xFFFFFFFF);
        uint times = _harness.Alloc(0x18);
        GuestMemory.Fill(times, 0xEE, 0x18);
        Assert.Equal(NotActivated, UserCallOnGuest("PsmDrmGetActInfo", word0, word1, times, TimesBlock(times + 8, times + 16)));
        Assert.Equal(0u, GuestMemory.R32(word0));
        Assert.Equal(0u, GuestMemory.R32(word1));
        Assert.Equal(new byte[0x18], GuestMemory.ReadSpan(times, 0x18).ToArray());
        Assert.Equal(NotActivated, UserCallOnGuest("PsmDrmGetActInfo", 0u, 0u, 0u, TimesBlock(0, 0)));
    }

    /// <summary>The runtime's PSSE reader (pss_crypto_open) takes its content key from scePsmDrmGetRifKey, as on the
    /// console: without activation and hook nothing opens the file; a kernel plugin hook on the export that writes the
    /// key set opens it.</summary>
    [Fact]
    public void The_psse_reader_gets_its_key_through_GetRifKey_and_its_hooks()
    {
        const string ContentId = "EP0000-NPXX99998_00-0000000000000001";
        byte[] contentKey = Enumerable.Range(0x40, 16).Select(i => (byte)i).ToArray();
        byte[] plain = Enumerable.Range(0, 0x9000).Select(i => (byte)(i * 7)).ToArray();
        byte[] file = PsseFile.Encrypt(plain, contentKey, ContentId, new byte[16]);
        byte[] license = new byte[PsmLicense.Size];
        System.Text.Encoding.ASCII.GetBytes(ContentId).CopyTo(license, 0x50);
        contentKey.CopyTo(license, PsmLicense.ContentKeyOffset); // in clear, as a license plugin's: still not read by the emulator
        string dir = VitaSharp.Core.Io.FirmwareLayout.PsmTitles.Host(_harness.Root, "NPXX99998",
            VitaSharp.Core.Io.FirmwareLayout.PsmReadOnly, VitaSharp.Core.Io.FirmwareLayout.PsmLicense);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "license.rif"), license);
        AsPsmRuntime();
        MonoBridge bridge = _harness.Module<MonoBridge>();

        byte[]? opened = [];
        _harness.OnGuest(_ => opened = bridge.OpenPsse(file, "NPXX99998"));
        Assert.Null(opened);

        // add r1, r1, #0x20 (the content key in the key set); four ldr/str of the key words; return 0
        uint[] words = new uint[15];
        words[0] = 0xE2811020;
        for (int i = 0; i < 4; i++)
        {
            int ldrAt = 1 + i * 2, literalAt = 11 + i;
            words[ldrAt] = 0xE59F2000 | (uint)(literalAt * 4 - (ldrAt * 4 + 8));
            words[ldrAt + 1] = 0xE5812000 | (uint)(i * 4);
            words[literalAt] = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(contentKey.AsSpan(i * 4));
        }

        words[9] = 0xE3A00000;
        words[10] = BxLr;
        uint hook = LoadHookPlugin(b => b.Arm(words));
        WriteJump(_harness.Emu.FirmwareKernel.EntryOf(PsmDrmForDriver, GetRifKey), hook);
        _harness.OnGuest(_ => opened = bridge.OpenPsse(file, "NPXX99998"));
        Assert.Equal(plain, opened);
        Assert.Null(bridge.OpenPsse(file, null));
    }
}
