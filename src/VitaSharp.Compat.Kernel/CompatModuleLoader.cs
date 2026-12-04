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
    /// <summary>The NIDs among a module's own (nameless) exports: module_start, module_stop and their threads'
    /// parameters.</summary>
    public const uint ModuleStartNid = 0xD632ACDB;
    public const uint ModuleStopNid = 0xCEE8593C;
    public const uint ModuleStartThreadNid = 0x0F7C276C;
    public const uint ModuleStopThreadNid = 0xCF0CC697;

    /// <summary>The thread parameters: how many words follow (3), priority, stack size, attributes.</summary>
    private const uint ThreadParametersSize = 16;

    /// <summary>The user and kernel mode bits of a thread's attributes are the kernel's to set.</summary>
    private const uint ThreadAttributesMask = 0x0FFFFFFF;

    /// <summary>An ELF without an entry point.</summary>
    private const uint NoEntry = 0xFFFFFFFF;

    // the module info: attributes, version, name[28], gp, then the export and import tables' limits
    private const uint ModuleInfoSize = 52;
    private const int ModuleNameLength = 28;

    // an export entry is 4 words, an import entry 5; each says its size in words
    private const uint ExportEntrySize = 16;
    private const uint ImportEntrySize = 20;

    /// <summary>An import entry with variables has their table's address after the stubs'.</summary>
    private const uint ImportEntryWithVariablesSize = 24;

    /// <summary>An imported variable is the address of the list of its places, then its NID; a place is a word, the
    /// relocation type over the address's bits 2..27, and 0 ends the list.</summary>
    private const uint ImportedVariableSize = 8;
    private const int PlaceTypeShift = 26;

    /// <summary>An export (its address) or an import (its stub's address).</summary>
    private readonly record struct LinkedSymbol(string Library, uint Nid, uint Address);

    /// <summary>What a module's two tables say.</summary>
    private sealed class ModuleTables
    {
        public List<LinkedSymbol> Exports { get; } = [];

        public List<LinkedSymbol> ExportedVariables { get; } = [];

        public List<LinkedSymbol> Imports { get; } = [];

        public List<CompatVariableImport> ImportedVariables { get; } = [];

        public uint Start { get; set; }

        public uint Stop { get; set; }

        public CompatThreadParameters StartThread { get; set; }

        public CompatThreadParameters StopThread { get; set; }
    }

    /// <summary>The last file that was not loaded and why; null when every one was.</summary>
    public string? LastRefused { get; internal set; }

    /// <summary>Loads a program file (a module, or the PBP that has it) as module <paramref name="uid"/>, a relocatable
    /// one at the low or the high end of the free memory; returns 0 and the module, or the error.</summary>
    public uint Load(ReadOnlySpan<byte> file, int uid, bool high, out CompatModule? module)
    {
        module = null;
        CompatProgramFile program = CompatProgramFile.Read(file);
        ReadOnlySpan<byte> moduleFile = file.Slice(program.Offset, program.Size);
        CompatElfFile? elf = program.Problem == CompatElfProblem.None ? CompatElfFile.Read(moduleFile) : null;
        CompatElfProblem problem = elf?.Problem ?? program.Problem;
        uint result = problem switch
        {
            CompatElfProblem.None => LoadModule(moduleFile, elf!, uid, high, program.Kind, out module),
            CompatElfProblem.Encrypted => CompatKernelError.UnsupportedPrxType,
            _ => CompatKernelError.IllegalObject,
        };
        if (CompatKernelError.IsError(result))
        {
            LastRefused = string.Create(CultureInfo.InvariantCulture, $"{program.Kind} file of {file.Length} bytes, {problem}, 0x{result:X8}");
            CompatLog.Warn($"compat kernel: module not loaded: {LastRefused}");
        }

        return result;
    }

    private uint LoadModule(ReadOnlySpan<byte> file, CompatElfFile elf, int uid, bool high, CompatProgramKind kind, out CompatModule? module)
    {
        module = null;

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
        if (elf.Relocatable ? !partition.TryAllocate(size, high, CompatMemoryPartition.Granularity, out address) : !partition.TryAllocateAt(first, size))
        {
            return CompatKernelError.NoMemory;
        }

        uint result = Place(file, elf, uid, address, size, kind, out module);
        if (CompatKernelError.IsError(result))
        {
            partition.Free(address / CompatMemoryPartition.Granularity * CompatMemoryPartition.Granularity);
        }

        return result;
    }

    private uint Place(ReadOnlySpan<byte> file, CompatElfFile elf, int uid, uint address, uint size, CompatProgramKind kind, out CompatModule? module)
    {
        module = null;
        uint bias = elf.Relocatable ? address : 0;
        List<CompatModuleSegment> segments = [];
        uint text = 0;
        uint data = 0;
        uint zeroed = 0;
        foreach (CompatElfSegment segment in elf.Segments)
        {
            if (segment.Type == CompatElfFile.SegmentLoad)
            {
                uint target = bias + segment.VirtualAddress;
                memory.Write(target, file.Slice((int)segment.FileOffset, (int)segment.FileSize));
                memory.Fill(target + segment.FileSize, 0, segment.MemorySize - segment.FileSize);
                segments.Add(new CompatModuleSegment(target, segment.MemorySize));
                text += segment.Executable ? segment.FileSize : 0;
                data += segment.Executable ? 0 : segment.FileSize;
                zeroed += segment.MemorySize - segment.FileSize;
            }
        }

        if (!Relocate(elf, bias, address, size))
        {
            return CompatKernelError.IllegalObject;
        }

        // the module info's place is the first segment's "physical address": a file offset (the top bit says kernel)
        CompatElfSegment first = elf.Segments[0];
        uint info = bias + first.VirtualAddress + (first.PhysicalAddress & 0x7FFFFFFF) - first.FileOffset;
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
        ModuleTables tables = new() { Start = elf.Entry == NoEntry ? 0 : bias + elf.Entry };
        if (!TablesInside(exports, exportsEnd, address, size) || !TablesInside(imports, importsEnd, address, size)
            || !ReadExports(exports, exportsEnd, tables) || !ReadImports(uid, name, imports, importsEnd, tables))
        {
            return CompatKernelError.IllegalLibrary;
        }

        // nothing is linked before both tables are whole: a refused module leaves no address behind
        tables.Exports.ForEach(function => linker.AddExport(uid, function.Library, function.Nid, function.Address));
        tables.ExportedVariables.ForEach(variable => linker.AddVariableExport(uid, variable.Library, variable.Nid, variable.Address));
        tables.Imports.ForEach(function => linker.LinkImport(uid, name, function.Library, function.Nid, function.Address));
        tables.ImportedVariables.ForEach(linker.LinkVariable);
        memory.CodeWritten(address, size);
        module = new CompatModule(uid, name, address, size, tables.Start, memory.Read32(info + 32))
        {
            StopEntry = tables.Stop,
            StartThread = tables.StartThread,
            StopThread = tables.StopThread,
            AttributesAndVersion = memory.Read32(info),
            Segments = segments,
            Sizes = (text, data, zeroed),
            RelocationCount = elf.Relocations.Count,
            File = kind,
        };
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
            if (relocations[i].Type == CompatRelocationType.None)
            {
                continue;
            }

            uint place = PlaceOf(elf, bias, relocations[i]);
            if (!Inside(place, 4, start, size) || relocations[i].AddressSegment >= elf.Segments.Count || elf.Segments[relocations[i].AddressSegment].Type != CompatElfFile.SegmentLoad)
            {
                CompatLog.Warn(string.Create(CultureInfo.InvariantCulture, $"compat kernel: relocation {i} (type {relocations[i].Type}) outside the module"));
                return false;
            }

            originals[i] = memory.ReadUnaligned32(place);
        }

        // the LO16 (or 16-bit relocation) that completes each HI16: the next one in the table
        uint? low = null;
        for (int i = relocations.Count - 1; i >= 0; i--)
        {
            CompatRelocation relocation = relocations[i];
            if (relocation.Type == CompatRelocationType.None)
            {
                continue;
            }

            if (CompatRelocation.IsLowHalf(relocation.Type))
            {
                low = originals[i];
            }

            uint added = bias + elf.Segments[relocation.AddressSegment].VirtualAddress;
            if (CompatRelocation.Apply(relocation.Type, originals[i], added, relocation.LowHalf ?? low) is not { } value)
            {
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

    /// <summary>The export entries: the functions and variables of a named library can be imported by other modules; the
    /// nameless entry holds the module's own.</summary>
    private bool ReadExports(uint table, uint tableEnd, ModuleTables tables)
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
            if (entrySize > ExportEntrySize && entry + ExportEntrySize + 2 <= tableEnd)
            {
                // a longer entry has room for more variables than a byte counts
                variables = Math.Max(variables, memory.Read16(entry + ExportEntrySize));
            }

            uint entries = functions + variables;
            if (entrySize < ExportEntrySize || library == null || (nids & 3) != 0 || (entries != 0 && !CompatKernelMemory.IsUser(nids, entries * 8)))
            {
                return false;
            }

            for (uint i = 0; i < entries; i++)
            {
                LinkedSymbol symbol = new(library, memory.Read32(nids + (i * 4)), memory.Read32(nids + ((entries + i) * 4)));
                if (nameAddress == 0)
                {
                    ReadOwnExport(symbol, tables);
                }
                else
                {
                    (i < functions ? tables.Exports : tables.ExportedVariables).Add(symbol);
                }
            }

            entry += entrySize;
        }

        return true;
    }

    private void ReadOwnExport(LinkedSymbol symbol, ModuleTables tables)
    {
        switch (symbol.Nid)
        {
            case ModuleStartNid:
                tables.Start = symbol.Address;
                break;
            case ModuleStopNid:
                tables.Stop = symbol.Address;
                break;
            case ModuleStartThreadNid:
                tables.StartThread = ReadThreadParameters(symbol.Address);
                break;
            case ModuleStopThreadNid:
                tables.StopThread = ReadThreadParameters(symbol.Address);
                break;
            default:
                break;
        }
    }

    private CompatThreadParameters ReadThreadParameters(uint address)
    {
        return (address & 3) != 0 || !CompatKernelMemory.IsUser(address, ThreadParametersSize) || memory.Read32(address) == 0
            ? default
            : new CompatThreadParameters((int)memory.Read32(address + 4), memory.Read32(address + 8), memory.Read32(address + 12) & ThreadAttributesMask);
    }

    /// <summary>The import entries: a library, its functions' NIDs and the two-instruction stubs the module calls, then
    /// its variables.</summary>
    private bool ReadImports(int uid, string module, uint table, uint tableEnd, ModuleTables tables)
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
                || (functions != 0 && (!CompatKernelMemory.IsUser(nids, functions * 4) || !CompatKernelMemory.IsUser(stubs, functions * 8))))
            {
                return false;
            }

            for (uint i = 0; i < functions; i++)
            {
                tables.Imports.Add(new LinkedSymbol(library, memory.Read32(nids + (i * 4)), stubs + (i * 8)));
            }

            if (variables != 0 && (entrySize < ImportEntryWithVariablesSize || entry + ImportEntryWithVariablesSize > tableEnd
                || !ReadImportedVariables(uid, module, library, memory.Read32(entry + ImportEntrySize), variables, tables)))
            {
                return false;
            }

            entry += entrySize;
        }

        return true;
    }

    private bool ReadImportedVariables(int uid, string module, string library, uint table, uint count, ModuleTables tables)
    {
        if ((table & 3) != 0 || !CompatKernelMemory.IsUser(table, count * ImportedVariableSize))
        {
            return false;
        }

        for (uint i = 0; i < count; i++)
        {
            uint list = memory.Read32(table + (i * ImportedVariableSize));
            uint nid = memory.Read32(table + (i * ImportedVariableSize) + 4);
            List<CompatVariableReference> references = [];
            while (true)
            {
                if ((list & 3) != 0 || !CompatKernelMemory.IsUser(list, 4))
                {
                    return false;
                }

                uint place = memory.Read32(list);
                if (place == 0)
                {
                    break;
                }

                // the address's bits 2..27: its top nibble is 0 for the user memory
                uint address = (place & ((1u << PlaceTypeShift) - 1)) << 2;
                if (!CompatKernelMemory.IsUser(address, 4))
                {
                    return false;
                }

                references.Add(new CompatVariableReference(address, (CompatRelocationType)(place >> PlaceTypeShift), memory.Read32(address)));
                list += 4;
            }

            tables.ImportedVariables.Add(new CompatVariableImport(uid, module, library, nid, references));
        }

        return true;
    }
}
