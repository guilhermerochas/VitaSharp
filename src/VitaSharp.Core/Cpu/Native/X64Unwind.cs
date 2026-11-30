namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// The prologue of the x64 entry trampoline, as the Windows unwinder needs it: the offset just past each
/// <c>push</c> (in push order) with the pushed register's number, and the offset past the <c>sub rsp, frame</c>.
/// </summary>
public sealed class X64Prologue
{
    public required int[] PushEnds { get; init; }
    public required int[] PushRegisters { get; init; }
    public required int AllocEnd { get; init; }
    public required int FrameSize { get; init; }
}

/// <summary>
/// Windows x64 unwind data for the code arena (UNWIND_INFO, version 1, as documented in "x64 exception handling",
/// learn.microsoft.com/cpp/build/exception-handling-x64). Every generated block runs inside the frame the entry
/// trampoline builds (8 pushes and one stack allocation) and never moves rsp itself (callouts are <c>call</c>s whose
/// callee unwinds its own frame), so one function entry from the trampoline to the end of the arena, with the
/// trampoline's prologue, describes every instruction there: the same model as Dynarmic's
/// <c>exception_handler_windows.cpp</c> (one RUNTIME_FUNCTION for the whole buffer). The table is registered with
/// <c>RtlAddGrowableFunctionTable</c>, as CoreCLR does for its own JIT code, so profilers (ETW/PerfView, WPR,
/// Visual Studio), debuggers, WER, the crash log's call chain (<c>RtlVirtualUnwind</c>) and exception dispatch can
/// walk from a generated block to the managed caller of the trampoline instead of stopping (or reading garbage) there.
/// </summary>
public static class X64Unwind
{
    private const byte UwopPushNonvol = 0;
    private const byte UwopAllocLarge = 1;
    private const byte UwopAllocSmall = 2;

    /// <summary>Bytes of a RUNTIME_FUNCTION (BeginAddress, EndAddress, UnwindData: three RVAs).</summary>
    public const int RuntimeFunctionSize = 12;

    /// <summary>
    /// Writes the UNWIND_INFO of <paramref name="prologue"/> to <paramref name="destination"/> and returns its length
    /// (4-byte aligned; at most 4 + 2 * 12 bytes for 8 pushes and a 32-bit allocation).
    /// </summary>
    public static int WriteUnwindInfo(X64Prologue prologue, Span<byte> destination)
    {
        // unwind codes are listed in reverse prologue order: the allocation (last instruction) first
        Span<ushort> codes = stackalloc ushort[2 + 3 + prologue.PushEnds.Length];
        int count = 0;
        int frame = prologue.FrameSize;
        if (frame <= 0 || (frame & 7) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prologue), "the frame size must be a positive multiple of 8");
        }

        if (frame <= 128)
        {
            codes[count++] = Code(prologue.AllocEnd, UwopAllocSmall, (frame - 8) / 8);
        }
        else if (frame <= 512 * 1024 - 8)
        {
            codes[count++] = Code(prologue.AllocEnd, UwopAllocLarge, 0);
            codes[count++] = (ushort)(frame / 8);
        }
        else
        {
            codes[count++] = Code(prologue.AllocEnd, UwopAllocLarge, 1);
            codes[count++] = (ushort)frame;
            codes[count++] = (ushort)(frame >> 16);
        }

        for (int i = prologue.PushEnds.Length - 1; i >= 0; i--)
        {
            codes[count++] = Code(prologue.PushEnds[i], UwopPushNonvol, prologue.PushRegisters[i]);
        }

        int slots = (count + 1) & ~1; // the array is padded to an even number of slots (4-byte alignment)
        int length = 4 + 2 * slots;
        if (destination.Length < length)
        {
            throw new ArgumentException("the destination is too small for the unwind info", nameof(destination));
        }

        destination[..length].Clear();
        destination[0] = 1; // Version 1, no flags (no handler, no chained info)
        destination[1] = checked((byte)prologue.AllocEnd); // SizeOfProlog: the allocation is the last instruction
        destination[2] = (byte)count;
        destination[3] = 0; // no frame register
        for (int i = 0; i < count; i++)
        {
            destination[4 + 2 * i] = (byte)codes[i];
            destination[5 + 2 * i] = (byte)(codes[i] >> 8);
        }

        return length;
    }

    private static ushort Code(int offset, byte operation, int info)
    {
        return (ushort)(checked((byte)offset) | ((operation | (info << 4)) << 8));
    }

    /// <summary>Writes a RUNTIME_FUNCTION (three RVAs relative to the table's base).</summary>
    public static void WriteRuntimeFunction(Span<byte> destination, uint begin, uint end, uint unwindData)
    {
        BitConverter.TryWriteBytes(destination, begin);
        BitConverter.TryWriteBytes(destination[4..], end);
        BitConverter.TryWriteBytes(destination[8..], unwindData);
    }
}
