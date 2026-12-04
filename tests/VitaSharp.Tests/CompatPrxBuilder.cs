using System.Buffers.Binary;
using System.Text;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Kernel;

namespace VitaSharp.Tests;

/// <summary>The Allegrex's memory up to the end of the user partition (32 MB at PSP physical 0x08000000).</summary>
public sealed class CompatRamBus : IAllegrexBus
{
    private const uint Base = 0x08000000;

    private readonly byte[] _ram = new byte[0x2000000];

    public Span<byte> Span(uint address, int length)
    {
        return _ram.AsSpan((int)(address - Base), length);
    }

    public byte Read8(uint address)
    {
        return _ram[address - Base];
    }

    public ushort Read16(uint address)
    {
        return BinaryPrimitives.ReadUInt16LittleEndian(_ram.AsSpan((int)(address - Base)));
    }

    public uint Read32(uint address)
    {
        return BinaryPrimitives.ReadUInt32LittleEndian(_ram.AsSpan((int)(address - Base)));
    }

    public void Write8(uint address, byte value)
    {
        _ram[address - Base] = value;
    }

    public void Write16(uint address, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(_ram.AsSpan((int)(address - Base)), value);
    }

    public void Write32(uint address, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_ram.AsSpan((int)(address - Base)), value);
    }
}

/// <summary>
/// Builds an unencrypted relocatable module (PRX) for the Allegrex in the test: instructions, text and data in one
/// segment, calls by library and function name (import stubs), addresses through relocations. Our own encoding of the
/// public format; no console's bytes.
/// </summary>
public sealed class CompatPrxBuilder(string name)
{
    public const uint EntryOffset = 0;

    private const int SegmentOffset = 0x100;
    private const int PbpHeaderSize = 0x28;
    private const int Relocation32 = 2;
    private const int Relocation26 = 4;
    private const int RelocationHi16 = 5;
    private const int RelocationLo16 = 6;

    private readonly List<byte> _bytes = [];
    private readonly Dictionary<string, uint> _labels = [];
    private readonly List<(uint Offset, int Type, string Label)> _fixes = [];
    private readonly List<(string Library, uint Nid)> _imports = [];
    private readonly List<(string Library, uint Nid, string Label, bool Variable)> _exports = [];
    private readonly List<(string Library, uint Nid, int Type, string Place)> _variables = [];

    /// <summary>The relocations are packed (type B, a program header) instead of a section's table.</summary>
    public bool Packed { get; init; }

    /// <summary>Packed relocations of the test's own instead of the module's.</summary>
    public byte[]? PackedStream { get; init; }

    /// <summary>Extra zeroed bytes after the file's part of the segment.</summary>
    public uint ZeroedSize { get; init; } = 0x40;

    public uint Size => (uint)_bytes.Count;

    /// <summary>The next instruction or data has this name.</summary>
    public CompatPrxBuilder Label(string label)
    {
        _labels[label] = Size;
        return this;
    }

    public uint OffsetOf(string label)
    {
        return _labels[label];
    }

    public CompatPrxBuilder Code(params uint[] words)
    {
        foreach (uint word in words)
        {
            _bytes.AddRange(BitConverter.GetBytes(word));
        }

        return this;
    }

    /// <summary>reg = the address of a label (lui + addiu).</summary>
    public CompatPrxBuilder Address(int register, string label)
    {
        _fixes.Add((Size, RelocationHi16, label));
        _fixes.Add((Size + 4, RelocationLo16, label));
        return Code(AllegrexAsm.Lui(register, 0), AllegrexAsm.Addiu(register, register, 0));
    }

    /// <summary>A word with the address of a label.</summary>
    public CompatPrxBuilder Pointer(string label)
    {
        _fixes.Add((Size, Relocation32, label));
        return Code(0);
    }

    /// <summary>reg = a constant.</summary>
    public CompatPrxBuilder Set(int register, uint value)
    {
        return Code(AllegrexAsm.Lui(register, (int)(value >> 16)), AllegrexAsm.Ori(register, register, (int)(value & 0xFFFF)));
    }

    /// <summary>Calls a library function by its name.</summary>
    public CompatPrxBuilder Call(string library, string function)
    {
        return Call(library, CompatLinker.NidOf(function));
    }

    /// <summary>Calls a library function by its NID (jal to its import stub).</summary>
    public CompatPrxBuilder Call(string library, uint nid)
    {
        if (!_imports.Contains((library, nid)))
        {
            _imports.Add((library, nid));
        }

        _fixes.Add((Size, Relocation26, StubLabel(library, nid)));
        return Code(0x0C000000, AllegrexAsm.Nop);
    }

    public CompatPrxBuilder Text(string label, string text)
    {
        return Data(label, Encoding.ASCII.GetBytes(text + "\0"));
    }

    public CompatPrxBuilder Data(string label, byte[] data)
    {
        Label(label);
        _bytes.AddRange(data);
        while (_bytes.Count % 4 != 0)
        {
            _bytes.Add(0);
        }

        return this;
    }

    /// <summary>Other modules may import this function.</summary>
    public CompatPrxBuilder Export(string library, string function, string label)
    {
        _exports.Add((library, CompatLinker.NidOf(function), label, false));
        return this;
    }

    /// <summary>Other modules may use this variable.</summary>
    public CompatPrxBuilder ExportVariable(string library, string variable, string label)
    {
        _exports.Add((library, CompatLinker.NidOf(variable), label, true));
        return this;
    }

    /// <summary>One of the module's own exports: module_start, module_stop or a thread's parameters.</summary>
    public CompatPrxBuilder ExportOwn(string function, string label, bool variable = false)
    {
        _exports.Add(("", CompatLinker.NidOf(function), label, variable));
        return this;
    }

    /// <summary>reg = the address of another module's variable, plus an offset.</summary>
    public CompatPrxBuilder VariableAddress(int register, string library, string variable, int offset = 0)
    {
        AddVariablePlace(library, variable, RelocationHi16);
        Code(AllegrexAsm.Lui(register, (offset + 0x8000) >> 16));
        AddVariablePlace(library, variable, RelocationLo16);
        return Code(AllegrexAsm.Addiu(register, register, offset));
    }

    /// <summary>A word with the address of another module's variable, plus an offset.</summary>
    public CompatPrxBuilder VariablePointer(string library, string variable, uint offset = 0)
    {
        AddVariablePlace(library, variable, Relocation32);
        return Code(offset);
    }

    /// <summary>A PBP (EBOOT.PBP) with a module and, around it, the other parts' bytes.</summary>
    public static byte[] Pbp(byte[] module)
    {
        byte[] metadata = "\0PSF"u8.ToArray();
        byte[] file = [.. new byte[PbpHeaderSize], .. metadata, .. module, .. "data"u8];
        "\0PBP"u8.CopyTo(file);
        U32(file, 4, 0x00010000);
        for (int part = 0; part < 8; part++)
        {
            int start = part switch
            {
                0 => PbpHeaderSize,
                < 7 => PbpHeaderSize + metadata.Length,
                _ => PbpHeaderSize + metadata.Length + module.Length,
            };
            U32(file, 8 + (part * 4), (uint)start);
        }

        return file;
    }

    public static string StubLabel(string library, uint nid)
    {
        return $"stub {library} {nid:X8}";
    }

    /// <summary>The table entry of an imported variable: the address of its places, its NID.</summary>
    public static string VariableTableLabel(string library, uint nid)
    {
        return $"table {library} {nid:X8}";
    }

    /// <summary>The module file.</summary>
    public byte[] Build()
    {
        foreach ((string library, uint nid) in _imports)
        {
            Label(StubLabel(library, nid)).Code(AllegrexAsm.RType(0x08, 0, AllegrexAsm.Ra, 0), AllegrexAsm.Nop);
            Data($"nid {library} {nid:X8}", BitConverter.GetBytes(nid));
            Text($"import {library} {nid:X8}", library);
        }

        string[] libraries = [.. _exports.Select(export => export.Library).Distinct()];
        foreach (string library in libraries)
        {
            Text($"export {library}", library).Label($"resident {library}");
            Code([.. ExportsOf(library).Select(export => export.Nid)]);
            ExportsOf(library).ForEach(export => Pointer(export.Label));
        }

        (string Library, uint Nid)[] variables = [.. _variables.Select(variable => (variable.Library, variable.Nid)).Distinct()];
        foreach ((string library, uint nid) in variables)
        {
            Label($"places {library} {nid:X8}");
            foreach ((string _, uint _, int type, string place) in _variables.Where(variable => (variable.Library, variable.Nid) == (library, nid)))
            {
                _fixes.Add((Size, Relocation26, place));
                Code((uint)type << 26);
            }

            Code(0).Text($"variable {library} {nid:X8}", library).Label(VariableTableLabel(library, nid)).Pointer($"places {library} {nid:X8}").Code(nid);
        }

        Label("exports");
        foreach (string library in libraries)
        {
            _ = library.Length == 0 ? Code(0) : Pointer($"export {library}");
            int variableCount = ExportsOf(library).Count(export => export.Variable);
            Code(0x40010000, (uint)(((ExportsOf(library).Count - variableCount) << 16) | (variableCount << 8) | 4)).Pointer($"resident {library}");
        }

        Label("exports end").Label("imports");
        foreach ((string library, uint nid) in _imports)
        {
            Pointer($"import {library} {nid:X8}").Code(0x40010000, 0x00010005).Pointer($"nid {library} {nid:X8}").Pointer(StubLabel(library, nid));
        }

        foreach ((string library, uint nid) in variables)
        {
            Pointer($"variable {library} {nid:X8}").Code(0x40010000, 0x00000106, 0, 0).Pointer(VariableTableLabel(library, nid));
        }

        Label("imports end");
        byte[] info = new byte[32];
        info[2] = 1;
        Encoding.ASCII.GetBytes(name).CopyTo(info, 4);
        Data("module info", info).Pointer("module info").Pointer("exports").Pointer("exports end").Pointer("imports").Pointer("imports end");
        return File();
    }

    /// <summary>A library's exports as the table has them: functions, then variables.</summary>
    private List<(string Library, uint Nid, string Label, bool Variable)> ExportsOf(string library)
    {
        return [.. _exports.Where(export => export.Library == library).OrderBy(export => export.Variable)];
    }

    private void AddVariablePlace(string library, string variable, int type)
    {
        string place = $"place {_variables.Count}";
        Label(place);
        _variables.Add((library, CompatLinker.NidOf(variable), type, place));
    }

    /// <summary>The packed form of the module's relocations, all in segment 0: 3 bits of flags, 1 of segment, 3 of type,
    /// 9 of distance.</summary>
    private byte[] PackRelocations(byte[] segment)
    {
        // the flags: 1 place, 2/3 relocate near/far, 4/5 the same with a low half behind; the types: 1 word, 2 jump,
        // 3 high half, 4 low half; then place 0
        List<byte> stream = [0, 0, 3, 3, 6, 0x00, 0x01, 0x03, 0x11, 0x13, 5, 2, 3, 4, 5, 1, 0];
        uint place = 0;
        foreach ((uint offset, int type, string _) in _fixes)
        {
            int distance = (int)(offset - place);
            bool near = distance is >= -256 and < 256;
            int packedType = type switch
            {
                Relocation32 => 1,
                Relocation26 => 2,
                RelocationHi16 => 3,
                _ => 4,
            };
            int flag = (near ? 2 : 3) + (type == RelocationHi16 ? 2 : 0);
            stream.AddRange(BitConverter.GetBytes((ushort)(((near ? distance : distance >> 16) << 7) | (packedType << 4) | flag)));
            if (!near)
            {
                stream.AddRange(BitConverter.GetBytes((ushort)distance));
            }

            if (type == RelocationHi16)
            {
                stream.AddRange(segment.AsSpan((int)offset + 4, 2));
            }

            place = offset;
        }

        return [.. stream];
    }

    /// <summary>The ELF around the segment: one load segment, then one relocation section or packed segment.</summary>
    private byte[] File()
    {
        byte[] segment = [.. _bytes];
        byte[] relocations = new byte[_fixes.Count * 8];
        for (int i = 0; i < _fixes.Count; i++)
        {
            (uint offset, int type, string label) = _fixes[i];
            Patch(segment.AsSpan((int)offset, 4), type, _labels[label]);
            BinaryPrimitives.WriteUInt32LittleEndian(relocations.AsSpan(i * 8), offset);
            relocations[(i * 8) + 4] = (byte)type;
        }

        bool packed = Packed || PackedStream != null;
        if (packed)
        {
            relocations = PackedStream ?? PackRelocations(segment);
        }

        int relocationOffset = SegmentOffset + segment.Length;
        int sectionOffset = relocationOffset + relocations.Length;
        byte[] file = new byte[sectionOffset + 0x28];
        "\u007FELF\u0001\u0001\u0001"u8.CopyTo(file);
        U16(file, 0x10, CompatElfFile.TypeRelocatable);
        U16(file, 0x12, 8);
        U32(file, 0x18, EntryOffset);
        U32(file, 0x1C, 0x34);
        U32(file, 0x20, packed ? 0 : (uint)sectionOffset);
        U16(file, 0x2A, 0x20);
        U16(file, 0x2C, packed ? (ushort)2 : (ushort)1);
        U16(file, 0x2E, 0x28);
        U16(file, 0x30, packed ? (ushort)0 : (ushort)1);

        // the program header: its "physical address" is the module info's place in the file
        U32(file, 0x34, CompatElfFile.SegmentLoad);
        U32(file, 0x38, SegmentOffset);
        U32(file, 0x40, SegmentOffset + _labels["module info"]);
        U32(file, 0x44, (uint)segment.Length);
        U32(file, 0x48, (uint)segment.Length + ZeroedSize);
        U32(file, 0x4C, 5);
        segment.CopyTo(file, SegmentOffset);
        relocations.CopyTo(file, relocationOffset);
        if (packed)
        {
            U32(file, 0x54, CompatElfFile.PackedRelocationType);
            U32(file, 0x58, (uint)relocationOffset);
            U32(file, 0x64, (uint)relocations.Length);
            return file;
        }

        U32(file, sectionOffset + 4, CompatElfFile.RelocationType);
        U32(file, sectionOffset + 16, (uint)relocationOffset);
        U32(file, sectionOffset + 20, (uint)relocations.Length);
        return file;
    }

    /// <summary>The label's offset in the module as the linker leaves it (the module at address 0).</summary>
    private static void Patch(Span<byte> word, int type, uint value)
    {
        uint original = BinaryPrimitives.ReadUInt32LittleEndian(word);
        uint patched = type switch
        {
            Relocation26 => original | (value >> 2),
            RelocationHi16 => original | ((value + 0x8000) >> 16),
            RelocationLo16 => original | (value & 0xFFFF),
            _ => value,
        };
        BinaryPrimitives.WriteUInt32LittleEndian(word, patched);
    }

    private static void U16(byte[] file, int offset, ushort value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(offset), value);
    }

    private static void U32(byte[] file, int offset, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(offset), value);
    }
}
