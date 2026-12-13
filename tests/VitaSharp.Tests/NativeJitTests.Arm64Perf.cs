using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Decoder = VitaSharp.Core.Cpu.Decoder;

namespace VitaSharp.Tests;

/// <summary>
/// Code quality of the ARM64 backend on typical loop blocks: host instructions executed per guest instruction (counted
/// in the sandbox while the block runs chained to itself through its link slot) and static code size, with every
/// optimisation of <see cref="Arm64Emitter.A64Opt"/> off, each one alone, and all on. Every run is also compared with
/// the interpreter, so the table doubles as a correctness check of each switch position.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>Loop bodies: each ends in a conditional branch back to its first instruction; r2 counts iterations.</summary>
    internal static readonly (string Name, bool Thumb, string Words)[] s_perfBlocks =
    [
        // ldr r3,[r0],#4; add r4,r4,r3; subs r2,r2,#1; bne loop
        ("arm sum", false, "E4903004,E0844003,E2522001,1AFFFFFB"),
        // add r5,r5,#1; cmp r5,r2; blt loop
        ("arm cmp loop", false, "E2855001,E1550002,BAFFFFFC"),
        // ldr r3,[r0],#4; cmp r3,r4; movgt r4,r3; subs r2,r2,#1; bne loop (running maximum: a GT region)
        ("arm max", false, "E4903004,E1530004,C1A04003,E2522001,1AFFFFFA"),
        // ldmia r1!,{r3-r6}; stmia r0!,{r3-r6}; subs r2,#1; bne loop
        ("thumb memcpy", true, "C978,C078,3A01,D1FB"),
        // ldrb r3,[r1,r5]; strb r3,[r0,r5]; adds r5,#1; cmp r5,r2; blt loop
        ("thumb bytecopy", true, "5D4B,5543,3501,4295,DBFA"),
        // vld1.32 {d0-d1},[r0]!; vmul.f32 q1,q0,q2; vmla.f32 q3,q1,q2; vadd.f32 q4,q3,q1; vst1.32 {d8-d9},[r1]!; subs r2,r2,#1; bne loop
        ("neon mla", false, "F4200A8D,F3002D54,F2026D54,F2068D42,F4018A8D,E2522001,1AFFFFF8"),
        // vqshl.s32 d0,d1,d2; vqshl.s32 d3,d4,d5; subs r2,r2,#1; bne loop (two SIMD callouts in a row)
        ("arm 2 callouts", false, "F2220411,F2253414,E2522001,1AFFFFFB"),
        // vldr s0,[r0]; vmul.f32 s1,s0,s2; vadd.f32 s3,s3,s1; add r0,r0,#4; subs r2,r2,#1; bne loop
        ("vfp dot", false, "ED900A00,EE600A01,EE711AA0,E2800004,E2522001,1AFFFFF9"),
        // vldr s0,[r0]; vldr s1,[r0,#4]; vmul.f32 s2,s0,s4; vmla.f32 s2,s1,s5; vadd.f32 s3,s3,s2; vmul.f32 s7,s3,s6;
        // add r0,r0,#8; subs r2,r2,#1; bne loop (single precision through odd and even S registers)
        ("vfp single", false, "ED900A00,EDD00A01,EE201A02,EE001AA2,EE711A81,EE613A83,E2800008,E2522001,1AFFFFF6"),
        // 4x4 matrix times vec4 in scalar single precision (9 + 7 vldr from r1/sp, 4 vmul + 12 vmla, 4 vstr to r0), then
        // subs r2,r2,#1; bne loop: Dead Space's hottest block on its busiest thread (sampled RIP, x64 4473 bytes for 40 instructions)
        // ldr r3,[r1,#4]; ldr r4,[r1,#8]; add r3,r3,r4; str r3,[r1,#12]; strh r4,[r1,#16]; ldrb r5,[r1,#20]; add r1,r1,#24;
        // subs r2,r2,#1; bne loop (fields of a struct through one base register)
        ("arm struct", false, "E5913004,E5914008,E0833004,E581300C,E1C141B0,E5D15014,E2811018,E2522001,1AFFFFF6"),
        // push {r4-r7}; pop {r4-r7}; subs r2,#1; bne loop (a function's register save and restore)
        ("thumb push pop", true, "B4F0,BCF0,3A01,D1FB"),
        ("vfp mat4 vec4", false, "ED9D6A01,EDD15A07,ED917A05,EDD17A06,EDD16A04,ED914A01,EDD14A02,ED915A03,EDD13A00,EE666A26,EE267A07,EE667A27,EE266A25,EDDD5A00,EE456AA3,EE057A84,EDD13A08,ED914A09,EE457AA4,EE056A85,EDD14A0A,EDDD5A02,ED915A0B,EE456AA3,EE057A84,EE457AA4,EE056A85,EDD13A0C,EDDD5A03,ED914A0D,EDD14A0E,ED915A0F,EE456AA3,EE057A84,EE457AA4,EE056A85,EDC06A00,ED806A03,ED807A01,EDC07A02,E2522001,1AFFFFD5"),
    ];

    private static byte[] GuestBytes(bool thumb, string words)
    {
        var bytes = new List<byte>();
        foreach (string w in words.Split(','))
        {
            uint v = Convert.ToUInt32(w, 16);
            if (!thumb)
            {
                bytes.AddRange(BitConverter.GetBytes(v));
            }
            else if (w.Length > 4)
            {
                bytes.AddRange([(byte)(v >> 16), (byte)(v >> 24), (byte)v, (byte)(v >> 8)]);
            }
            else
            {
                bytes.AddRange([(byte)v, (byte)(v >> 8)]);
            }
        }
        return bytes.ToArray();
    }

    private static void PerfState(CpuState* s, bool thumb, int iterations)
    {
        *s = default;
        s->MemBase = GuestMemory.Base;
        s->R[0] = DataBase + 0x1000;
        s->R[1] = DataBase + 0x4000;
        s->R[2] = (uint)iterations;
        s->R[5] = 0;
        s->R[13] = DataBase + 0x100;
        s->R[15] = CodeBase;
        s->Thumb = thumb ? 1u : 0u;
        s->Fpscr = 0x0300_0000;
        for (int i = 0; i < 32; i++)
        {
            s->D[i] = 0x3F80_0000_4000_0000UL + (ulong)i * 0x0001_0000_0001_0000UL;
        }
    }

    /// <summary>
    /// Runs <paramref name="iterations"/> loop iterations natively (first run unlinked, then linked to itself) and
    /// returns host instructions per loop iteration in the linked run, static words, and whether the state matched the
    /// interpreter.
    /// </summary>
    /// <summary>Host instructions per iteration of a self-linked loop. <paramref name="budgetOnly"/>: the sandbox runs the
    /// device's budget-only trampoline (no block counts), so the iterations are known from the loop count.</summary>
    private (double PerIter, int Words, string Diff) MeasureLoop(Arm64Sandbox sb, bool thumb, string words, int iterations, bool guards = false, bool budgetOnly = false)
    {
        Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
        code.Clear();
        GuestBytes(thumb, words).CopyTo(code);
        var cache = new BlockCache();
        if (guards)
        {
            cache.ArmDataAborts(); // the data abort guards (a data abort handler is registered)
        }

        Block b = cache.Get(CodeBase, thumb);
        // the loop's own block is its only known successor (the code after the loop is never decoded)
        CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs, successors: (pc, t) => pc == b.Start && t == thumb ? b : null)!;
        NativeCodeInfo info = cb.Native!.Value;
        CpuState* s = CpuState.Allocate();
        try
        {
            Span<byte> data = GuestMemory.Span(DataBase, 0x8000);
            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i * 7 + 3);
            }

            PerfState(s, thumb, iterations);
            while (s->R[15] == CodeBase && s->Exit == ExitReason.None)
            {
                CpuCore.Interpret(s, b);
            }

            Snapshot interp = Take(s, null);

            for (int i = 0; i < data.Length; i++)
            {
                data[i] = (byte)(i * 7 + 3);
            }

            PerfState(s, thumb, iterations);
            s->CycleAcc = 0;
            s->CheckWindow = 1L << 40;
            s->LinkBreak = 0;
            s->NBlocks = 0;
            s->NInstr = 0;
            sb.Run(s, cb.NativeEntry); // one iteration: the exit back to the loop is not linked yet
            Assert.Equal(budgetOnly ? 0 : 1, s->NBlocks);
            Assert.True(s->LastExitSlot != 0 && *(nint*)s->LastExitSlot == 0);
            *(nint*)s->LastExitSlot = cb.NativeEntry;
            s->NBlocks = 0;
            s->NInstr = 0;
            sb.Executed = 0;
            sb.Counting = true;
            sb.Run(s, cb.NativeEntry);
            sb.Counting = false;
            long blocks = budgetOnly ? iterations - 1 : s->NBlocks;
            Assert.Equal(iterations - 1, blocks);
            Snapshot native = Take(s, null);
            *(nint*)s->LastExitSlot = 0;
            return ((double)sb.Executed / blocks, info.Size / 4, Diff(interp, native));
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// Compare + branch fusion: every flag-setting form (CMP, CMN, TST, TEQ, ADDS, SUBS, ADCS, SBCS, MOVS with a shift
    /// carry) followed by an instruction under each of the 14 conditions, with operands at the flag edges, against the
    /// interpreter, with fusion on and off. The fused forms must also be shorter.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64FusedConditionsMatchInterpreter()
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        uint[] setters = [0xE1500001, 0xE1700001, 0xE1100001, 0xE1300001, 0xE0903001, 0xE0503001, 0xE0B03001, 0xE0D03001, 0xE1B03080];
        uint[] edge = [0, 1, 2, 0x7FFFFFFF, 0x80000000, 0x80000001, 0xFFFFFFFF, 0xFFFFFFFE, 0x12345678];
        var rng = new Random(77);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        int compared = 0, shorter = 0;
        // with the guest flags in NZCV every branch is fused, whatever the option says: the sizes to compare with are those
        // of the code without them (compiled only)
        Arm64Emitter.Runtime withoutNativeFlags = sb.Stubs;
        withoutNativeFlags.NativeFlags = false;
        int shorterThanUnfused = 0;
        var longerThanFused = new List<string>();
        // TST, TEQ and MOVS keep V (and C): with all four flags read after the block, the kept ones have to be put together
        // with the new ones in NZCV (MRS, UBFX, BFI, MSR), where the code without it stores only the flags that changed. It
        // is an allowance for the few pairs that need it, not for the three setters: their number is fixed too, and all the
        // pairs together may not be longer than the fused code
        uint[] keepsFlags = [0xE1100001, 0xE1300001, 0xE1B03080];
        const int MergeBytes = 4 * 4, MostPairsThatMerge = 14;
        int longerForKeptFlags = 0, nativeBytes = 0, fusedBytes = 0;
        var failures = new List<string>();
        try
        {
            foreach (uint setter in setters)
            {
                for (uint cond = 0; cond < 14; cond++)
                {
                    uint[] prog = [setter, cond << 28 | 0x03A02001, (cond ^ 1) << 28 | 0x03A02002, 0xE12FFF1E];
                    byte[] bytes = prog.SelectMany(BitConverter.GetBytes).ToArray();
                    bytes.CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                    Block b = BlockBuilder.Build(CodeBase, false);
                    int[] size = new int[2];
                    for (int fused = 0; fused < 2; fused++)
                    {
                        Arm64Emitter.Opts = fused == 1 ? old | Arm64Emitter.A64Opt.FuseBranch : old & ~Arm64Emitter.A64Opt.FuseBranch;
                        CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                        size[fused] = (cb.Native!.Value).Size;
                        for (int k = 0; k < 24; k++)
                        {
                            var st = new RandomState(rng);
                            st.Regs[0] = edge[rng.Next(edge.Length)];
                            st.Regs[1] = rng.Next(3) == 0 ? (uint)rng.NextInt64() : edge[rng.Next(edge.Length)];
                            st.Flags = (uint)rng.Next(16) << 28;
                            st.Apply(s, false);
                            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                            st.Apply(s, false);
                            Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                            compared++;
                            string d = Diff(interp, native);
                            if (d.Length > 0 && failures.Count < 10)
                            {
                                failures.Add($"{setter:X8} cond {cond} fused {fused} r0 {st.Regs[0]:X8} r1 {st.Regs[1]:X8} flags {st.Flags:X8}:{d}");
                            }
                        }
                    }
                    if (size[1] < size[0])
                    {
                        shorter++;
                    }

                    if (sb.Stubs.NativeFlags)
                    {
                        Arm64Emitter.Opts = old & ~Arm64Emitter.A64Opt.FuseBranch;
                        int unfused = NativeArm64Compiler.Instance.Compile(b, withoutNativeFlags)!.Native!.Value.Size;
                        Arm64Emitter.Opts = old | Arm64Emitter.A64Opt.FuseBranch;
                        int fusedSize = NativeArm64Compiler.Instance.Compile(b, withoutNativeFlags)!.Native!.Value.Size;
                        int nativeSize = Math.Max(size[0], size[1]);
                        shorterThanUnfused += nativeSize < unfused ? 1 : 0;
                        nativeBytes += nativeSize;
                        fusedBytes += fusedSize;
                        bool merges = keepsFlags.Contains(setter);
                        longerForKeptFlags += merges && nativeSize > fusedSize ? 1 : 0;
                        if (nativeSize > fusedSize + (merges ? MergeBytes : 0))
                        {
                            longerThanFused.Add($"{setter:X8} cond {cond}: {nativeSize} bytes with native flags, {fusedSize} fused and {unfused} unfused without");
                        }
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} runs; fused code shorter for {shorter} of {setters.Length * 14} setter/condition pairs");
        Assert.True(failures.Count == 0, string.Join("\n", failures));
        if (sb.Stubs.NativeFlags)
        {
            output.WriteLine($"native flags: {shorterThanUnfused} pairs shorter than unfused code without them, {longerForKeptFlags} longer than fused code without them for the flags their setter keeps (at most {MergeBytes} bytes), {longerThanFused.Count} longer otherwise; {nativeBytes} bytes in all, {fusedBytes} fused without them");
            Assert.True(longerThanFused.Count == 0, string.Join("\n", longerThanFused));
            Assert.True(longerForKeptFlags <= MostPairsThatMerge, $"{longerForKeptFlags} pairs longer for the flags their setter keeps");
            Assert.True(nativeBytes <= fusedBytes, $"{nativeBytes} bytes with native flags, {fusedBytes} fused without them");
            // the six setters of all four flags, under every condition
            Assert.True(shorterThanUnfused >= 6 * 14, $"native flags shortened only {shorterThanUnfused} blocks");
            return;
        }

        // CMP/CMN/ADDS/SUBS/ADCS/SBCS under HI/LS/GT/LE save four instructions (GE/LT save one, which the literal pool's
        // 8-byte alignment can absorb); TST/TEQ/MOVS leave C/V to older flags and are not fused for those conditions
        Assert.True(shorter >= 6 * 4, $"fusion shortened only {shorter} blocks");
    }

    /// <summary>The VFP fast-path mode check (<see cref="Arm64Emitter.A64Opt.FastFpCheck"/>) at every FPSCR bit around
    /// the mode field (LEN, the reserved bit 19, STRIDE, RMode, FZ, DN, AHP, QC and the flags), against the interpreter.</summary>
    [Arm64SandboxFact]
    public void Arm64VfpModeCheckEdges()
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        // vadd.f32 s3,s1,s4; vmul.f64 d5,d6,d7; vcmp.f32 s1,s4; b .
        uint[] prog = [0xEE701A82, 0xEE265B07, 0xEEF40A42, 0xEAFFFFFE];
        prog.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Block b = BlockBuilder.Build(CodeBase, false);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        var rng = new Random(91);
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        try
        {
            foreach (bool fast in new[] { false, true })
            {
                Arm64Emitter.Opts = fast ? old | Arm64Emitter.A64Opt.FastFpCheck : old & ~Arm64Emitter.A64Opt.FastFpCheck;
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                for (int bit = 15; bit <= 31; bit++)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        var st = new RandomState(rng);
                        for (int i = 0; i < 32; i++)
                        {
                            st.D[i] = CpuFuzzTests.RandomSpecialSimd(rng);
                        }

                        st.Fpscr = 0x0300_0000u ^ (1u << bit);
                        st.Apply(s, false);
                        Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                        st.Apply(s, false);
                        Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                        string d = Diff(interp, native);
                        if (d.Length > 0 && failures.Count < 10)
                        {
                            failures.Add($"fast {fast} fpscr {st.Fpscr:X8}:{d}");
                        }
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// The SIMD register cache (<see cref="Arm64Emitter.A64Opt.VecCache"/>) under stress: long ARM blocks whose NEON,
    /// VFP, VMOV core/S, VLDR/VSTR and conditional VFP instructions all use D0-D7 / S0-S15 (so cached registers are
    /// reused, overwritten through every other path, and reloaded after FpOp handler calls when FPSCR is not in the Vita
    /// mode), against the interpreter with the cache on and off.
    /// </summary>
    private static readonly NeonClass[] s_neonNoMemory =
        [NeonClass.ThreeSame, NeonClass.ThreeSameFloat, NeonClass.ThreeSameFloat, NeonClass.Scalar, NeonClass.Shift, NeonClass.Misc, NeonClass.Vext, NeonClass.Vtbl, NeonClass.ThreeDiff];

    [Arm64SandboxTheory]
    [InlineData(400, 3101)]
    public void Arm64SimdCacheMatchesInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, insts = 0, detailed = 0, withCallouts = 0;
        const uint LowRegs = ~(0x00400000u | 0x00088000u | 0x000000A8u); // D/N/M bits and the top bit of each field: D0-D7, S0-S15
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var code = new List<byte>();
                int n = rng.Next(6, 16);
                for (int k = 0, attempts = 0; k < n && attempts < 400; attempts++)
                {
                    uint r = (uint)rng.NextInt64();
                    uint ins = rng.Next(12) switch
                    {
                        < 4 => RandomNeon(rng, s_neonNoMemory[rng.Next(s_neonNoMemory.Length)]) & LowRegs,
                        < 7 => ((rng.Next(4) == 0 ? (uint)rng.Next(14) : 14u) << 28) | 0x0E000A00u | (r & 0x00FFF1EF & LowRegs), // VFP data processing
                        7 => 0xEE000A10u | (r & 0x00106000) | 0x1000 | (r & 0x00070080),                                            // VMOV S0-S15 <-> r1/r3/r5/r7
                        8 => 0xED900B00u | (r & 0x0000700F),                                                                        // VLDR d0-d7, [r0, #0-60]
                        9 => 0xED800B00u | (r & 0x0000700F),                                                                        // VSTR
                        // callouts (handler calls, FPCR switched to the host mode): MRS r1/r3/r5/r7, APSR; MSR APSR_nzcvq, r3;
                        // VQSHL/VQRSHL (register), a SIMD-only callout
                        10 => rng.Next(3) == 0 ? 0xE128F003u : 0xE10F1000u | (r & 0x6000),
                        _ => (0xF2000410u | (r & 0x01300100) | (r & 0x00076007 & LowRegs)) & ~0x40u,
                    };
                    DecodedInst d = Decoder.DecodeArm(ins, CodeBase);
                    if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false))
                    {
                        continue;
                    }

                    if (d.Op.ToString().StartsWith("Neon_") && !SimdDefined(ins, false))
                    {
                        continue;
                    }

                    code.AddRange(BitConverter.GetBytes(ins));
                    k++;
                }
                if (code.Count == 0)
                {
                    continue;
                }

                code.AddRange([0xFE, 0xFF, 0xFF, 0xEA]);
                code.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, false);
                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Regs[0] = DataBase + 0x400;
                st.Fpscr = rng.Next(4) != 0 ? (uint)rng.Next(16) << 28 | 0x0300_0000 : (uint)rng.Next(16) << 28 | (uint)rng.Next(16) << 22;
                st.Apply(s, false);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                if (NativeArm64Compiler.NewFrontend().Translate(b).Callouts > 0)
                {
                    withCallouts++;
                }

                for (int mode = 0; mode < 4; mode++)
                {
                    bool cache = (mode & 1) != 0, lazy = (mode & 2) != 0;
                    Arm64Emitter.A64Opt o = old & ~(Arm64Emitter.A64Opt.VecCache | Arm64Emitter.A64Opt.LazyFpcr);
                    Arm64Emitter.Opts = o | (cache ? Arm64Emitter.A64Opt.VecCache : 0) | (lazy ? Arm64Emitter.A64Opt.LazyFpcr : 0);
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    st.Apply(s, false);
                    Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                    compared++;
                    insts += b.Insts.Length;
                    string diff = Diff(interp, native);
                    if (diff.Length > 0)
                    {
                        if (detailed++ < 4)
                        {
                            output.WriteLine($"--- cache {cache} lazy fpcr {lazy} fpscr {st.Fpscr:X8}{diff}\n{DescribeArm64(b, cb)}");
                        }

                        Record(failures, $"cache {cache} lazy {lazy}", b, diff);
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} runs ({insts} instructions, {withCallouts} blocks with callouts); failing kinds {failures.Count}");
        Assert.True(withCallouts > iterations / 10, "too few blocks with callouts");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>
    /// Single-precision VFP in the SIMD register cache (<see cref="Arm64Emitter.A64Opt.SingleCache"/>): long ARM blocks
    /// of scalar VFP over S0-S15 (odd and even halves of D0-D7, mostly single precision, some doubles), VMOV Sn/Rt both
    /// ways, VLDR/VSTR of S and D registers, NEON ops on the same D registers and VMRS/VMSR-free FPSCR modes, against the
    /// interpreter with the single cache, the write-back cache and the direct VLDR/VSTR S
    /// (<see cref="Arm64Emitter.A64Opt.SingleDirect"/>) each on and off; some VLDR/VSTR S are conditional.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(500, 4202)]
    public void Arm64SingleCacheMatchesInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, insts = 0, detailed = 0;
        const uint LowRegs = ~(0x00400000u | 0x00088000u | 0x000000A8u); // D0-D7, S0-S15
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var code = new List<byte>();
                int n = rng.Next(6, 20);
                for (int k = 0, attempts = 0; k < n && attempts < 400; attempts++)
                {
                    uint r = (uint)rng.NextInt64();
                    uint ins = rng.Next(16) switch
                    {
                        // VFP data processing, single precision (sz = 0) most of the time
                        < 7 => 0xEE000A00u | (r & 0x00FFF0EF & LowRegs),
                        7 => 0xEE000A00u | (r & 0x00FFF1EF & LowRegs),
                        // VMOV Sn <-> r1/r3/r5/r7
                        8 or 9 => 0xEE000A10u | (r & 0x00106000) | 0x1000 | (r & 0x00070080),
                        // VLDR/VSTR S0-S15, [r0, #0-60]; sometimes conditional (a region: the cache across a label)
                        10 => (rng.Next(4) == 0 ? (uint)rng.Next(14) << 28 | 0x0D900A00u : 0xED900A00u) | (r & 0x0040700F),
                        11 => (rng.Next(4) == 0 ? (uint)rng.Next(14) << 28 | 0x0D800A00u : 0xED800A00u) | (r & 0x0040700F),
                        // VLDR/VSTR D0-D7
                        12 => 0xED900B00u | (r & 0x0000700F),
                        13 => 0xED800B00u | (r & 0x0000700F),
                        _ => RandomNeon(rng, s_neonNoMemory[rng.Next(s_neonNoMemory.Length)]) & LowRegs,
                    };
                    DecodedInst d = Decoder.DecodeArm(ins, CodeBase);
                    if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false))
                    {
                        continue;
                    }

                    if (d.Op.ToString().StartsWith("Neon_") && !SimdDefined(ins, false))
                    {
                        continue;
                    }

                    code.AddRange(BitConverter.GetBytes(ins));
                    k++;
                }
                if (code.Count == 0)
                {
                    continue;
                }

                code.AddRange([0xFE, 0xFF, 0xFF, 0xEA]);
                code.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, false);
                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Regs[0] = DataBase + 0x400;
                // mostly the Vita mode (inline VFP), sometimes another one (the block interprets or takes handlers)
                st.Fpscr = rng.Next(6) != 0 ? (uint)rng.Next(16) << 28 | 0x0300_0000 : (uint)rng.Next(16) << 28 | (uint)rng.Next(16) << 22;
                st.Apply(s, false);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                for (int mode = 0; mode < 8; mode++)
                {
                    bool single = (mode & 1) != 0, lazy = (mode & 2) != 0, direct = (mode & 4) != 0;
                    if (direct && !single)
                    {
                        continue; // SingleDirect works on the single cache
                    }

                    Arm64Emitter.A64Opt o = old & ~(Arm64Emitter.A64Opt.SingleCache | Arm64Emitter.A64Opt.LazyVec | Arm64Emitter.A64Opt.SingleDirect);
                    Arm64Emitter.Opts = o | (single ? Arm64Emitter.A64Opt.SingleCache : 0) | (lazy ? Arm64Emitter.A64Opt.LazyVec : 0)
                        | (direct ? Arm64Emitter.A64Opt.SingleDirect : 0);
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    st.Apply(s, false);
                    Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                    compared++;
                    insts += b.Insts.Length;
                    string diff = Diff(interp, native);
                    if (diff.Length > 0)
                    {
                        if (detailed++ < 4)
                        {
                            output.WriteLine($"--- single {single} lazy {lazy} direct {direct} fpscr {st.Fpscr:X8}{diff}\n{DescribeArm64(b, cb)}");
                        }

                        Record(failures, $"single {single} lazy {lazy} direct {direct}", b, diff);
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} runs ({insts} instructions); failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>
    /// Deferred conditional regions (<see cref="Arm64Emitter.A64Opt.DeferRegions"/>) under stress: long ARM blocks of
    /// conditional data processing (flag setters and not, inside and outside the regions), conditional loads/stores,
    /// conditional MRS/MSR APSR (core callouts: a flush and invalidation inside the region) and VQSHL (SIMD-only
    /// callouts), against the interpreter with the option on and off.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(600, 3301)]
    public void Arm64DeferredRegionsMatchInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, shorter = 0, longer = 0, detailed = 0;
        int wordsSaved = 0, wordsAdded = 0, mostAdded = 0, wordsWithout = 0;
        // with static registers and the guest flags in NZCV, what a region would keep back is stored before its branch already:
        // the option has nothing left to shorten, and the code is held against that of static registers alone (compiled only)
        bool nothingToDefer = sb.Stubs.StaticRegs && sb.Stubs.NativeFlags;
        Arm64Emitter.Runtime withoutNativeFlags = sb.Stubs;
        withoutNativeFlags.NativeFlags = false;
        int wordsWith = 0, wordsStaticOnly = 0;
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var code = new List<byte>();
                int n = rng.Next(4, 28);
                for (int k = 0, attempts = 0; k < n && attempts < 400; attempts++)
                {
                    uint r = (uint)rng.NextInt64();
                    uint cond = rng.Next(3) == 0 ? 14u : (uint)rng.Next(14);
                    uint ins = rng.Next(10) switch
                    {
                        // data processing, r0-r7, immediate or shifted register
                        < 6 => (cond << 28) | (r & 0x03F77F67) & ~(rng.Next(2) == 0 ? 0x02000000u : 0x10u),
                        6 => (cond << 28) | 0x05800000u | (r & 0x00106000) | 0x1000 | (r & 0x3FC), // LDR/STR r1/r3/r5/r7, [r0, #imm]
                        7 => (cond << 28) | (rng.Next(3) == 0 ? 0x0128F003u : 0x010F1000u | (r & 0x6000)), // MSR APSR_nzcvq, r3 / MRS
                        8 => (cond << 28) | 0x00100000u | (r & 0x00E00000) | (r & 0x00077007) & ~0x8000u, // flag setters, Rd r0-r7
                        _ => (0xF2000410u | (r & 0x01300100) | (r & 0x00076007)) & ~0x40u,  // VQSHL/VQRSHL d, d, d
                    };
                    if (rng.Next(10) == 0)
                    {
                        ins = (cond << 28) | 0x0A000000u; // a conditional branch (ends the block)
                    }

                    DecodedInst d = Decoder.DecodeArm(ins, CodeBase);
                    if (d.EndsBlock && d.Op.ToString() != "A32_B" || CpuFuzzTests.IsUnpredictable(d, false))
                    {
                        continue;
                    }

                    if (d.Op.ToString().StartsWith("Neon_") && !SimdDefined(ins, false))
                    {
                        continue;
                    }

                    code.AddRange(BitConverter.GetBytes(ins));
                    k++;
                    if (d.EndsBlock)
                    {
                        break;
                    }
                }
                if (code.Count == 0)
                {
                    continue;
                }

                code.AddRange([0xFE, 0xFF, 0xFF, 0xEA]);
                code.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, false);
                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Regs[0] = DataBase + 0x400;
                st.Apply(s, false);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                int[] words = new int[2];
                for (int mode = 0; mode < 2; mode++)
                {
                    Arm64Emitter.Opts = mode == 1 ? old | Arm64Emitter.A64Opt.DeferRegions : old & ~Arm64Emitter.A64Opt.DeferRegions;
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    words[mode] = (cb.Native!.Value).Size;
                    st.Apply(s, false);
                    Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                    compared++;
                    string diff = Diff(interp, native);
                    if (diff.Length > 0)
                    {
                        if (detailed++ < 4)
                        {
                            output.WriteLine($"--- deferred {mode == 1}{diff}\n{DescribeArm64(b, cb)}");
                        }

                        Record(failures, $"deferred {mode == 1}", b, diff);
                    }
                }
                wordsWithout += words[0] / 4;
                wordsWith += words[1] / 4;
                if (nothingToDefer)
                {
                    Arm64Emitter.Opts = old | Arm64Emitter.A64Opt.DeferRegions;
                    wordsStaticOnly += NativeArm64Compiler.Instance.Compile(b, withoutNativeFlags)!.Native!.Value.Size / 4;
                }

                if (words[1] < words[0])
                {
                    wordsSaved += (words[0] - words[1]) / 4;
                    shorter++;
                }

                if (words[1] > words[0])
                {
                    int added = (words[1] - words[0]) / 4;
                    wordsAdded += added;
                    mostAdded = Math.Max(mostAdded, added);
                    longer++;
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} runs, {shorter} blocks shorter, {longer} longer with deferred regions; failing kinds {failures.Count}");
        output.WriteLine($"{wordsSaved} words saved in the shorter blocks, {wordsAdded} added in the longer ones (at most {mostAdded} in one block), of {wordsWithout} words without deferred regions");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        if (nothingToDefer)
        {
            output.WriteLine($"{wordsWith} words with both options, {wordsStaticOnly} with static registers alone");
            Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
            Assert.True(longer == 0, "deferred regions made code longer");
            Assert.True(wordsWith <= wordsStaticOnly, $"{wordsWith} words with native flags, {wordsStaticOnly} without them");
            return;
        }

        Assert.True(shorter > 2 * longer && shorter > 0, "deferred regions made code longer");
        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.Successors"/>: random blocks ending in a conditional branch, with random target and
    /// fall-through blocks (often starting with a flag setter or a register move, so stores become dead). The native
    /// block runs with the stores its successors overwrite dropped, then the successor runs in the interpreter; the state
    /// after the successor must equal running both in the interpreter. Core callouts (MRS/MSR) keep every store.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(500, 4407)]
    public void Arm64DeadSuccessorStoresMatchInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, shorter = 0, longer = 0, detailed = 0;
        long dropped0 = NativeArm64Compiler.DeadStoresDropped;
        const uint Target = CodeBase + 0x400;
        uint RandomIns(uint cond)
        {
            while (true)
            {
                uint r = (uint)rng.NextInt64();
                uint ins = rng.Next(12) switch
                {
                    < 5 => (cond << 28) | (r & 0x03F77F67) & ~(rng.Next(2) == 0 ? 0x02000000u : 0x10u), // data processing r0-r7
                    5 => (cond << 28) | 0x05800000u | (r & 0x00106000) | 0x1000 | (r & 0x3FC),             // LDR/STR r1/r3/r5/r7, [r0, #imm]
                    6 => (cond << 28) | 0x03A00000u | (r & 0x7000) | (r & 0xFF),                           // MOV r0-r7, #imm
                    7 => (cond << 28) | 0x00A00000u | (r & 0x00077007) & ~0x8000u,                         // ADC (reads C)
                    8 when rng.Next(4) == 0 => (cond << 28) | (rng.Next(3) == 0 ? 0x0128F003u : 0x010F1000u | (r & 0x6000)), // MSR / MRS
                    _ => (cond << 28) | 0x00100000u | (r & 0x00E00000) | (r & 0x00077007) & ~0x8000u,     // flag setters, Rd r0-r7
                };
                DecodedInst d = Decoder.DecodeArm(ins, CodeBase);
                if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false))
                {
                    continue;
                }

                return ins;
            }
        }
        uint Cond() => rng.Next(3) == 0 ? (uint)rng.Next(14) : 14u;
        byte[] Words(List<uint> w) => w.SelectMany(BitConverter.GetBytes).ToArray();
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var a = new List<uint>();
                int n = rng.Next(1, 10);
                for (int k = 0; k < n; k++)
                {
                    a.Add(RandomIns(Cond()));
                }

                uint bpc = CodeBase + 4u * (uint)a.Count;
                a.Add(((uint)rng.Next(14) << 28) | 0x0A000000u | (((Target - (bpc + 8)) >> 2) & 0xFFFFFF)); // bcond Target
                // the fall-through block follows the branch, the target block is at Target; both end in "b ."
                List<uint> Successor()
                {
                    var w = new List<uint>();
                    int m = rng.Next(0, 6);
                    if (rng.Next(3) != 0)
                    {
                        w.Add(RandomIns(14));
                    }

                    for (int k = 0; k < m; k++)
                    {
                        w.Add(RandomIns(Cond()));
                    }

                    w.Add(0xEAFFFFFE);
                    return w;
                }
                List<uint> fall = Successor();
                Span<byte> code = GuestMemory.Span(CodeBase, 0x800);
                code.Clear();
                Words(a).CopyTo(code);
                Words(fall).CopyTo(code[(4 * a.Count)..]);
                Words(Successor()).CopyTo(code[0x400..]);
                var blocks = new Dictionary<(uint, bool), Block>();
                Block Get(uint pc, bool thumb) => blocks.TryGetValue((pc, thumb), out Block? x) ? x : blocks[(pc, thumb)] = BlockBuilder.Build(pc, thumb);
                Block b = Get(CodeBase, false);
                var st = new RandomState(rng);
                st.Regs[0] = DataBase + 0x400;
                st.Apply(s, false);
                Snapshot interp = Take(s, Guard(() => { CpuCore.Interpret(s, b); CpuCore.Interpret(s, Get(s->R[15], false)); }));
                int[] words = new int[2];
                for (int mode = 0; mode < 2; mode++)
                {
                    Arm64Emitter.Opts = mode == 1 ? old | Arm64Emitter.A64Opt.Successors : old & ~Arm64Emitter.A64Opt.Successors;
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs, successors: Get)!;
                    words[mode] = (cb.Native!.Value).Size;
                    st.Apply(s, false);
                    Snapshot native = Take(s, Guard(() => { RunArm64(sb, s, cb.NativeEntry); CpuCore.Interpret(s, Get(s->R[15], false)); }));
                    compared++;
                    string diff = Diff(interp, native);
                    if (diff.Length > 0)
                    {
                        if (detailed++ < 4)
                        {
                            output.WriteLine($"--- successors {mode == 1}{diff}\n{DescribeArm64(b, cb)}\nfall: {string.Join(",", fall.Select(x => x.ToString("X8")))}");
                        }

                        Record(failures, $"successors {mode == 1}", b, diff);
                    }
                }
                if (words[1] < words[0])
                {
                    shorter++;
                }

                if (words[1] > words[0])
                {
                    longer++;
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        long dropped = NativeArm64Compiler.DeadStoresDropped - dropped0;
        output.WriteLine($"compared {compared} runs, {dropped} stores dropped, {shorter} blocks shorter, {longer} longer; failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }
        // static size may grow: R15 moves to each exit's dispatcher paths (StateLiveness.ColdPc), off the linked path
        Assert.True(dropped > 0 && shorter > 0, "no stores dropped");
        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.BackEdgeBreak"/>: with LinkBreak set and a full pacing window left, a linked forward
    /// exit chains on and the linked back edge returns (two blocks); without the option the first exit returns.
    /// The pinned counters must also hand the dispatcher the right block and cycle totals.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64LinkBreakOnBackEdges()
    {
        if (Arm64Runner.Native)
        {
            return; // the switches change the trampoline (sandbox only)
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        // A: add r0,r0,#1; b B ; B: add r1,r1,#1; b A
        uint[] prog = [0xE2800001, 0xEA000000, 0xE320F000, 0xE2811001, 0xEAFFFFFA];
        prog.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (bool backEdge in new[] { true, false })
            {
                Arm64Emitter.Opts = backEdge ? old | Arm64Emitter.A64Opt.BackEdgeBreak : old & ~Arm64Emitter.A64Opt.BackEdgeBreak;
                using var sb = new Arm64Sandbox();
                Block a = BlockBuilder.Build(CodeBase, false);
                Block b = BlockBuilder.Build(CodeBase + 0xC, false);
                CompiledBlock ca = NativeArm64Compiler.Instance.Compile(a, sb.Stubs)!;
                CompiledBlock cbb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                var entries = new Dictionary<uint, nint> { [a.Start] = ca.NativeEntry, [b.Start] = cbb.NativeEntry };
                *s = default;
                s->MemBase = GuestMemory.Base;
                s->R[15] = CodeBase;
                for (int link = 0; link < 2; link++) // link A -> B, then B -> A
                {
                    s->CycleAcc = 0;
                    s->CheckWindow = 1L << 40;
                    s->LinkBreak = 0;
                    s->NBlocks = 0;
                    s->NInstr = 0;
                    sb.Run(s, entries[s->R[15]]);
                    Assert.Equal(1, s->NBlocks);
                    *(nint*)s->LastExitSlot = entries[s->R[15]];
                }
                s->R[15] = CodeBase;
                s->CycleAcc = 5;
                s->CheckWindow = 1L << 40;
                s->LinkBreak = 1;
                s->NBlocks = 0;
                s->NInstr = 0;
                sb.Run(s, ca.NativeEntry);
                Assert.Equal(backEdge ? 2 : 1, s->NBlocks);
                Assert.Equal(5 + a.Cycles + (backEdge ? b.Cycles : 0), s->CycleAcc);
                Assert.Equal(backEdge ? CodeBase : CodeBase + 0xC, s->R[15]);
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.NoBlockCounts"/>: a self-linked loop on the budget-only trampoline keeps the cycle
    /// budget exact, leaves the block counts alone and ends in the interpreter's state; its linked exit also leaves R15
    /// to the dispatcher path (<see cref="StateLiveness.ColdPc"/>), and the loop must still end at the right address. Its guest
    /// store marks the page through the pinned dirty-table register.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64BudgetOnlyCounters()
    {
        if (Arm64Runner.Native)
        {
            return; // the switch changes the trampoline (sandbox only)
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        // loop: add r0,r0,#3; str r0,[r1]; subs r2,r2,#1; bne loop; b .
        uint[] prog = [0xE2800003, 0xE5810000, 0xE2522001, 0x1AFFFFFB, 0xEAFFFFFE];
        prog.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        using var sb = new Arm64Sandbox(countInstructions: false, noBlockCounts: true);
        Block b = BlockBuilder.Build(CodeBase, false);
        CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs, successors: (pc, t) => pc == b.Start && !t ? b : null)!;
        CpuState* s = CpuState.Allocate();
        try
        {
            *s = default;
            s->MemBase = GuestMemory.Base;
            s->R[15] = CodeBase;
            s->R[1] = DataBase + 0x10;
            s->R[2] = 10;
            s->NBlocks = 7;
            s->NInstr = 9;
            s->CycleAcc = 0;
            s->CheckWindow = 1L << 40;
            s->LinkBreak = 0;
            DirtyPages.Table[DataBase >> DirtyPages.PageShift] = 0;
            sb.Run(s, cb.NativeEntry); // one iteration: the back edge is not linked yet
            Assert.Equal(1, DirtyPages.Table[DataBase >> DirtyPages.PageShift]); // the out-of-line mark (pinned table base)
            Assert.Equal(CodeBase, s->R[15]);
            *(nint*)s->LastExitSlot = cb.NativeEntry;
            sb.Run(s, cb.NativeEntry);
            Assert.Equal(30u, s->R[0]);
            Assert.Equal(0u, s->R[2]);
            Assert.Equal(CodeBase + 16, s->R[15]);
            Assert.Equal(30u, GuestMemory.Read<uint>(DataBase + 0x10));
            Assert.Equal(1u, s->Z);
            Assert.Equal(10 * b.Cycles, s->CycleAcc);
            Assert.Equal(7, s->NBlocks);
            Assert.Equal(9, s->NInstr);
            *(nint*)s->LastExitSlot = 0;
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.GroupMarks"/>: blocks of STR/STRB/STRH/STRD/STMDB through one or two base registers
    /// at random offsets around page boundaries. Every page a store wrote must be marked dirty, or be the page after a
    /// marked one (the sweep's rule), and memory must match the interpreter; grouping must leave fewer marks.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(400, 5501)]
    public void Arm64GroupedDirtyMarksCoverStores(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        int fewer = 0, more = 0;
        var failures = new List<string>();
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var words = new List<uint>();
                int n = rng.Next(2, 9);
                for (int k = 0; k < n; k++)
                {
                    uint rn = (uint)rng.Next(2) * 8;            // r0 or r8
                    uint rt = 1 + (uint)rng.Next(6);
                    uint imm = (uint)rng.Next(rng.Next(2) == 0 ? 64 : 4096) & ~3u;
                    words.Add(rng.Next(6) switch
                    {
                        0 => 0xE5C00000u | rn << 16 | rt << 12 | imm,                                   // STRB rt, [rn, #imm]
                        1 => 0xE1C000B0u | rn << 16 | rt << 12 | (imm & 0xF0) << 4 | (imm & 0xF),      // STRH rt, [rn, #imm8]
                        2 => 0xE1C000F0u | rn << 16 | 2u << 12 | (imm & 0xF0) << 4 | (imm & 0xF & ~7u), // STRD r2, r3, [rn, #imm8]
                        3 => 0xE9200000u | rn << 16 | 0x00FEu,                                           // STMDB rn!, {r1-r7}
                        _ => 0xE5800000u | rn << 16 | rt << 12 | imm,                                    // STR rt, [rn, #imm]
                    });
                    if (rng.Next(5) == 0)
                    {
                        words.Add(0xE2800000u | rn << 16 | rn << 12 | (uint)rng.Next(256)); // add rn, rn, #imm
                    }
                }
                words.Add(0xEAFFFFFE);
                words.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, false);
                var st = new RandomState(rng);
                // bases a little below a page boundary of the data area (stores cross into the next page)
                st.Regs[0] = DataBase + 0x2000 - (uint)rng.Next(0x200) * 4;
                st.Regs[8] = DataBase + 0x5000 - (uint)rng.Next(0x200) * 4;
                st.Apply(s, false);
                byte[] before = GuestMemory.Span(DataBase, (int)DataSize).ToArray();
                CpuCore.Interpret(s, b);
                Snapshot interp = Take(s, null);
                byte[] after = interp.Mem;
                int[] marks = new int[2];
                for (int mode = 0; mode < 2; mode++)
                {
                    // without the shared pointer (A64Opt.BaseOffset folds stores only with grouped marks: the sizes would
                    // compare two changes; Arm64BaseOffsetMatchesInterpreter covers both together)
                    Arm64Emitter.A64Opt o = old & ~Arm64Emitter.A64Opt.BaseOffset;
                    Arm64Emitter.Opts = mode == 1 ? o | Arm64Emitter.A64Opt.GroupMarks : o & ~Arm64Emitter.A64Opt.GroupMarks;
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    st.Apply(s, false);
                    uint p0 = DataBase >> DirtyPages.PageShift, pages = DataSize >> DirtyPages.PageShift;
                    for (uint p = 0; p <= pages; p++)
                    {
                        DirtyPages.Table[p0 + p] = 0;
                    }

                    RunArm64(sb, s, cb.NativeEntry);
                    Snapshot native = Take(s, null);
                    string diff = Diff(interp, native);
                    if (diff.Length > 0)
                    {
                        failures.Add($"group {mode == 1}: {diff}");
                    }

                    for (int i = 0; i < after.Length; i++)
                    {
                        if (after[i] == before[i])
                        {
                            continue;
                        }

                        uint pg = (DataBase + (uint)i) >> DirtyPages.PageShift;
                        if (DirtyPages.Table[pg] == 0 && DirtyPages.Table[pg - 1] == 0)
                        {
                            failures.Add($"group {mode == 1}: page {pg:X} written, not marked\n{DescribeArm64(b, cb)}");
                            break;
                        }
                    }
                    marks[mode] = (cb.Native!.Value).Size; // fewer marks: shorter code
                }
                if (marks[1] < marks[0])
                {
                    fewer++;
                }

                if (marks[1] > marks[0])
                {
                    more++;
                }

                if (failures.Count > 3)
                {
                    break;
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"{fewer} blocks shorter with grouped marks, {more} longer");
        foreach (string f in failures)
        {
            output.WriteLine(f);
        }

        Assert.True(failures.Count == 0, failures.FirstOrDefault());
        Assert.True(fewer > 0 && more == 0);
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.Superblocks"/>: three random ARM or Thumb blocks in a row, the first two ending in a
    /// conditional branch (B&lt;c&gt;, B&lt;c&gt;.W in Thumb) to a far "b ." and the last in "b .", compiled as one
    /// superblock. One native run must leave the state the interpreter leaves after running the same blocks until a
    /// branch is taken or the last block ends, and charge the cycles of exactly the blocks it ran.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(false, 300, 6601)]
    [InlineData(true, 300, 6602)]
    public void Arm64SuperblocksMatchInterpreter(bool thumb, int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        int chained = 0;
        const uint Target = CodeBase + 0x800;
        try
        {
            Arm64Emitter.Opts = old | Arm64Emitter.A64Opt.Superblocks;
            for (int it = 0; it < iterations && failures.Count < 4; it++)
            {
                var code = new List<byte>();
                void Arm(uint w) => code.AddRange(BitConverter.GetBytes(w));
                void T16(uint h) => code.AddRange(BitConverter.GetBytes((ushort)h));
                for (int blk = 0; blk < 3; blk++)
                {
                    int n = rng.Next(1, 6);
                    for (int k = 0; k < n; k++)
                    {
                        uint r = (uint)rng.NextInt64();
                        if (!thumb)
                        {
                            uint cond = rng.Next(3) == 0 ? (uint)rng.Next(14) : 14u;
                            uint ins = rng.Next(3) switch
                            {
                                0 => (cond << 28) | 0x05800000u | (r & 0x00106000) | 0x1000 | (r & 0x3FC), // LDR/STR r1/r3/r5/r7, [r0, #imm]
                                1 => (cond << 28) | 0x00100000u | (r & 0x00E00000) | (r & 0x00077007) & ~0x8000u, // flag setters
                                _ => (cond << 28) | (r & 0x03F77F67) & ~0x10u,                               // data processing
                            };
                            DecodedInst d = Decoder.DecodeArm(ins, CodeBase);
                            if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false))
                            {
                                k--;
                                continue;
                            }
                            Arm(ins);
                        }
                        else
                        {
                            T16(rng.Next(4) switch
                            {
                                0 => 0x1800u | (r & 0x1FF),        // ADDS r, r, r
                                1 => 0x2000u | (r & 0x7FF),        // MOVS r, #imm
                                2 => 0x4280u | (r & 0x3F),         // CMP r, r
                                _ => 0x3000u | (r & 0x7FF),        // ADDS r, #imm
                            });
                        }
                    }
                    uint at = CodeBase + (uint)code.Count;
                    if (blk == 2)
                    {
                        if (thumb)
                        {
                            T16(0xE7FE);
                        }
                        else
                        {
                            Arm(0xEAFFFFFE);
                        }

                        break;
                    }
                    if (!thumb)
                    {
                        Arm(((uint)rng.Next(14) << 28) | 0x0A000000u | (((Target - (at + 8)) >> 2) & 0xFFFFFF));
                    }
                    else
                    {
                        // B<c>.W Target
                        uint imm = Target - (at + 4);
                        T16(0xF000u | ((uint)rng.Next(14) << 6) | ((imm >> 12) & 0x3F));
                        T16(0x8000u | ((imm >> 1) & 0x7FF));
                    }
                }
                Span<byte> mem = GuestMemory.Span(CodeBase, 0x1000);
                mem.Clear();
                code.ToArray().CopyTo(mem);
                (thumb ? BitConverter.GetBytes((ushort)0xE7FE) : BitConverter.GetBytes(0xEAFFFFFEu)).CopyTo(mem[0x800..]);
                var blocks = new Dictionary<uint, Block>();
                Block Get(uint pc) => blocks.TryGetValue(pc, out Block? x) ? x : blocks[pc] = BlockBuilder.Build(pc, thumb);
                Block a = Get(CodeBase);
                Block? Succ(uint pc, bool t)
                {
                    if (t != thumb)
                    {
                        return null;
                    }

                    Block x = Get(pc);
                    x.ExecCount = 1;
                    return x;
                }
                var st = new RandomState(rng);
                st.Regs[0] = DataBase + 0x400;
                st.Apply(s, thumb);
                long cycles = 0;
                Snapshot interp = Take(s, Guard(() =>
                {
                    Block b = a;
                    for (int k = 0; k < 3; k++)
                    {
                        CpuCore.Interpret(s, b);
                        cycles += b.Cycles;
                        if (s->R[15] == Target || s->R[15] < b.End)
                        {
                            break; // taken, or the final "b ."
                        }

                        b = Get(s->R[15]);
                    }
                }));
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(a, sb.Stubs, successors: Succ)!;
                if (a._deps != null)
                {
                    chained++;
                }

                st.Apply(s, thumb);
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                string diff = Diff(interp, native);
                if (interp.Error == null && s->CycleAcc != cycles)
                {
                    diff += $" cycles {cycles} vs {s->CycleAcc}";
                }

                if (diff.Length > 0)
                {
                    failures.Add($"thumb {thumb}:{diff}\n{DescribeArm64(a, cb)}");
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
        output.WriteLine($"{chained} of {iterations} blocks compiled as superblocks");
        foreach (string f in failures)
        {
            output.WriteLine(f);
        }

        Assert.True(failures.Count == 0, failures.FirstOrDefault());
        Assert.True(chained > iterations / 2);
    }

    /// <summary>
    /// <see cref="Arm64Emitter.A64Opt.AssocDispatch"/>: an indirect exit finds its target in either way of its
    /// dispatch-table set. Two Thumb blocks 2 bytes apart share a set (one in each way); BX to the second must enter it
    /// directly, with and without the option (single-way: the exact entry).
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64TwoWayDispatchFindsBothWays()
    {
        if (Arm64Runner.Native)
        {
            return; // the sandbox's own table
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        Span<byte> mem = GuestMemory.Span(CodeBase, 0x1000);
        mem.Clear();
        BitConverter.GetBytes((ushort)0x4700).CopyTo(mem);          // bx r0
        BitConverter.GetBytes((ushort)0xE7FE).CopyTo(mem[0x100..]); // T1: b .
        BitConverter.GetBytes((ushort)0x2107).CopyTo(mem[0x102..]); // T2: movs r1, #7
        BitConverter.GetBytes((ushort)0xE7FE).CopyTo(mem[0x104..]); //     b .
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (bool assoc in new[] { true, false })
            {
                Arm64Emitter.Opts = assoc ? old | Arm64Emitter.A64Opt.AssocDispatch : old & ~Arm64Emitter.A64Opt.AssocDispatch;
                using var sb = new Arm64Sandbox();
                Block a = BlockBuilder.Build(CodeBase, true);
                Block t1 = BlockBuilder.Build(CodeBase + 0x100, true);
                Block t2 = BlockBuilder.Build(CodeBase + 0x102, true);
                CompiledBlock ca = NativeArm64Compiler.Instance.Compile(a, sb.Stubs)!;
                CompiledBlock c1 = NativeArm64Compiler.Instance.Compile(t1, sb.Stubs)!;
                CompiledBlock c2 = NativeArm64Compiler.Instance.Compile(t2, sb.Stubs)!;
                sb.Publish(t1.Start, true, c1.NativeEntry);
                sb.Publish(t2.Start, true, c2.NativeEntry);
                *s = default;
                s->MemBase = GuestMemory.Base;
                s->Thumb = 1;
                s->R[15] = CodeBase;
                s->R[0] = (CodeBase + 0x102) | 1;
                s->CycleAcc = 0;
                s->CheckWindow = 1L << 40;
                s->LinkBreak = 0;
                sb.Run(s, ca.NativeEntry);
                Assert.Equal(7u, s->R[1]);                    // T2 ran inside native code
                Assert.Equal(CodeBase + 0x104, s->R[15]);
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            CpuState.Free(s);
        }
    }

    /// <summary>The count <see cref="Arm64BlockCost"/> makes without running the code agrees with the instructions the
    /// sandbox executes. The sandbox takes 11 more per iteration, whatever the block: the exit through the link slot
    /// instead of the patched branch (8), the block and instruction counts (2) and a share of the trampoline (1). Its
    /// counting layout adds up to 3 more to stores and callouts; a conditional instruction not taken is one less.
    /// The trampoline runs once per measure and its length depends on the options (static registers and native flags load
    /// and store the state there), so it is left out: what a block executes is the difference between a run of 400
    /// iterations and one of 40, divided by the 360 between them, and the trampoline's share is the fixed 1. A count wrong
    /// by 3 either way must be found.</summary>
    [Arm64SandboxFact]
    public void Arm64BlockCostAgreesWithTheExecutedInstructions()
    {
        if (Arm64Runner.Native)
        {
            return; // counts instructions with a Unicorn hook
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        using var sb = new Arm64Sandbox(countInstructions: true);
        var problems = new List<string>();
        int foundWithLess = 0, foundWithMore = 0;
        long Total(bool thumb, string words, int iterations) => (long)Math.Round(MeasureLoop(sb, thumb, words, iterations).PerIter * (iterations - 1));
        // ldrex r3,[r0]; subs r2,r2,#1; bne loop: its wait for a store in flight does not run
        foreach ((string name, bool thumb, string words) in s_perfBlocks.Append(("arm ldrex", false, "E1903F9F,E2522001,1AFFFFFC")))
        {
            double executed = (Total(thumb, words, 400) - Total(thumb, words, 40)) / 360.0 + 1;
            Block b = BlockBuilder.Build(CodeBase, thumb);
            Arm64BlockCost cost = Arm64BlockCost.Of(b, (pc, t) => pc == b.Start && t == thumb ? b : null)!.Value;
            output.WriteLine($"{name,-16} executed {executed:F2}, {executed - cost.Instructions:F2} more than counted {cost}");
            foundWithLess += executed - (cost.Instructions - 3) is < 10 or > 15 ? 1 : 0;
            foundWithMore += executed - (cost.Instructions + 3) is < 10 or > 15 ? 1 : 0;
            if (executed - cost.Instructions is < 10 or > 15)
            {
                problems.Add($"{name}: {executed:F1} executed, {cost.Instructions} counted");
            }
        }

        output.WriteLine($"a count 3 too low is found in {foundWithLess} blocks, 3 too high in {foundWithMore}");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
        Assert.True(foundWithLess > 0 && foundWithMore > 0, "a count wrong by 3 instructions passes");
    }

    /// <summary>
    /// <see cref="NativeArm64Compiler.WideVfp"/>: each D register of VLDM/VSTM is one access to guest memory (two before), with
    /// and without the data abort fault exits a device uses, and the loops leave the interpreter's registers and memory.
    /// A matrix row loop (VLDM of eight D, four multiplications by a scalar, VSTM of eight D) and a 32-byte copy loop.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64VfpDoublesUseOneAccessEach()
    {
        if (Arm64Runner.Native)
        {
            return; // counts instructions with a Unicorn hook; Arm64WideVfpMatchesInterpreter runs the code there
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        using var sb = new Arm64Sandbox(countInstructions: true);
        (string Name, int Doubles, string Words)[] loops =
        [
            // vldmia r1!, {d8-d15}; vmul.f32 q0, q8, d8[0]; q1, q8, d10[1]; q2, q9, d13[0]; q3, q9, d15[1]; vstmia r0!, {d0-d7}
            ("matrix rows", 16, "ECB18B10,F3A009C8,F3A029EA,F3A249CD,F3A269EF,ECA00B10,E2522001,1AFFFFF7"),
            ("copy of 32 bytes", 8, "ECB10B08,ECA00B08,E2522001,1AFFFFFB"), // vldmia r1!, {d0-d3}; vstmia r0!, {d0-d3}
        ];
        bool wasWide = NativeArm64Compiler.WideVfp, wasFaults = HostFaultAborts.Arm64FaultExits;
        var problems = new List<string>();
        try
        {
            foreach ((string name, int doubles, string words) in loops)
            {
                foreach (bool faultExits in new[] { false, true })
                {
                    HostFaultAborts.Arm64FaultExits = faultExits;
                    double[] executed = new double[2];
                    foreach (bool wide in new[] { false, true })
                    {
                        NativeArm64Compiler.WideVfp = wide;
                        (executed[wide ? 1 : 0], int size, string diff) = MeasureLoop(sb, thumb: false, words, 40, guards: faultExits);
                        var cache = new BlockCache();
                        if (faultExits)
                        {
                            cache.ArmDataAborts();
                        }

                        Block b = cache.Get(CodeBase, false);
                        Arm64BlockCost cost = Arm64BlockCost.Of(b, (pc, t) => pc == b.Start && !t ? b : null)!.Value;
                        output.WriteLine($"{name}, fault exits {faultExits}, wide {wide}: {executed[wide ? 1 : 0]:F1} executed, {size} words, {cost}");
                        int expected = wide ? doubles : 2 * doubles;
                        if (cost.GuestMemory != expected)
                        {
                            problems.Add($"{name}, fault exits {faultExits}, wide {wide}: {cost.GuestMemory} guest accesses, expected {expected}");
                        }

                        if (diff.Length > 0)
                        {
                            problems.Add($"{name}, fault exits {faultExits}, wide {wide}:{diff}");
                        }
                    }

                    if (executed[1] > executed[0] - doubles)
                    {
                        problems.Add($"{name}, fault exits {faultExits}: {executed[1]:F1} instructions executed, {executed[0]:F1} before");
                    }
                }
            }
        }
        finally
        {
            NativeArm64Compiler.WideVfp = wasWide;
            HostFaultAborts.Arm64FaultExits = wasFaults;
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Random ARM blocks of VLDM/VSTM/VLDR/VSTR of D registers (some S ones, some conditional, with and without write-back)
    /// at bases that are only word aligned and often cross a page, mixed with NEON multiplications by a scalar, other NEON
    /// ops and VMOV S on the same registers, against the interpreter: <see cref="NativeArm64Compiler.WideVfp"/> off and on,
    /// with no data abort handler, the guards and the fault exits, and with the SIMD register cache off. Every page a store
    /// wrote must be marked dirty or follow a marked one (<see cref="DirtyPages"/>).
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData(500, 8201)]
    public void Arm64WideVfpMatchesInterpreter(int iterations, int seed)
    {
        EnsureGuestPages();
        using var arena = new ArenaScope();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        bool wasWide = NativeArm64Compiler.WideVfp, wasFaults = HostFaultAborts.Arm64FaultExits;
        CpuState* s = CpuState.Allocate();
        var failures = new List<string>();
        int compared = 0, crossing = 0;
        try
        {
            for (int it = 0; it < iterations && failures.Count < 4; it++)
            {
                uint[] words = RandomDoublesBlock(rng);
                words.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Regs[0] = DataBase + 0x2000 - (uint)rng.Next(0x20) * 4;
                st.Regs[8] = DataBase + 0x5000 - (uint)rng.Next(0x20) * 4;
                st.Fpscr = 0x0300_0000;
                crossing += (st.Regs[0] & 7) == 4 ? 1 : 0;
                Block reference = new BlockCache().Get(CodeBase, false);
                st.Apply(s, false);
                byte[] before = GuestMemory.Span(DataBase, (int)DataSize).ToArray();
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, reference)));
                for (int mode = 0; mode < 8; mode++)
                {
                    // aborts: 0 = no handler, 1 = guards, 2 = fault exits, 3 = no handler and no SIMD register cache
                    int aborts = mode >> 1;
                    NativeArm64Compiler.WideVfp = (mode & 1) != 0;
                    HostFaultAborts.Arm64FaultExits = aborts == 2;
                    Arm64Emitter.Opts = aborts == 3 ? old & ~Arm64Emitter.A64Opt.VecCache : old;
                    var cache = new BlockCache();
                    if (aborts is 1 or 2)
                    {
                        cache.ArmDataAborts();
                    }

                    Block b = cache.Get(CodeBase, false);
                    CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                    st.Apply(s, false);
                    uint firstPage = DataBase >> DirtyPages.PageShift, pages = DataSize >> DirtyPages.PageShift;
                    new Span<byte>(DirtyPages.Table + firstPage - 1, (int)pages + 2).Clear();

                    string? error = Guard(() => RunArm64(sb, s, cb.NativeEntry));
                    // the marks of the code alone, before the snapshot: a writable span of guest memory marks its pages
                    byte[] marks = new ReadOnlySpan<byte>(DirtyPages.Table + firstPage - 1, (int)pages + 2).ToArray();
                    Snapshot native = Take(s, error);
                    compared++;
                    string diff = Diff(interp, native);
                    for (int i = 0; i < before.Length && diff.Length == 0 && interp.Error == null && DirtyPages.Enabled; i++)
                    {
                        uint page = (DataBase + (uint)i) >> DirtyPages.PageShift;
                        if (interp.Mem[i] != before[i] && marks[page - firstPage + 1] == 0 && marks[page - firstPage] == 0)
                        {
                            diff = $" page {page:X} written, not marked";
                        }
                    }

                    if (diff.Length > 0)
                    {
                        failures.Add($"wide {NativeArm64Compiler.WideVfp} aborts {aborts}:{diff}\n{DescribeArm64(b, cb)}");
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
            NativeArm64Compiler.WideVfp = wasWide;
            HostFaultAborts.Arm64FaultExits = wasFaults;
            CpuState.Free(s);
        }

        output.WriteLine($"compared {compared} runs, {crossing} blocks with a base that is only word aligned");
        Assert.True(failures.Count == 0, failures.FirstOrDefault());
        Assert.True(crossing * 4 > iterations, $"only {crossing} word-aligned bases");
    }

    /// <summary>4-14 instructions of <see cref="Arm64WideVfpMatchesInterpreter"/> through r0 and r8, then <c>b .</c>.</summary>
    private static uint[] RandomDoublesBlock(Random rng)
    {
        const uint LowRegs = ~(0x00400000u | 0x00088000u | 0x000000A8u); // D0-D7, S0-S15
        var words = new List<uint>();
        int count = rng.Next(4, 15);
        while (words.Count < count)
        {
            uint baseRegister = rng.Next(2) == 0 ? 0u : 8u;
            uint doubles = (uint)rng.Next(1, 9), first = (uint)rng.Next(0, rng.Next(3) == 0 ? (int)(33 - doubles) : 8);
            uint register = (first & 15) << 12 | first >> 4 << 22;
            uint load = (uint)rng.Next(2) << 20, up = (uint)rng.Next(2) << 23, writeBack = (uint)rng.Next(2) << 21;
            uint condition = rng.Next(8) == 0 ? (uint)rng.Next(14) << 28 : 0xE0000000u;
            uint word = rng.Next(12) switch
            {
                < 3 => condition | 0x0C800B00u | writeBack | load | baseRegister << 16 | register | doubles * 2,  // VLDMIA/VSTMIA
                3 => condition | 0x0D200B00u | load | baseRegister << 16 | register | doubles * 2,                // VLDMDB/VSTMDB rn!
                4 or 5 => condition | 0x0D000B00u | up | load | baseRegister << 16 | register | (uint)rng.Next(32), // VLDR/VSTR D
                6 => condition | 0x0D000A00u | up | load | baseRegister << 16 | register | (uint)rng.Next(32),     // VLDR/VSTR S
                7 => 0xEE000A10u | ((uint)rng.NextInt64() & 0x00176080) | 0x1000,                                  // VMOV Sn <-> r1/r3/r5/r7
                < 11 => RandomNeon(rng, NeonClass.Scalar) & (rng.Next(3) == 0 ? ~0u : LowRegs),
                _ => RandomNeon(rng, s_neonNoMemory[rng.Next(s_neonNoMemory.Length)]) & LowRegs,
            };
            DecodedInst d = Decoder.DecodeArm(word, CodeBase);
            if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, false) || (d.Op.ToString().StartsWith("Neon_") && !SimdDefined(word, false)))
            {
                continue;
            }

            words.Add(word);
        }

        words.Add(0xEAFFFFFE);
        return [.. words];
    }

    /// <summary>
    /// The data abort cases of VFP loads and stores (<see cref="AbortMatrixCases"/>) with <see cref="NativeArm64Compiler.WideVfp"/>:
    /// a D register crossing into an unmapped page aborts at that page's start with the base restored, through the guards and
    /// through the fault exits.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64WideVfpDataAbortsMatchTheInterpreter()
    {
        bool wasWide = NativeArm64Compiler.WideVfp;
        NativeArm64Compiler.WideVfp = true;
        try
        {
            int cases = 0;
            foreach (object?[] c in AbortMatrixCases)
            {
                string words = (string)c[1]!;
                if (!words.StartsWith("ED") && !words.StartsWith("EC") && !words.StartsWith("F4"))
                {
                    continue;
                }

                cases++;
                output.WriteLine($"{words} r0 {c[2]} {c[3]}");
                NativeArm64DataAbortsMatchTheInterpreter((bool)c[0]!, words, (AbortBase)c[2]!, (int)c[3]!, (AbortBase)c[4]!, (int)c[5]!, (int)c[6]!);
                NativeArm64HostFaultDataAbortsMatchTheInterpreter((bool)c[0]!, words, (AbortBase)c[2]!, (int)c[3]!, (AbortBase)c[4]!, (int)c[5]!, (int)c[6]!);
            }

            Assert.True(cases >= 9, $"only {cases} cases");
        }
        finally
        {
            NativeArm64Compiler.WideVfp = wasWide;
        }
    }

    [Arm64SandboxFact]
    public void Arm64CodeQualityTable()
    {
        if (Arm64Runner.Native)
        {
            return; // counts instructions with a Unicorn hook; the switches also change the trampoline
        }

        EnsureGuestPages();
        using var arena = new ArenaScope();
        Arm64Emitter.A64Opt old = Arm64Emitter.Opts;
        var configs = new List<(string Name, Arm64Emitter.A64Opt Opts)> { ("none", Arm64Emitter.A64Opt.None) };
        for (int i = 0; i < Arm64Emitter.OptNames.Length; i++)
        {
            configs.Add(("+" + Arm64Emitter.OptNames[i], (Arm64Emitter.A64Opt)(1 << i)));
        }

        configs.Add(("all", Arm64Emitter.A64Opt.All));
        configs.Add(("all -scache", Arm64Emitter.A64Opt.All & ~Arm64Emitter.A64Opt.SingleCache));
        configs.Add(("all -sdirect", Arm64Emitter.A64Opt.All & ~Arm64Emitter.A64Opt.SingleDirect));
        configs.Add(("all -abase", Arm64Emitter.A64Opt.All & ~Arm64Emitter.A64Opt.BaseOffset));
        var results = new Dictionary<(string, string), (double, int)>();
        var diffs = new List<string>();
        const int Iterations = 40;
        try
        {
            foreach ((string? cname, Arm64Emitter.A64Opt opts) in configs)
            {
                Arm64Emitter.Opts = opts;
                using var sb = new Arm64Sandbox(countInstructions: true); // the trampoline follows the pinned-counter switch
                foreach ((string? name, bool thumb, string? words) in s_perfBlocks)
                {
                    (double perIter, int size, string? diff) = MeasureLoop(sb, thumb, words, Iterations);
                    results[(cname, name)] = (perIter, size);
                    if (diff.Length > 0)
                    {
                        diffs.Add($"{cname} {name}:{diff}");
                    }
                }
            }
        }
        finally
        {
            Arm64Emitter.Opts = old;
        }
        output.WriteLine($"{"block",-16} {"guest",5} | " + string.Join(" | ", configs.Select(c => $"{c.Name,15}")));
        foreach ((string? name, bool thumb, string? words) in s_perfBlocks)
        {
            int guest = words.Split(',').Length;
            output.WriteLine($"{name,-16} {guest,5} | " + string.Join(" | ", configs.Select(c =>
            {
                (double p, int w) = results[(c.Name, name)];
                return $"{p,5:F1} {p / guest,4:F1} {w,4}";
            })));
        }
        output.WriteLine("cells: host instructions per iteration, per guest instruction, static words (code + literal pool)");
        foreach ((string? name, bool thumb, string? words) in s_perfBlocks)
        {
            GuestBytes(thumb, words).CopyTo(GuestMemory.Span(CodeBase, 0x1000));
            IrBlock ir = NativeArm64Compiler.NewFrontend().Translate(BlockBuilder.Build(CodeBase, thumb));
            IrPasses.DeadCode(ir);
            output.WriteLine($"--- {name}\n{ir}");
        }
        Assert.True(diffs.Count == 0, string.Join("\n", diffs));
        foreach ((string? name, bool _, string _) in s_perfBlocks)
        {
            Assert.True(results[("all", name)].Item1 <= results[("none", name)].Item1, $"{name}: optimised code executes more instructions");
        }

        // A64Opt.SingleCache: the single-precision loops keep their S operands and results in registers
        Assert.True(results[("all", "vfp single")].Item1 < results[("all -scache", "vfp single")].Item1, "vfp single: scache saves nothing");

        // A64Opt.SingleDirect: VLDR/VSTR S go straight between guest memory and the cache, and no longer write back the
        // whole cache (Dead Space's matrix block)
        Assert.True(results[("all", "vfp mat4 vec4")].Item1 < results[("all -sdirect", "vfp mat4 vec4")].Item1, "vfp mat4 vec4: sdirect saves nothing");

        // A64Opt.BaseOffset: accesses through one base register at constant offsets share one host pointer (struct fields,
        // LDM/STM, pushes and pops, VLDR runs)
        foreach (string block in (ReadOnlySpan<string>)["vfp mat4 vec4", "thumb memcpy", "arm struct", "thumb push pop"])
        {
            Assert.True(results[("all", block)].Item1 < results[("all -abase", block)].Item1, $"{block}: abase saves nothing");
        }
    }
}
