using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// VMSR to the FPSCR in native code (ArmFrontend.VfpVmsr). A write that keeps the mode bits the generated code depends
/// on (LEN, STRIDE, rounding, FZ, DN: FPSCR[25:16]) only stores the register: no interpreter callout (FIFA 13 runs
/// ~1,300 of them per frame, each a flush, a reverse P/Invoke and shared counters). A write that changes any of them
/// still calls the handler exactly like before (rounding notice, ExitReason.FpMode for short-vector mode), and the
/// block still ends after the VMSR, so the next block's entry check sees the new mode. Both backends against the
/// interpreter, for every bit written; the host keeps its own floating-point mode after the run.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const uint VmsrR0 = 0xEEE10A10; // vmsr fpscr, r0

    /// <summary>Values written from the Vita mode that keep FPSCR[25:16]: cumulative flags, NZCV, the trap-enable and
    /// reserved bits the Cortex-A9 reads as zero, and the same value again.</summary>
    public static TheoryData<uint> SameModeWrites => new()
    {
        0x0300_0000u, // the same value
        0x0300_0010u, // IXC (inexact) set, as after a conversion
        0x0300_009Fu, // every cumulative flag
        0xF300_0000u, // N Z C V
        0x0300_9F00u, // the trap-enable bits (read as zero)
        0x0308_6060u, // reserved bits 19, 14:13, 6:5 (read as zero)
    };

    /// <summary>Values written from the Vita mode that change FPSCR[25:16]: the handler path.</summary>
    public static TheoryData<uint> ModeChangingWrites => new()
    {
        0x0303_0000u, // LEN = 3: short-vector mode
        0x0310_0000u, // STRIDE = 1
        0x0340_0000u, // round toward +infinity
        0x03C0_0000u, // round toward zero
        0x0200_0000u, // FZ off
        0x0100_0000u, // DN off
    };

    private static uint RunVmsrNative(CpuState* s, Block b, bool arm64, IArm64Runner? runner)
    {
        long before = NativeRuntime.CalloutHits[(int)Op.Vfp_Vmsr];
        if (arm64)
        {
            CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, runner!.Stubs)!;
            RunArm64(runner, s, cb.NativeEntry);
        }
        else
        {
            CompiledBlock cb = NativeX64Compiler.Instance.Compile(b)!;
            RunNative(s, cb.NativeEntry);
        }

        return (uint)(NativeRuntime.CalloutHits[(int)Op.Vfp_Vmsr] - before);
    }

    /// <summary>One VMSR block (a VFP op before it, so the block has the FPSCR entry check) natively and interpreted.</summary>
    private void VmsrCase(uint written, bool arm64, out uint callouts, out string diff)
    {
        using var arena = new ArenaScope();
        using IArm64Runner? runner = arm64 ? Arm64Runner.Create() : null;
        WriteCode(CodeBase, VaddF32(20, 0, 1), VmsrR0, VaddF32(21, 0, 1), SvcEnd);
        Block b = BlockBuilder.Build(CodeBase, false);
        Assert.Equal(2, b.Insts.Length); // the VMSR ends the block
        CpuState* s = CpuState.Allocate();
        try
        {
            InitOperands(s, VitaFpscr);
            s->R[0] = written;
            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
            InitOperands(s, VitaFpscr);
            s->R[0] = written;
            uint hits = 0;
            Snapshot native = Take(s, Guard(() => hits = RunVmsrNative(s, b, arm64, runner)));
            callouts = hits;
            diff = interp.Error != null || native.Error != null ? $" threw: {interp.Error ?? "-"} vs {native.Error ?? "-"}" : Diff(interp, native);
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [NativeTheory]
    [MemberData(nameof(SameModeWrites))]
    public void X64VmsrKeepingTheModeIsNotACallout(uint written)
    {
        VmsrCase(written, arm64: false, out uint callouts, out string diff);
        Assert.True(diff.Length == 0, $"FPSCR <- {written:X8}:{diff}");
        Assert.Equal(0u, callouts);
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    [Arm64SandboxTheory]
    [MemberData(nameof(SameModeWrites))]
    public void Arm64VmsrKeepingTheModeIsNotACallout(uint written)
    {
        VmsrCase(written, arm64: true, out uint callouts, out string diff);
        Assert.True(diff.Length == 0, $"FPSCR <- {written:X8}:{diff}");
        Assert.Equal(0u, callouts);
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest FPCR (FZ)");
    }

    /// <summary>A mode change still goes through the handler: rounding notice, ExitReason.FpMode for LEN/STRIDE.</summary>
    [NativeTheory]
    [MemberData(nameof(ModeChangingWrites))]
    public void X64VmsrChangingTheModeStillCallsTheHandler(uint written)
    {
        VmsrCase(written, arm64: false, out uint callouts, out string diff);
        Assert.True(diff.Length == 0, $"FPSCR <- {written:X8}:{diff}");
        Assert.Equal(1u, callouts);
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest MXCSR (FTZ/DAZ)");
    }

    [Arm64SandboxTheory]
    [MemberData(nameof(ModeChangingWrites))]
    public void Arm64VmsrChangingTheModeStillCallsTheHandler(uint written)
    {
        VmsrCase(written, arm64: true, out uint callouts, out string diff);
        Assert.True(diff.Length == 0, $"FPSCR <- {written:X8}:{diff}");
        Assert.Equal(1u, callouts);
        Assert.True(HostKeepsDenormals(), "managed code after the run sees the guest FPCR (FZ)");
    }

    /// <summary>VITASHARP_JIT_VMSR_INLINE=0: every VMSR is the handler again (the A/B switch).</summary>
    [NativeFact]
    public void VmsrInlineSwitchOffKeepsTheCallout()
    {
        bool old = ArmFrontend.InlineVmsr;
        try
        {
            ArmFrontend.InlineVmsr = false;
            VmsrCase(0x0300_0010u, arm64: false, out uint callouts, out string diff);
            Assert.True(diff.Length == 0, diff);
            Assert.Equal(1u, callouts);
        }
        finally
        {
            ArmFrontend.InlineVmsr = old;
        }
    }

    /// <summary>
    /// Every single bit written from the Vita mode (and from a non-Vita start: round toward zero, FZ off), both backends
    /// against the interpreter: FPSCR, exit reason and registers identical whichever path the write took. Then the next
    /// block runs in the mode just written (the entry check after an inline write), also against the interpreter.
    /// </summary>
    [Fact]
    public void VmsrEveryBitMatchesTheInterpreterOnBothBackends()
    {
        var failures = new List<string>();
        foreach (bool arm64 in new[] { false, true })
        {
            if ((arm64 ? Arm64Runner.SkipReason : NativeJitAvailability.SkipReason) != null)
            {
                continue;
            }

            foreach (uint start in new[] { VitaFpscr, 0x03C0_0000u, 0x0000_0000u })
            {
                for (int bit = 0; bit < 32; bit++)
                {
                    string diff = VmsrThenNextBlock(start, start ^ (1u << bit), arm64);
                    if (diff.Length > 0 && failures.Count < 10)
                    {
                        failures.Add($"{(arm64 ? "arm64" : "x64")} {start:X8} -> {start ^ (1u << bit):X8}:{diff}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.True(HostKeepsDenormals(), "managed code after the runs sees the guest floating-point mode");
    }

    /// <summary>A conditional VMSR (taken and skipped) keeps the handler path and matches the interpreter.</summary>
    [Fact]
    public void ConditionalVmsrMatchesTheInterpreter()
    {
        var failures = new List<string>();
        foreach (bool arm64 in new[] { false, true })
        {
            if ((arm64 ? Arm64Runner.SkipReason : NativeJitAvailability.SkipReason) != null)
            {
                continue;
            }

            foreach (uint cond in new[] { 0x0u, 0x1u })
            {
                foreach (uint written in new[] { 0x0300_0010u, 0x03C0_0000u })
                {
                    string diff = VmsrThenNextBlock(VitaFpscr, written, arm64, Conditional(VmsrR0, cond));
                    if (diff.Length > 0)
                    {
                        failures.Add($"{(arm64 ? "arm64" : "x64")} cond {cond} <- {written:X8}:{diff}");
                    }
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>F8 / periodic log: the "PERF callouts" line gives the callouts per frame by op (Vfp_Vmsr first when it
    /// is the only one, as in the FIFA 13 session) and whether the inline VMSR is on; the window restarts at every call.</summary>
    [Fact]
    public void CalloutsPerFrameLineShowsVmsr()
    {
        long[] perOp = new long[(int)Op.Count];
        perOp[(int)Op.Vfp_Vmsr] = 2600;
        perOp[(int)Op.Vfp_Vmrs] = 20;
        string line = NativeRuntime.FormatCalloutsPerFrame(perOp, 2);
        Assert.StartsWith("PERF callouts: 1310.0/frame over 2 frames since the last report: Vfp_Vmsr 1300.0, Vfp_Vmrs 10.0;", line);
        Assert.Contains($"VMSR inline {(ArmFrontend.InlineVmsr ? "on" : "off")}", line);

        NativeRuntime.CalloutWindowLine(100);
        string quiet = NativeRuntime.CalloutWindowLine(110);
        Assert.StartsWith("PERF callouts: ", quiet); // frames: process-wide window (another report may run between)
    }

    private string VmsrThenNextBlock(uint start, uint written, bool arm64, uint vmsr = VmsrR0)
    {
        using var arena = new ArenaScope();
        using IArm64Runner? runner = arm64 ? Arm64Runner.Create() : null;
        const uint Second = CodeBase + 8;
        // the next block: denormal sum (FZ), default NaN (DN), a conversion by RMode
        WriteCode(CodeBase, VaddF32(20, 0, 1), vmsr, VaddF32(21, 0, 1), VaddF32(23, 5, 6), VcvtrS32F32(30, 8), SvcEnd);
        CpuState* s = CpuState.Allocate();
        try
        {
            Block first = BlockBuilder.Build(CodeBase, false);
            InitOperands(s, start);
            s->R[0] = written;
            string? error = Guard(() => CpuCore.Interpret(s, first));
            bool vector = (s->Fpscr & Vfp.FpscrVectorMask) != 0;
            uint exit = (uint)s->Exit;
            s->Exit = ExitReason.None;
            s->R[15] = Second;
            if (error == null && !vector)
            {
                error = Guard(() => CpuCore.Interpret(s, BlockBuilder.Build(Second, false)));
            }

            Snapshot interp = Take(s, error);
            interp.Exit = exit;

            InitOperands(s, start);
            s->R[0] = written;
            error = Guard(() => RunVmsrNative(s, first, arm64, runner));
            exit = (uint)s->Exit;
            s->Exit = ExitReason.None;
            s->R[15] = Second;
            if (error == null && !vector)
            {
                // the dispatcher runs short-vector code its own way; the scalar next block natively
                Block next = BlockBuilder.Build(Second, false);
                error = Guard(() => RunVmsrNative(s, next, arm64, runner));
            }

            Snapshot native = Take(s, error);
            native.Exit = exit;
            return interp.Error != null || native.Error != null ? $" threw: {interp.Error ?? "-"} vs {native.Error ?? "-"}" : Diff(interp, native);
        }
        finally
        {
            CpuState.Free(s);
        }
    }
}
