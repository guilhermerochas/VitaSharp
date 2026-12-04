using System.Buffers.Binary;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>
/// The packed relocations of a module (a program header of type 0x700000A1): a stream of 16-bit commands, each an index
/// into a table of flags, a segment number, an index into a table of types and, in the bits left, a distance. A command
/// either moves the place (a segment and an offset in it) or moves on and relocates there. Field widths and both tables
/// come first; the tables' first byte is their size and counts as entry 0.
/// </summary>
internal ref struct CompatPackedRelocations(ReadOnlySpan<byte> data, int segmentIndex)
{
    private const int CommandBits = 16;

    /// <summary>The command relocates; else it only sets the place.</summary>
    private const int FlagRelocate = 0x01;

    // where the offset comes from: the command's own bits, those and 16 more, or a whole word
    private const int FlagOffsetMask = 0x06;
    private const int FlagOffsetInCommand = 0x00;
    private const int FlagOffsetLong = 0x02;
    private const int FlagOffsetWord = 0x04;

    // the low half of a HI16's address: none, the one of the HI16 just before, or the next 16 bits
    private const int FlagLowMask = 0x38;
    private const int FlagLowNone = 0x00;
    private const int FlagLowSame = 0x08;
    private const int FlagLowFollows = 0x10;

    private readonly ReadOnlySpan<byte> _data = data;
    private readonly int _segmentIndex = segmentIndex;
    private int _at;

    /// <summary>Adds the relocations to <paramref name="relocations"/>; false when the stream is not whole.</summary>
    public bool Read(List<CompatRelocation> relocations)
    {
        // two bytes nothing needs, then the widths
        if (_data.Length < 4)
        {
            return false;
        }

        int flagBits = _data[2];
        int typeBits = _data[3];
        int segmentBits = 1;
        while (1 << segmentBits < _segmentIndex)
        {
            segmentBits++;
        }

        _at = 4;
        int typeShift = flagBits + segmentBits;
        int offsetShift = typeShift + typeBits;
        if (offsetShift > CommandBits || !TryTable(out ReadOnlySpan<byte> flags) || !TryTable(out ReadOnlySpan<byte> types))
        {
            return false;
        }

        uint place = 0;
        int placeSegment = 0;
        uint low = 0;
        CompatRelocationType lastType = CompatRelocationType.None;

        // an odd byte at the end is padding
        while (_data.Length - _at >= 2)
        {
            TryHalf(out uint command);
            int flagIndex = Field(command, 0, flagBits);
            int segment = Field(command, flagBits, segmentBits);
            if (flagIndex >= flags.Length)
            {
                return false;
            }

            int flag = flags[flagIndex];
            if ((flag & FlagRelocate) == 0)
            {
                placeSegment = segment;
                place = 0;
                if ((flag & FlagOffsetMask) == FlagOffsetLong || !TryMove((int)(command >> typeShift), flag & FlagOffsetMask, ref place))
                {
                    return false;
                }

                continue;
            }

            int typeIndex = Field(command, typeShift, typeBits);
            if (typeIndex >= types.Length || TypeOf(types[typeIndex]) is not { } type
                || !TryMove((short)command >> offsetShift, flag & FlagOffsetMask, ref place) || !TryLow(flag & FlagLowMask, lastType, ref low))
            {
                return false;
            }

            relocations.Add(new CompatRelocation(place, type, placeSegment, segment, type == CompatRelocationType.High16 ? low : null));
            lastType = type;
        }

        return true;
    }

    /// <summary>The packed format has its own type numbers.</summary>
    private static CompatRelocationType? TypeOf(int packed)
    {
        return packed switch
        {
            0 => CompatRelocationType.None,
            1 or 5 => CompatRelocationType.Low16,
            2 => CompatRelocationType.Word32,
            3 => CompatRelocationType.Jump26,
            4 => CompatRelocationType.High16,
            6 => CompatRelocationType.JumpTo,
            7 => CompatRelocationType.JumpAndLinkTo,
            _ => null,
        };
    }

    private static int Field(uint command, int shift, int bits)
    {
        return (int)(command >> shift) & ((1 << bits) - 1);
    }

    private bool TryMove(int distance, int from, ref uint place)
    {
        switch (from)
        {
            case FlagOffsetInCommand:
                place += (uint)distance;
                return true;
            case FlagOffsetLong when TryHalf(out uint lowBits):
                place += ((uint)distance << 16) | lowBits;
                return true;
            case FlagOffsetWord:
                return TryWord(out place);
            default:
                return false;
        }
    }

    private bool TryLow(int from, CompatRelocationType lastType, ref uint low)
    {
        switch (from)
        {
            case FlagLowNone:
                low = 0;
                return true;
            case FlagLowSame:
                low = lastType == CompatRelocationType.High16 ? low : 0;
                return true;
            case FlagLowFollows:
                return TryHalf(out low);
            default:
                return false;
        }
    }

    private bool TryTable(out ReadOnlySpan<byte> table)
    {
        table = default;
        if (_at >= _data.Length || _data[_at] == 0 || _data.Length - _at < _data[_at])
        {
            return false;
        }

        table = _data.Slice(_at, _data[_at]);
        _at += table.Length;
        return true;
    }

    private bool TryHalf(out uint value)
    {
        value = 0;
        if (_data.Length - _at < 2)
        {
            return false;
        }

        value = BinaryPrimitives.ReadUInt16LittleEndian(_data[_at..]);
        _at += 2;
        return true;
    }

    private bool TryWord(out uint value)
    {
        value = 0;
        if (_data.Length - _at < 4)
        {
            return false;
        }

        value = BinaryPrimitives.ReadUInt32LittleEndian(_data[_at..]);
        _at += 4;
        return true;
    }
}
