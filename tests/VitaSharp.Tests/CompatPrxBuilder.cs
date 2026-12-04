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
    private const int Relocation32 = 2;
    private const int Relocation26 = 4;
    private const int RelocationHi16 = 5;
    private const int RelocationLo16 = 6;

    private readonly List<byte> _bytes = [];
    private readonly Dictionary<string, uint> _labels = [];
    private readonly List<(uint Offset, int Type, string Label)> _fixes = [];
    private readonly List<(string Library, uint Nid)> _imports = [];
    private readonly List<(string Library, uint Nid, string Label)> _exports = [];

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
        _exports.Add((library, CompatLinker.NidOf(function), label));
        return this;
    }

    public static string StubLabel(string library, uint nid)
    {
        return $"stub {library} {nid:X8}";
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

        foreach ((string library, uint nid, string label) in _exports)
        {
            Text($"export {library} {nid:X8}", library);
            Label($"resident {library} {nid:X8}").Code(nid).Pointer(label);
        }

        Label("exports");
        foreach ((string library, uint nid, string _) in _exports)
        {
            Pointer($"export {library} {nid:X8}").Code(0x40010000, 0x00010004).Pointer($"resident {library} {nid:X8}");
        }

        Label("exports end").Label("imports");
        foreach ((string library, uint nid) in _imports)
        {
            Pointer($"import {library} {nid:X8}").Code(0x40010000, 0x00010005).Pointer($"nid {library} {nid:X8}").Pointer(StubLabel(library, nid));
        }

        Label("imports end");
        byte[] info = new byte[32];
        info[2] = 1;
        Encoding.ASCII.GetBytes(name).CopyTo(info, 4);
        Data("module info", info).Pointer("module info").Pointer("exports").Pointer("exports end").Pointer("imports").Pointer("imports end");
        return File();
    }

    /// <summary>The ELF around the segment: one load segment, one relocation section.</summary>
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

        int relocationOffset = SegmentOffset + segment.Length;
        int sectionOffset = relocationOffset + relocations.Length;
        byte[] file = new byte[sectionOffset + 0x28];
        "\u007FELF\u0001\u0001\u0001"u8.CopyTo(file);
        U16(file, 0x10, CompatElfFile.TypeRelocatable);
        U16(file, 0x12, 8);
        U32(file, 0x18, EntryOffset);
        U32(file, 0x1C, 0x34);
        U32(file, 0x20, (uint)sectionOffset);
        U16(file, 0x2A, 0x20);
        U16(file, 0x2C, 1);
        U16(file, 0x2E, 0x28);
        U16(file, 0x30, 1);

        // the program header: its "physical address" is the module info's place in the file
        U32(file, 0x34, CompatElfFile.SegmentLoad);
        U32(file, 0x38, SegmentOffset);
        U32(file, 0x40, SegmentOffset + _labels["module info"]);
        U32(file, 0x44, (uint)segment.Length);
        U32(file, 0x48, (uint)segment.Length + ZeroedSize);
        segment.CopyTo(file, SegmentOffset);
        relocations.CopyTo(file, relocationOffset);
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
