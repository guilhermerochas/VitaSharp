using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Desktop.Launcher;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The emulator option "PSP kernel" (Compat/Psp/PspKernelSource.cs, docs/notes/psp-compat.md "PSP kernel"): the
/// console's firmware from the user's own files (keys/pcbc.bin or os0:kd/pcbc.bin, keys/pspemu.txt with the key of tag
/// 0x4C94A1F0) or VitaSharp's own reimplementation; Automatic picks the firmware when a valid file is there. InitEx
/// follows the choice (the user's pcbc.bin at PSP 0x88600000 only for the firmware; never a silent fall back when the
/// firmware is asked for and missing) and the F8 says which source and why, with only the size and a short hash of the
/// user's file. Every file here is synthetic.
/// </summary>
[Collection("guest")]
public sealed partial class PspKernelSourceTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Unavailable = unchecked((int)0x80020004);
    private const int BadLicense = unchecked((int)0x8001000D);
    private const uint PcbcMagic = 0x43425350; // "PSBC"

    /// <summary>A synthetic tag key (not any console's): 16 bytes counting up.</summary>
    private const string SyntheticKeyHex = "000102030405060708090A0B0C0D0E0F";

    private readonly HleHarness _harness = new(fixture, "pspkernel");

    public void Dispose()
    {
        _harness.Dispose();
    }

    private Compat Compat => _harness.Module<Compat>();

    private string Keys => Path.Combine(_harness.Root, "keys");

    private string HostPath(string guest)
    {
        string host = _harness.Emu.Vfs.Resolve(guest, forWrite: true)!;
        Directory.CreateDirectory(Path.GetDirectoryName(host)!);
        return host;
    }

    private static byte[] SyntheticPcbc()
    {
        byte[] pcbc = new byte[0x200];
        BinaryPrimitives.WriteUInt32LittleEndian(pcbc, PcbcMagic);
        return pcbc;
    }

    private static byte[] RandomBytes(int length)
    {
        byte[] bytes = new byte[length];
        new Random(1234).NextBytes(bytes);
        return bytes;
    }

    private void WriteKeysFile(string name, byte[] content)
    {
        Directory.CreateDirectory(Keys);
        File.WriteAllBytes(Path.Combine(Keys, name), content);
    }

    /// <summary>The window taken, a pcff with an encrypted pspbtcnf.bin placed, the setting chosen, InitEx run: its
    /// result and the window.</summary>
    private (int Result, uint Window) InitEx(PspKernelSetting setting, byte[]? btcnf = null)
    {
        _harness.Emu.IsSystemProgram = true;
        _harness.Emu.PspKernelSetting = setting;
        _harness.Emu.KeysFolder = Keys;
        byte[] pcff = PcffPackageTests.Package(("/kd/pspbtcnf.bin", btcnf ?? PcffPackageTests.PspModule(PspKernelChoice.KernelTag)));
        File.WriteAllBytes(HostPath("vs0:app/NPXS10028/pcff.bin"), pcff);
        uint bases = _harness.Alloc(8);
        Assert.Equal(0, Call(Compat, "sceCompatAllocCdramWithHole", bases));

        // ScePspemu's apitype of a PSP game (0x123) in the parameters at PSP 0x89FF0000
        GuestMemory.W32(GuestMemory.R32(bases) + 0x1FF0000, 0x123);
        int result = Call(Compat, "sceCompatInitEx", 1);
        return (result, GuestMemory.R32(bases));
    }

    private string KernelLine()
    {
        return Assert.Single(Compat.DiagnosticLines(), line => line.StartsWith("psp kernel: ", StringComparison.Ordinal));
    }

    /// <summary>Automatic with the user's keys/pcbc.bin: the firmware; InitEx places the user's image at PSP
    /// 0x88600000 and the F8 names the file with its size and short hash (never its bytes).</summary>
    [Fact]
    public void AutoWithTheUsersPcbcBootsTheFirmware()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            WriteKeysFile("pcbc.bin", SyntheticPcbc());
            (int result, uint window) = InitEx(PspKernelSetting.Auto);

            Assert.Equal(0, result);
            Assert.Equal(PcbcMagic, GuestMemory.R32(window + 0x600000));
            string line = KernelLine();
            Assert.StartsWith("psp kernel: source=firmware (setting=auto) reason=user pcbc.bin keys/pcbc.bin (0x200 bytes, sha256 ", line);
            Assert.DoesNotContain("50534243", line, StringComparison.OrdinalIgnoreCase);
        });
    }

    /// <summary>Automatic with the pcbc.bin where earlier versions read it (os0:kd/pcbc.bin): the firmware too.</summary>
    [Fact]
    public void AutoTakesThePcbcOfTheEarlierPlace()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            File.WriteAllBytes(HostPath("os0:kd/pcbc.bin"), SyntheticPcbc());
            (int result, uint window) = InitEx(PspKernelSetting.Auto);

            Assert.Equal(0, result);
            Assert.Equal(PcbcMagic, GuestMemory.R32(window + 0x600000));
            Assert.StartsWith("psp kernel: source=firmware (setting=auto) reason=user pcbc.bin os0:kd/pcbc.bin (0x200 bytes", KernelLine());
        });
    }

    /// <summary>Automatic without any user file: the reimplementation (the open boot stops at the encrypted btcnf,
    /// the real state today) takes the core and InitEx answers 0.</summary>
    [Fact]
    public void AutoWithoutAFileUsesTheReimplementation()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            (int result, uint window) = InitEx(PspKernelSetting.Auto);

            Assert.Equal(0, result);
            Assert.Equal(0u, GuestMemory.R32(window + 0x600000));
            Assert.Equal("psp kernel: source=reimplementation (setting=auto) reason=no user pcbc.bin (keys/pcbc.bin or os0:kd/pcbc.bin) or key tag.4C94A1F0 (keys/pspemu.txt)", KernelLine());
            Assert.Contains("psp kernel decrypt: not run (no user key of tag 0x4C94A1F0)", Compat.DiagnosticLines());
            Assert.Contains(Compat.DiagnosticLines(), line => line.StartsWith("boot: open stage=btcnf module=/kd/pspbtcnf.bin tag=0x4C94A1F0 result=encrypted-no-key", StringComparison.Ordinal));
        });
    }

    /// <summary>Automatic without the user's pcbc.bin or tag key takes the core with the reimplemented kernel as if it
    /// had been chosen: InitEx answers 0, the core is the kernel's (not the bare one), the boot handshake passes and a
    /// title runs to its end. The F8 says how far the boot went.</summary>
    [Fact]
    public void AutomaticWithoutPcbcTakesTheReimplementedKernelAndInitExReturnsZero()
    {
        CompatPrxBuilder program = new("title");
        byte[] file = program.Call("LoadExecForUser", "sceKernelExitGame").Build();
        _harness.OnGuest(_ =>
        {
            Compat.CoreFactory = _ => throw new InvalidOperationException("the firmware's core was asked for");
            (int result, uint window) = InitEx(PspKernelSetting.Auto);
            Assert.Equal(0, result);
            Assert.Contains("psp boot: kernel reimplementation, InitEx ok, Start not called, handshake not called", Compat.DiagnosticLines());

            GuestMemory.WriteCString(window + 0x1FF0008, "ms0:/EBOOT.PBP", 0x40);
            Assert.Equal(0, Compat.ReleaseCoreForTests());
            Assert.Equal(0, Call(Compat, "sceCompatWaitSpecialRequest", 1));
            Assert.Contains("psp boot: kernel reimplementation, InitEx ok, Start not called, handshake ok", Compat.DiagnosticLines());
            ServeTitle(_harness, window, file);

            CompatKernel kernel = Compat.ReimplementedKernel!;
            bool ended = Compat.Runner!.WaitUntil(() => kernel.State == CompatKernelState.Exited, 5_000_000, () => false);
            Assert.True(ended, $"{kernel.State} {kernel.Failure}");
            Assert.Equal(0, Call(Compat, "sceCompatStop"));
        });
    }

    /// <summary>A title whose license does not pass does not run on the reimplemented kernel, chosen or come to by
    /// Automatic: Start answers 0x8001000D, no core thread, state 1, and the F8 says where the boot stopped.</summary>
    [Theory]
    [InlineData(PspKernelSetting.Auto)]
    [InlineData(PspKernelSetting.Reimplementation)]
    public void ATitleWithoutALicenseStopsAtStart(PspKernelSetting setting)
    {
        _harness.OnGuest(_ =>
        {
            byte[] activation = new byte[0x1038];
            BinaryPrimitives.WriteUInt16BigEndian(activation, 1);
            File.WriteAllBytes(HostPath("tm0:npdrm/act.dat"), activation);
            Assert.Equal(0, InitEx(setting).Result);

            Assert.Equal(BadLicense, Call(Compat, "sceCompatStart"));
            Assert.Equal(1, Call(Compat, "sceCompatGetStatus"));
            Assert.Null(Compat.Runner);
            Assert.Contains("psp boot: kernel reimplementation, InitEx ok, Start 0x8001000D, handshake not called", Compat.DiagnosticLines());
        });
    }

    /// <summary>The firmware chosen without the file: an error in the F8 (source none), nothing loaded, no silent
    /// fall back to the reimplementation.</summary>
    [Fact]
    public void FirmwareWithoutTheFileIsAnError()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            (int result, uint window) = InitEx(PspKernelSetting.Firmware);

            Assert.Equal(Unavailable, result);
            Assert.Equal(0u, GuestMemory.R32(window + 0x600000));
            Assert.Equal("psp kernel: source=none (setting=firmware) reason=setting firmware but no user pcbc.bin (keys/pcbc.bin or os0:kd/pcbc.bin) or key tag.4C94A1F0 (keys/pspemu.txt)", KernelLine());
            Assert.Null(Compat.Runner);
            Assert.Contains("psp boot: kernel none, InitEx 0x80020004, Start not called, handshake not called", Compat.DiagnosticLines());
        });
    }

    /// <summary>An invalid pcbc.bin (the still-encrypted inner layer, a SELF, a size that is not whole words): not
    /// loaded; Automatic falls to the reimplementation naming the problem, the firmware setting is an error.</summary>
    [Theory]
    [InlineData(PspKernelSetting.Auto, "encrypted", "psp kernel: source=reimplementation (setting=auto) reason=keys/pcbc.bin invalid: encrypted (0x1000 bytes, sha256 ")]
    [InlineData(PspKernelSetting.Firmware, "encrypted", "psp kernel: source=none (setting=firmware) reason=setting firmware but keys/pcbc.bin invalid: encrypted (0x1000 bytes, sha256 ")]
    [InlineData(PspKernelSetting.Auto, "self", "psp kernel: source=reimplementation (setting=auto) reason=keys/pcbc.bin invalid: container (0x200 bytes")]
    [InlineData(PspKernelSetting.Firmware, "odd", "psp kernel: source=none (setting=firmware) reason=setting firmware but keys/pcbc.bin invalid: not-word-aligned (0x1FE bytes")]
    public void AnInvalidPcbcIsNotLoaded(PspKernelSetting setting, string kind, string expected)
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            byte[] image = kind switch
            {
                "encrypted" => RandomBytes(0x1000),
                "self" => Encoding.ASCII.GetBytes("SCE\0").Concat(new byte[0x1FC]).ToArray(),
                _ => new byte[0x1FE],
            };
            WriteKeysFile("pcbc.bin", image);
            (int result, uint window) = InitEx(setting);

            Assert.Equal(setting == PspKernelSetting.Auto ? 0 : Unavailable, result);
            Assert.Equal(0u, GuestMemory.R32(window + 0x600000));
            Assert.StartsWith(expected, KernelLine());
        });
    }

    /// <summary>The reimplementation is the compat core's kernel in C# over SceCompat's window: the F8 names it and lists
    /// the calls nothing answers, and a module built here runs on the Allegrex in the window's memory. Choosing the
    /// firmware afterwards takes it away.</summary>
    [Fact]
    public void TheReimplementedKernelRunsAModuleInTheWindow()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            Assert.DoesNotContain(Compat.DiagnosticLines(), line => line.StartsWith("compat kernel: ", StringComparison.Ordinal));
            (int _, uint window) = InitEx(PspKernelSetting.Reimplementation);
            Assert.Contains(Compat.DiagnosticLines(), line => line.StartsWith("compat kernel: reimplemented (C#), state Stopped, modules none", StringComparison.Ordinal));

            CompatKernel kernel = Compat.ReimplementedKernel!;
            CompatPrxBuilder program = new("window");
            program.Call("TestMissing", 0x12345678).Address(AllegrexAsm.T0, "result").Code(AllegrexAsm.Sw(AllegrexAsm.V0, AllegrexAsm.T0, 0))
                .Call("LoadExecForUser", "sceKernelExitGame").Data("result", new byte[4]);
            uint module = kernel.LoadModule(program.Build());
            Assert.False(CompatKernelError.IsError(kernel.StartModule(module, [])));
            kernel.Run(100_000);

            // PSP 0x08804000, the first user address, is the window + 0x804000
            Assert.Equal(CompatKernelError.LibraryNotYetLinked, GuestMemory.R32(window + 0x804000 + program.OffsetOf("result")));
            Assert.Contains(Compat.DiagnosticLines(), line => line.StartsWith("compat kernel: reimplemented (C#), state Exited, modules window at 0x08804000", StringComparison.Ordinal));
            Assert.Contains("compat kernel: no handler: TestMissing NID 0x12345678 (module window), calls 1", Compat.DiagnosticLines());

            _harness.Emu.PspKernelSetting = PspKernelSetting.Firmware;
            Call(Compat, "sceCompatInitEx", 1);
            Assert.DoesNotContain(Compat.DiagnosticLines(), line => line.StartsWith("compat kernel: ", StringComparison.Ordinal));
        });
    }

    /// <summary>InitEx, the core released, the handshake and the title's file served, as ScePspemu does.</summary>
    private uint StartTitle(byte[] file, int block = 0)
    {
        (int result, uint window) = InitEx(PspKernelSetting.Reimplementation);
        Assert.Equal(0, result);
        if (block != 0)
        {
            Assert.Equal(0, Call(Compat, "sceCompatFrameBufferInit", block));
        }

        GuestMemory.WriteCString(window + 0x1FF0008, "ms0:/EBOOT.PBP", 0x40);
        Assert.Equal(0, Compat.ReleaseCoreForTests());
        Assert.Equal(0, Call(Compat, "sceCompatWaitSpecialRequest", 1));

        ServeTitle(_harness, window, file);
        return window;
    }

    /// <summary>ScePspemu's file server: the kernel reads its title, one request after the other.</summary>
    internal static void ServeTitle(HleHarness harness, uint window, byte[] file)
    {
        Compat compat = harness.Module<Compat>();
        uint info = harness.Alloc(8);
        int position = 0;
        uint command;
        do
        {
            uint request = window + (((uint)Call(compat, "sceCompatWaitAndGetRequest", 3u, 0u) << 1) & 0x3FFFFFF);
            command = GuestMemory.R32(request);
            ulong answer = command == 0xC67 ? 0x41u : 0u;
            if (command == 0xC5E)
            {
                Assert.Equal(0x41u, GuestMemory.R32(request + 0x10));
                Span<byte> buffer = GuestMemory.Span(window + (GuestMemory.R32(request + 0x18) & 0x3FFFFFF), (int)GuestMemory.R32(request + 0x20));
                int size = Math.Min(buffer.Length, file.Length - position);
                file.AsSpan(position, size).CopyTo(buffer);
                position += size;
                answer = (ulong)size;
            }

            Assert.Equal(0, Call(compat, "sceCompatWaitIntr", 0u));
            GuestMemory.W32(info, GuestMemory.R32(request + 4));
            GuestMemory.W32(info + 4, GuestMemory.R32(request + 8));
            Assert.Equal(0, Call(compat, "sceCompatReturnValueEx", 0u, info, answer));
        }
        while (command != 0xC6B);
    }

    /// <summary>The whole way of a title on the reimplemented kernel: InitEx takes the core, the boot handshake, then the
    /// program's file through SceCompat's request ring and answers, served here as ScePspemu's thread does, and it runs.</summary>
    [Fact]
    public void ScePspemuServesTheReimplementedKernelsTitle()
    {
        CompatPrxBuilder program = new("title");
        byte[] file = program.Call("LoadExecForUser", "sceKernelExitGame").Build();
        _harness.OnGuest(_ =>
        {
            StartTitle(file);

            CompatKernel kernel = Compat.ReimplementedKernel!;
            bool ended = Compat.Runner!.WaitUntil(() => kernel.State == CompatKernelState.Exited, 5_000_000, () => false);
            Assert.True(ended, $"{kernel.State} {kernel.Failure}");
            Assert.Contains(Compat.DiagnosticLines(), line => line.StartsWith("compat kernel: ScePspemu: handshake Running, title ms0:/EBOOT.PBP, requests 4, answers 4", StringComparison.Ordinal));
            Assert.Equal(0, Call(Compat, "sceCompatStop"));
        });
    }

    /// <summary>The reimplementation forced with the user's pcbc.bin and key present: both ignored (not loaded, the
    /// btcnf still encrypted-no-key) and the F8 says so.</summary>
    [Fact]
    public void ReimplementationIgnoresTheUsersFiles()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            WriteKeysFile("pcbc.bin", SyntheticPcbc());
            File.WriteAllBytes(HostPath("os0:kd/pcbc.bin"), SyntheticPcbc());
            WriteKeysFile("pspemu.txt", Encoding.ASCII.GetBytes($"tag.4C94A1F0 = {SyntheticKeyHex}\n"));
            (int result, uint window) = InitEx(PspKernelSetting.Reimplementation);

            Assert.Equal(0, result);
            Assert.Equal(0u, GuestMemory.R32(window + 0x600000));
            Assert.Equal("psp kernel: source=reimplementation (setting=reimplementation) reason=setting reimplementation: the user's pcbc.bin/tag key is ignored", KernelLine());
            Assert.Contains(Compat.DiagnosticLines(), line => line.Contains("result=encrypted-no-key", StringComparison.Ordinal));
        });
    }

    /// <summary>The user's tag key and KIRK keys (synthetic, random) with a pcff whose pspbtcnf.bin is a ~PSP module of
    /// tag 0x4C94A1F0 encrypted under them: InitEx decrypts it as memlmd does, parses the boot config (the boot line is
    /// ok with the tag), and the F8 says "decrypt ... ok" with the seed and size, never a key byte.</summary>
    [Fact]
    public void TheUsersTagKeyDecryptsTheBootConfig()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            PspModuleDecrypterTests.SyntheticKeys keys = PspModuleDecrypterTests.NewKeys();
            byte[] plain = PspBootConfigTests.TwoModes();
            WriteKeysFile("pspemu.txt", Encoding.ASCII.GetBytes(keys.TagKeyText));
            WriteKeysFile("kirk.txt", Encoding.ASCII.GetBytes(keys.KirkText));
            InitEx(PspKernelSetting.Auto, PspModuleDecrypterTests.Encrypt(plain, PspKernelChoice.KernelTag, keys));

            IReadOnlyList<string> lines = Compat.DiagnosticLines();
            Assert.Contains($"psp kernel decrypt: /kd/pspbtcnf.bin ok (kirk7 seed 0x5A, 0x{plain.Length:X} bytes)", lines);
            Assert.Contains(lines, line => line.StartsWith("boot: open stage=btcnf module=/kd/pspbtcnf.bin tag=0x4C94A1F0 result=ok", StringComparison.Ordinal));
            string all = string.Join("\n", lines);
            foreach (byte[] key in new[] { keys.TagKey, keys.Kirk1, keys.SeedKey })
            {
                Assert.DoesNotContain(Convert.ToHexString(key), all, StringComparison.OrdinalIgnoreCase);
            }
        });
    }

    /// <summary>The tag key without the user's kirk.txt: not decrypted, the F8 says why (no kirk1) and the btcnf stays
    /// encrypted-key-present with the same reason.</summary>
    [Fact]
    public void WithoutTheKirkKeysTheDecryptionSaysWhy()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            PspModuleDecrypterTests.SyntheticKeys keys = PspModuleDecrypterTests.NewKeys();
            WriteKeysFile("pspemu.txt", Encoding.ASCII.GetBytes(keys.TagKeyText));
            InitEx(PspKernelSetting.Auto, PspModuleDecrypterTests.Encrypt(PspBootConfigTests.TwoModes(), PspKernelChoice.KernelTag, keys));

            IReadOnlyList<string> lines = Compat.DiagnosticLines();
            Assert.Contains("psp kernel decrypt: /kd/pspbtcnf.bin failed: no-kirk1 (keys/kirk.txt has no kirk1)", lines);
            Assert.Contains(lines, line => line.StartsWith("boot: open stage=btcnf module=/kd/pspbtcnf.bin tag=0x4C94A1F0 result=encrypted-key-present", StringComparison.Ordinal) && line.Contains("decryption failed: keys/kirk.txt has no kirk1", StringComparison.Ordinal));
        });
    }

    /// <summary>Automatic with only the user's key of tag 0x4C94A1F0: the firmware (the kernel modules' key), the btcnf
    /// stage says the key is there, the F8 has the key's size and short hash, never the key.</summary>
    [Fact]
    public void AutoWithOnlyTheTagKeyUsesTheFirmwareKey()
    {
        UseScriptedCore();
        _harness.OnGuest(_ =>
        {
            WriteKeysFile("pspemu.txt", Encoding.ASCII.GetBytes($"# synthetic\ntag.4C94A1F0 = {SyntheticKeyHex}\n"));
            (int result, uint _) = InitEx(PspKernelSetting.Auto);

            Assert.Equal(Unavailable, result);
            string line = KernelLine();
            Assert.StartsWith("psp kernel: source=firmware (setting=auto) reason=user key tag.4C94A1F0 keys/pspemu.txt (0x10 bytes, sha256 ", line);
            Assert.DoesNotContain(SyntheticKeyHex, string.Join("\n", Compat.DiagnosticLines()), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(Compat.DiagnosticLines(), l => l.StartsWith("boot: open stage=btcnf module=/kd/pspbtcnf.bin tag=0x4C94A1F0 result=encrypted-key-present", StringComparison.Ordinal));
        });
    }

    /// <summary>Before any InitEx the F8 says the choice was not made.</summary>
    [Fact]
    public void BeforeInitExTheLineSaysSo()
    {
        Assert.Equal("psp kernel: source=none (setting=auto) reason=InitEx has not run", KernelLine());
    }

    /// <summary>The pcbc check: raw code passes; empty, larger than the slot, not whole words, a container, ciphertext
    /// do not.</summary>
    [Fact]
    public void ThePcbcCheckTakesOnlyTheDecryptedCode()
    {
        Assert.Equal(PspKernelFileProblem.None, PspKernelChoice.CheckPcbc(SyntheticPcbc()));
        Assert.Equal(PspKernelFileProblem.None, PspKernelChoice.CheckPcbc(new byte[0x5CE0]));
        Assert.Equal(PspKernelFileProblem.Empty, PspKernelChoice.CheckPcbc([]));
        Assert.Equal(PspKernelFileProblem.TooLarge, PspKernelChoice.CheckPcbc(new byte[PspKernelChoice.PcbcMaxSize + 4]));
        Assert.Equal(PspKernelFileProblem.NotWordAligned, PspKernelChoice.CheckPcbc(new byte[6]));
        Assert.Equal(PspKernelFileProblem.Container, PspKernelChoice.CheckPcbc(Encoding.ASCII.GetBytes("\u007FELF0000")));
        Assert.Equal(PspKernelFileProblem.Container, PspKernelChoice.CheckPcbc(Encoding.ASCII.GetBytes("~PSP0000")));
        Assert.Equal(PspKernelFileProblem.Encrypted, PspKernelChoice.CheckPcbc(RandomBytes(0x5CE0)));
    }

    /// <summary>The key file: the tag's line with 16 or 0x90 bytes; another length is bad, no line is no key.</summary>
    [Fact]
    public void TheKeyFileTakesTheTagLine()
    {
        Assert.Equal(PspKernelFileProblem.None, PspKernelChoice.ParseTagKey($"tag.4c94a1f0 = {SyntheticKeyHex} # comment", out byte[] key));
        Assert.Equal(16, key.Length);
        Assert.Equal(PspKernelFileProblem.None, PspKernelChoice.ParseTagKey("tag.4C94A1F0=" + new string('A', 0x90 * 2), out key));
        Assert.Equal(0x90, key.Length);
        Assert.Equal(PspKernelFileProblem.BadKey, PspKernelChoice.ParseTagKey("tag.4C94A1F0 = 0011", out _));
        Assert.Equal(PspKernelFileProblem.NoTagKey, PspKernelChoice.ParseTagKey("tag.457B9AF0 = " + SyntheticKeyHex, out _));
    }

    /// <summary>The setting's text both ways, the launcher passes it to the game (auto by default) and the emulator
    /// takes it from its options.</summary>
    [Fact]
    public void TheSettingGoesFromTheLauncherToTheEmulator()
    {
        foreach (PspKernelSetting setting in Enum.GetValues<PspKernelSetting>())
        {
            Assert.Equal(setting, PspKernelChoice.ParseSetting(PspKernelChoice.SettingName(setting)));
        }

        Assert.Null(PspKernelChoice.ParseSetting("psp"));
        Assert.Contains("--psp-kernel=auto", new LauncherSettings().RunOptions());
        Assert.Contains("--psp-kernel=firmware", new LauncherSettings { PspKernel = "firmware" }.RunOptions());
        Assert.Contains("--psp-kernel=reimplementation", new LauncherSettings { PspKernel = "Reimplementation" }.RunOptions());
        Assert.Contains("--psp-kernel=auto", new LauncherSettings { PspKernel = "bogus" }.RunOptions());
        Assert.Equal(PspKernelSetting.Auto, _harness.Emu.PspKernelSetting);
    }

    private void UseScriptedCore()
    {
        Compat.CoreFactory = _ => new NullCore();
    }

    /// <summary>A core that never runs (InitEx only takes it).</summary>
    private sealed class NullCore : VitaSharp.Core.Compat.ICompatCore
    {
        public bool Halted => true;

        public void Reset(uint pc)
        {
        }

        public int Run(int cycles)
        {
            return cycles;
        }

        public void RaiseInterrupt(int line)
        {
        }

        public void ClearInterrupt(int line)
        {
        }

        public void Stop()
        {
        }
    }
}
