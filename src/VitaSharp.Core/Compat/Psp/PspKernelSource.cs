using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>The emulator option "PSP kernel" (the Vita has no such setting): where the PSP kernel the compat core boots
/// comes from.</summary>
public enum PspKernelSetting
{
    /// <summary>The console's firmware when the user's file is there (a valid <c>pcbc.bin</c> or the key of tag
    /// 0x4C94A1F0), else the reimplementation. The default.</summary>
    Auto,

    /// <summary>Only the console's firmware, from the user's file; without it the core is not taken and the F8 says so
    /// (no silent fall back to the reimplementation).</summary>
    Firmware,

    /// <summary>Only VitaSharp's own PSP kernel boot (the open pcbc, docs/notes/psp-compat.md "Open boot"); the user's
    /// files are ignored.</summary>
    Reimplementation,
}

/// <summary>The PSP kernel source in use (the F8 line's source).</summary>
public enum PspKernelSourceKind
{
    /// <summary>The console's firmware: the user's decrypted pcbc and/or the key of the kernel modules' tag.</summary>
    Firmware,

    /// <summary>VitaSharp's own boot of the PSP kernel (the open pcbc).</summary>
    Reimplementation,

    /// <summary>Neither: the setting asks for the firmware and the user's file is missing or not valid.</summary>
    None,
}

/// <summary>What is wrong with the user's file (the reason's word).</summary>
public enum PspKernelFileProblem
{
    /// <summary>Nothing wrong.</summary>
    None,

    /// <summary>The file is not there.</summary>
    Missing,

    /// <summary>The file has no bytes.</summary>
    Empty,

    /// <summary>Larger than the pcbc slot of the window (0xA00000 bytes).</summary>
    TooLarge,

    /// <summary>The size is not a whole number of MIPS instructions.</summary>
    NotWordAligned,

    /// <summary>A container (SELF, ELF or ~PSP), not the decrypted image the core runs at 0x88600000.</summary>
    Container,

    /// <summary>The bytes look encrypted (more than 7.5 bits per byte): the skprx's inner layer, not the dump.</summary>
    Encrypted,

    /// <summary>The key file has no key of tag 0x4C94A1F0.</summary>
    NoTagKey,

    /// <summary>The tag key is not 16 or 0x90 bytes of hex.</summary>
    BadKey,
}

/// <summary>
/// The option "PSP kernel" resolved for one InitEx: which source boots the PSP kernel and why. Two sources:
/// (1) the console's firmware, from the user's own console, in a file of theirs (never in the repository, the policy
/// of <c>keys/kirk.txt</c>): the decrypted boot code <c>pcbc.bin</c> (the PSP 6.6x "reboot" code SceCompat places at
/// PSP 0x88600000; in <c>keys/pcbc.bin</c> of the data folder, or <c>os0:kd/pcbc.bin</c> where earlier versions read
/// it) and/or the key of the kernel modules' tag 0x4C94A1F0 (<c>keys/pspemu.txt</c>, line
/// <c>tag.4C94A1F0 = hex</c>); (2) VitaSharp's own boot (the open pcbc, still being written). The F8 line names the
/// source, the setting and the reason; it carries only presence, size and a short hash of the user's file, never its
/// bytes or the key.
/// </summary>
public sealed class PspKernelChoice
{
    /// <summary>The key file's name in the data folder's <c>keys</c> folder.</summary>
    public const string KeyFileName = "pspemu.txt";

    /// <summary>The boot code's file name in the data folder's <c>keys</c> folder.</summary>
    public const string PcbcFileName = "pcbc.bin";

    /// <summary>The tag of the PSP kernel modules and of pspbtcnf.bin in the pcff (docs/notes/psp-compat.md).</summary>
    public const uint KernelTag = 0x4C94A1F0;

    /// <summary>The pcbc slot's size in the window (SceCompat loads at most this much at PSP 0x88600000).</summary>
    public const int PcbcMaxSize = 0xA00000;

    /// <summary>The name of the tag key's line in the key file.</summary>
    public static readonly string KeyName = "tag." + KernelTag.ToString("X8", CultureInfo.InvariantCulture);

    /// <summary>Encrypted data is close to 8 bits per byte (the skprx's inner layer measured 7.99); code and tables
    /// are well below. Judged only on files of at least <see cref="EntropyMinimumLength"/> bytes.</summary>
    private const double EncryptedBitsPerByte = 7.5;

    private const int EntropyMinimumLength = 0x400;

    private PspKernelChoice(PspKernelSetting setting, PspKernelSourceKind source, string reason)
    {
        Setting = setting;
        Source = source;
        Reason = reason;
    }

    /// <summary>The setting the choice was made for.</summary>
    public PspKernelSetting Setting { get; }

    /// <summary>The source in use.</summary>
    public PspKernelSourceKind Source { get; }

    /// <summary>Why (the F8 line's reason).</summary>
    public string Reason { get; }

    /// <summary>The user's decrypted boot code when the source is the firmware and it is there.</summary>
    public byte[]? Pcbc { get; private set; }

    /// <summary>The user's key of tag 0x4C94A1F0 when the source is the firmware and it is there.</summary>
    public byte[]? TagKey { get; private set; }

    /// <summary>True when the setting asked for the firmware and it is not there (an error for the user).</summary>
    public bool IsError => Source == PspKernelSourceKind.None;

    /// <summary>The choice before any InitEx (the F8 line until the core is taken).</summary>
    public static PspKernelChoice NotChosen(PspKernelSetting setting)
    {
        return new PspKernelChoice(setting, PspKernelSourceKind.None, "InitEx has not run");
    }

    /// <summary>The setting's text (auto, firmware, reimplementation): the command line's and the F8's.</summary>
    public static string SettingName(PspKernelSetting setting)
    {
        return setting switch
        {
            PspKernelSetting.Firmware => "firmware",
            PspKernelSetting.Reimplementation => "reimplementation",
            _ => "auto",
        };
    }

    /// <summary>The setting of a text (auto, firmware, reimplementation; any case); null for anything else.</summary>
    public static PspKernelSetting? ParseSetting(string? text)
    {
        return text?.Trim().ToLowerInvariant() switch
        {
            "auto" => PspKernelSetting.Auto,
            "firmware" => PspKernelSetting.Firmware,
            "reimplementation" => PspKernelSetting.Reimplementation,
            _ => null,
        };
    }

    /// <summary>The source's text in the F8 line.</summary>
    public static string SourceName(PspKernelSourceKind source)
    {
        return source switch
        {
            PspKernelSourceKind.Firmware => "firmware",
            PspKernelSourceKind.Reimplementation => "reimplementation",
            _ => "none",
        };
    }

    /// <summary>The problem's word in the reason.</summary>
    public static string ProblemName(PspKernelFileProblem problem)
    {
        return problem switch
        {
            PspKernelFileProblem.None => "ok",
            PspKernelFileProblem.Missing => "missing",
            PspKernelFileProblem.Empty => "empty",
            PspKernelFileProblem.TooLarge => "too-large",
            PspKernelFileProblem.NotWordAligned => "not-word-aligned",
            PspKernelFileProblem.Container => "container",
            PspKernelFileProblem.Encrypted => "encrypted",
            PspKernelFileProblem.NoTagKey => "no-tag-key",
            PspKernelFileProblem.BadKey => "bad-key",
            _ => problem.ToString(),
        };
    }

    /// <summary>The folder of the user's key files for the data folder whose file system root is
    /// <paramref name="fsRoot"/> (the same <c>keys</c> folder as <see cref="KirkKeys"/>).</summary>
    public static string KeysFolder(string fsRoot)
    {
        string dataRoot = Path.GetDirectoryName(Path.GetFullPath(fsRoot)) ?? fsRoot;
        return Path.Combine(dataRoot, "keys");
    }

    /// <summary>The places the user's pcbc.bin is looked for, in order, each with the name the F8 shows (never the
    /// host path, which may hold the user's name): keys/pcbc.bin, then os0:kd/pcbc.bin (next to the firmware's
    /// pcbc.skprx, where SceSblFwLoader takes a decrypted image of a blob and earlier versions documented it).</summary>
    public static IReadOnlyList<(string Shown, string HostPath)> PcbcPlaces(string fsRoot, string keysFolder)
    {
        return
        [
            ("keys/" + PcbcFileName, Path.Combine(keysFolder, PcbcFileName)),
            (Io.FirmwareLayout.KernelModules.Guest(PcbcFileName), Io.FirmwareLayout.KernelModules.Host(fsRoot, PcbcFileName)),
        ];
    }

    /// <summary>Checks a decrypted pcbc image: raw MIPS code for PSP 0x88600000 (not empty, at most the slot, whole
    /// words, not a SELF/ELF/~PSP container, not ciphertext).</summary>
    public static PspKernelFileProblem CheckPcbc(ReadOnlySpan<byte> image)
    {
        if (image.Length == 0)
        {
            return PspKernelFileProblem.Empty;
        }

        if (image.Length > PcbcMaxSize)
        {
            return PspKernelFileProblem.TooLarge;
        }

        if (image.Length % 4 != 0)
        {
            return PspKernelFileProblem.NotWordAligned;
        }

        if (image.Length >= 4)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(image);

            // "SCE\0" (SELF), "\x7FELF", "~PSP": the magic words are fixed by the formats
            if (magic is 0x00454353 or 0x464C457F or 0x5053507E)
            {
                return PspKernelFileProblem.Container;
            }
        }

        if (image.Length >= EntropyMinimumLength && BitsPerByte(image) > EncryptedBitsPerByte)
        {
            return PspKernelFileProblem.Encrypted;
        }

        return PspKernelFileProblem.None;
    }

    /// <summary>The tag key in a key file's text ('#' comments, <c>name = hex</c> lines; the key is 16 or 0x90 bytes,
    /// the two sizes of the PSP's tag keys).</summary>
    public static PspKernelFileProblem ParseTagKey(string text, out byte[] key)
    {
        key = [];
        bool found = false;
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine;
            int comment = line.IndexOf('#');
            if (comment >= 0)
            {
                line = line[..comment];
            }

            int equals = line.IndexOf('=');
            if (equals <= 0 || !line[..equals].Trim().Equals(KeyName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            found = true;
            string hex = line[(equals + 1)..].Trim().Replace(" ", "", StringComparison.Ordinal);
            if (Util.HexText.TryDecode(hex, out byte[] decoded) && decoded.Length is 0x10 or 0x90)
            {
                key = decoded;
                return PspKernelFileProblem.None;
            }
        }

        return found ? PspKernelFileProblem.BadKey : PspKernelFileProblem.NoTagKey;
    }

    /// <summary>
    /// The choice for <paramref name="setting"/> with the user's files of the data folder whose file system root is
    /// <paramref name="fsRoot"/> and the keys folder <paramref name="keysFolder"/> (null: <see cref="KeysFolder"/>).
    /// Auto: the firmware when a valid pcbc.bin or tag key is there (an invalid one is named in the reason and the
    /// reimplementation runs); Firmware: the same files, an error (source none) without a valid one; Reimplementation:
    /// the user's files are not read.
    /// </summary>
    public static PspKernelChoice Resolve(PspKernelSetting setting, string fsRoot, string? keysFolder = null)
    {
        keysFolder ??= KeysFolder(fsRoot);
        if (setting == PspKernelSetting.Reimplementation)
        {
            bool present = PcbcPlaces(fsRoot, keysFolder).Any(place => File.Exists(place.HostPath)) || File.Exists(Path.Combine(keysFolder, KeyFileName));
            return new PspKernelChoice(setting, PspKernelSourceKind.Reimplementation,
                present ? "setting reimplementation: the user's pcbc.bin/tag key is ignored" : "setting reimplementation");
        }

        List<string> found = [];
        List<string> problems = [];
        byte[]? pcbc = null;
        foreach ((string shown, string hostPath) in PcbcPlaces(fsRoot, keysFolder))
        {
            if (!File.Exists(hostPath))
            {
                continue;
            }

            byte[] image = File.ReadAllBytes(hostPath);
            PspKernelFileProblem problem = CheckPcbc(image);
            if (problem != PspKernelFileProblem.None)
            {
                problems.Add(string.Create(CultureInfo.InvariantCulture, $"{shown} invalid: {ProblemName(problem)} (0x{image.Length:X} bytes, sha256 {ShortHash(image)})"));
                continue;
            }

            pcbc = image;
            found.Add(string.Create(CultureInfo.InvariantCulture, $"user pcbc.bin {shown} (0x{image.Length:X} bytes, sha256 {ShortHash(image)})"));
            break;
        }

        byte[]? tagKey = null;
        string keyPath = Path.Combine(keysFolder, KeyFileName);
        if (File.Exists(keyPath))
        {
            PspKernelFileProblem problem = ParseTagKey(File.ReadAllText(keyPath), out byte[] key);
            if (problem == PspKernelFileProblem.None)
            {
                tagKey = key;
                found.Add(string.Create(CultureInfo.InvariantCulture, $"user key {KeyName} keys/{KeyFileName} (0x{key.Length:X} bytes, sha256 {ShortHash(key)})"));
            }
            else
            {
                problems.Add($"keys/{KeyFileName} invalid: {ProblemName(problem)}");
            }
        }

        string problemText = problems.Count > 0 ? "; " + string.Join("; ", problems) : "";
        if (found.Count > 0)
        {
            return new PspKernelChoice(setting, PspKernelSourceKind.Firmware, string.Join(" + ", found) + problemText)
            {
                Pcbc = pcbc,
                TagKey = tagKey,
            };
        }

        string missing = problems.Count > 0
            ? string.Join("; ", problems)
            : $"no user pcbc.bin (keys/{PcbcFileName} or {Io.FirmwareLayout.KernelModules.Guest(PcbcFileName)}) or key {KeyName} (keys/{KeyFileName})";
        if (setting == PspKernelSetting.Firmware)
        {
            return new PspKernelChoice(setting, PspKernelSourceKind.None, "setting firmware but " + missing);
        }

        return new PspKernelChoice(setting, PspKernelSourceKind.Reimplementation, missing);
    }

    /// <summary>The F8 and log line: <c>psp kernel: source=&lt;firmware|reimplementation|none&gt;
    /// (setting=&lt;auto|firmware|reimplementation&gt;) reason=&lt;...&gt;</c>.</summary>
    public string DiagnosticLine()
    {
        return $"psp kernel: source={SourceName(Source)} (setting={SettingName(Setting)}) reason={Reason}";
    }

    /// <summary>The first 4 bytes of the SHA-256, in hex: enough to tell two files apart, nothing of the content.</summary>
    private static string ShortHash(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexStringLower(hash[..4]);
    }

    private static double BitsPerByte(ReadOnlySpan<byte> data)
    {
        Span<int> counts = stackalloc int[256];
        counts.Clear(); // stackalloc is not zeroed under SkipLocalsInit
        foreach (byte value in data)
        {
            counts[value]++;
        }

        double bits = 0;
        foreach (int count in counts)
        {
            if (count == 0)
            {
                continue;
            }

            double share = (double)count / data.Length;
            bits -= share * Math.Log2(share);
        }

        return bits;
    }
}
