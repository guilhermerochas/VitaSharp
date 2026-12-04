namespace VitaSharp.Core.Compat.Kernel;

/// <summary>What a relocation changes; the first seven are the module format's own numbers.</summary>
public enum CompatRelocationType
{
    None = 0,

    /// <summary>The low 16 bits of an instruction.</summary>
    Half16 = 1,

    /// <summary>A whole word, at any address.</summary>
    Word32 = 2,

    /// <summary>A jump's target.</summary>
    Jump26 = 4,

    /// <summary>The high half of an address; the low half (<see cref="Low16"/>) is added to it as a signed number.</summary>
    High16 = 5,
    Low16 = 6,

    /// <summary>An offset from $gp: the same wherever the module is.</summary>
    GpRelative16 = 7,

    /// <summary>A target whose instruction becomes a <c>j</c> (packed relocations only).</summary>
    JumpTo = 0x10,

    /// <summary>A target whose instruction becomes a <c>jal</c> (packed relocations only).</summary>
    JumpAndLinkTo = 0x11,
}

/// <summary>One relocation of a module: where (an offset in segment <paramref name="OffsetSegment"/>), what kind, and the
/// segment whose load address is added.</summary>
/// <param name="LowHalf">A packed HI16's own low half; null: the next LO16 of the table has it.</param>
public readonly record struct CompatRelocation(uint Offset, CompatRelocationType Type, int OffsetSegment, int AddressSegment, uint? LowHalf = null)
{
    private const uint InstructionJump = 0x08000000;
    private const uint InstructionJumpAndLink = 0x0C000000;
    private const uint TargetMask = 0x03FFFFFF;

    /// <summary>The word <paramref name="original"/> with <paramref name="added"/> added to the address in it; null when
    /// the kind is unknown, or a high half comes without its low one.</summary>
    public static uint? Apply(CompatRelocationType type, uint original, uint added, uint? lowHalf)
    {
        uint target = (original + (added >> 2)) & TargetMask;
        switch (type)
        {
            case CompatRelocationType.None:
            case CompatRelocationType.GpRelative16:
                return original;
            case CompatRelocationType.Half16:
            case CompatRelocationType.Low16:
                return (original & 0xFFFF0000) | ((original + added) & 0xFFFF);
            case CompatRelocationType.Word32:
                return original + added;
            case CompatRelocationType.Jump26:
                return (original & ~TargetMask) | target;
            case CompatRelocationType.JumpTo:
                return InstructionJump | target;
            case CompatRelocationType.JumpAndLinkTo:
                return InstructionJumpAndLink | target;
            case CompatRelocationType.High16 when lowHalf is { } low:
                // the low half is added as a signed number: the high half makes up for it
                uint full = (original << 16) + (uint)(short)low + added;
                return (original & 0xFFFF0000) | ((full + 0x8000) >> 16);
            default:
                return null;
        }
    }

    /// <summary>True for the relocation that completes the high halves before it.</summary>
    public static bool IsLowHalf(CompatRelocationType type)
    {
        return type is CompatRelocationType.Half16 or CompatRelocationType.Low16;
    }
}
