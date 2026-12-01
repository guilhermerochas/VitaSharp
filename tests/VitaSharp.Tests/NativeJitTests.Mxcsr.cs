using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The x64 code runs with the guest VFP MXCSR (FTZ + DAZ, round to nearest) from the entry trampoline to the epilogue,
/// with no switch per VFP operation (Dynarmic SwitchMxcsrOnEntry/OnExit, Ryujinx EnterArmFpMode once per dispatch);
/// the host's MXCSR comes back around every call to host code (callouts, VFP slow paths) and at the exit. These tests
/// hold both halves: the VFP results match the interpreter bit for bit (flush to zero, default NaN, every FPSCR
/// rounding mode through the handlers, FPSCR changed between blocks, callouts between VFP ops), and host code never
/// runs with the guest mode: a handler adding two denormals (FZ off) would get zero under DAZ, and so would managed
/// code after the run if the epilogue left the guest mode on.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const uint VitaFpscr = 0x0300_0000;   // DN + FZ, round to nearest: the fast paths' mode
    private const uint SvcEnd = 0xEF000000;
    private const uint SmallestDenormal = 0x00000001;
    private const uint QuietNan = 0x7FC00001;     // not the default NaN: DN replaces it with 0x7FC00000

    // single-precision register fields: Sd = Vd:D, Sn = Vn:N, Sm = Vm:M
    private static uint VfpS(uint baseOp, int d, int n, int m) =>
        baseOp | (uint)(d & 1) << 22 | (uint)(n >> 1) << 16 | (uint)(d >> 1) << 12 | (uint)(n & 1) << 7 | (uint)(m & 1) << 5 | (uint)(m >> 1);

    private static uint VaddF32(int d, int n, int m) => VfpS(0xEE300A00, d, n, m);
    private static uint VmulF32(int d, int n, int m) => VfpS(0xEE200A00, d, n, m);
    private static uint VdivF32(int d, int n, int m) => VfpS(0xEE800A00, d, n, m);
    private static uint VmlaF32(int d, int n, int m) => VfpS(0xEE000A00, d, n, m);
    // double-precision register fields: Dd = D:Vd, Dn = N:Vn, Dm = M:Vm (d16-d31 with the high bit)
    private static uint VaddF64(int d, int n, int m) =>
        0xEE300B00u | (uint)(d >> 4) << 22 | (uint)(n & 15) << 16 | (uint)(d & 15) << 12 | (uint)(n >> 4) << 7 | (uint)(m >> 4) << 5 | (uint)(m & 15);
    private static uint VcvtrS32F32(int d, int m) => VfpS(0xEEBD0A40, d, 0, m);  // rounds by FPSCR.RMode
    private static uint VcvtS32F32(int d, int m) => VfpS(0xEEBD0AC0, d, 0, m);   // round toward zero
    private static uint VmsrFpscr(int rt) => 0xEEE10A10u | (uint)rt << 12;
    private static uint VldrS(int d, int rn, int words) => 0xED900A00u | (uint)(d & 1) << 22 | (uint)rn << 16 | (uint)(d >> 1) << 12 | (uint)words;
    private static uint VstrS(int d, int rn, int words) => 0xED800A00u | (uint)(d & 1) << 22 | (uint)rn << 16 | (uint)(d >> 1) << 12 | (uint)words;
    private static uint Conditional(uint ins, uint cond) => (ins & 0x0FFFFFFF) | cond << 28;
    private const uint AddR1R1One = 0xE2811001; // add r1, r1, #1 (integer code between VFP ops)

    [SuppressMessage("Style", "IDE0044", Justification = "volatile on purpose: the JIT must not fold the denormal into a constant")]
    private static volatile uint s_denormalBits = SmallestDenormal;

    /// <summary>Managed float addition of two denormals: 2 * the smallest denormal unless the thread runs with DAZ/FTZ.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool HostKeepsDenormals()
    {
        float tiny = BitConverter.UInt32BitsToSingle(s_denormalBits);
        return BitConverter.SingleToUInt32Bits(tiny + tiny) == 2 * SmallestDenormal;
    }

    private static void SetS(CpuState* s, int index, uint bits) => ((uint*)s->D)[index] = bits;
    private static uint GetS(CpuState* s, int index) => ((uint*)s->D)[index];

    private void WriteCode(uint address, params uint[] code)
    {
        EnsureGuestPages();
        for (int i = 0; i < code.Length; i++)
        {
            BitConverter.GetBytes(code[i]).CopyTo(GuestMemory.Span(address + 4 * (uint)i, 4));
        }
    }

    /// <summary>The single-precision operands the cases read: denormals, the smallest normal and its neighbours, NaN.</summary>
    private static void InitOperands(CpuState* s, uint fpscr)
    {
        *s = default;
        s->MemBase = GuestMemory.Base;
        s->R[15] = CodeBase;
        s->Cpsr = 0x10 | 0x40000000; // Z set: an EQ-conditional op runs, an NE one is skipped
        s->Fpscr = fpscr;
        s->R[0] = 0;
        s->R[2] = DataBase;
        uint[] operands =
        [
            SmallestDenormal, SmallestDenormal, 0x007FFFFF, 0x00800000, 0x80800001, QuietNan, 0x3F800000, 0x33800000,
            0x3FC00000, 0xBFC00000, 0x40200000, 0x00400000, 0x7F7FFFFF, 0x3F000001, 0x34000000, 0x80000001,
        ];
        for (int i = 0; i < operands.Length; i++)
        {
            SetS(s, i, operands[i]);
        }

        // d8 / d9 (s16-s19): doubles with a denormal and a normal
        s->D[8] = 0x0000000000000001;
        s->D[9] = 0x3FF0000000000000;
        GuestMemory.Span(DataBase, (int)DataSize).Clear();
        BitConverter.GetBytes(0x00000003u).CopyTo(GuestMemory.Span(DataBase, 4));
    }

    /// <summary>Runs the block at <see cref="CodeBase"/> interpreted and natively from the same state; returns the diff.</summary>
    private string InterpreterVsNative(uint fpscr, out Snapshot native)
    {
        CpuState* s = CpuState.Allocate();
        try
        {
            Block b = BlockBuilder.Build(CodeBase, false);
            InitOperands(s, fpscr);
            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
            CompiledBlock cb = NativeX64Compiler.Instance.Compile(b)!;
            InitOperands(s, fpscr);
            native = Take(s, Guard(() => RunNative(s, cb.NativeEntry)));
            // Diff ignores the state when both runs threw the same exception: a case must actually run
            return interp.Error != null || native.Error != null ? $" threw: {interp.Error ?? "-"} vs {native.Error ?? "-"}" : Diff(interp, native);
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    // a VFP-heavy block: fast ops back to back, integer code and guest memory between them, a conditional op (a label
    // in the IR), doubles, conversions and a store of a VFP result
    private static readonly uint[] s_mixedVfpBlock =
    [
        VaddF32(20, 0, 1),            // denormal + denormal: 0 under FZ, 2 denormals otherwise
        VmulF32(21, 2, 6),            // the largest denormal * 1
        VaddF32(22, 3, 4),            // smallest normal + (-(smallest normal + ulp)): a denormal difference
        AddR1R1One,
        VaddF32(23, 5, 6),            // NaN + 1: the default NaN under DN
        VldrS(24, 2, 0),              // a denormal from guest memory
        VaddF32(25, 24, 24),
        Conditional(VmulF32(26, 8, 9), 0x0),  // EQ: runs
        Conditional(VmulF32(27, 8, 9), 0x1),  // NE: skipped
        VdivF32(28, 6, 12),           // 1 / the largest finite: a denormal quotient
        VmlaF32(29, 13, 14),          // accumulate a tiny product
        VaddF64(16, 8, 9),            // double: denormal + 1 (d16: d0-d15 alias the single results above)
        VcvtrS32F32(30, 8),           // 1.5 by RMode
        VcvtrS32F32(31, 9),           // -1.5 by RMode
        VstrS(21, 2, 1),
        VcvtS32F32(19, 10),           // 2.5 toward zero
        SvcEnd,
    ];

    /// <summary>
    /// The Vita's mode (FZ, DN, round to nearest): the fast paths run back to back under the guest MXCSR loaded once at
    /// entry; flush to zero, default NaN, the tiny-result fallback and the conditional op all match the interpreter.
    /// </summary>
    [NativeFact]
    public void VfpFastPathsUnderTheEntryMxcsrMatchTheInterpreter()
    {
        using var arena = new ArenaScope();
        WriteCode(CodeBase, s_mixedVfpBlock);
        string diff = InterpreterVsNative(VitaFpscr, out Snapshot native);
        Assert.True(diff.Length == 0, $"Vita mode:{diff}");
        Assert.Equal(0ul, native.D[10]);                        // s20: denormal + denormal, s21: denormal * 1, flushed
        Assert.Equal(0x7FC00000u, (uint)(native.D[11] >> 32));  // s23: the default NaN
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    /// <summary>
    /// Every FPSCR mode other than the Vita's runs the interpreter handlers from the code (each VFP op a call to host
    /// code between guest-mode stretches): FZ off, DN off, each rounding mode. The handlers compute in managed code,
    /// so a call made with the guest MXCSR still loaded flushes the denormal operands (DAZ) and differs.
    /// </summary>
    [NativeTheory]
    [InlineData(0x0000_0000u)] // FZ off, DN off, round to nearest
    [InlineData(0x0200_0000u)] // DN only
    [InlineData(0x0100_0000u)] // FZ only
    [InlineData(0x0340_0000u)] // Vita + round toward +infinity
    [InlineData(0x0380_0000u)] // Vita + round toward -infinity
    [InlineData(0x03C0_0000u)] // Vita + round toward zero
    [InlineData(0x00C0_0000u)] // FZ off + round toward zero
    public void VfpHandlerCallsRunWithTheHostMxcsr(uint fpscr)
    {
        Assert.True(HostKeepsDenormals(), "the test thread already runs with FTZ/DAZ");
        using var arena = new ArenaScope();
        WriteCode(CodeBase, s_mixedVfpBlock);
        string diff = InterpreterVsNative(fpscr, out Snapshot native);
        Assert.True(diff.Length == 0, $"FPSCR {fpscr:X8}:{diff}");
        if ((fpscr & 0x0100_0000) == 0)
        {
            Assert.Equal(2 * SmallestDenormal, (uint)native.D[10]); // s20 = 2 denormals: computed by the handler on the host
            Assert.Equal(0x007FFFFFu, (uint)(native.D[10] >> 32));  // s21 = the largest denormal * 1, kept
        }

        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    /// <summary>
    /// VMSR ends its block (the handler sets FPSCR): a fast op in the Vita mode, the VMSR callout leaving FZ off, then
    /// the next block's ops run through the handlers in the new mode. Both blocks natively against the interpreter.
    /// </summary>
    [NativeFact]
    public void FpscrChangedByVmsrBetweenBlocksMatchesTheInterpreter()
    {
        using var arena = new ArenaScope();
        const uint Second = CodeBase + 8;
        WriteCode(CodeBase, VaddF32(20, 0, 1), VmsrFpscr(0), VaddF32(21, 0, 1), VmulF32(22, 2, 6), SvcEnd);
        CpuState* s = CpuState.Allocate();
        try
        {
            Block first = BlockBuilder.Build(CodeBase, false);
            Assert.Equal(2, first.Insts.Length);
            Block next = BlockBuilder.Build(Second, false);
            InitOperands(s, VitaFpscr);
            CpuCore.Interpret(s, first);
            s->R[15] = Second;
            CpuCore.Interpret(s, next);
            Snapshot interp = Take(s, null);

            CompiledBlock firstCode = NativeX64Compiler.Instance.Compile(first)!;
            CompiledBlock nextCode = NativeX64Compiler.Instance.Compile(next)!;
            InitOperands(s, VitaFpscr);
            RunNative(s, firstCode.NativeEntry);
            Assert.Equal(0u, s->Fpscr & 0x0300_0000);
            Assert.Equal(0u, GetS(s, 20));                 // flushed in the Vita mode
            s->R[15] = Second;
            RunNative(s, nextCode.NativeEntry);
            Assert.Equal(2 * SmallestDenormal, GetS(s, 21)); // FZ off now: a denormal sum
            Assert.Equal(0x007FFFFFu, GetS(s, 22));
            string diff = Diff(interp, Take(s, null));
            Assert.True(diff.Length == 0, diff);
        }
        finally
        {
            CpuState.Free(s);
        }

        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    /// <summary>
    /// A callout (an instruction the code always hands to its handler) between VFP fast paths in the Vita mode: the
    /// ops after it still run under the guest MXCSR (flushing), so the mode is put back after the host call.
    /// </summary>
    [NativeFact]
    public void VfpOpsAfterACalloutStillFlush()
    {
        using var arena = new ArenaScope();
        // mrs r3, apsr has no inline lowering: the x64 code calls its handler
        WriteCode(CodeBase, VaddF32(20, 0, 1), 0xE10F3000, VaddF32(21, 0, 1), VmulF32(22, 2, 6), VaddF32(23, 5, 6), SvcEnd);
        string diff = InterpreterVsNative(VitaFpscr, out Snapshot native);
        Assert.True(diff.Length == 0, $"Vita mode with a callout:{diff}");
        Assert.Equal(0ul, native.D[10]);                       // s20, s21: flushed
        Assert.Equal(0x7FC00000u, (uint)(native.D[11] >> 32)); // s23: the default NaN
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    /// <summary>
    /// A data abort in the middle of VFP code (Windows x64: a host fault, the native filter and the managed handler;
    /// elsewhere the guard): the op before the access ran flushed under the guest MXCSR, the one after it never ran,
    /// and the abort's exit leaves through the epilogue, so managed code after the run has the host mode back.
    /// </summary>
    [NativeFact]
    public void ADataAbortBetweenVfpOpsLeavesWithTheHostMxcsr()
    {
        using var arena = new ArenaScope();
        const uint Sentinel = 0x1234_5678;
        // vadd.f32 s20, s0, s1; ldr r3, [r4] (an unmapped page); vadd.f32 s21, s0, s1
        WriteCode(CodeBase, VaddF32(20, 0, 1), 0xE5943000, VaddF32(21, 0, 1), SvcEnd);
        Assert.Equal(0, GuestMemory.MappedTable(GuestMemory.Base)[AbortTestAddress >> 12]);
        var cache = new BlockCache();
        cache.ArmDataAborts();
        Block b = cache.Get(CodeBase, false);
        CompiledBlock cb = NativeX64Compiler.Instance.Compile(b)!;
        CpuState* s = CpuState.Allocate();
        try
        {
            InitOperands(s, VitaFpscr);
            s->AbortGuard = 1;
            s->R[4] = AbortTestAddress;
            SetS(s, 20, Sentinel);
            SetS(s, 21, Sentinel);
            long before = Interlocked.Read(ref HostFaultAborts.Entered);
            RunNative(s, cb.NativeEntry);
            Assert.True(ExitReason.DataAbort == s->Exit, $"exit {s->Exit}");
            Assert.Equal(CodeBase + 4, s->R[15]);
            Assert.Equal(AbortTestAddress, s->AbortAddr);
            Assert.Equal(0u, GetS(s, 20));        // denormal + denormal under FZ: flushed
            Assert.Equal(Sentinel, GetS(s, 21)); // after the abort: not run
            if (HostFaultAborts.Supported && HostFaultAborts.X64FaultExits)
            {
                Assert.True(Interlocked.Read(ref HostFaultAborts.Entered) > before, "the abort did not come through a host fault");
            }
        }
        finally
        {
            CpuState.Free(s);
        }

        Assert.True(HostKeepsDenormals(), "managed code after a data abort sees the guest MXCSR (FTZ/DAZ)");
    }
}
