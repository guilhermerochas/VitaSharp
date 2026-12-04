using System.Globalization;
using System.Text;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// Puts a module in the Allegrex's memory: its segments (a relocatable module at the lowest free address of the user
/// partition, a program at its own), the relocations, then the module info's export and import tables, whose functions
/// go to the <see cref="CompatLinker"/>. Any failure gives the memory back and answers the console's error.
/// </summary>
public sealed class CompatModuleLoader(CompatKernelMemory memory, CompatMemoryPartition partition, CompatLinker linker)
{
    /// <summary>The NID of module_start among a module's own (nameless) exports.</summary>
    public const uint ModuleStartNid = 0xD632ACDB;

    private const int RelocationNone = 0;
    private const int Relocation16 = 1;
    private const int Relocation32 = 2;
    private const int Relocation26 = 4;
    private const int RelocationHi16 = 5;
    private const int RelocationLo16 = 6;
    private const int RelocationGpRel16 = 7;

    // the module info: attributes, version, name[28], gp, then the export and import tables' limits
    private const uint ModuleInfoSize = 52;
    private const int ModuleNameLength = 28;

    // an export entry is 4 words, an import entry 5; each says its size in words
    private const uint ExportEntrySize = 16;
    private const uint ImportEntrySize = 20;

    /// <summary>An export (its address) or an import (its stub's address).</summary>
    private readonly record struct LinkedFunction(string Library, uint Nid, uint Address);

    /// <summary>Loads <paramref name="file"/> as module <paramref name="uid"/>; returns 0 and the module, or the error.</summary>
    public uint Load(ReadOnlySpan<byte> file, int uid, out CompatModule? module)
    {
        module = null;
        CompatElfFile elf = CompatElfFile.Read(file);
        if (elf.Problem != CompatElfProblem.None)
        {
            CompatLog.Warn($"compat kernel: module not loaded: {elf.Problem}");
            return elf.Problem is CompatElfProblem.Encrypted or CompatElfProblem.PackedRelocations
                ? CompatKernelError.UnsupportedPrxType
                : CompatKernelError.IllegalObject;
        }

        uint first = uint.MaxValue;
        ulong end = 0;
        foreach (CompatElfSegment segment in elf.Segments)
        {
            if (segment.Type == CompatElfFile.SegmentLoad)
            {
                first = Math.Min(first, segment.VirtualAddress);
                end = Math.Max(end, (ulong)segment.VirtualAddress + segment.MemorySize);
            }
        }

        if (end <= first || end > CompatKernelMemory.UserEnd)
        {
            return CompatKernelError.IllegalObject;
        }

        // a module's addresses start at 0: its load address is added to each
        uint size = (uint)end - (elf.Relocatable ? 0 : first);
        uint address = first;
        if (elf.Relocatable ? !partition.TryAllocate(size, high: false, CompatMemoryPartition.Granularity, out address) : !partition.TryAllocateAt(first, size))
        {
            return CompatKernelError.NoMemory;
        }

        uint result = Place(file, elf, uid, address, size, out module);
        if (CompatKernelError.IsError(result))
        {
            partition.Free(address / CompatMemoryPartition.Granularity * CompatMemoryPartition.Granularity);
        }

        return result;
    }

    private uint Place(ReadOnlySpan<byte> file, CompatElfFile elf, int uid, uint address, uint size, out CompatModule? module)
    {
        module = null;
        uint bias = elf.Relocatable ? address : 0;
        foreach (CompatElfSegment segment in elf.Segments)
        {
            if (segment.Type == CompatElfFile.SegmentLoad)
            {
                uint target = bias + segment.VirtualAddress;
                memory.Write(target, file.Slice((int)segment.FileOffset, (int)segment.FileSize));
                memory.Fill(target + segment.FileSize, 0, segment.MemorySize - segment.FileSize);
            }
        }

        if (!Relocate(elf, bias, address, size))
        {
            return CompatKernelError.IllegalObject;
        }

        // the module info's place is the first segment's "physical address": a file offset (the top bit says kernel)
        CompatElfSegment text = elf.Segments[0];
        uint info = bias + text.VirtualAddress + (text.PhysicalAddress & 0x7FFFFFFF) - text.FileOffset;
        if (!Inside(info, ModuleInfoSize, address, size) || (info & 3) != 0)
        {
            return CompatKernelError.IllegalObject;
        }

        Span<byte> nameBytes = stackalloc byte[ModuleNameLength];
        memory.Read(info + 4, nameBytes);
        int nameEnd = nameBytes.IndexOf((byte)0);
        string name = Encoding.ASCII.GetString(nameEnd < 0 ? nameBytes : nameBytes[..nameEnd]);
        uint exports = memory.Read32(info + 36);
        uint exportsEnd = memory.Read32(info + 40);
        uint imports = memory.Read32(info + 44);
        uint importsEnd = memory.Read32(info + 48);
        uint entry = bias + elf.Entry;
        List<LinkedFunction> exported = [];
        List<LinkedFunction> imported = [];
        if (!TablesInside(exports, exportsEnd, address, size) || !TablesInside(imports, importsEnd, address, size)
            || !ReadExports(exports, exportsEnd, exported, ref entry) || !ReadImports(name, imports, importsEnd, imported))
        {
            return CompatKernelError.IllegalLibrary;
        }

        // nothing is linked before both tables are whole: a refused module leaves no address behind
        foreach (LinkedFunction function in exported)
        {
            linker.AddExport(function.Library, function.Nid, function.Address);
        }

        foreach (LinkedFunction function in imported)
        {
            linker.LinkImport(name, function.Library, function.Nid, function.Address);
        }

        memory.CodeWritten(address, size);
        module = new CompatModule(uid, name, address, size, entry, memory.Read32(info + 32));
        return CompatKernelError.Ok;
    }

    private static bool Inside(uint address, uint length, uint start, uint size)
    {
        return address >= start && (ulong)address + length <= (ulong)start + size;
    }

    private static bool TablesInside(uint table, uint tableEnd, uint start, uint size)
    {
        return table == tableEnd || (tableEnd > table && (table & 3) == 0 && Inside(table, tableEnd - table, start, size));
    }

    /// <summary>Applies the relocations, each to the instruction or word as the file has it (a HI16 needs the LO16 that
    /// follows it before that one changes); false when one names a place outside the module.</summary>
    private bool Relocate(CompatElfFile elf, uint bias, uint start, uint size)
    {
        IReadOnlyList<CompatRelocation> relocations = elf.Relocations;
        uint[] originals = new uint[relocations.Count];
        for (int i = 0; i < relocations.Count; i++)
        {
            if (relocations[i].Type == RelocationNone)
            {
                continue;
            }

            uint place = PlaceOf(elf, bias, relocations[i]);
            if (!Inside(place, 4, start, size) || relocations[i].AddressSegment >= elf.Segments.Count)
            {
                CompatLog.Warn(string.Create(CultureInfo.InvariantCulture, $"compat kernel: relocation {i} (type {relocations[i].Type}) outside the module"));
                return false;
            }

            originals[i] = memory.ReadUnaligned32(place);
        }

        // the LO16 (or 16-bit relocation) that completes each HI16: the next one in the table
        int low = -1;
        for (int i = relocations.Count - 1; i >= 0; i--)
        {
            CompatRelocation relocation = relocations[i];
            uint original = originals[i];
            uint added = relocation.Type == RelocationNone ? 0 : bias + elf.Segments[relocation.AddressSegment].VirtualAddress;
            uint value;
            switch (relocation.Type)
            {
                case RelocationNone:
                case RelocationGpRel16:
                    continue;
                case Relocation16:
                case RelocationLo16:
                    low = i;
                    value = (original & 0xFFFF0000) | ((original + added) & 0xFFFF);
                    break;
                case Relocation32:
                    value = original + added;
                    break;
                case Relocation26:
                    value = (original & 0xFC000000) | ((original + (added >> 2)) & 0x03FFFFFF);
                    break;
                case RelocationHi16 when low >= 0:
                    // the low half is added as a signed number: the high half makes up for it
                    uint full = (original << 16) + (uint)(short)originals[low] + added;
                    value = (original & 0xFFFF0000) | ((full + 0x8000) >> 16);
                    break;
                default:
                    CompatLog.Warn(string.Create(CultureInfo.InvariantCulture, $"compat kernel: relocation {i} of type {relocation.Type} cannot be applied"));
                    return false;
            }

            memory.WriteUnaligned32(PlaceOf(elf, bias, relocation), value);
        }

        return true;
    }

    private static uint PlaceOf(CompatElfFile elf, uint bias, CompatRelocation relocation)
    {
        return relocation.OffsetSegment < elf.Segments.Count ? bias + elf.Segments[relocation.OffsetSegment].VirtualAddress + relocation.Offset : 0;
    }

    /// <summary>The export entries: the functions of a named library can be imported by other modules; the nameless
    /// entry holds the module's own, where module_start is the place it starts.</summary>
    private bool ReadExports(uint table, uint tableEnd, List<LinkedFunction> exported, ref uint entryPoint)
    {
        uint entry = table;
        while (entry + ExportEntrySize <= tableEnd)
        {
            uint nameAddress = memory.Read32(entry);
            uint entrySize = memory.Read8(entry + 8) * 4u;
            uint variables = memory.Read8(entry + 9);
            uint functions = memory.Read16(entry + 10);
            uint nids = memory.Read32(entry + 12);
            string? library = nameAddress == 0 ? "" : memory.ReadText(nameAddress);
            uint entries = functions + variables;
            if (entrySize < ExportEntrySize || library == null || (nids & 3) != 0 || !CompatKernelMemory.IsUser(nids, entries * 8))
            {
                return false;
            }

            for (uint i = 0; i < functions; i++)
            {
                uint nid = memory.Read32(nids + (i * 4));
                uint address = memory.Read32(nids + ((entries + i) * 4));
                if (nameAddress != 0)
                {
                    exported.Add(new LinkedFunction(library, nid, address));
                }
                else if (nid == ModuleStartNid)
                {
                    entryPoint = address;
                }
            }

            entry += entrySize;
        }

        return true;
    }

    /// <summary>The import entries: a library, its functions' NIDs and the two-instruction stubs the module calls.</summary>
    private bool ReadImports(string module, uint table, uint tableEnd, List<LinkedFunction> imported)
    {
        uint entry = table;
        while (entry + ImportEntrySize <= tableEnd)
        {
            string? library = memory.ReadText(memory.Read32(entry));
            uint entrySize = memory.Read8(entry + 8) * 4u;
            uint variables = memory.Read8(entry + 9);
            uint functions = memory.Read16(entry + 10);
            uint nids = memory.Read32(entry + 12);
            uint stubs = memory.Read32(entry + 16);
            if (entrySize < ImportEntrySize || library == null || ((nids | stubs) & 3) != 0
                || !CompatKernelMemory.IsUser(nids, functions * 4) || !CompatKernelMemory.IsUser(stubs, functions * 8))
            {
                return false;
            }

            if (variables != 0)
            {
                CompatLog.Warn($"compat kernel: {module} imports {variables} variables of {library}: not linked");
            }

            for (uint i = 0; i < functions; i++)
            {
                imported.Add(new LinkedFunction(library, memory.Read32(nids + (i * 4)), stubs + (i * 8)));
            }

            entry += entrySize;
        }

        return true;
    }
}
