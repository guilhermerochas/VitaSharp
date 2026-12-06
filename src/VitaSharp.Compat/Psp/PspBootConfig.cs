using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>What is wrong with the boot config or with the mode the apitype asks for (the boot line's result).</summary>
public enum BtcnfProblem
{
    /// <summary>Nothing wrong.</summary>
    None,

    /// <summary>The pcff was not read, so there is no boot config to look at.</summary>
    NoPcff,

    /// <summary>The pcff has no <c>/kd/pspbtcnf.bin</c>.</summary>
    NotFound,

    /// <summary>The file is still a <c>~PSP</c> module and no key opens its tag (the decryption stage did not run).</summary>
    EncryptedNoKey,

    /// <summary>The file is still a <c>~PSP</c> module; the user's key of its tag is present but the decryption failed
    /// (the F8's "psp kernel decrypt:" line says why).</summary>
    EncryptedKeyPresent,

    /// <summary>The first word is not the boot config's signature.</summary>
    BadMagic,

    /// <summary>The header, a mode or a module entry, or a name points past the end of the file.</summary>
    Truncated,

    /// <summary>A module path has no NUL before the end of the name table.</summary>
    UnterminatedPath,

    /// <summary>The apitype is none of the PSP's known apitypes, so it names no run level.</summary>
    UnknownApitype,

    /// <summary>No mode of the table is the apitype's run level.</summary>
    NoMode,
}

/// <summary>One mode of the boot config (0x20 bytes): which module entries it scans and its run level.</summary>
/// <param name="Index">The mode's index in the table.</param>
/// <param name="SearchCount">How many module entries the mode scans (+0x00).</param>
/// <param name="SearchStart">The first module entry the mode scans (+0x02).</param>
/// <param name="RunLevel">The mode's run level bit (+0x04), the bit the module entries' mode mask is tested with.</param>
/// <param name="Secondary">The second mode word (+0x08), kept for the F8.</param>
public readonly record struct BtcnfMode(int Index, ushort SearchCount, ushort SearchStart, uint RunLevel, uint Secondary);

/// <summary>One module entry of the boot config (0x20 bytes).</summary>
/// <param name="Index">The entry's index in the table.</param>
/// <param name="Path">The module's flash0 path, from the name table.</param>
/// <param name="Modes">The run levels the module loads in (+0x08, low half of the flags).</param>
/// <param name="LoadMode">The load mode byte (+0x0A).</param>
/// <param name="SignCheck">The signature check byte (+0x0B).</param>
public readonly record struct BtcnfModule(int Index, string Path, ushort Modes, byte LoadMode, byte SignCheck);

/// <summary>The mode the apitype chose and the modules it loads, in boot order, or why there is none.</summary>
/// <param name="Apitype">The apitype ScePspemu wrote at PSP 0x89FF0000.</param>
/// <param name="RunLevel">The apitype's run level bit (0 when unknown).</param>
/// <param name="Mode">The chosen mode (null when none).</param>
/// <param name="Modules">The modules of the mode, in table order.</param>
/// <param name="Problem">What went wrong (the config's own problem first).</param>
/// <param name="Detail">The problem in words.</param>
public sealed record BtcnfSelection(uint Apitype, uint RunLevel, BtcnfMode? Mode, IReadOnlyList<BtcnfModule> Modules,
    BtcnfProblem Problem, string Detail);

/// <summary>
/// The PSP boot config (<c>flash0:/kd/pspbtcnf.bin</c>, the "btcnf") after decryption, as the PSP's reboot code (on the
/// Vita, the pcbc) reads it to know which modules to load for the boot's mode. Layout (public: pspsdk/procfw
/// <c>pspbtcnf.h</c> / <c>pspbtcnf_editor.py</c>, the compat layer <c>BtcnfHeader</c>; only as the contract): a 0x40-byte
/// header {+0x00 signature 0x0F803001, +0x04 devkit, +0x10 mode table offset, +0x14 mode count, +0x20 module table
/// offset, +0x24 module count, +0x30 name table start, +0x34 name table end}; 0x20-byte modes {+0x00 u16 entries
/// scanned, +0x02 u16 first entry, +0x04 run level, +0x08 second word}; 0x20-byte module entries {+0x00 path offset
/// in the name table, +0x08 u16 run level mask, +0x0A load mode, +0x0B signature check, +0x10 hash}. The run level
/// bits are the PSP's (VSH 0x01, GAME 0x02, UPDATER 0x04, POPS 0x08, APP 0x20, UMDEMU 0x40, MLNAPP 0x80: the
/// "VGUPAEM" letters of the btcnf text form). The bytes come already decrypted (the decryption is the open boot's
/// slice b): this only parses (docs/notes/psp-compat.md, "Open boot").
/// </summary>
public sealed class PspBootConfig
{
    /// <summary>The boot config's path in the pcff (fixed by the PSP flash0 layout, which is why it is compared by
    /// value).</summary>
    public const string FileName = "/kd/pspbtcnf.bin";

    /// <summary>The header's signature.</summary>
    public const uint Magic = 0x0F803001;

    /// <summary>The header's size and fields.</summary>
    public const int HeaderSize = 0x40, DevkitOffset = 0x04, ModeTableOffset = 0x10, ModeCountOffset = 0x14,
        ModuleTableOffset = 0x20, ModuleCountOffset = 0x24, NameStartOffset = 0x30, NameEndOffset = 0x34;

    /// <summary>A mode's and a module entry's size.</summary>
    public const int ModeSize = 0x20, ModuleSize = 0x20;

    /// <summary>The run level bits.</summary>
    public const uint RunLevelVsh = 0x01, RunLevelGame = 0x02, RunLevelUpdater = 0x04, RunLevelPops = 0x08,
        RunLevelApp = 0x20, RunLevelUmdEmu = 0x40, RunLevelMlnApp = 0x80;

    /// <summary>The modules the F8 line names before "+N".</summary>
    private const int ShortListLength = 6;

    /// <summary>
    /// The PSP's apitypes (pspsdk <c>pspinit.h</c> PSPInitApitype) and the run level each boots in: the UMD emulation
    /// ones (0x123 a PSP game from the memory stick, what the Vita's ScePspemu writes for a PSP game; 0x124 for an
    /// EBOOT.PBP) in UMDEMU, the memory stick PSone one (0x144, ScePspemu's PSone) in POPS, the disc game in GAME, the
    /// disc updater in UPDATER, the VSH exits in VSH and the MLN apps in MLNAPP. The values are fixed by the firmware,
    /// which is why they are compared by value. Others: no run level (the F8 says so).
    /// </summary>
    private static readonly (uint Apitype, uint RunLevel)[] s_apitypes =
    [
        (0x120, RunLevelGame),
        (0x121, RunLevelUpdater),
        (0x123, RunLevelUmdEmu),
        (0x124, RunLevelUmdEmu),
        (0x125, RunLevelUmdEmu),
        (0x126, RunLevelUmdEmu),
        (0x144, RunLevelPops),
        (0x170, RunLevelMlnApp),
        (0x171, RunLevelMlnApp),
        (0x210, RunLevelVsh),
        (0x220, RunLevelVsh),
    ];

    private readonly List<BtcnfMode> _modes = [];
    private readonly List<BtcnfModule> _modules = [];

    private PspBootConfig(BtcnfProblem problem, string detail, uint tag)
    {
        Problem = problem;
        Detail = detail;
        Tag = tag;
    }

    /// <summary>The config's own problem (before any mode is chosen).</summary>
    public BtcnfProblem Problem { get; private set; }

    /// <summary>The problem in words.</summary>
    public string Detail { get; private set; }

    /// <summary>The <c>~PSP</c> tag of the file (still encrypted, or decrypted with the user's key); 0 for a plain
    /// file.</summary>
    public uint Tag { get; }

    /// <summary>The header's devkit word (the firmware version it was built for).</summary>
    public uint Devkit { get; private set; }

    /// <summary>The modes in table order.</summary>
    public IReadOnlyList<BtcnfMode> Modes => _modes;

    /// <summary>The module entries in table order.</summary>
    public IReadOnlyList<BtcnfModule> Modules => _modules;

    /// <summary>The state when the pcff was not read.</summary>
    public static PspBootConfig NoPcff()
    {
        return new PspBootConfig(BtcnfProblem.NoPcff, "the pcff was not read", 0);
    }

    /// <summary>The state when the pcff has no boot config.</summary>
    public static PspBootConfig NotFound()
    {
        return new PspBootConfig(BtcnfProblem.NotFound, "the pcff has no " + FileName, 0);
    }

    /// <summary>The state when the boot config is still a <c>~PSP</c> module of tag <paramref name="tag"/> and no key
    /// decrypted it.</summary>
    public static PspBootConfig EncryptedNoKey(uint tag)
    {
        string detail = string.Create(CultureInfo.InvariantCulture, $"{FileName} is ~PSP tag 0x{tag:X8} and no key decrypted it");
        return new PspBootConfig(BtcnfProblem.EncryptedNoKey, detail, tag);
    }

    /// <summary>The boot config still in its ~PSP envelope while the user's key of <paramref name="tag"/> is present:
    /// the decryption failed for <paramref name="why"/> (<see cref="PspModuleDecrypter"/>).</summary>
    public static PspBootConfig EncryptedKeyPresent(uint tag, string why)
    {
        string detail = string.Create(CultureInfo.InvariantCulture, $"{FileName} is ~PSP tag 0x{tag:X8}; the user's key of the tag is present but the decryption failed: {why}");
        return new PspBootConfig(BtcnfProblem.EncryptedKeyPresent, detail, tag);
    }

    /// <summary>The run level an apitype boots in, 0 for an unknown one.</summary>
    public static uint RunLevelOf(uint apitype)
    {
        foreach ((uint known, uint runLevel) in s_apitypes)
        {
            if (known == apitype)
            {
                return runLevel;
            }
        }

        return 0;
    }

    /// <summary>A run level's name ("umdemu", "pops"...), or its hex value.</summary>
    public static string RunLevelName(uint runLevel)
    {
        return runLevel switch
        {
            RunLevelVsh => "vsh",
            RunLevelGame => "game",
            RunLevelUpdater => "updater",
            RunLevelPops => "pops",
            RunLevelApp => "app",
            RunLevelUmdEmu => "umdemu",
            RunLevelMlnApp => "mlnapp",
            _ => string.Create(CultureInfo.InvariantCulture, $"0x{runLevel:X}"),
        };
    }

    /// <summary>Parses a decrypted boot config: the header, every mode (whose scanned entries must exist) and every
    /// module entry with its path. The first problem stops the parse.</summary>
    public static PspBootConfig Parse(ReadOnlySpan<byte> config)
    {
        return Parse(config, 0);
    }

    /// <summary>Parses a boot config decrypted from a <c>~PSP</c> module of <paramref name="tag"/> (the tag stays in
    /// the boot line).</summary>
    public static PspBootConfig Parse(ReadOnlySpan<byte> config, uint tag)
    {
        PspBootConfig boot = new(BtcnfProblem.None, "", tag);
        boot.ParseInto(config);
        return boot;
    }

    private void ParseInto(ReadOnlySpan<byte> config)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        if (config.Length < HeaderSize)
        {
            Fail(BtcnfProblem.Truncated, string.Create(inv, $"0x{config.Length:X} bytes, shorter than the 0x{HeaderSize:X}-byte header"));
            return;
        }

        uint signature = BinaryPrimitives.ReadUInt32LittleEndian(config);
        if (signature != Magic)
        {
            Fail(BtcnfProblem.BadMagic, string.Create(inv, $"signature 0x{signature:X8}, not 0x{Magic:X8}"));
            return;
        }

        Devkit = BinaryPrimitives.ReadUInt32LittleEndian(config[DevkitOffset..]);
        uint modeTable = BinaryPrimitives.ReadUInt32LittleEndian(config[ModeTableOffset..]);
        uint modeCount = BinaryPrimitives.ReadUInt32LittleEndian(config[ModeCountOffset..]);
        uint moduleTable = BinaryPrimitives.ReadUInt32LittleEndian(config[ModuleTableOffset..]);
        uint moduleCount = BinaryPrimitives.ReadUInt32LittleEndian(config[ModuleCountOffset..]);
        uint nameStart = BinaryPrimitives.ReadUInt32LittleEndian(config[NameStartOffset..]);
        uint nameEnd = BinaryPrimitives.ReadUInt32LittleEndian(config[NameEndOffset..]);
        if (nameStart > nameEnd || nameEnd > (uint)config.Length)
        {
            Fail(BtcnfProblem.Truncated, string.Create(inv, $"name table 0x{nameStart:X}..0x{nameEnd:X} is outside the file (0x{config.Length:X} bytes)"));
            return;
        }

        for (uint index = 0; index < moduleCount; index++)
        {
            ulong at = moduleTable + ((ulong)index * ModuleSize);
            if (at + ModuleSize > (ulong)config.Length)
            {
                Fail(BtcnfProblem.Truncated, string.Create(inv, $"module entry {index} at 0x{at:X} runs past the end of the file (0x{config.Length:X} bytes)"));
                return;
            }

            ReadOnlySpan<byte> entry = config.Slice((int)at, ModuleSize);
            uint pathOffset = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            ulong pathAt = (ulong)nameStart + pathOffset;
            if (pathAt >= nameEnd)
            {
                Fail(BtcnfProblem.Truncated, string.Create(inv, $"module entry {index}: path offset 0x{pathOffset:X} is past the name table (0x{nameEnd - nameStart:X} bytes)"));
                return;
            }

            ReadOnlySpan<byte> rest = config[(int)pathAt..(int)nameEnd];
            int terminator = rest.IndexOf((byte)0);
            if (terminator < 0)
            {
                Fail(BtcnfProblem.UnterminatedPath, string.Create(inv, $"module entry {index}: the path at 0x{pathAt:X} has no NUL before the end of the name table (0x{nameEnd:X})"));
                return;
            }

            string path = Encoding.Latin1.GetString(rest[..terminator]);
            ushort modes = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x08..]);
            _modules.Add(new BtcnfModule((int)index, path, modes, entry[0x0A], entry[0x0B]));
        }

        for (uint index = 0; index < modeCount; index++)
        {
            ulong at = modeTable + ((ulong)index * ModeSize);
            if (at + ModeSize > (ulong)config.Length)
            {
                Fail(BtcnfProblem.Truncated, string.Create(inv, $"mode {index} at 0x{at:X} runs past the end of the file (0x{config.Length:X} bytes)"));
                return;
            }

            ReadOnlySpan<byte> entry = config.Slice((int)at, ModeSize);
            ushort searchCount = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            ushort searchStart = BinaryPrimitives.ReadUInt16LittleEndian(entry[0x02..]);
            if (searchStart + searchCount > moduleCount)
            {
                Fail(BtcnfProblem.Truncated, string.Create(inv, $"mode {index} scans entries {searchStart}..{searchStart + searchCount - 1} of {moduleCount}"));
                return;
            }

            uint runLevel = BinaryPrimitives.ReadUInt32LittleEndian(entry[0x04..]);
            uint secondary = BinaryPrimitives.ReadUInt32LittleEndian(entry[0x08..]);
            _modes.Add(new BtcnfMode((int)index, searchCount, searchStart, runLevel, secondary));
        }
    }

    private void Fail(BtcnfProblem problem, string detail)
    {
        Problem = problem;
        Detail = detail;
        _modes.Clear();
        _modules.Clear();
    }

    /// <summary>The mode of <paramref name="apitype"/>'s run level and the module entries it scans whose mask has that
    /// run level, in table order (the reboot code's load order).</summary>
    public BtcnfSelection Select(uint apitype)
    {
        uint runLevel = RunLevelOf(apitype);
        if (Problem != BtcnfProblem.None)
        {
            return new BtcnfSelection(apitype, runLevel, null, [], Problem, Detail);
        }

        CultureInfo inv = CultureInfo.InvariantCulture;
        if (runLevel == 0)
        {
            return new BtcnfSelection(apitype, 0, null, [], BtcnfProblem.UnknownApitype,
                string.Create(inv, $"apitype 0x{apitype:X} is not a known PSP apitype"));
        }

        foreach (BtcnfMode mode in _modes)
        {
            if (mode.RunLevel != runLevel)
            {
                continue;
            }

            List<BtcnfModule> chosen = [];
            for (int i = mode.SearchStart; i < mode.SearchStart + mode.SearchCount; i++)
            {
                if ((_modules[i].Modes & runLevel) != 0)
                {
                    chosen.Add(_modules[i]);
                }
            }

            return new BtcnfSelection(apitype, runLevel, mode, chosen, BtcnfProblem.None, "");
        }

        return new BtcnfSelection(apitype, runLevel, null, [], BtcnfProblem.NoMode,
            string.Create(inv, $"no mode for run level {RunLevelName(runLevel)} (0x{runLevel:X2}) of apitype 0x{apitype:X} among {_modes.Count} modes"));
    }

    /// <summary>The problem's name in the F8 lines.</summary>
    public static string ProblemName(BtcnfProblem problem)
    {
        return problem switch
        {
            BtcnfProblem.None => "ok",
            BtcnfProblem.NoPcff => "no-pcff",
            BtcnfProblem.NotFound => "not-found",
            BtcnfProblem.EncryptedNoKey => "encrypted-no-key",
            BtcnfProblem.EncryptedKeyPresent => "encrypted-key-present",
            BtcnfProblem.BadMagic => "bad-magic",
            BtcnfProblem.Truncated => "truncated",
            BtcnfProblem.UnterminatedPath => "unterminated-path",
            BtcnfProblem.UnknownApitype => "unknown-apitype",
            BtcnfProblem.NoMode => "no-mode",
            _ => problem.ToString(),
        };
    }

    /// <summary>The F8 line (compat_core.txt): "btcnf: mode &lt;n&gt; (0x&lt;apitype&gt;): N modules [a, b, ... +k]", or
    /// "btcnf: no mode (0x&lt;apitype&gt;): &lt;result&gt;: &lt;detail&gt;".</summary>
    public static string DiagnosticLine(BtcnfSelection selection)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        if (selection.Mode is not { } mode)
        {
            return string.Create(inv, $"btcnf: no mode (0x{selection.Apitype:X}): {ProblemName(selection.Problem)}: {selection.Detail}");
        }

        StringBuilder text = new();
        text.Append(inv, $"btcnf: mode {mode.Index} (0x{selection.Apitype:X}): {selection.Modules.Count} modules [");
        int shown = Math.Min(selection.Modules.Count, ShortListLength);
        for (int i = 0; i < shown; i++)
        {
            if (i > 0)
            {
                text.Append(", ");
            }

            text.Append(selection.Modules[i].Path);
        }

        if (selection.Modules.Count > shown)
        {
            text.Append(inv, $", +{selection.Modules.Count - shown}");
        }

        return text.Append(']').ToString();
    }

    /// <summary>The open boot's line for this stage: "stage=btcnf module=/kd/pspbtcnf.bin tag=&lt;0x...|-&gt;
    /// result=&lt;ok|...&gt;" (the F8's "boot: open ..." and the log's "SceCompat: open boot: ...").</summary>
    public string BootStage(BtcnfSelection selection)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        string module = Problem is BtcnfProblem.NoPcff or BtcnfProblem.NotFound ? "-" : FileName;
        string tag = Tag != 0 ? string.Create(inv, $"0x{Tag:X8}") : "-";
        if (selection.Problem == BtcnfProblem.None)
        {
            return string.Create(inv, $"stage=btcnf module={module} tag={tag} result=ok mode={selection.Mode!.Value.Index} runlevel={RunLevelName(selection.RunLevel)} apitype=0x{selection.Apitype:X} modules={selection.Modules.Count}");
        }

        return $"stage=btcnf module={module} tag={tag} result={ProblemName(selection.Problem)} ({selection.Detail})";
    }
}
