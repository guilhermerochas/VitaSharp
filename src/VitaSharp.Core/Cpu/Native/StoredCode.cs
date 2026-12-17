using System.Buffers.Binary;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>Guest code outside a block that the block's translation read: where it starts and ends, its instruction set
/// and the fingerprint of its instructions (<see cref="BlockBuilder.FingerprintOf"/>).</summary>
public readonly record struct CodeDependency(uint Start, uint End, bool Thumb, ulong Fingerprint);

/// <summary>
/// A block's ARM64 code as <see cref="CodeStore"/> keeps it: the machine code with its exits unlinked and its host
/// addresses taken out, what says where those go (<see cref="CodeRelocation"/>), and the guest code it was made from. One
/// object is filled again for every block (one per thread).
/// </summary>
public sealed class StoredCode
{
    /// <summary>Bytes of a record before its lists: see <see cref="Write"/>.</summary>
    private const int HeaderBytes = 56;

    private const int ExitBytes = 4;
    private const int SiteBytes = 4;
    private const int RelocationBytes = 8;
    private const int FaultSiteBytes = 12;
    private const int DependencyBytes = 20;

    /// <summary>The longest code of one block that is kept.</summary>
    public const int MaxCodeBytes = 128 * 1024;

    public uint Start { get; set; }
    public uint End { get; set; }
    public bool Thumb { get; set; }

    /// <summary>The state of the process the code depends on (<see cref="CodeStore.ModeOf"/>).</summary>
    public byte Mode { get; set; }

    public int Instructions { get; set; }
    public ulong Fingerprint { get; set; }
    public bool UnloggedStores { get; set; }
    public int HotBytes { get; set; }
    public int InstructionBytes { get; set; }

    /// <summary>The guest addresses of the link slots' exits, in their order; bit 0: Thumb.</summary>
    public List<uint> Exits { get; } = [];

    /// <summary><see cref="Arm64Emitter.PatchSites"/>.</summary>
    public List<int> PatchSites { get; } = [];

    public List<CodeRelocation> Relocations { get; } = [];

    /// <summary><see cref="Arm64Emitter.FaultSites"/>.</summary>
    public List<(uint Start, uint End, uint Stub)> FaultSites { get; } = [];

    public List<CodeDependency> Dependencies { get; } = [];

    private byte[] _code = new byte[4096];
    private int _codeBytes;

    public Span<byte> Code => _code.AsSpan(0, _codeBytes);

    public void SetCode(ReadOnlySpan<byte> code)
    {
        if (_code.Length < code.Length)
        {
            _code = new byte[Math.Max(code.Length, 2 * _code.Length)];
        }

        code.CopyTo(_code);
        _codeBytes = code.Length;
    }

    public void ClearLists()
    {
        Exits.Clear();
        PatchSites.Clear();
        Relocations.Clear();
        FaultSites.Clear();
        Dependencies.Clear();
    }

    /// <summary>The bytes of <see cref="Write"/>; 0 when the block does not fit a record.</summary>
    public int RecordBytes
    {
        get
        {
            bool fits = _codeBytes is > 0 and <= MaxCodeBytes && Exits.Count <= ushort.MaxValue && PatchSites.Count <= ushort.MaxValue
                && Relocations.Count <= ushort.MaxValue && FaultSites.Count <= ushort.MaxValue && Dependencies.Count <= ushort.MaxValue;
            return fits ? RecordLength(Exits.Count, PatchSites.Count, Relocations.Count, FaultSites.Count, Dependencies.Count, _codeBytes) : 0;
        }
    }

    private static int RecordLength(int exits, int sites, int relocations, int faults, int dependencies, int codeBytes) =>
        HeaderBytes + (exits * ExitBytes) + (sites * SiteBytes) + (relocations * RelocationBytes) + (faults * FaultSiteBytes)
        + (dependencies * DependencyBytes) + codeBytes;

    /// <summary>Writes the record into <paramref name="record"/> (<see cref="RecordBytes"/> bytes, little endian).</summary>
    public void Write(Span<byte> record)
    {
        record[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(record, Start);
        BinaryPrimitives.WriteUInt32LittleEndian(record[4..], End);
        record[8] = Thumb ? (byte)1 : (byte)0;
        record[9] = Mode;
        record[10] = UnloggedStores ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(record[12..], Instructions);
        BinaryPrimitives.WriteUInt64LittleEndian(record[16..], Fingerprint);
        BinaryPrimitives.WriteInt32LittleEndian(record[24..], HotBytes);
        BinaryPrimitives.WriteInt32LittleEndian(record[28..], InstructionBytes);
        BinaryPrimitives.WriteInt32LittleEndian(record[32..], _codeBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(record[36..], (ushort)Exits.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(record[38..], (ushort)PatchSites.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(record[40..], (ushort)Relocations.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(record[42..], (ushort)FaultSites.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(record[44..], (ushort)Dependencies.Count);
        int at = HeaderBytes;
        foreach (uint exit in Exits)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record[at..], exit);
            at += ExitBytes;
        }

        foreach (int site in PatchSites)
        {
            BinaryPrimitives.WriteInt32LittleEndian(record[at..], site);
            at += SiteBytes;
        }

        foreach (CodeRelocation relocation in Relocations)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record[at..], relocation.Offset);
            BinaryPrimitives.WriteUInt16LittleEndian(record[(at + 4)..], (ushort)relocation.Kind);
            BinaryPrimitives.WriteUInt16LittleEndian(record[(at + 6)..], relocation.Index);
            at += RelocationBytes;
        }

        foreach ((uint start, uint end, uint stub) in FaultSites)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record[at..], start);
            BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 4)..], end);
            BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 8)..], stub);
            at += FaultSiteBytes;
        }

        foreach (CodeDependency dependency in Dependencies)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(record[at..], dependency.Start);
            BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 4)..], dependency.End);
            BinaryPrimitives.WriteUInt64LittleEndian(record[(at + 8)..], dependency.Fingerprint);
            BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 16)..], dependency.Thumb ? 1u : 0u);
            at += DependencyBytes;
        }

        Code.CopyTo(record[at..]);
    }

    /// <summary>Reads a record back. False when it is not one: its lengths do not add up, or an offset is outside the code.</summary>
    public bool Read(ReadOnlySpan<byte> record)
    {
        ClearLists();
        _codeBytes = 0;
        if (record.Length < HeaderBytes)
        {
            return false;
        }

        Start = BinaryPrimitives.ReadUInt32LittleEndian(record);
        End = BinaryPrimitives.ReadUInt32LittleEndian(record[4..]);
        Thumb = record[8] != 0;
        Mode = record[9];
        UnloggedStores = record[10] != 0;
        Instructions = BinaryPrimitives.ReadInt32LittleEndian(record[12..]);
        Fingerprint = BinaryPrimitives.ReadUInt64LittleEndian(record[16..]);
        HotBytes = BinaryPrimitives.ReadInt32LittleEndian(record[24..]);
        InstructionBytes = BinaryPrimitives.ReadInt32LittleEndian(record[28..]);
        int codeBytes = BinaryPrimitives.ReadInt32LittleEndian(record[32..]);
        int exits = BinaryPrimitives.ReadUInt16LittleEndian(record[36..]);
        int sites = BinaryPrimitives.ReadUInt16LittleEndian(record[38..]);
        int relocations = BinaryPrimitives.ReadUInt16LittleEndian(record[40..]);
        int faults = BinaryPrimitives.ReadUInt16LittleEndian(record[42..]);
        int dependencies = BinaryPrimitives.ReadUInt16LittleEndian(record[44..]);
        if (codeBytes is <= 0 or > MaxCodeBytes || (codeBytes & 3) != 0 || sites > exits
            || RecordLength(exits, sites, relocations, faults, dependencies, codeBytes) != record.Length
            || InstructionBytes <= 0 || InstructionBytes > codeBytes || HotBytes < 0 || HotBytes > InstructionBytes)
        {
            return false;
        }

        int at = HeaderBytes;
        for (int i = 0; i < exits; i++)
        {
            Exits.Add(BinaryPrimitives.ReadUInt32LittleEndian(record[at..]));
            at += ExitBytes;
        }

        bool inside = true;
        for (int i = 0; i < sites; i++)
        {
            int site = BinaryPrimitives.ReadInt32LittleEndian(record[at..]);
            inside &= site >= -1 && site < InstructionBytes;
            PatchSites.Add(site);
            at += SiteBytes;
        }

        for (int i = 0; i < relocations; i++)
        {
            Relocations.Add(new CodeRelocation(BinaryPrimitives.ReadUInt32LittleEndian(record[at..]),
                (RelocationKind)BinaryPrimitives.ReadUInt16LittleEndian(record[(at + 4)..]),
                BinaryPrimitives.ReadUInt16LittleEndian(record[(at + 6)..])));
            at += RelocationBytes;
        }

        for (int i = 0; i < faults; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(record[at..]);
            uint end = BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 4)..]);
            uint stub = BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 8)..]);
            inside &= start < end && end <= (uint)InstructionBytes && stub < (uint)InstructionBytes;
            FaultSites.Add((start, end, stub));
            at += FaultSiteBytes;
        }

        for (int i = 0; i < dependencies; i++)
        {
            Dependencies.Add(new CodeDependency(BinaryPrimitives.ReadUInt32LittleEndian(record[at..]),
                BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 4)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(record[(at + 16)..]) != 0,
                BinaryPrimitives.ReadUInt64LittleEndian(record[(at + 8)..])));
            at += DependencyBytes;
        }

        SetCode(record[at..]);
        return inside;
    }
}
