using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat.Psp;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The open boot's btcnf stage (docs/notes/psp-compat.md, "Open boot"): the decrypted PSP boot config
/// (<c>/kd/pspbtcnf.bin</c>: header, modes, module entries with run level mask and path) and the mode the apitype of
/// ScePspemu's parameters picks, with the F8 lines (<c>btcnf: mode ...</c>, <c>boot: open stage=btcnf ...</c>). Every
/// boot config is synthetic, built here from the public layout (nothing of the firmware).
/// </summary>
public sealed class PspBootConfigTests
{
    private const ushort Vsh = 0x01, Game = 0x02, Pops = 0x08, UmdEmu = 0x40;

    /// <summary>A boot config: the 0x40-byte header, the modes {count, start, run level}, the module entries {path,
    /// run level mask} and the name table. <paramref name="moduleCountField"/> overrides the header's module count,
    /// <paramref name="unterminatedLast"/> drops the last path's NUL (it then ends the name table).</summary>
    internal static byte[] Config((ushort Count, ushort Start, uint RunLevel)[] modes, (string Path, ushort Modes)[] modules,
        int? moduleCountField = null, bool unterminatedLast = false)
    {
        int modeTable = PspBootConfig.HeaderSize;
        int moduleTable = modeTable + (modes.Length * PspBootConfig.ModeSize);
        int nameStart = moduleTable + (modules.Length * PspBootConfig.ModuleSize);
        List<byte> names = [];
        int[] offsets = new int[modules.Length];
        for (int i = 0; i < modules.Length; i++)
        {
            offsets[i] = names.Count;
            names.AddRange(Encoding.ASCII.GetBytes(modules[i].Path));
            if (!unterminatedLast || i != modules.Length - 1)
            {
                names.Add(0);
            }
        }

        byte[] config = new byte[nameStart + names.Count];
        Span<byte> header = config;
        BinaryPrimitives.WriteUInt32LittleEndian(header, PspBootConfig.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[PspBootConfig.DevkitOffset..], 0x06060010);
        BinaryPrimitives.WriteUInt32LittleEndian(header[PspBootConfig.ModeTableOffset..], (uint)modeTable);
        BinaryPrimitives.WriteInt32LittleEndian(header[PspBootConfig.ModeCountOffset..], modes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[PspBootConfig.ModuleTableOffset..], (uint)moduleTable);
        BinaryPrimitives.WriteInt32LittleEndian(header[PspBootConfig.ModuleCountOffset..], moduleCountField ?? modules.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(header[PspBootConfig.NameStartOffset..], (uint)nameStart);
        BinaryPrimitives.WriteUInt32LittleEndian(header[PspBootConfig.NameEndOffset..], (uint)config.Length);
        for (int i = 0; i < modes.Length; i++)
        {
            Span<byte> mode = config.AsSpan(modeTable + (i * PspBootConfig.ModeSize));
            BinaryPrimitives.WriteUInt16LittleEndian(mode, modes[i].Count);
            BinaryPrimitives.WriteUInt16LittleEndian(mode[2..], modes[i].Start);
            BinaryPrimitives.WriteUInt32LittleEndian(mode[4..], modes[i].RunLevel);
            BinaryPrimitives.WriteUInt32LittleEndian(mode[8..], 1);
        }

        for (int i = 0; i < modules.Length; i++)
        {
            Span<byte> entry = config.AsSpan(moduleTable + (i * PspBootConfig.ModuleSize));
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)offsets[i]);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], 0x80010000u | modules[i].Modes);
        }

        names.ToArray().CopyTo(config, nameStart);
        return config;
    }

    /// <summary>Two modes (UMD emulation, PSone) over five modules, as a boot config with a module shared by both,
    /// one per mode and one of neither.</summary>
    internal static byte[] TwoModes()
    {
        return Config(
            [(5, 0, UmdEmu), (5, 0, Pops)],
            [
                ("/kd/sysmem.prx", Vsh | Game | Pops | UmdEmu),
                ("/kd/loadcore.prx", Vsh | Game | Pops | UmdEmu),
                ("/kd/np9660.prx", UmdEmu),
                ("/kd/pops_01g.prx", Pops),
                ("/vsh/module/vshmain.prx", Vsh),
            ]);
    }

    /// <summary>A valid boot config with two modes: each apitype of ScePspemu (0x123 PSP game, 0x124 EBOOT.PBP, 0x144
    /// PSone) picks its run level's mode, and the modules are the mode's entries with that run level, in table order.</summary>
    [Fact]
    public void EachApitypePicksItsModeAndItsModulesInOrder()
    {
        var config = PspBootConfig.Parse(TwoModes());

        Assert.Equal(BtcnfProblem.None, config.Problem);
        Assert.Equal(0x06060010u, config.Devkit);
        Assert.Equal(2, config.Modes.Count);
        Assert.Equal(5, config.Modules.Count);
        Assert.Equal((byte)0x01, config.Modules[0].LoadMode);
        Assert.Equal((byte)0x80, config.Modules[0].SignCheck);

        BtcnfSelection game = config.Select(0x123);
        Assert.Equal(BtcnfProblem.None, game.Problem);
        Assert.Equal(0, game.Mode!.Value.Index);
        Assert.Equal(["/kd/sysmem.prx", "/kd/loadcore.prx", "/kd/np9660.prx"], game.Modules.Select(module => module.Path));
        Assert.Equal("btcnf: mode 0 (0x123): 3 modules [/kd/sysmem.prx, /kd/loadcore.prx, /kd/np9660.prx]", PspBootConfig.DiagnosticLine(game));
        Assert.Equal("stage=btcnf module=/kd/pspbtcnf.bin tag=- result=ok mode=0 runlevel=umdemu apitype=0x123 modules=3", config.BootStage(game));

        Assert.Equal(0, config.Select(0x124).Mode!.Value.Index);

        BtcnfSelection psone = config.Select(0x144);
        Assert.Equal(1, psone.Mode!.Value.Index);
        Assert.Equal("btcnf: mode 1 (0x144): 3 modules [/kd/sysmem.prx, /kd/loadcore.prx, /kd/pops_01g.prx]", PspBootConfig.DiagnosticLine(psone));
    }

    /// <summary>A mode scans only its own range of entries: a module outside the range is not loaded even with the
    /// run level; the F8 list is short (six names, then "+N").</summary>
    [Fact]
    public void AModeScansOnlyItsRangeAndTheListIsShort()
    {
        (string, ushort)[] modules = Enumerable.Range(0, 9).Select(i => ($"/kd/m{i}.prx", UmdEmu)).ToArray();
        var config = PspBootConfig.Parse(Config([(8, 0, UmdEmu)], modules));

        BtcnfSelection selection = config.Select(0x123);

        Assert.Equal(8, selection.Modules.Count);
        Assert.Equal("btcnf: mode 0 (0x123): 8 modules [/kd/m0.prx, /kd/m1.prx, /kd/m2.prx, /kd/m3.prx, /kd/m4.prx, /kd/m5.prx, +2]", PspBootConfig.DiagnosticLine(selection));
    }

    /// <summary>No mode for the apitype's run level (a VSH-only config for a PSone boot): no-mode, named in the F8;
    /// an apitype the PSP does not have: unknown-apitype.</summary>
    [Fact]
    public void AnApitypeWithoutItsModeSaysSo()
    {
        var config = PspBootConfig.Parse(Config([(1, 0, Vsh)], [("/vsh/module/vshmain.prx", Vsh)]));

        BtcnfSelection psone = config.Select(0x144);
        Assert.Equal(BtcnfProblem.NoMode, psone.Problem);
        Assert.Null(psone.Mode);
        Assert.Equal("stage=btcnf module=/kd/pspbtcnf.bin tag=- result=no-mode (no mode for run level pops (0x08) of apitype 0x144 among 1 modes)", config.BootStage(psone));
        Assert.Equal("btcnf: no mode (0x144): no-mode: no mode for run level pops (0x08) of apitype 0x144 among 1 modes", PspBootConfig.DiagnosticLine(psone));

        BtcnfSelection unknown = config.Select(0x999);
        Assert.Equal(BtcnfProblem.UnknownApitype, unknown.Problem);
        Assert.Equal("stage=btcnf module=/kd/pspbtcnf.bin tag=- result=unknown-apitype (apitype 0x999 is not a known PSP apitype)", config.BootStage(unknown));
    }

    /// <summary>A module count past the file's end (the last entry cut): truncated, with the entry named; a mode that
    /// scans past the module count and a header shorter than 0x40: truncated too.</summary>
    [Fact]
    public void ATruncatedEntrySaysWhichOne()
    {
        byte[] bytes = Config([(1, 0, UmdEmu)], [("/kd/sysmem.prx", UmdEmu)], moduleCountField: 3);
        var config = PspBootConfig.Parse(bytes);

        Assert.Equal(BtcnfProblem.Truncated, config.Problem);
        Assert.Empty(config.Modules);
        BtcnfSelection selection = config.Select(0x123);
        Assert.Equal($"stage=btcnf module=/kd/pspbtcnf.bin tag=- result=truncated (module entry 1 at 0x80 runs past the end of the file (0x{bytes.Length:X} bytes))", config.BootStage(selection));

        var wideMode = PspBootConfig.Parse(Config([(2, 0, UmdEmu)], [("/kd/sysmem.prx", UmdEmu)]));
        Assert.Equal(BtcnfProblem.Truncated, wideMode.Problem);
        Assert.Equal("mode 0 scans entries 0..1 of 1", wideMode.Detail);

        var shortHeader = PspBootConfig.Parse(new byte[0x20]);
        Assert.Equal("0x20 bytes, shorter than the 0x40-byte header", shortHeader.Detail);
    }

    /// <summary>A path without its NUL before the end of the name table: unterminated-path, with the entry named.</summary>
    [Fact]
    public void APathWithoutTerminatorSaysSo()
    {
        byte[] bytes = Config([(2, 0, UmdEmu)], [("/kd/sysmem.prx", UmdEmu), ("/kd/loadcore.prx", UmdEmu)], unterminatedLast: true);
        var config = PspBootConfig.Parse(bytes);

        Assert.Equal(BtcnfProblem.UnterminatedPath, config.Problem);
        BtcnfSelection selection = config.Select(0x123);
        Assert.Equal(BtcnfProblem.UnterminatedPath, selection.Problem);
        Assert.Equal($"stage=btcnf module=/kd/pspbtcnf.bin tag=- result=unterminated-path (module entry 1: the path at 0x{bytes.Length - 16:X} has no NUL before the end of the name table (0x{bytes.Length:X}))", config.BootStage(selection));
    }

    /// <summary>A file that is not a boot config (a wrong signature): bad-magic.</summary>
    [Fact]
    public void AWrongSignatureIsBadMagic()
    {
        byte[] bytes = TwoModes();
        bytes[0] ^= 0xFF;

        var config = PspBootConfig.Parse(bytes);

        Assert.Equal(BtcnfProblem.BadMagic, config.Problem);
        Assert.Equal("signature 0x0F8030FE, not 0x0F803001", config.Detail);
    }

    /// <summary>The boot config still in its ~PSP envelope (no key for its tag, slice b not run): encrypted-no-key, with
    /// the tag; no pcff: no-pcff.</summary>
    [Fact]
    public void AnEncryptedConfigSaysThereIsNoKey()
    {
        var encrypted = PspBootConfig.EncryptedNoKey(0x4C94A1F0);
        Assert.Equal("stage=btcnf module=/kd/pspbtcnf.bin tag=0x4C94A1F0 result=encrypted-no-key (/kd/pspbtcnf.bin is ~PSP tag 0x4C94A1F0 and no key decrypted it)", encrypted.BootStage(encrypted.Select(0x123)));
        var none = PspBootConfig.NoPcff();
        Assert.Equal("stage=btcnf module=- tag=- result=no-pcff (the pcff was not read)", none.BootStage(none.Select(0)));
    }
}
