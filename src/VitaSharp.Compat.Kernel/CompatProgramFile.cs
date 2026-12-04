using System.Buffers.Binary;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The kinds of program file the compat kernel takes.</summary>
public enum CompatProgramKind
{
    /// <summary>The module itself (PRX or ELF).</summary>
    Module,

    /// <summary>A PBP: the title's metadata, its module and its data in one file (EBOOT.PBP).</summary>
    Pbp,
}

/// <summary>
/// A program file as the memory card or the disc has it: the module itself, or a PBP, whose seventh part (DATA.PSP) is
/// the module. A PBP is a 40-byte header ("\0PBP", the version, the start of each of its eight parts) and the parts in
/// that order, each ending where the next starts.
/// </summary>
/// <param name="Kind">The container.</param>
/// <param name="Problem">Why there is no module in it.</param>
/// <param name="Offset">The module's first byte in the file.</param>
/// <param name="Size">The module's size.</param>
public readonly record struct CompatProgramFile(CompatProgramKind Kind, CompatElfProblem Problem, int Offset, int Size)
{
    public const int PbpHeaderSize = 0x28;

    /// <summary>The place of the module among a PBP's parts; DATA.PSAR comes after it.</summary>
    public const int PbpModulePart = 6;

    private const int PbpFirstPartField = 8;

    /// <summary>Finds the module of a program file.</summary>
    public static CompatProgramFile Read(ReadOnlySpan<byte> file)
    {
        if (!file.StartsWith("\0PBP"u8))
        {
            return new CompatProgramFile(CompatProgramKind.Module, CompatElfProblem.None, 0, file.Length);
        }

        if (file.Length < PbpHeaderSize)
        {
            return new CompatProgramFile(CompatProgramKind.Pbp, CompatElfProblem.Truncated, 0, 0);
        }

        uint start = BinaryPrimitives.ReadUInt32LittleEndian(file[(PbpFirstPartField + (PbpModulePart * 4))..]);
        uint end = BinaryPrimitives.ReadUInt32LittleEndian(file[(PbpFirstPartField + ((PbpModulePart + 1) * 4))..]);
        return start < PbpHeaderSize || start > end || end > file.Length
            ? new CompatProgramFile(CompatProgramKind.Pbp, CompatElfProblem.Truncated, 0, 0)
            : new CompatProgramFile(CompatProgramKind.Pbp, CompatElfProblem.None, (int)start, (int)(end - start));
    }
}
