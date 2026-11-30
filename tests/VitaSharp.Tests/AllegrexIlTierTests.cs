using System.Reflection;
using VitaSharp.Core.Compat.Allegrex;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>
/// The IL tier keeps the interpreter's behaviour: a hot loop compiles and ends with the same state, a misaligned
/// access inside compiled code raises its address error at the exact PC, an interrupt a store raises is taken at the
/// next instruction, and every other Allegrex test passes again with the tier forced on (every compilable block
/// compiled at its first run).
/// </summary>
public sealed class AllegrexIlTierTests
{
    private const uint Base = AllegrexRig.CodeBase;

    private static uint[] Loop()
    {
        // t0 += t1; t2 ^= t0; t1 += 1; lw/sw through a0; bne t1, a1, start; slot: addu v0, v0, t0
        return
        [
            Addu(T0, T0, T1),
            RType(0x26, T2, T2, T0),
            Addiu(T1, T1, 1),
            Lw(V1, A0, 0),
            Addu(V1, V1, T2),
            Sw(V1, A0, 0),
            Bne(T1, A1, -7),
            Addu(V0, V0, T0),
            Nop,
        ];
    }

    private static AllegrexRig RunLoop(long hotInstructions, out int compiled)
    {
        using IDisposable tier = AllegrexCore.ForceIlTier(hotInstructions);
        AllegrexRig rig = new(Loop());
        rig[A0] = Base + 0x3000;
        rig[A1] = 5000;
        rig.Core.Run(5000 * 7);
        compiled = rig.Core.CompiledBlocks;
        return rig;
    }

    [Fact]
    public void AHotLoopCompilesAndEndsWithTheInterpretersState()
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig interpreted = RunLoop(long.MaxValue, out int none);
        AllegrexRig compiled = RunLoop(0, out int blocks);
        Assert.Equal(0, none);
        Assert.True(blocks > 0);
        for (int register = 0; register < 32; register++)
        {
            Assert.Equal(interpreted[register], compiled[register]);
        }

        Assert.Equal(interpreted.Core.Pc, compiled.Core.Pc);
        Assert.Equal(interpreted.Bus.Read32(Base + 0x3000), compiled.Bus.Read32(Base + 0x3000));
    }

    /// <summary>The F8 capture's IL statistics: a loop the tier takes runs its instructions in compiled code; a hot
    /// block with an instruction it does not take (lwc1, then mfc1) is counted with that instruction as its first
    /// blocker, by primary opcode (or SPECIAL function), each kind once, most frequent first (the list is built in a
    /// stackalloc'd span the module does not zero: SkipLocalsInit).</summary>
    [Fact]
    public void TheTierCountsItsInstructionsAndTheBlockersOfHotBlocks()
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig compiled = RunLoop(0, out _);
        Assert.True(compiled.Core.IlInstructions > compiled.Core.ExecutedInstructions / 2);
        Assert.Equal(0, compiled.Core.IlRejectedBlocks);
        Assert.Equal("none", compiled.Core.IlBlockerSummary(4));

        using IDisposable tier = AllegrexCore.ForceIlTier(0);
        uint lwc1 = (0x31u << 26) | ((uint)A0 << 21) | (3u << 16);
        uint mfc1 = (0x11u << 26) | (3u << 11) | ((uint)V1 << 16);
        AllegrexRig rig = new(lwc1, Addiu(T1, T1, 1), Bne(T1, A1, -3), Nop, mfc1, Addiu(T2, T2, 1), Bne(T2, A1, -3), Nop, Nop);
        rig[A0] = Base + 0x3000;
        rig[A1] = 100;
        rig.Core.Run(800);
        Assert.Equal(0L, rig.Core.IlInstructions);
        Assert.Equal(2, rig.Core.IlRejectedBlocks);
        Assert.Equal("op 0x11 x1, op 0x31 x1", rig.Core.IlBlockerSummary(4));
        Assert.Equal("op 0x11 x1", rig.Core.IlBlockerSummary(1));
    }

    /// <summary>
    /// A two-block loop with FPU and VFPU arithmetic (one region: the blocks jump to each other in compiled code),
    /// with the Count/Compare timer interrupt arriving inside it, and optionally the inexact exception enabled.
    /// </summary>
    private static AllegrexRig RunFloatLoop(long hotInstructions, bool trapInexact, out int compiled)
    {
        uint addS = 0x46000000u | (1u << 16) | (0u << 11) | (2u << 6);   // add.s f2, f0, f1
        uint mulS = 0x46000002u | (1u << 16) | (2u << 11) | (0u << 6);   // mul.s f0, f2, f1
        uint vadd = 0x60000000u | (2u << 16) | (1u << 8) | 0u | 0x8080u; // vadd.q C000, C010, C020
        uint vmul = 0x64000000u | (2u << 16) | (0u << 8) | 1u | 0x8080u; // vmul.q C010, C000, C020
        uint vdot = 0x64800000u | (1u << 16) | (0u << 8) | 3u | 0x8080u; // vdot.q S030, C000, C010
        uint jump = (0x02u << 26) | ((Base >> 2) & 0x03FFFFFF);
        using IDisposable tier = AllegrexCore.ForceIlTier(hotInstructions);
        AllegrexRig rig = new(addS, vadd, Beq(T0, Zero, 3), Addiu(T1, T1, 1), Nop, Nop, mulS, vdot, jump, vmul);
        rig.Core.Fpr[0] = BitConverter.SingleToUInt32Bits(1.5f);
        rig.Core.Fpr[1] = BitConverter.SingleToUInt32Bits(1.0001f);
        for (int i = 0; i < 128; i++)
        {
            rig.Core.WriteVfpuRegister(i, BitConverter.SingleToUInt32Bits(0.25f + (i * 0.125f)));
        }

        rig.Core.Fcr31 = trapInexact ? 0x80u : 0u;
        rig.Core.Status = AllegrexCore.StatusIe | AllegrexCore.CauseTimerInterrupt;
        rig.Core.WriteCop0(AllegrexCore.Cop0Compare, 1003);
        rig.Core.Run(500);
        rig.Core.Run(1000);
        compiled = rig.Core.CompiledBlocks;
        return rig;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFloatLoopRegionEndsWithTheInterpretersState(bool trapInexact)
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig interpreted = RunFloatLoop(long.MaxValue, trapInexact, out _);
        AllegrexRig compiled = RunFloatLoop(0, trapInexact, out int regions);
        Assert.True(regions > 0);
        for (int register = 0; register < 32; register++)
        {
            Assert.Equal(interpreted[register], compiled[register]);
            Assert.Equal(interpreted.Core.Fpr[register], compiled.Core.Fpr[register]);
        }

        for (int register = 0; register < 128; register++)
        {
            Assert.Equal(interpreted.Core.ReadVfpuRegister(register), compiled.Core.ReadVfpuRegister(register));
        }

        Assert.Equal(interpreted.Core.Fcr31, compiled.Core.Fcr31);
        Assert.Equal(interpreted.Core.Pc, compiled.Core.Pc);
        Assert.Equal(interpreted.Core.Epc, compiled.Core.Epc);
        Assert.Equal(interpreted.Core.Cause, compiled.Core.Cause);
        Assert.Equal(interpreted.Core.ReadCop0(AllegrexCore.Cop0Count), compiled.Core.ReadCop0(AllegrexCore.Cop0Count));
    }

    [Fact]
    public void AMisalignedLoadInCompiledCodeRaisesAtItsPc()
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        using IDisposable tier = AllegrexCore.ForceIlTier();
        AllegrexRig rig = new(Addiu(T0, T0, 1), Lw(V1, A0, 2), Addiu(T0, T0, 1), Bne(T0, Zero, -4), Nop);
        rig[A0] = Base + 0x3000;

        // the whole block's budget, so the compiled code runs: it leaves at the load, the decoder raises the error,
        // and the remaining three instructions run at the (empty) exception vector
        rig.Core.Run(5);
        Assert.Equal(AllegrexRig.ExceptionBase + 12, rig.Core.Pc);
        Assert.Equal(Base + 4, rig.Core.Epc);
        Assert.Equal(1u, rig[T0]);
        Assert.True(rig.Core.CompiledBlocks >= 1);
    }

    private const int S0 = 16, S1 = 17, S2 = 18, T3 = 11, T4 = 12, T5 = 13;

    private static uint Lbu(int rt, int baseRegister, int offset) => IType(0x24, rt, baseRegister, offset);

    private static uint Lb(int rt, int baseRegister, int offset) => IType(0x20, rt, baseRegister, offset);

    private static uint Lh(int rt, int baseRegister, int offset) => IType(0x21, rt, baseRegister, offset);

    private static uint Sb(int rt, int baseRegister, int offset) => IType(0x28, rt, baseRegister, offset);

    private static uint Sh(int rt, int baseRegister, int offset) => IType(0x29, rt, baseRegister, offset);

    /// <summary>
    /// A loop of four blocks with what the tier used to refuse: lbu/lb/sb/sh, mult with mflo/mfhi, a load and stores
    /// in delay slots, bgtz, beql (taken on even counts, its slot annulled on odd ones), bltzal (never taken, still
    /// linking) and bgez closing the loop; a0 walks the data, a2 counts down, a3 is a second buffer.
    /// </summary>
    private static uint[] GeneralLoop()
    {
        return
        [
            Lbu(T0, A0, 0),                   // 0
            Lb(T1, A0, 1),
            RType(0x18, 0, T0, T1),           // mult t0, t1
            RType(0x12, T2, 0, 0),            // mflo t2
            RType(0x10, T3, 0, 0),            // mfhi t3
            Addu(V0, V0, T2),
            RType(0x26, V1, V1, T3),          // xor v1, v1, t3
            Sb(T2, A0, 3),
            Sh(T3, A0, 6),
            Addiu(A0, A0, 4),
            Addiu(A2, A2, -1),
            IType(0x07, 0, A2, 3),            // 11: bgtz a2, 15
            Lw(T4, A0, -4),                   // slot: a load
            Beq(Zero, Zero, 10),              // 13: out to 24
            Nop,
            Addu(S0, S0, T4),                 // 15
            IType(0x0C, T5, A2, 1),           // andi t5, a2, 1
            IType(0x14, T5, Zero, 3),         // 17: beql zero, t5, 21
            Addiu(S1, S1, 1),                 // likely slot
            IType(0x01, 0x10, A2, 1),         // 19: bltzal a2, 21
            Sw(S0, A3, 0),                    // slot: a store
            Addiu(S2, S2, 3),                 // 21
            IType(0x01, 0x01, A2, -23),       // 22: bgez a2, 0
            Sh(S2, A3, 4),                    // slot: a store
            Beq(Zero, Zero, -1),              // 24: the end
            Nop,
        ];
    }

    private static AllegrexRig RunGeneralLoop(long hotInstructions, int instructions)
    {
        using IDisposable tier = AllegrexCore.ForceIlTier(hotInstructions);
        AllegrexRig rig = new(GeneralLoop());
        for (uint i = 0; i < 0x200; i += 4)
        {
            rig.Bus.Write32(Base + 0x3000 + i, (i * 0x9E3779B1u) ^ 0x80FF7F01u);
        }

        rig[A0] = Base + 0x3000;
        rig[A2] = 40;
        rig[A3] = Base + 0x3800;
        rig.Core.Run(instructions);
        return rig;
    }

    private static void AssertSameState(AllegrexRig interpreted, AllegrexRig compiled, uint memory, uint bytes)
    {
        for (int register = 0; register < 32; register++)
        {
            Assert.True(interpreted[register] == compiled[register], $"r{register}: 0x{interpreted[register]:X8} interpreted, 0x{compiled[register]:X8} compiled");
        }

        Assert.Equal(interpreted.Core.Hi, compiled.Core.Hi);
        Assert.Equal(interpreted.Core.Lo, compiled.Core.Lo);
        Assert.Equal(interpreted.Core.Pc, compiled.Core.Pc);
        Assert.Equal(interpreted.Core.Epc, compiled.Core.Epc);
        Assert.Equal(interpreted.Core.Cause, compiled.Core.Cause);
        Assert.Equal(interpreted.Core.ReadCop0(AllegrexCore.Cop0BadVAddr), compiled.Core.ReadCop0(AllegrexCore.Cop0BadVAddr));
        Assert.Equal(interpreted.Core.ExecutedInstructions, compiled.Core.ExecutedInstructions);
        Assert.Equal(interpreted.Core.ReadCop0(AllegrexCore.Cop0Count), compiled.Core.ReadCop0(AllegrexCore.Cop0Count));
        for (uint i = 0; i < bytes; i += 4)
        {
            Assert.Equal(interpreted.Bus.Read32(memory + i), compiled.Bus.Read32(memory + i));
        }
    }

    /// <summary>
    /// The general instructions in compiled code (handed to the interpreter one at a time), the branches decoded from
    /// the encoding (blez/bgtz, REGIMM, branch-likely) and loads/stores in delay slots: the loop compiles whole, runs
    /// almost all of its instructions in compiled code and ends, at every budget (stops inside the loop included),
    /// with the interpreter's registers, HI/LO, PC, Count and memory.
    /// </summary>
    [Theory]
    [InlineData(37)]
    [InlineData(401)]
    [InlineData(5000)]
    public void GeneralInstructionsAndBranchesInCompiledCodeKeepTheInterpretersState(int instructions)
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig interpreted = RunGeneralLoop(long.MaxValue, instructions);
        AllegrexRig compiled = RunGeneralLoop(0, instructions);
        Assert.Equal(0, interpreted.Core.CompiledBlocks);
        Assert.True(compiled.Core.CompiledBlocks > 0);
        Assert.Equal(0, compiled.Core.IlRejectedBlocks);
        AssertSameState(interpreted, compiled, Base + 0x3000, 0x900);
        if (instructions == 5000)
        {
            Assert.True(compiled.Core.IlInstructions > compiled.Core.ExecutedInstructions * 9 / 10, $"{compiled.Core.IlInstructions} of {compiled.Core.ExecutedInstructions} compiled");
        }
    }

    /// <summary>
    /// Address errors from instructions the interpreter runs inside compiled code: a misaligned lh in the body raises at
    /// its PC, one in a delay slot (and a misaligned lw there) at the branch with Cause.BD; the exception's vector,
    /// EPC, BadVAddr and the instructions counted are the interpreter's.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void AddressErrorsOfInterpretedInstructionsInCompiledCodeAreTheInterpreters(int where)
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        uint[] code = where switch
        {
            0 => [Addiu(T0, T0, 1), Lh(V1, A0, 1), Addiu(T0, T0, 1), Bne(T0, Zero, -4), Nop],
            1 => [Addiu(T0, T0, 1), Addiu(T1, T1, 2), Bne(T0, Zero, -3), Lh(V1, A0, 1), Nop],
            _ => [Addiu(T0, T0, 1), Addiu(T1, T1, 2), Bne(T0, Zero, -3), Lw(V1, A0, 2), Nop],
        };
        AllegrexRig Run(long hot)
        {
            using IDisposable tier = AllegrexCore.ForceIlTier(hot);
            AllegrexRig rig = new(code);
            rig[A0] = Base + 0x3000;
            rig.Core.Run(6);
            return rig;
        }

        AllegrexRig interpreted = Run(long.MaxValue);
        AllegrexRig compiled = Run(0);
        Assert.True(compiled.Core.CompiledBlocks > 0);
        AssertSameState(interpreted, compiled, Base + 0x3000, 16);
        Assert.Equal(where == 0 ? Base + 4 : Base + 8, compiled.Core.Epc);
        Assert.Equal(where == 0 ? 0u : 0x80000000u, compiled.Core.Cause & 0x80000000u);
    }

    private const int S3 = 19, S4 = 20, S5 = 21, S6 = 22, S7 = 23;

    private static uint Lhu(int rt, int baseRegister, int offset) => IType(0x25, rt, baseRegister, offset);

    /// <summary>
    /// One block of the general instructions the tier compiles straight to IL: lbu/lb/lh/lhu, mult/multu with
    /// mflo/mfhi, mthi/mtlo, seb/seh, ext/ins, sb/sh, closed by bgtz with a byte store in its delay slot (which the
    /// interpreter still takes: an address error there would point at the branch). a0 walks the data, a3 a second
    /// buffer, a2 counts down.
    /// </summary>
    private static uint[] CompiledGeneralLoop()
    {
        return
        [
            Lbu(T0, A0, 0),
            Lb(T1, A0, 1),
            Lh(T2, A0, 2),
            Lhu(T3, A0, 4),
            RType(0x18, 0, T0, T1),           // mult t0, t1
            RType(0x12, V0, 0, 0),            // mflo v0
            RType(0x10, V1, 0, 0),            // mfhi v1
            RType(0x19, 0, T2, T3),           // multu t2, t3
            RType(0x12, T4, 0, 0),            // mflo t4
            RType(0x10, T5, 0, 0),            // mfhi t5
            Special3(0x20, S0, 0, T2, 0x10),  // seb s0, t2
            Special3(0x20, S1, 0, T3, 0x18),  // seh s1, t3
            Special3(0x00, 8, T4, S2, 3),     // ext s2, t4, 3, 9
            Special3(0x04, 12, T5, S3, 5),    // ins s3, t5, 5, 8 (msb 12)
            Addu(S4, S4, V0),
            RType(0x26, S5, S5, V1),          // xor s5, s5, v1
            Addu(S6, S6, S0),
            Addu(S6, S6, S1),
            RType(0x26, S7, S7, S2),          // xor s7, s7, s2
            Addu(S7, S7, S3),
            Sb(V0, A3, 0),
            Sh(V1, A3, 2),
            RType(0x11, 0, S6, 0),            // mthi s6
            RType(0x13, 0, S7, 0),            // mtlo s7
            Addiu(A0, A0, 8),
            Addiu(A3, A3, 4),
            Addiu(A2, A2, -1),
            IType(0x07, 0, A2, -28),          // bgtz a2, start
            Sb(T4, A3, 1),                    // slot: a byte store
            Beq(Zero, Zero, -1),              // the end
            Nop,
        ];
    }

    private static AllegrexRig RunCompiledGeneralLoop(long hotInstructions, int instructions)
    {
        using IDisposable tier = AllegrexCore.ForceIlTier(hotInstructions);
        AllegrexRig rig = new(CompiledGeneralLoop());
        for (uint i = 0; i < 0x400; i += 4)
        {
            rig.Bus.Write32(Base + 0x3000 + i, (i * 0x9E3779B1u) ^ 0x80FF7F81u);
        }

        rig[A0] = Base + 0x3000;
        rig[A2] = 100;
        rig[A3] = Base + 0x3800;
        rig.Core.Run(instructions);
        return rig;
    }

    /// <summary>
    /// The general instructions the tier compiles straight to IL run in compiled code without the interpreter (only
    /// the delay slot's byte store goes to it) and end, at every budget (stops inside the block included), with the
    /// interpreter's registers, HI/LO, PC, Count and memory. Before, each one was an interpreter call that wrote the
    /// register locals back and loaded them all again. The F8 capture's list of instructions handed to the interpreter
    /// names that one store.
    /// </summary>
    [Theory]
    [InlineData(23)]
    [InlineData(411)]
    [InlineData(2900)]
    public void HotGeneralInstructionsCompileWithoutTheInterpreterAndKeepItsState(int instructions)
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig interpreted = RunCompiledGeneralLoop(long.MaxValue, instructions);
        AllegrexRig compiled = RunCompiledGeneralLoop(0, instructions);
        Assert.Equal(0, interpreted.Core.CompiledBlocks);
        Assert.True(compiled.Core.CompiledBlocks > 0);
        Assert.Equal(0, compiled.Core.IlRejectedBlocks);
        AssertSameState(interpreted, compiled, Base + 0x3000, 0xA00);
        if (instructions == 2900)
        {
            // 100 iterations of 29 instructions: at most one interpreter call per iteration, the slot's sb
            Assert.True(compiled.Core.IlInterpretedInstructions <= 100, $"{compiled.Core.IlInterpretedInstructions} instructions handed to the interpreter: {compiled.Core.IlInterpretedSummary(8)}");
            Assert.Equal($"op 0x28 x{compiled.Core.IlInterpretedInstructions}", compiled.Core.IlInterpretedSummary(8));
        }
    }

    /// <summary>A misaligned lh/lhu/sh compiled straight to IL raises its address error at its own PC, as the
    /// interpreter does: the compiled code leaves before it and the interpreter takes it (EPC, BadVAddr, the count of
    /// instructions run, and memory untouched by the store).</summary>
    [Theory]
    [InlineData(0x21)]
    [InlineData(0x25)]
    [InlineData(0x29)]
    public void AMisalignedHalfwordInCompiledCodeRaisesAtItsPc(int opcode)
    {
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        uint[] code = [Addiu(T0, T0, 1), Lbu(T1, A0, 0), IType(opcode, V1, A0, 1), Addiu(T0, T0, 1), Bne(T0, Zero, -5), Nop];
        AllegrexRig Run(long hot)
        {
            using IDisposable tier = AllegrexCore.ForceIlTier(hot);
            AllegrexRig rig = new(code);
            rig[A0] = Base + 0x3000;
            rig[V1] = 0x1234;
            rig.Core.Run(7);
            return rig;
        }

        AllegrexRig interpreted = Run(long.MaxValue);
        AllegrexRig compiled = Run(0);
        Assert.True(compiled.Core.CompiledBlocks > 0);
        AssertSameState(interpreted, compiled, Base + 0x3000, 16);
        Assert.Equal(Base + 8, compiled.Core.Epc);
        Assert.Equal(Base + 0x3001, compiled.Core.ReadCop0(AllegrexCore.Cop0BadVAddr));
    }

    private static uint VfpuOp(uint opcode, int size, int vd, int vs, int vt)
    {
        uint sizeBits = size switch
        {
            1 => 0u,
            2 => 0x0080u,
            3 => 0x8000u,
            _ => 0x8080u,
        };
        return opcode | ((uint)vt << 16) | ((uint)vs << 8) | (uint)vd | sizeBits;
    }

    private const uint Vadd = 0x60000000u;
    private const uint Vsub = 0x60800000u;
    private const uint Vmul = 0x64000000u;
    private const uint Vdot = 0x64800000u;

    /// <summary>
    /// A loop over every lane layout vadd/vsub/vmul/vdot take: whole columns (one vector load), rows (gathered), three
    /// lanes, a pair from lane 2, a single lane, a destination that is also a source; operands that send the vector to
    /// the lane-by-lane rules (denormal inputs, products below FLT_MIN, inf - inf and 0 * inf NaNs, sums growing to
    /// infinity); and a second path that sets the D (saturation, write mask) and S (negation) prefixes before jumping
    /// into a compiled block. The reference is the decoder alone, one instruction at a time.
    /// </summary>
    private static uint[] VfpuLoop()
    {
        uint jumpToThird = (0x02u << 26) | (((Base + 0x50) >> 2) & 0x03FFFFFF);
        return
        [
            VfpuOp(Vadd, 4, 0, 1, 2),             // 0x00 vadd.q C000, C010, C020: whole columns
            VfpuOp(Vsub, 4, 0x24, 0x25, 0x26),    // vsub.q R100, R110, R120: rows
            VfpuOp(Vmul, 3, 8, 9, 10),            // vmul.t C200, C210, C220
            VfpuOp(Vadd, 2, 0x4C, 0x4D, 0x4E),    // vadd.p C302, C312, C322: lanes 2 and 3
            VfpuOp(Vmul, 1, 16, 17, 18),          // vmul.s S400, S410, S420
            VfpuOp(Vmul, 4, 1, 1, 0),             // vmul.q C010, C010, C000: grows to infinity
            VfpuOp(Vmul, 4, 20, 21, 22),          // vmul.q C500, C510, C520: products below FLT_MIN
            VfpuOp(Vsub, 4, 24, 25, 26),          // vsub.q C600, C610, C620: inf - inf, denormal inputs
            VfpuOp(Vdot, 4, 31, 0x3C, 0x3D),      // vdot.q S730, R700, R710
            VfpuOp(Vdot, 3, 23, 20, 24),          // vdot.t S530, C500, C600 (NaN lanes)
            Addiu(T1, T1, 1),
            IType(0x0C, T2, T1, 1),               // andi t2, t1, 1
            Bne(T2, Zero, 3),                     // 0x30: odd counts set the prefixes first
            Nop,
            Beq(Zero, Zero, 5),                   // even counts: straight into the third block
            Nop,
            0xDE00_0455u,                         // 0x40: vpfxd: saturate every lane to [0, 1], lane 2 not written
            0xDC0A_00E4u,                         // vpfxs: negate lanes 1 and 3
            jumpToThird,
            Nop,
            VfpuOp(Vadd, 4, 4, 5, 6),             // 0x50 vadd.q C100, C110, C120 (with or without the prefixes)
            VfpuOp(Vmul, 4, 12, 4, 6),            // vmul.q C300, C100, C120
            Bne(T1, A1, -23),                     // back to the start
            Nop,
            Beq(Zero, Zero, -1),                  // the end
            Nop,
        ];
    }

    private enum VfpuPath
    {
        Decoder,
        BlockCache,
        Compiled,
    }

    private static AllegrexRig RunVfpuLoop(VfpuPath path, int instructions)
    {
        using IDisposable tier = AllegrexCore.ForceIlTier(path == VfpuPath.Compiled ? 0 : long.MaxValue);
        AllegrexRig rig = new(VfpuLoop());
        for (int register = 0; register < 128; register++)
        {
            rig.Core.WriteVfpuRegister(register, BitConverter.SingleToUInt32Bits(0.75f + (register * 0.3125f)));
        }

        // C510/C520: products below FLT_MIN (one exactly at it, one rounding up to it); C610/C620: inf - inf, a NaN
        // operand, denormal inputs, a zero difference
        uint[] tinyLeft = [0x1E3C_E508u, 0x0080_0000u, 0x2000_0000u, 0x8000_0001u];
        uint[] tinyRight = [0x1F00_0000u, 0x3F80_0000u, 0x1F7F_FFFFu, 0x4000_0000u];
        uint[] differenceLeft = [0x7F80_0000u, 0x7FC0_0000u, 0x0000_0003u, 0x3F80_0000u];
        uint[] differenceRight = [0x7F80_0000u, 0x3F80_0000u, 0x8040_0000u, 0x3F80_0000u];
        for (int lane = 0; lane < 4; lane++)
        {
            rig.Core.WriteVfpuRegister(21 | (lane << 5), tinyLeft[lane]);
            rig.Core.WriteVfpuRegister(22 | (lane << 5), tinyRight[lane]);
            rig.Core.WriteVfpuRegister(25 | (lane << 5), differenceLeft[lane]);
            rig.Core.WriteVfpuRegister(26 | (lane << 5), differenceRight[lane]);
        }

        rig[A1] = 60;
        if (path != VfpuPath.Decoder)
        {
            rig.Core.Run(instructions);
        }
        else
        {
            for (int i = 0; i < instructions; i++)
            {
                rig.Core.StepThroughTheDecoder();
            }
        }

        return rig;
    }

    /// <summary>
    /// vadd/vsub/vmul/vdot in compiled code and in the block cache work on the register bank in place, a whole vector
    /// per SIMD operation, and end at every budget (stops inside the loop and inside a block included) with the
    /// decoder's 128 VFPU registers, prefixes and control registers, general registers, PC and Count; no VFPU
    /// instruction goes to the interpreter one at a time. The vectors the SIMD check sends lane by lane and the regions
    /// entered with a prefix set are counted for the F8 capture's il tier line.
    /// </summary>
    [Theory]
    [InlineData(9)]
    [InlineData(131)]
    [InlineData(1500)]
    public void VfpuVectorsInCompiledCodeKeepTheDecodersState(int instructions)
    {
        AllegrexRig decoded = RunVfpuLoop(VfpuPath.Decoder, instructions);
        AllegrexRig cached = RunVfpuLoop(VfpuPath.BlockCache, instructions);
        AssertSameVfpuState(decoded, cached);
        Assert.Equal(0, cached.Core.CompiledBlocks);
        if (!AllegrexCore.IlTierSupported)
        {
            return;
        }

        AllegrexRig compiled = RunVfpuLoop(VfpuPath.Compiled, instructions);
        Assert.True(compiled.Core.CompiledBlocks > 0);
        AssertSameVfpuState(decoded, compiled);
        Assert.Equal(0L, compiled.Core.IlInterpretedInstructions);
        if (instructions == 1500)
        {
            Assert.True(compiled.Core.IlInstructions > compiled.Core.ExecutedInstructions / 2, $"{compiled.Core.IlInstructions} of {compiled.Core.ExecutedInstructions} compiled");
            Assert.True(compiled.Core.VfpuLaneByLaneInstructions > 0);
            Assert.True(compiled.Core.IlVfpuPrefixExits > 0);
        }
    }

    private static void AssertSameVfpuState(AllegrexRig decoded, AllegrexRig other)
    {
        AssertSameState(decoded, other, Base + 0x3000, 16);
        for (int register = 0; register < 128; register++)
        {
            Assert.True(decoded.Core.ReadVfpuRegister(register) == other.Core.ReadVfpuRegister(register), $"VFPU register {register}: 0x{decoded.Core.ReadVfpuRegister(register):X8} decoded, 0x{other.Core.ReadVfpuRegister(register):X8} other");
        }

        for (int control = 0; control < AllegrexCore.VfpuControlCount; control++)
        {
            Assert.Equal(decoded.Core.ReadVfpuControl(control), other.Core.ReadVfpuControl(control));
        }
    }

    /// <summary>The Allegrex tests to run again with the tier forced: (class, method, InlineData row).</summary>
    public static TheoryData<string, string, int> AllegrexTests()
    {
        TheoryData<string, string, int> data = [];
        foreach (Type type in typeof(AllegrexIlTierTests).Assembly.GetTypes())
        {
            if (!type.Name.StartsWith("Allegrex", StringComparison.Ordinal) || !type.Name.EndsWith("Tests", StringComparison.Ordinal) || type == typeof(AllegrexIlTierTests))
            {
                continue;
            }

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                if (method.GetCustomAttribute<TheoryAttribute>() != null)
                {
                    int rows = method.GetCustomAttributes<InlineDataAttribute>().Count();
                    for (int row = 0; row < rows; row++)
                    {
                        data.Add(type.FullName!, method.Name, row);
                    }
                }
                else if (method.GetCustomAttribute<FactAttribute>() != null)
                {
                    data.Add(type.FullName!, method.Name, -1);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllegrexTests))]
    public void PassesWithTheTierForced(string typeName, string methodName, int row)
    {
        Type type = typeof(AllegrexIlTierTests).Assembly.GetType(typeName)!;
        MethodInfo method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)!;
        object?[]? arguments = null;
        if (row >= 0)
        {
            arguments = method.GetCustomAttributes<InlineDataAttribute>().ElementAt(row).GetData(method).Single();
        }

        object? instance = method.IsStatic ? null : Activator.CreateInstance(type);

        // single-instruction blocks: a test that runs one instruction runs it in compiled code
        using IDisposable tier = AllegrexCore.ForceIlTier(0, 1);
        try
        {
            method.Invoke(instance, arguments);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }
        finally
        {
            (instance as IDisposable)?.Dispose();
        }
    }
}
