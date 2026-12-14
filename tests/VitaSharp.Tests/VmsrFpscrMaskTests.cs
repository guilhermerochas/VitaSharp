using VitaSharp.Core.Cpu;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// VMSR to the FPSCR keeps only the bits the Cortex-A9's VFPv3 implements. The A9 has no trapped floating-point
/// exceptions, so the six exception enable bits (IDE 15, IXE 12, UFE 11, OFE 10, DZE 9, IOE 8) and the reserved bits
/// (19, 14:13, 6:5) read as zero whatever was written; a program that writes 0xFFFFFFFF and reads the register back
/// (a feature probe) must see what the console's CPU gives. The expected values come from the Unicorn (QEMU) Cortex-A9
/// of <see cref="CortexA9Reference"/>, not from a hard-coded mask. Every backend ends a block at VMSR and runs this one
/// handler (<see cref="Vfp.Vmsr"/>).
/// </summary>
[Collection("guest")]
public sealed unsafe class VmsrFpscrMaskTests
{
    private const uint Vmsr = 0xEEE10A10; // vmsr fpscr, r0
    private const uint VmrsR1 = 0xEEF11A10; // vmrs r1, fpscr
    private const uint CodeAddress = CortexA9Reference.CodeBase;

    /// <summary>Written values: everything set, nothing set, the Vita runtime's mode, short-vector fields, the enable
    /// bits alone, the reserved bits alone, and the bits that are kept.</summary>
    public static readonly TheoryData<uint, string> Written = new()
    {
        { 0xFFFFFFFF, "every bit" },
        { 0x00000000, "no bit" },
        { 0x03000000, "DN + FZ (the Vita runtime's mode)" },
        { 0x00370000, "STRIDE 3, LEN 8" },
        { 0x00009F00, "the exception enable bits" },
        { 0x00086060, "the reserved bits 19, 14:13, 6:5" },
        { 0xFC3700DF, "NZCV, QC, AHP, DN, FZ, RMode, STRIDE, LEN, IDC and the cumulative flags" },
        { 0x00001000, "IXE alone" },
        { 0x00008000, "IDE alone" },
    };

    private static uint ReferenceRead(uint written)
    {
        using var reference = new CortexA9Reference();
        byte[] code = BitConverter.GetBytes(Vmsr).Concat(BitConverter.GetBytes(VmrsR1)).ToArray();
        reference.WriteCode(CodeAddress, code);
        reference.Core[0] = written;
        reference.Fpscr = 0;
        Assert.Equal(CortexA9Reference.Outcome.Completed, reference.Run(CodeAddress, false, 2));
        return (uint)reference.Core[1];
    }

    private static uint HandlerRead(uint written)
    {
        CpuState* state = CpuState.Allocate();
        try
        {
            *state = default;
            state->R[0] = written;
            Vfp.Vmsr(state, Vmsr, CodeAddress);
            Vfp.Vmrs(state, VmrsR1, CodeAddress + 4);
            return state->R[1];
        }
        finally
        {
            CpuState.Free(state);
        }
    }

    [UnicornTheory]
    [MemberData(nameof(Written))]
    public void VmsrThenVmrsReadsWhatTheCortexA9Reads(uint written, string what)
    {
        Assert.True(ReferenceRead(written) == HandlerRead(written), $"{what}: wrote {written:X8}, the A9 reads {ReferenceRead(written):X8}, VitaSharp {HandlerRead(written):X8}");
    }

    [Fact]
    public void TheEnableBitsReadZeroAndTheShortVectorModeStillSwitches()
    {
        uint read = HandlerRead(0xFFFFFFFF);
        Assert.Equal(0u, read & 0x9F00u);
        Assert.Equal(0u, read & 0x86060u);
        // the bits a game's mode depends on stay: DN, FZ, rounding, STRIDE, LEN and the flags
        Assert.Equal(0xFC370000u, HandlerRead(0xFC370000));
        CpuState* state = CpuState.Allocate();
        try
        {
            *state = default;
            state->R[0] = 0x00010000; // LEN 2
            Vfp.Vmsr(state, Vmsr, CodeAddress);
            Assert.Equal(ExitReason.FpMode, state->Exit);
            Assert.Equal(0x00010000u, state->Fpscr);

            *state = default;
            state->R[0] = 0x00009F00; // only enable bits: nothing stored, no mode change
            Vfp.Vmsr(state, Vmsr, CodeAddress);
            Assert.Equal(ExitReason.None, state->Exit);
            Assert.Equal(0u, state->Fpscr);
        }
        finally
        {
            CpuState.Free(state);
        }
    }
}
