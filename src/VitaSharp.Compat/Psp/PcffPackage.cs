using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Compat.Psp;

/// <summary>What the reader found wrong with the package or one of its files (the first one decides the boot line).</summary>
public enum PcffProblem
{
    /// <summary>Nothing wrong.</summary>
    None,

    /// <summary>The package was not loaded (SceSblFwLoader failed) or was not read yet.</summary>
    NotLoaded,

    /// <summary>The first table entry's name is not a pointer into the package: there is no file table.</summary>
    NoTable,

    /// <summary>An entry's name or data is outside the loaded package, or the table runs past its end.</summary>
    Truncated,

    /// <summary>A file starts with <c>~PSP</c> but its header is shorter than the header or its sizes do not match.</summary>
    BadHeader,

    /// <summary>A <c>~PSP</c> module's tag is none of the tags the Vita's pcff is known to use.</summary>
    UnknownTag,
}

/// <summary>One file of the pcff table.</summary>
/// <param name="Index">The entry's index in the table.</param>
/// <param name="Name">The file's path in the PSP flash0 (as the table names it), "" when the name is unreadable.</param>
/// <param name="Address">The file's PSP address (in 0x8B000000..).</param>
/// <param name="Size">The file's size in the table.</param>
/// <param name="IsModule">The file starts with the <c>~PSP</c> magic.</param>
/// <param name="Tag">The <c>~PSP</c> header's tag word (+0xD0), 0 for a plain file.</param>
/// <param name="Attribute">The <c>~PSP</c> header's module attribute (+0x04).</param>
/// <param name="DecryptedSize">The <c>~PSP</c> header's decrypted (ELF) size (+0x28).</param>
/// <param name="Problem">What is wrong with this file.</param>
/// <param name="Detail">The problem in words (empty when none).</param>
public readonly record struct PcffFile(int Index, string Name, uint Address, uint Size, bool IsModule, uint Tag,
    ushort Attribute, uint DecryptedSize, PcffProblem Problem, string Detail);

/// <summary>
/// The Vita's PSP flash0 package (<c>vs0:app/NPXS10028/pcff.skprx</c>, SceSblPcffBin) as it lies in the compat core's
/// memory after <c>sceCompatInitEx</c>: at PSP 0x8B000000 a table of 12-byte entries {name pointer, data pointer,
/// size} (PSP addresses), ended by the first entry whose name is not a pointer into the package, then the names and
/// the files. The pcbc (the PSP "reboot" code) reads its files by name from this table (the compat layer's payloadex finds
/// it as <c>sceKernelBootLoadFile(BootFile{name, buffer, size})</c>). The PSP modules are <c>~PSP</c> files whose
/// 0x150-byte header is the PSP's PRX header (psdevwiki "PRX", uOFW/Jpcsp: attribute +0x04, name +0x0A (zeroed in the
/// pcff), decrypted size +0x28, file size +0x2C, tag +0xD0). This reads only: nothing is decrypted (docs/notes/psp-compat.md,
/// "Open boot").
/// </summary>
public sealed class PcffPackage
{
    /// <summary>The package's PSP address (bank 3 of the compat core).</summary>
    public const uint BaseAddress = 0x8B000000;

    /// <summary>The largest package SceCompat loads (CDRAM + 0x3000000 .. + 0x5000000).</summary>
    public const uint MaxSize = 0x2000000;

    /// <summary>One table entry's size.</summary>
    public const int EntrySize = 12;

    /// <summary>The <c>~PSP</c> header's size and fields.</summary>
    public const int HeaderSize = 0x150, AttributeOffset = 0x04, DecryptedSizeOffset = 0x28, FileSizeOffset = 0x2C, TagOffset = 0xD0;

    /// <summary>"~PSP" read as a little-endian word.</summary>
    public const uint PspMagic = 0x5053507E;

    /// <summary>The longest file name read (flash0 paths are short).</summary>
    private const int MaxNameLength = 256;

    /// <summary>A table bound well above the 187 files of FW 3.74's pcff.</summary>
    private const int MaxEntries = 4096;

    /// <summary>The problem lines the F8 lists at most.</summary>
    private const int MaxProblemLines = 8;

    /// <summary>
    /// The tags of the <c>~PSP</c> modules of the Vita's pcff (FW 3.74, read from the package's headers): the kernel
    /// (every module of the boot config, <c>pspbtcnf.bin</c> itself and the <c>kermit_*</c> drivers), the user/vsh
    /// libraries, and <c>/vsh/module/hvauth_r.prx</c> (the only one with a tag of the PSP's public list). The values
    /// are fixed by the firmware's files, which is why they are compared by value; the keys are not here (the first
    /// two are the pcbc's, see docs/notes/psp-compat.md).
    /// </summary>
    private static readonly (uint Tag, string Role)[] s_knownTags =
    [
        (0x4C94A1F0, "kernel"),
        (0x457B9AF0, "user"),
        (0x457B90F0, "vsh"),
    ];

    private readonly List<PcffFile> _files = [];

    private PcffPackage(int loadedSize, PcffProblem problem, string detail)
    {
        LoadedSize = loadedSize;
        Problem = problem;
        Detail = detail;
    }

    /// <summary>The package's loaded size.</summary>
    public int LoadedSize { get; }

    /// <summary>The package's files in table order.</summary>
    public IReadOnlyList<PcffFile> Files => _files;

    /// <summary>The <c>~PSP</c> files.</summary>
    public int Modules { get; private set; }

    /// <summary>The first problem: of the package, else of the first file with one.</summary>
    public PcffProblem Problem { get; private set; }

    /// <summary>The first problem in words.</summary>
    public string Detail { get; private set; }

    /// <summary>The file of the first problem (null for a problem of the package itself).</summary>
    public PcffFile? ProblemFile { get; private set; }

    /// <summary>The state before InitEx loaded the package, or when SceSblFwLoader failed with
    /// <paramref name="loaderError"/>.</summary>
    public static PcffPackage NotLoaded(int loaderError)
    {
        string detail = loaderError == 0
            ? "InitEx has not loaded it"
            : string.Create(CultureInfo.InvariantCulture, $"SceSblFwLoader failed (0x{loaderError:X8})");
        return new PcffPackage(0, PcffProblem.NotLoaded, detail);
    }

    /// <summary>The role of a known tag, null for an unknown one.</summary>
    public static string? TagRole(uint tag)
    {
        foreach ((uint known, string role) in s_knownTags)
        {
            if (known == tag)
            {
                return role;
            }
        }

        return null;
    }

    /// <summary>Reads the table and each file's <c>~PSP</c> header from the package as loaded (at most
    /// <see cref="MaxSize"/> bytes, starting at <see cref="BaseAddress"/>).</summary>
    public static PcffPackage Read(ReadOnlySpan<byte> image)
    {
        if (image.Length > MaxSize)
        {
            image = image[..(int)MaxSize];
        }

        PcffPackage package = new(image.Length, PcffProblem.None, "");
        CultureInfo inv = CultureInfo.InvariantCulture;
        for (int index = 0; index < MaxEntries; index++)
        {
            int entry = index * EntrySize;
            if (entry + EntrySize > image.Length)
            {
                string detail = string.Create(inv, $"entry {index}: the table runs past the end of the package (0x{image.Length:X} bytes)");
                package.SetPackageProblem(index == 0 ? PcffProblem.NoTable : PcffProblem.Truncated, detail);
                return package;
            }

            uint nameAddress = BinaryPrimitives.ReadUInt32LittleEndian(image[entry..]);
            uint dataAddress = BinaryPrimitives.ReadUInt32LittleEndian(image[(entry + 4)..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(image[(entry + 8)..]);
            if (nameAddress - BaseAddress >= MaxSize)
            {
                if (index == 0)
                {
                    package.SetPackageProblem(PcffProblem.NoTable, string.Create(inv, $"no file table at 0x{BaseAddress:X8} (first name pointer 0x{nameAddress:X8})"));
                }

                return package;
            }

            package.AddFile(image, index, nameAddress, dataAddress, size);
        }

        package.SetPackageProblem(PcffProblem.Truncated, string.Create(inv, $"more than {MaxEntries} table entries"));
        return package;
    }

    /// <summary>Why the table ended abnormally (null when it ended with its end entry).</summary>
    public string? TableDetail { get; private set; }

    private void SetPackageProblem(PcffProblem problem, string detail)
    {
        TableDetail = detail;
        if (Problem != PcffProblem.None)
        {
            return;
        }

        Problem = problem;
        Detail = detail;
        ProblemFile = null;
    }

    private void AddFile(ReadOnlySpan<byte> image, int index, uint nameAddress, uint dataAddress, uint size)
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        string name = ReadName(image, nameAddress - BaseAddress);
        PcffProblem problem = PcffProblem.None;
        string detail = "";
        bool isModule = false;
        uint tag = 0;
        ushort attribute = 0;
        uint decryptedSize = 0;
        ulong dataOffset = (ulong)dataAddress - BaseAddress;
        if (name.Length == 0)
        {
            problem = PcffProblem.Truncated;
            detail = string.Create(inv, $"name at 0x{nameAddress:X8} is outside the package or not terminated");
        }
        else if (dataAddress < BaseAddress || dataOffset + size > (ulong)image.Length)
        {
            problem = PcffProblem.Truncated;
            detail = string.Create(inv, $"data 0x{dataAddress:X8} + 0x{size:X} is past the end of the package (0x{BaseAddress + (uint)image.Length:X8})");
        }
        else if (size >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(image[(int)dataOffset..]) == PspMagic)
        {
            isModule = true;
            Modules++;
            ReadOnlySpan<byte> file = image.Slice((int)dataOffset, (int)size);
            if (size < HeaderSize)
            {
                problem = PcffProblem.BadHeader;
                detail = string.Create(inv, $"~PSP file of 0x{size:X} bytes, shorter than its 0x{HeaderSize:X}-byte header");
            }
            else
            {
                attribute = BinaryPrimitives.ReadUInt16LittleEndian(file[AttributeOffset..]);
                decryptedSize = BinaryPrimitives.ReadUInt32LittleEndian(file[DecryptedSizeOffset..]);
                uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(file[FileSizeOffset..]);
                tag = BinaryPrimitives.ReadUInt32LittleEndian(file[TagOffset..]);
                if (fileSize != size)
                {
                    problem = PcffProblem.BadHeader;
                    detail = string.Create(inv, $"~PSP header file size 0x{fileSize:X} differs from the table's 0x{size:X}");
                }
                else if (decryptedSize == 0)
                {
                    problem = PcffProblem.BadHeader;
                    detail = "~PSP header decrypted size is 0";
                }
                else if (TagRole(tag) == null)
                {
                    problem = PcffProblem.UnknownTag;
                    detail = string.Create(inv, $"unknown tag 0x{tag:X8}");
                }
            }
        }

        PcffFile pcffFile = new(index, name, dataAddress, size, isModule, tag, attribute, decryptedSize, problem, detail);
        _files.Add(pcffFile);
        if (problem != PcffProblem.None && Problem == PcffProblem.None)
        {
            Problem = problem;
            Detail = detail;
            ProblemFile = pcffFile;
        }
    }

    /// <summary>A NUL-terminated name at <paramref name="offset"/>; "" when it is outside the image or not terminated.</summary>
    private static string ReadName(ReadOnlySpan<byte> image, uint offset)
    {
        if (offset >= (uint)image.Length)
        {
            return "";
        }

        ReadOnlySpan<byte> rest = image[(int)offset..];
        int end = rest[..Math.Min(rest.Length, MaxNameLength)].IndexOf((byte)0);
        if (end <= 0)
        {
            return "";
        }

        return Encoding.Latin1.GetString(rest[..end]);
    }

    /// <summary>The tags of the <c>~PSP</c> modules with their counts, in first-seen order: "{0x4C94A1F0 kernel x71, ...}".</summary>
    public string TagSummary()
    {
        List<(uint Tag, int Count)> counts = [];
        foreach (PcffFile file in _files)
        {
            if (!file.IsModule || file.DecryptedSize == 0)
            {
                continue;
            }

            int at = counts.FindIndex(item => item.Tag == file.Tag);
            if (at < 0)
            {
                counts.Add((file.Tag, 1));
            }
            else
            {
                counts[at] = (file.Tag, counts[at].Count + 1);
            }
        }

        StringBuilder text = new("{");
        for (int i = 0; i < counts.Count; i++)
        {
            if (i > 0)
            {
                text.Append(", ");
            }

            text.Append(CultureInfo.InvariantCulture, $"0x{counts[i].Tag:X8} {TagRole(counts[i].Tag) ?? "unknown"} x{counts[i].Count}");
        }

        return text.Append('}').ToString();
    }

    /// <summary>The F8 lines (compat_core.txt): "pcff: N modules in M files, tags {...}", one line per file with a
    /// problem (at most <see cref="MaxProblemLines"/>), or why there is no table.</summary>
    public IReadOnlyList<string> DiagnosticLines()
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        List<string> lines = [];
        if (Problem is PcffProblem.NotLoaded or PcffProblem.NoTable)
        {
            lines.Add("pcff: not read: " + Detail);
            return lines;
        }

        lines.Add(string.Create(inv, $"pcff: {Modules} modules in {_files.Count} files (0x{LoadedSize:X} bytes), tags {TagSummary()}"));
        int problems = 0;
        foreach (PcffFile file in _files)
        {
            if (file.Problem == PcffProblem.None)
            {
                continue;
            }

            problems++;
            if (problems <= MaxProblemLines)
            {
                lines.Add(string.Create(inv, $"pcff problem: entry {file.Index} \"{file.Name}\" {ProblemName(file.Problem)}: {file.Detail}"));
            }
        }

        if (problems > MaxProblemLines)
        {
            lines.Add(string.Create(inv, $"pcff problem: {problems - MaxProblemLines} more"));
        }

        if (TableDetail != null)
        {
            lines.Add("pcff problem: table truncated: " + TableDetail);
        }

        return lines;
    }

    /// <summary>The open boot's line for this stage: "stage=pcff module=&lt;name|-&gt; tag=&lt;0x...|-&gt; result=&lt;ok|...&gt;"
    /// (the F8's "boot: open ..." and the log's "SceCompat: open boot: ...").</summary>
    public string BootStage()
    {
        CultureInfo inv = CultureInfo.InvariantCulture;
        if (Problem == PcffProblem.None)
        {
            return string.Create(inv, $"stage=pcff module=- tag=- result=ok files={_files.Count} modules={Modules}");
        }

        string module = ProblemFile is { } file && file.Name.Length > 0 ? file.Name : "-";
        string tag = ProblemFile is { IsModule: true, DecryptedSize: > 0 } tagged ? string.Create(inv, $"0x{tagged.Tag:X8}") : "-";
        return $"stage=pcff module={module} tag={tag} result={ProblemName(Problem)} ({Detail})";
    }

    /// <summary>The problem's name in the F8 lines.</summary>
    public static string ProblemName(PcffProblem problem)
    {
        return problem switch
        {
            PcffProblem.None => "ok",
            PcffProblem.NotLoaded => "not-loaded",
            PcffProblem.NoTable => "no-table",
            PcffProblem.Truncated => "truncated",
            PcffProblem.BadHeader => "bad-header",
            PcffProblem.UnknownTag => "unknown-tag",
            _ => problem.ToString(),
        };
    }
}
