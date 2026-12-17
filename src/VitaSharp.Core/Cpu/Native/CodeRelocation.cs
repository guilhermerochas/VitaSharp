using System.Buffers.Binary;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>What a host address in ARM64 code is the address of.</summary>
public enum RelocationKind : ushort
{
    /// <summary>An address nobody named: the code cannot be used in another process.</summary>
    Unknown,
    /// <summary>The trampoline's way out to the dispatcher (<see cref="Arm64Emitter.Runtime.Epilogue"/>).</summary>
    Epilogue,
    /// <summary>The bridge to the interpreter's handlers and the HLE (<see cref="Arm64Emitter.Runtime.Callout"/>).</summary>
    Callout,
    /// <summary>A word of the block's link slots, <see cref="CodeRelocation.Index"/> words from their start.</summary>
    Slot,
    /// <summary>The start of the code arena (<see cref="Arm64Emitter.Runtime.CodeBase"/>).</summary>
    CodeBase,
    /// <summary>The exclusive monitor's table.</summary>
    ExclusiveTable,
}

/// <summary>The addresses of one process that relocated code gets.</summary>
public readonly record struct HostAddresses(ulong Epilogue, ulong Callout, ulong CodeBase, ulong ExclusiveTable, ulong Slots, int SlotWords);

/// <summary>
/// One host address in a block's ARM64 code: the byte offset of its 64-bit word in the literal pool and what it is the
/// address of. The emitter names every address when it asks for the literal; it is never found by its value, which can be
/// equal to a guest constant.
/// </summary>
public readonly record struct CodeRelocation(uint Offset, RelocationKind Kind, ushort Index)
{
    /// <summary>Writes the process's addresses into <paramref name="code"/>. False, with the code to be thrown away, when
    /// one of them is outside the code or is not known.</summary>
    public static bool Apply(Span<byte> code, ReadOnlySpan<CodeRelocation> relocations, in HostAddresses addresses)
    {
        foreach (CodeRelocation relocation in relocations)
        {
            if (!relocation.IsInside(code.Length) || (relocation.Kind == RelocationKind.Slot && relocation.Index >= addresses.SlotWords))
            {
                return false;
            }

            ulong address = relocation.Kind switch
            {
                RelocationKind.Epilogue => addresses.Epilogue,
                RelocationKind.Callout => addresses.Callout,
                RelocationKind.Slot => addresses.Slots == 0 ? 0 : addresses.Slots + (8UL * relocation.Index),
                RelocationKind.CodeBase => addresses.CodeBase,
                RelocationKind.ExclusiveTable => addresses.ExclusiveTable,
                _ => 0,
            };
            if (address == 0)
            {
                return false;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(code[(int)relocation.Offset..], address);
        }

        return true;
    }

    /// <summary>Takes this process's addresses out of <paramref name="code"/>; false when one of them is not known.</summary>
    public static bool Clear(Span<byte> code, ReadOnlySpan<CodeRelocation> relocations)
    {
        foreach (CodeRelocation relocation in relocations)
        {
            if (relocation.Kind == RelocationKind.Unknown || !relocation.IsInside(code.Length))
            {
                return false;
            }

            BinaryPrimitives.WriteUInt64LittleEndian(code[(int)relocation.Offset..], 0);
        }

        return true;
    }

    private bool IsInside(int codeBytes) => (Offset & 3) == 0 && (long)Offset + 8 <= codeBytes;
}
