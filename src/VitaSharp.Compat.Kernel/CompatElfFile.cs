using System.Buffers.Binary;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A program header the loader uses.</summary>
public readonly record struct CompatElfSegment(uint Type, uint FileOffset, uint VirtualAddress, uint PhysicalAddress, uint FileSize, uint MemorySize);

/// <summary>One relocation: where (an offset in segment <see cref="OffsetSegment"/>), what kind, and the segment whose
/// load address is added.</summary>
public readonly record struct CompatRelocation(uint Offset, int Type, int OffsetSegment, int AddressSegment);

/// <summary>Why a file is not a module the compat kernel loads.</summary>
public enum CompatElfProblem
{
    None,

    /// <summary>An encrypted envelope (~PSP, ~SCE): the kernel has no keys.</summary>
    Encrypted,

    /// <summary>Not a little-endian 32-bit MIPS ELF of a module or program.</summary>
    NotModule,

    /// <summary>A header, segment or table runs past the file.</summary>
    Truncated,

    /// <summary>The packed relocations (type B), which are not read yet.</summary>
    PackedRelocations,
}

/// <summary>
/// The unencrypted ELF/PRX of an Allegrex module, read without touching memory: its segments and its relocations
/// (sections of type 0x700000A0, or the program headers of that type when there are no sections).
/// </summary>
public sealed class CompatElfFile
{
    public const uint SegmentLoad = 1;
    public const uint RelocationType = 0x700000A0;
    public const uint PackedRelocationType = 0x700000A1;

    /// <summary>e_type of a relocatable module (PRX); a fixed program is 2.</summary>
    public const ushort TypeRelocatable = 0xFFA0;

    private const ushort TypeFixed = 2;
    private const ushort MachineMips = 8;
    private const int HeaderSize = 0x34;
    private const int SegmentHeaderSize = 0x20;
    private const int SectionHeaderSize = 0x28;
    private const int RelocationSize = 8;

    private CompatElfFile(CompatElfProblem problem)
    {
        Problem = problem;
    }

    public CompatElfProblem Problem { get; private init; }

    public bool Relocatable { get; private init; }

    public uint Entry { get; private init; }

    public IReadOnlyList<CompatElfSegment> Segments { get; private init; } = [];

    public IReadOnlyList<CompatRelocation> Relocations { get; private init; } = [];

    /// <summary>Reads a module file; <see cref="Problem"/> says why it cannot be loaded.</summary>
    public static CompatElfFile Read(ReadOnlySpan<byte> file)
    {
        if (file.StartsWith("~PSP"u8) || file.StartsWith("~SCE"u8))
        {
            return new CompatElfFile(CompatElfProblem.Encrypted);
        }

        // ELF, 32-bit, little-endian
        if (file.Length < HeaderSize || !file.StartsWith("\u007FELF\u0001\u0001"u8) || U16(file, 0x12) != MachineMips)
        {
            return new CompatElfFile(CompatElfProblem.NotModule);
        }

        ushort type = U16(file, 0x10);
        if (type is not TypeRelocatable and not TypeFixed)
        {
            return new CompatElfFile(CompatElfProblem.NotModule);
        }

        List<CompatElfSegment> segments = [];
        if (!ReadSegments(file, segments))
        {
            return new CompatElfFile(CompatElfProblem.Truncated);
        }

        List<CompatRelocation> relocations = [];
        CompatElfProblem problem = type == TypeRelocatable ? ReadRelocations(file, segments, relocations) : CompatElfProblem.None;
        return new CompatElfFile(problem)
        {
            Relocatable = type == TypeRelocatable,
            Entry = U32(file, 0x18),
            Segments = segments,
            Relocations = relocations,
        };
    }

    private static bool ReadSegments(ReadOnlySpan<byte> file, List<CompatElfSegment> segments)
    {
        uint table = U32(file, 0x1C);
        int count = U16(file, 0x2C);
        if (U16(file, 0x2A) != SegmentHeaderSize || !Fits(file, table, (uint)count * SegmentHeaderSize))
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> header = file.Slice((int)table + (i * SegmentHeaderSize), SegmentHeaderSize);
            CompatElfSegment segment = new(U32(header, 0), U32(header, 4), U32(header, 8), U32(header, 12), U32(header, 16), U32(header, 20));
            if (!Fits(file, segment.FileOffset, segment.FileSize) || (segment.Type == SegmentLoad && segment.FileSize > segment.MemorySize))
            {
                return false;
            }

            segments.Add(segment);
        }

        return true;
    }

    private static CompatElfProblem ReadRelocations(ReadOnlySpan<byte> file, List<CompatElfSegment> segments, List<CompatRelocation> relocations)
    {
        int sections = U16(file, 0x30);
        if (sections == 0)
        {
            foreach (CompatElfSegment segment in segments)
            {
                if (segment.Type == PackedRelocationType)
                {
                    return CompatElfProblem.PackedRelocations;
                }

                if (segment.Type == RelocationType)
                {
                    ReadRelocationTable(file.Slice((int)segment.FileOffset, (int)segment.FileSize), relocations);
                }
            }

            return CompatElfProblem.None;
        }

        uint table = U32(file, 0x20);
        if (U16(file, 0x2E) != SectionHeaderSize || !Fits(file, table, (uint)sections * SectionHeaderSize))
        {
            return CompatElfProblem.Truncated;
        }

        for (int i = 0; i < sections; i++)
        {
            ReadOnlySpan<byte> header = file.Slice((int)table + (i * SectionHeaderSize), SectionHeaderSize);
            uint type = U32(header, 4);
            if (type == PackedRelocationType)
            {
                return CompatElfProblem.PackedRelocations;
            }

            if (type != RelocationType)
            {
                continue;
            }

            if (!Fits(file, U32(header, 16), U32(header, 20)))
            {
                return CompatElfProblem.Truncated;
            }

            ReadRelocationTable(file.Slice((int)U32(header, 16), (int)U32(header, 20)), relocations);
        }

        return CompatElfProblem.None;
    }

    private static void ReadRelocationTable(ReadOnlySpan<byte> table, List<CompatRelocation> relocations)
    {
        for (int at = 0; at + RelocationSize <= table.Length; at += RelocationSize)
        {
            relocations.Add(new CompatRelocation(U32(table, at), table[at + 4] & 0x0F, table[at + 5], table[at + 6]));
        }
    }

    private static bool Fits(ReadOnlySpan<byte> file, uint offset, uint length)
    {
        return (ulong)offset + length <= (ulong)file.Length;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes, int offset)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int offset)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    }
}
