using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Decoder = VitaSharp.Core.Cpu.Decoder;

namespace VitaSharp.Tests;

/// <summary>
/// The ARM64 backend: blocks are compiled by <see cref="NativeArm64Compiler"/> and the AArch64 code runs natively on ARM64
/// hosts, elsewhere in <see cref="Arm64Sandbox"/> (Unicorn), on the real CpuState and guest memory. The same random guest blocks,
/// states and snapshots as the x64 differential tests: registers, flags, FPSCR (QC included), the SIMD register file,
/// the exclusive monitor, memory and the per-block accounting must match the interpreter bit for bit.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private static string DescribeArm64(Block b, CompiledBlock cb)
    {
        IrBlock ir = NativeArm64Compiler.NewFrontend().Translate(b);
        IrPasses.DeadCode(ir);
        NativeCodeInfo info = cb.Native!.Value;
        return $"guest: {string.Join(" ", b.Insts.Select(i => $"{i.Address:X}:{i.Raw:X8}:{i.Op}{(i.Cond != 14 ? $"/c{i.Cond}" : "")}"))}\nIR:\n{ir}\narm64 (entry {cb.NativeEntry:X}):\n{info.Disassemble(cb.NativeEntry)}";
    }

    private static void RunArm64(IArm64Runner sb, CpuState* s, nint entry)
    {
        s->CycleAcc = 0;
        s->CheckWindow = 0;
        s->LinkBreak = 1;
        s->NBlocks = 0;
        s->NInstr = 0;
        sb.Run(s, entry);
        if (s->CalloutFault != 0)
        {
            NativeRuntime.ThrowPendingFault(s);
        }
        // the block found FPSCR outside the Vita mode at its entry (A64Opt.FpEntryCheck): the dispatcher interprets it
        if (s->TierUpRequest == 2)
        {
            s->TierUpRequest = 0;
            CpuCore.Interpret(s, BlockBuilder.Build(s->R[15], s->Thumb != 0));
        }
    }

    /// <summary>
    /// The runner of the ARM64 tests keeps the block counts on every host: the sandbox by default, and the host runtime
    /// of an ARM64 process because the test assembly asks for it (<see cref="Arm64Runner.CountBlocksOnArm64Hosts"/>).
    /// Without that, the count checks of every test here failed on ARM64 hosts (seen under qemu-aarch64).
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64RunnerKeepsBlockCounts()
    {
        EnsureGuestPages();
        using IArm64Runner runner = Arm64Runner.Create();
        Assert.True(Arm64Runner.CountsBlocks(runner), "the runner's trampoline is the budget-only one: NBlocks/NInstr stay 0");
    }

    [Arm64SandboxTheory]
    [InlineData(false, "E3A00001,E2811005,E0802001,E12FFF1E")] // mov r0,#1; add r1,r1,#5; add r2,r0,r1; bx lr
    [InlineData(false, "E3500000,03A03007,13A03009,E12FFF1E")] // cmp r0,#0; moveq r3,#7; movne r3,#9; bx lr
    [InlineData(false, "E5901004,E5812008,E8BD000F,E12FFF1E")] // ldr r1,[r0,#4]; str r2,[r1,#8]; pop {r0-r3}; bx lr
    [InlineData(true, "2001,1840,4770")]                        // movs r0,#1; adds r0,r0,r1; bx lr
    [InlineData(true, "C927,78DA,E90767C2,F8133981,B2B0,F23508CD,E7FE")]
    [InlineData(false, "D02A1B7C,E457C548,E8D97DAA,E75FBA81,68F3FB5E")]
    [InlineData(false, "E0D12113,E1B02251,E0A33004,C0534775,EAFFFFFE")]  // register shifts with carry, ADC, SUBS gt
    [InlineData(false, "E7F0F0F0")]                                      // UDF: exit raised inline
    public void Arm64Smoke(bool thumb, string words)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        Arm64Emitter.VerifyAllocation = true;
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
        bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Block b = BlockBuilder.Build(CodeBase, thumb);
        CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
        output.WriteLine(DescribeArm64(b, cb));
        CpuState* s = CpuState.Allocate();
        try
        {
            var st = new RandomState(new Random(5));
            void Init()
            {
                st.Apply(s, thumb);
                s->R[13] = DataBase + 0x100;
                s->R[0] = DataBase + 0x200;
            }
            Init();
            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
            Init();
            Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
            Assert.Equal("", Diff(interp, native));
            Assert.Equal(b.Cycles, s->CycleAcc);
            Assert.Equal(1, s->NBlocks);
            Assert.Equal(b.Insts.Length, s->NInstr);
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// The SIMD register cache (A64Opt.VecCache + LazyVec) with partial aliasing: a Q register held dirty in a cache
    /// register, then a D/S op on one half of it (or on the other Q half), must keep the untouched half. The first case
    /// is the Misc fuzz failure of seed 2707: VSWP took the cached q13 as its d26 source and relabelled it as d13
    /// without storing the dirty d27 first.
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData("F3F0A0CE,F3F2A00D,EAFFFFFE")]          // vrev32.8 q13, q7; vswp d26, d13
    [InlineData("F3F0A0CE,F3F2B00D,EAFFFFFE")]          // vrev32.8 q13, q7; vswp d27, d13
    [InlineData("F3F0A0CE,F3B2D02A,EAFFFFFE")]          // vrev32.8 q13, q7; vswp d13, d26
    [InlineData("F3F0A0CE,F3F2A00D,F3F2A00D,EAFFFFFE")] // vrev32.8 q13, q7; vswp d26, d13 twice
    [InlineData("F3F0A0CE,F3F2A00D,F26AA880,EAFFFFFE")] // vrev32.8 q13, q7; vswp d26, d13; vadd.i32 d26, d26, d0
    [InlineData("F3F0A0CE,F26AA880,EAFFFFFE")]          // vrev32.8 q13, q7; vadd.i32 d26, d26, d0
    [InlineData("F3F0A0CE,F260B110,EAFFFFFE")]          // vrev32.8 q13, q7; vmov d27, d0
    [InlineData("F3F0A0CE,F3F2A18D,EAFFFFFE")]          // vrev32.8 q13, q7; vzip.8 d26, d13
    [InlineData("F260B110,F3F2A04C,EAFFFFFE")]          // vmov d27, d0; vswp q13, q6
    [InlineData("F3B0C0CE,F3B2C000,EE0D1A10,EAFFFFFE")] // vrev32.8 q6, q7; vswp d12, d0; vmov s26, r1
    [InlineData("F3B0C0CE,F3B2C000,EE1D0A90,EAFFFFFE")] // vrev32.8 q6, q7; vswp d12, d0; vmov r0, s27
    public void Arm64VecCachePartialAliasMatchesInterpreter(string words)
    {
        EnsureGuestPages();
        var bytes = new List<byte>();
        foreach (string w in words.Split(','))
        {
            bytes.AddRange(BitConverter.GetBytes(Convert.ToUInt32(w, 16)));
        }

        bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Block b = BlockBuilder.Build(CodeBase, false);
        Assert.Equal(0, NativeArm64Compiler.NewFrontend().Translate(b).Callouts); // every op inline: the cache is used
        Arm64Smoke(false, words);
    }

    /// <summary>
    /// The block of the seed 2202 difference seen under qemu-aarch64 (R3/R10 0 in the interpreter, 0x39 natively), with
    /// the memory it touches set before each run. T32 LDMDB r12!, {r3,r4,r6,r7,r9,r10,r11,lr} loads the eight words
    /// below r12 in register order (lowest register from the lowest address) and writes r12-32 back (Rn is not in the
    /// list); STMIA r12, {r1-r8,r12,lr} then stores over the same words without writeback, r12 being the written-back
    /// value. The full fuzz block adds the SMLAWB that takes the loaded r10 as its accumulator (the R3 of the report).
    /// </summary>
    [Arm64SandboxTheory]
    [InlineData("E93C4ED8,E88C51FE,E7FE", DataBase + 0x1000, true)]
    [InlineData("9736,EAFD2245,E93C4ED8,E88C51FE,EA79D72C,FB36A361,3927,1592,50FF,2C19,9E04,E7FE", DataBase + 0x1000, true)]
    [InlineData("9736,EAFD2245,E93C4ED8,E88C51FE,EA79D72C,FB36A361,3927,1592,50FF,2C19,9E04,E7FE", 0x2C0E6AACu, true)]
    // the reported address left unmapped, as in the fuzz run: without a data abort handler the interpreter and native
    // code both read and write the guest window's host memory (demand-zero, never a fault)
    [InlineData("E93C4ED8,E88C51FE,E7FE", 0x3C0E6AACu, false)]
    [InlineData("9736,EAFD2245,E93C4ED8,E88C51FE,EA79D72C,FB36A361,3927,1592,50FF,2C19,9E04,E7FE", 0x3C0E6AACu, false)]
    public void Arm64ThumbLdmdbWritebackThenStmMatchesInterpreter(string words, uint r12, bool mapWindow)
    {
        EnsureGuestPages();
        const uint Window = 0x40;
        uint low = r12 - 0x20;
        Assert.True(mapWindow || fx.Memory.FindBlock(low) == null, "the unmapped cases need an unmapped window");
        if (mapWindow && fx.Memory.FindBlock(low) == null)
        {
            Assert.True(fx.Memory.MapFixed(low & ~0xFFFu, 0x1000, "ldm window"), "map the LDM window");
        }

        var bytes = new List<byte>();
        foreach (string w in words.Split(','))
        {
            uint v = Convert.ToUInt32(w, 16);
            if (w.Length > 4)
            {
                bytes.AddRange([(byte)(v >> 16), (byte)(v >> 24), (byte)v, (byte)(v >> 8)]);
            }
            else
            {
                bytes.AddRange([(byte)v, (byte)(v >> 8)]);
            }
        }

        bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
        Block b = BlockBuilder.Build(CodeBase, true);
        using IArm64Runner sb = Arm64Runner.Create();
        CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
        output.WriteLine(DescribeArm64(b, cb));
        // the initial registers of the reported run (r12 moved into the mapped data for the first two cases)
        uint[] regs =
        [
            0x00204EA0, 0x00000039, 0xB0C05857, 0x00000038, 0x002061B4, 0x00205182, 0xF617CA5B, 0x002065A5,
            0x00204A11, 0x00205A34, 0x51056FAE, 0x002048F8, r12, 0x0020474C, 0x3464ADB4,
        ];
        CpuState* s = CpuState.Allocate();
        try
        {
            var st = new RandomState(new Random(2202)) { Flags = 0x38040000, Fpscr = 0x03000000 };
            regs.CopyTo(st.Regs, 0);
            uint[] memory = new uint[Window / 4];
            for (int i = 0; i < memory.Length; i++)
            {
                memory[i] = 0x1111_0000u + (uint)i;
            }

            void Init()
            {
                st.Apply(s, true);
                MemoryMarshal.AsBytes(memory.AsSpan()).CopyTo(GuestMemory.Span(low, (int)Window));
            }
            Init();
            Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
            byte[] interpWindow = GuestMemory.Span(low, (int)Window).ToArray();
            if (b.Insts.Length == 3)
            {
                // the ARM semantics, independently of both backends
                Assert.Equal(low, interp.R[12]);
                int[] loaded = [3, 4, 6, 7, 9, 10, 11, 14];
                for (int i = 0; i < loaded.Length; i++)
                {
                    Assert.Equal(memory[i], interp.R[loaded[i]]);
                }

                uint[] stored = [regs[1], regs[2], memory[0], memory[1], regs[5], memory[2], memory[3], regs[8], low, memory[7]];
                Assert.Equal(stored, MemoryMarshal.Cast<byte, uint>(interpWindow.AsSpan(0, stored.Length * 4)).ToArray());
            }

            Init();
            Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
            Assert.Equal("", Diff(interp, native));
            Assert.Equal(interpWindow, GuestMemory.Span(low, (int)Window).ToArray());
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [Arm64SandboxTheory]
    [InlineData(false, 1_500, 2101, false)]
    [InlineData(true, 1_500, 2102, false)]
    [InlineData(false, 500, 2103, true)]
    [InlineData(true, 500, 2104, true)]
    public void Arm64BlocksMatchInterpreterQuick(bool thumb, int iterations, int seed, bool spillStress) => Arm64Differential(thumb, iterations, seed, spillStress);

    [Arm64SandboxTheory]
    [Trait("Category", "Slow")]
    [InlineData(false, 30_000, 2201, false)]
    [InlineData(true, 30_000, 2202, false)]
    [InlineData(false, 8_000, 2203, true)]
    [InlineData(true, 8_000, 2204, true)]
    public void Arm64BlocksMatchInterpreter(bool thumb, int iterations, int seed, bool spillStress) => Arm64Differential(thumb, iterations, seed, spillStress);

    private void Arm64Differential(bool thumb, int iterations, int seed, bool spillStress)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        bool oldValidate = NativeX64Compiler.ValidateIr;
        NativeX64Compiler.ValidateIr = true;
        Arm64Emitter.VerifyAllocation = true;
        int oldMax = Arm64Emitter.MaxTempRegisters;
        if (spillStress)
        {
            Arm64Emitter.MaxTempRegisters = 2;
        }

        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int Count, string Example)>();
        int compared = 0, insts = 0, unstable = 0, detailed = 0;
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                Block? b = RandomBlock(rng, thumb, 12, forUnicorn: false);
                if (b == null)
                {
                    continue;
                }

                var st = new RandomState(rng);
                byte[] codeSnap = GuestMemory.Span(CodeBase, 0x1000).ToArray();
                void Restore()
                {
                    st.Apply(s, thumb);
                    codeSnap.CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                    ClearAroundOutsideRegisters(st);
                }
                if (s_trace != null)
                {
                    s_trace.WriteLine($"{it} {(thumb ? "T" : "A")} {string.Join(",", b.Insts.Select(i => $"{i.Raw:X8}:{i.Op}"))}");
                    s_trace.Flush();
                }
                Snapshot interp = default, prev = default;
                bool stable = false;
                for (int k = 0; k < 4 && !stable; k++)
                {
                    Restore();
                    interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                    stable = k > 0 && Diff(prev, interp).Length == 0;
                    prev = interp;
                }
                if (!stable)
                {
                    unstable++;
                    continue;
                }
                if (s_trace != null)
                {
                    s_trace.WriteLine($"  arm64 regs {string.Join(" ", st.Regs.Select(r => r.ToString("X8")))} flags {st.Flags:X8}");
                    s_trace.Flush();
                }
                CompiledBlock? cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs);
                Assert.NotNull(cb);
                Restore();
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb!.NativeEntry)));
                bool accountingOk = native.Error != null || s->NBlocks == 1 && s->NInstr == b.Insts.Length && s->CycleAcc == b.Cycles;
                compared++;
                insts += b.Insts.Length;
                string d = Diff(interp, native);
                if (native.Error == "InvalidOperationException" && interp.Error == null)
                {
                    d += " sandbox fault";
                }

                if (!accountingOk)
                {
                    d += $" accounting: blocks {s->NBlocks} instr {s->NInstr} cycles {s->CycleAcc} (expected 1/{b.Insts.Length}/{b.Cycles})";
                }

                if (d.Length > 0)
                {
                    if (detailed++ < 6)
                    {
                        string why = "";
                        try
                        {
                            Restore();
                            RunArm64(sb, s, cb!.NativeEntry);
                        }
                        catch (Exception e)
                        {
                            why = e.Message;
                        }
                        output.WriteLine($"--- {b}:{d} {why}\nregs {string.Join(" ", st.Regs.Select(r => r.ToString("X8")))} flags {st.Flags:X8} fpscr {st.Fpscr:X8}\n{DescribeArm64(b, cb!)}");
                    }
                    Record(failures, "arm64", b, d);
                }
            }
        }
        finally
        {
            NativeX64Compiler.ValidateIr = oldValidate;
            Arm64Emitter.MaxTempRegisters = oldMax;
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} blocks, {insts} instructions on the ARM64 backend ({unstable} skipped: memory-dependent), {sb.Callouts} callouts; failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Count).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>
    /// Memory a random state reaches outside the data the state restores: a register with a random 32-bit value
    /// addresses guest memory no test maps (seed 2202: LDMDB r12! / STMIA r12 at 0x2C0E6A8C), whose host memory keeps
    /// what each run stores. The differential then compared the native run against interpreter runs that had seen other
    /// memory (LDM loads what the previous run's STM stored over the same words). The page around each such register is
    /// cleared before every run, so every run starts from the same memory.
    /// </summary>
    private static void ClearAroundOutsideRegisters(RandomState st)
    {
        foreach (uint value in st.Regs)
        {
            uint page = value & ~0xFFFu;
            uint low = page >= 0x1000 ? page - 0x1000 : 0;
            ulong high = Math.Min((ulong)page + 0x2000, 0x1_0000_0000UL);
            bool overlapsCode = low < CodeBase + 0x1000 && high > CodeBase;
            bool overlapsData = low < DataBase + DataSize && high > DataBase;
            if (!overlapsCode && !overlapsData)
            {
                GuestMemory.Span(low, (int)(high - low)).Clear();
            }
        }
    }

    /// <summary>
    /// Debug aid: regenerates block <paramref name="index"/> of <see cref="Arm64Differential"/>'s sequence for
    /// <paramref name="seed"/> (same generator calls, nothing executed before it) and runs it once natively.
    /// </summary>
    internal void Arm64Replay(bool thumb, int seed, int index)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        var rng = new Random(seed);
        CpuState* s = CpuState.Allocate();
        try
        {
            for (int it = 0; it <= index; it++)
            {
                Block? b = RandomBlock(rng, thumb, 12, forUnicorn: false);
                if (b == null)
                {
                    continue;
                }

                var st = new RandomState(rng);
                if (it < index)
                {
                    continue;
                }

                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                output.WriteLine($"replay {b}\n{DescribeArm64(b, cb)}");
                st.Apply(s, thumb);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                st.Apply(s, thumb);
                Console.Error.WriteLine($"native entry {cb.NativeEntry:X}");
                Console.Error.Flush();
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                output.WriteLine($"diff: {Diff(interp, native)}");
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>VFP blocks with special operands, Vita FPSCR mode mostly (fast paths) and other modes (handler).</summary>
    [Arm64SandboxTheory]
    [InlineData(false, 1_500, 2501)]
    [InlineData(true, 1_000, 2502)]
    public void Arm64VfpQuick(bool thumb, int iterations, int seed) => Arm64VfpMatchesInterpreter(thumb, iterations, seed);

    [Arm64SandboxTheory]
    [Trait("Category", "Slow")]
    [InlineData(false, 30_000, 2511)]
    [InlineData(true, 20_000, 2512)]
    public void Arm64VfpMatchesInterpreter(bool thumb, int iterations, int seed)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        var rng = new Random(seed);
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, detailed = 0;
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var code = new List<byte>();
                int n = rng.Next(1, 7);
                for (int k = 0; k < n; k++)
                {
                    uint r = (uint)rng.NextInt64();
                    uint ins = rng.Next(5) == 0 ? 0xEE000A10u | (r & 0x00FFF1EF) : 0xEE000A00u | (r & 0x00FFF1EF);
                    if (rng.Next(3) == 0)
                    {
                        ins = (ins & ~0x00B000C0u) | ((uint)rng.Next(8) << 4 & 0x00B00000) | (r & 0x40);
                    }

                    if (thumb)
                    {
                        ins = (ins & 0x00FFFFFF) | 0xEE000000;
                    }

                    DecodedInst d = !thumb ? Decoder.DecodeArm(ins, CodeBase) : Decoder.DecodeThumb32(ins, CodeBase, false, 14);
                    if (d.EndsBlock || CpuFuzzTests.IsUnpredictable(d, thumb))
                    {
                        continue;
                    }

                    code.AddRange(!thumb ? BitConverter.GetBytes(ins) : [(byte)(ins >> 16), (byte)(ins >> 24), (byte)ins, (byte)(ins >> 8)]);
                }
                if (code.Count == 0)
                {
                    continue;
                }

                code.AddRange(thumb ? [0xFE, 0xE7] : [0xFE, 0xFF, 0xFF, 0xEA]);
                code.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, thumb);
                var st = new RandomState(rng);
                for (int i = 0; i < 32; i++)
                {
                    st.D[i] = CpuFuzzTests.RandomSpecialSimd(rng);
                }

                st.Fpscr = rng.Next(5) != 0 ? (uint)rng.Next(16) << 28 | 0x0300_0000 : (uint)rng.Next(16) << 28 | (uint)rng.Next(16) << 22;
                st.Apply(s, thumb);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                st.Apply(s, thumb);
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                compared++;
                string diff = Diff(interp, native);
                if (diff.Length > 0)
                {
                    if (detailed++ < 4)
                    {
                        output.WriteLine($"--- fpscr {st.Fpscr:X8} D=[{string.Join(" ", st.D.Take(16).Select(v => v.ToString("X16")))}]{diff}\n{DescribeArm64(b, cb)}");
                    }

                    Record(failures, "arm64", b, diff);
                }
            }
        }
        finally
        {
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} VFP blocks on the ARM64 backend; failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>VCVT between floating-point and fixed-point on the ARM64 backend (fixed-point FCVTZS/FCVTZU/SCVTF/UCVTF).</summary>
    [Arm64SandboxTheory]
    [InlineData(false, 600, 2521)]
    [InlineData(true, 600, 2522)]
    public void Arm64FixedConversionsMatchInterpreter(bool thumb, int iterations, int seed)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        var rng = new Random(seed);
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, detailed = 0;
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                var code = new List<byte>();
                int n = rng.Next(1, 6);
                for (int k = 0; k < n; k++)
                {
                    uint ins = RandomFixedConversion(rng);
                    code.AddRange(!thumb ? BitConverter.GetBytes(ins) : [(byte)(ins >> 16), (byte)(ins >> 24), (byte)ins, (byte)(ins >> 8)]);
                }
                code.AddRange(thumb ? [0xFE, 0xE7] : [0xFE, 0xFF, 0xFF, 0xEA]);
                code.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, thumb);
                var st = new RandomState(rng);
                for (int i = 0; i < 32; i++)
                {
                    uint lo = rng.Next(3) == 0 ? (uint)rng.NextInt64() : s_fixedSpecial[rng.Next(s_fixedSpecial.Length)];
                    uint hi = rng.Next(3) == 0 ? (uint)rng.NextInt64() : s_fixedSpecial[rng.Next(s_fixedSpecial.Length)];
                    st.D[i] = rng.Next(4) == 0 ? BitConverter.DoubleToUInt64Bits(rng.NextDouble() * Math.Pow(2, rng.Next(-40, 70)) * (rng.Next(2) * 2 - 1)) : lo | ((ulong)hi << 32);
                }
                st.Fpscr = rng.Next(5) != 0 ? 0x0300_0000u : (uint)rng.Next(16) << 22;
                st.Apply(s, thumb);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                st.Apply(s, thumb);
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                compared++;
                string diff = Diff(interp, native);
                if (diff.Length > 0)
                {
                    if (detailed++ < 4)
                    {
                        output.WriteLine($"--- fpscr {st.Fpscr:X8}{diff}\n{DescribeArm64(b, cb)}");
                    }

                    Record(failures, $"arm64 fpscr {st.Fpscr:X8}", b, diff);
                }
            }
        }
        finally
        {
            CpuState.Free(s);
        }
        output.WriteLine($"compared {compared} fixed-point conversion blocks on the ARM64 backend; failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(20))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    [Arm64SandboxTheory]
    [InlineData(false, NeonClass.ThreeSame, 150, 2601)]
    [InlineData(true, NeonClass.ThreeSame, 150, 2602)]
    [InlineData(false, NeonClass.ThreeSameFloat, 150, 2603)]
    [InlineData(false, NeonClass.Scalar, 150, 2604)]
    [InlineData(false, NeonClass.Shift, 150, 2605)]
    [InlineData(true, NeonClass.Shift, 150, 2606)]
    [InlineData(false, NeonClass.Misc, 150, 2607)]
    [InlineData(true, NeonClass.Misc, 150, 2608)]
    [InlineData(false, NeonClass.Vext, 150, 2609)]
    [InlineData(false, NeonClass.Vtbl, 150, 2610)]
    [InlineData(false, NeonClass.LoadStore, 150, 2611)]
    [InlineData(true, NeonClass.LoadStore, 150, 2612)]
    [InlineData(false, NeonClass.ThreeDiff, 150, 2615)]
    [InlineData(true, NeonClass.ThreeDiff, 150, 2616)]
    [InlineData(false, NeonClass.Any, 150, 2613)]
    [InlineData(true, NeonClass.Any, 150, 2614)]
    public void Arm64NeonQuick(bool thumb, NeonClass cls, int iterations, int seed) => Arm64NeonMatchesInterpreter(thumb, cls, iterations, seed);

    [Arm64SandboxTheory]
    [Trait("Category", "Slow")]
    [InlineData(false, NeonClass.ThreeSame, 6_000, 2701)]
    [InlineData(true, NeonClass.ThreeSame, 3_000, 2702)]
    [InlineData(false, NeonClass.ThreeSameFloat, 6_000, 2703)]
    [InlineData(false, NeonClass.Scalar, 4_000, 2704)]
    [InlineData(false, NeonClass.Shift, 6_000, 2705)]
    [InlineData(true, NeonClass.Shift, 3_000, 2706)]
    [InlineData(false, NeonClass.Misc, 6_000, 2707)]
    [InlineData(true, NeonClass.Misc, 3_000, 2708)]
    [InlineData(false, NeonClass.Vext, 2_000, 2709)]
    [InlineData(false, NeonClass.Vtbl, 2_000, 2710)]
    [InlineData(false, NeonClass.LoadStore, 6_000, 2711)]
    [InlineData(true, NeonClass.LoadStore, 3_000, 2712)]
    [InlineData(false, NeonClass.ThreeDiff, 4_000, 2715)]
    [InlineData(true, NeonClass.ThreeDiff, 3_000, 2716)]
    [InlineData(false, NeonClass.Any, 6_000, 2713)]
    [InlineData(true, NeonClass.Any, 6_000, 2714)]
    public void Arm64NeonMatchesInterpreter(bool thumb, NeonClass cls, int iterations, int seed)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        if (int.TryParse(Environment.GetEnvironmentVariable(EnvVars.FuzzIter), out int itOverride))
        {
            iterations = itOverride;
        }

        bool oldValidate = NativeX64Compiler.ValidateIr;
        NativeX64Compiler.ValidateIr = true;
        var rng = new Random(seed);
        CpuState* s = CpuState.Allocate();
        var failures = new Dictionary<string, (int, string)>();
        int compared = 0, detailed = 0, inlined = 0;
        try
        {
            for (int it = 0; it < iterations; it++)
            {
                Block? b = NeonBlock(rng, thumb, cls);
                if (b == null)
                {
                    continue;
                }

                var st = new RandomState(rng);
                NeonState(rng, st);
                st.Apply(s, thumb);
                Snapshot interp = Take(s, Guard(() => CpuCore.Interpret(s, b)));
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                if (NativeArm64Compiler.NewFrontend().Translate(b).Callouts == 0)
                {
                    inlined++;
                }

                st.Apply(s, thumb);
                Snapshot native = Take(s, Guard(() => RunArm64(sb, s, cb.NativeEntry)));
                compared++;
                string diff = Diff(interp, native);
                if (diff.Length > 0)
                {
                    if (detailed++ < 6)
                    {
                        output.WriteLine($"--- fpscr {st.Fpscr:X8} D=[{string.Join(" ", st.D.Select(v => v.ToString("X16")))}]{diff}\n{DescribeArm64(b, cb)}");
                    }

                    Record(failures, "arm64", b, diff);
                }
            }
        }
        finally
        {
            CpuState.Free(s);
            NativeX64Compiler.ValidateIr = oldValidate;
        }
        output.WriteLine($"compared {compared} NEON blocks on the ARM64 backend ({inlined} fully inline); failing kinds {failures.Count}");
        foreach ((string? k, (int count, string? ex)) in failures.OrderByDescending(f => f.Value.Item1).Take(40))
        {
            output.WriteLine($"{k,-40} x{count,-5} {ex}");
        }

        Assert.True(failures.Count == 0, $"{failures.Count} kinds of differences (see output)");
    }

    /// <summary>LDREX/STREX and LDREXD/STREXD monitor scenarios (same as the x64 tests), inline on ARM64.</summary>
    [Arm64SandboxTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Arm64ExclusivesMatchInterpreter(bool thumb, bool dual)
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        uint[] armFull = dual ? [0xE1B02F9F, 0xE2922001, 0xE1A04F92, 0xEAFFFFFE] : [0xE1901F9F, 0xE2811001, 0xE1802F91, 0xEAFFFFFE];
        uint[] armStore = dual ? [0xE1A04F92, 0xEAFFFFFE] : [0xE1802F91, 0xEAFFFFFE];
        string[] thumbFull = dual ? ["E8D0237F", "3201", "E8C02374", "E7FE"] : ["E8501F00", "3101", "E8401200", "E7FE"];
        string[] thumbStore = dual ? ["E8C02374", "E7FE"] : ["E8401200", "E7FE"];
        uint addr = DataBase + 0x100;
        ulong mem0 = dual ? 41 | (7ul << 32) : 41;
        CpuState* s = CpuState.Allocate();
        try
        {
            // scenario 6 (unaligned address: the native plain-store path) only off ARM64: there the interpreter's own
            // Interlocked compare-exchange raises an alignment fault (DataMisalignedException), as the guest CPU would
            for (int scenario = 0; scenario < (Arm64Runner.Native ? 6 : 7); scenario++)
            {
                bool storeOnly = scenario >= 1;
                uint at = scenario == 6 ? addr + 2 : addr; // unaligned: the plain-store path
                var bytes = new List<byte>();
                if (!thumb)
                {
                    foreach (uint w in storeOnly ? armStore : armFull)
                    {
                        bytes.AddRange(BitConverter.GetBytes(w));
                    }
                }
                else
                {
                    foreach (string w in storeOnly ? thumbStore : thumbFull)
                    {
                        uint v = Convert.ToUInt32(w, 16);
                        if (w.Length > 4)
                        {
                            bytes.AddRange([(byte)(v >> 16), (byte)(v >> 24), (byte)v, (byte)(v >> 8)]);
                        }
                        else
                        {
                            bytes.AddRange([(byte)v, (byte)(v >> 8)]);
                        }
                    }
                }

                bytes.ToArray().CopyTo(GuestMemory.Span(CodeBase, 0x1000));
                Block b = BlockBuilder.Build(CodeBase, thumb);
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(b, sb.Stubs)!;
                Assert.Equal(0, NativeArm64Compiler.NewFrontend().Translate(b).Callouts);
                int genIdx = (int)((at >> 3) & (VitaSharp.Core.Cpu.Arm.ExclusiveStripes - 1));
                uint[] gens = VitaSharp.Core.Cpu.Arm.s_exclusiveGens;

                (Snapshot Snap, uint GenDelta) Run(bool native)
                {
                    *s = default;
                    s->MemBase = GuestMemory.Base;
                    s->R[0] = at;
                    s->R[1] = 0x1234;
                    s->R[2] = 0x1234;
                    s->R[3] = 0x5678;
                    s->R[4] = 0x99;
                    s->R[15] = CodeBase;
                    s->Thumb = thumb ? 1u : 0u;
                    GuestMemory.Write(at, unchecked((uint)mem0));
                    GuestMemory.Write(at + 4, (uint)(mem0 >> 32));
                    uint g0 = gens[genIdx];
                    switch (scenario)
                    {
                        case 1:
                            s->ExclusiveValid = 0;
                            break;
                        case 2:
                            s->ExclusiveValid = 1;
                            s->ExclusiveAddr = at + 8;
                            s->ExclusiveGen = g0;
                            s->ExclusiveValue = mem0;
                            break;
                        case 3:
                            s->ExclusiveValid = 1;
                            s->ExclusiveAddr = at;
                            s->ExclusiveGen = g0 - 2;
                            s->ExclusiveValue = mem0;
                            break;
                        case 4:
                            s->ExclusiveValid = 1;
                            s->ExclusiveAddr = at;
                            s->ExclusiveGen = g0;
                            s->ExclusiveValue = mem0 ^ (dual ? 1ul << 40 : 1);
                            break;
                        case 5:
                        case 6:
                            s->ExclusiveValid = 1;
                            s->ExclusiveAddr = at;
                            s->ExclusiveGen = g0;
                            s->ExclusiveValue = mem0;
                            break;
                    }
                    if (native)
                    {
                        RunArm64(sb, s, cb.NativeEntry);
                    }
                    else
                    {
                        CpuCore.Interpret(s, b);
                    }

                    return (Take(s, null), gens[genIdx] - g0);
                }
                (Snapshot Snap, uint GenDelta) i = Run(false);
                (Snapshot Snap, uint GenDelta) n = Run(true);
                string diff = Diff(i.Snap, n.Snap);
                Assert.True(diff.Length == 0, $"scenario {scenario}: {diff}");
                Assert.Equal(i.GenDelta, n.GenDelta);
                output.WriteLine($"scenario {scenario}: status {(dual ? n.Snap.R[4] : n.Snap.R[2])} gen +{n.GenDelta}");
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// Chained execution inside generated code: a loop block linked to itself through its link slot runs until the
    /// pacing window or the loop ends, and an indirect exit (BX LR) reaches its target through the dispatch table.
    /// Counters and registers must equal running the blocks one at a time in the interpreter.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64LinksAndDispatchTable()
    {
        EnsureGuestPages();
        using IArm64Runner sb = Arm64Runner.Create();
        uint[] prog =
        [
            0xE2800001, // 00 loop: add r0, r0, #1
            0xE3500064, // 04 cmp r0, #100
            0xBAFFFFFC, // 08 blt loop
            0xE12FFF1E, // 0C bx lr
            0xE3A01007, // 10 target: mov r1, #7
            0xEF000042, // 14 svc #0x42
        ];
        Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
        code.Clear();
        for (int i = 0; i < prog.Length; i++)
        {
            BitConverter.GetBytes(prog[i]).CopyTo(code[(i * 4)..]);
        }

        Block loop = BlockBuilder.Build(CodeBase, false);
        Block tail = BlockBuilder.Build(CodeBase + 0xC, false);
        Block target = BlockBuilder.Build(CodeBase + 0x10, false);
        CompiledBlock cLoop = NativeArm64Compiler.Instance.Compile(loop, sb.Stubs)!;
        CompiledBlock cTail = NativeArm64Compiler.Instance.Compile(tail, sb.Stubs)!;
        CompiledBlock cTarget = NativeArm64Compiler.Instance.Compile(target, sb.Stubs)!;
        CpuState* s = CpuState.Allocate();
        try
        {
            // interpreter reference: block by block
            *s = default;
            s->MemBase = GuestMemory.Base;
            s->R[14] = CodeBase + 0x10;
            s->R[15] = CodeBase;
            long blocks = 0, cycles = 0;
            Block[] all = new[] { loop, tail, target };
            while (s->Exit == ExitReason.None)
            {
                Block b = all.First(x => x.Start == s->R[15]);
                CpuCore.Interpret(s, b);
                blocks++;
                cycles += b.Cycles;
            }
            uint r0 = s->R[0], r1 = s->R[1];

            // native, driven like CpuCore.Run: run, then link the static exit that returned (if its slot is empty)
            sb.Publish(target.Start, false, cTarget.NativeEntry);
            var entries = new Dictionary<uint, nint> { [loop.Start] = cLoop.NativeEntry, [tail.Start] = cTail.NativeEntry, [target.Start] = cTarget.NativeEntry };
            *s = default;
            s->MemBase = GuestMemory.Base;
            s->R[14] = CodeBase + 0x10;
            s->R[15] = CodeBase;
            long nb = 0, cyc = 0;
            int runs = 0;
            while (s->Exit == ExitReason.None)
            {
                s->CycleAcc = 0;
                s->CheckWindow = 1L << 40;
                s->LinkBreak = 0;
                s->NBlocks = 0;
                s->NInstr = 0;
                sb.Run(s, entries[s->R[15]]);
                runs++;
                nb += s->NBlocks;
                cyc += s->CycleAcc;
                if (s->LastExitSlot != 0 && *(nint*)s->LastExitSlot == 0)
                {
                    *(nint*)s->LastExitSlot = entries[s->R[15]];
                }
            }
            Assert.True(runs <= 3, $"{runs} trips through the dispatcher: chaining did not happen");
            output.WriteLine($"interpreter: {blocks} blocks; native: {nb} blocks");
            Assert.Equal(r0, s->R[0]);
            Assert.Equal(r1, s->R[1]);
            Assert.Equal(ExitReason.Svc, s->Exit);
            Assert.Equal(blocks, nb);
            Assert.Equal(cycles, cyc);
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// The Windows-on-ARM lazy-commit exception handler for guest memory: commits the faulting page of an access
    /// violation inside the guest range (VirtualAlloc is a stub here) and declines everything else.
    /// </summary>
    [Arm64SandboxFact]
    public void Arm64LazyCommitHandler()
    {
        if (Arm64Runner.Native)
        {
            return; // Windows-only code; the sandbox replaces VirtualAlloc with a stub
        }

        using var sb = new Arm64Sandbox();
        const ulong Base = 0x7000_0000_0000, Size = 0x1_0001_0000;
        ExecutableMemory code = NativeRuntime.Instance.Code;
        byte* handler = code.Place(_ => Arm64Emitter.EmitLazyCommitHandler(Base, Size, Arm64Sandbox.FakeStub));
        ulong* mem = (ulong*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(256);
        try
        {
            ulong* record = mem + 8, pointers = mem;
            pointers[0] = (ulong)record;
            (ulong A, ulong S, ulong T, ulong P)? call = null;
            ulong vaResult = 1;
            sb.FakeFunction = (a, s, t, p) => { call = (a, s, t, p); return vaResult; };
            ulong Run(uint code0, ulong address)
            {
                call = null;
                *(uint*)record = code0;
                record[5] = address; // ExceptionInformation[1] at +0x28
                sb.Call((ulong)handler, (ulong)pointers, 0);
                return sb.X0;
            }
            Assert.Equal(0xFFFFFFFFUL, Run(0xC0000005, Base + 0x12345) & 0xFFFFFFFF);
            Assert.Equal((Base + 0x12000, 0x1000UL, 0x1000UL, 4UL), call);
            Assert.Equal(0UL, Run(0xC0000005, Base + Size) & 0xFFFFFFFF);
            Assert.Null(call);
            Assert.Equal(0UL, Run(0xC0000005, Base - 1) & 0xFFFFFFFF);
            Assert.Equal(0UL, Run(0xC0000096, Base + 8) & 0xFFFFFFFF);
            Assert.Null(call);
            vaResult = 0; // commit failed: let the next handler see it
            Assert.Equal(0UL, Run(0xC0000005, Base + 8) & 0xFFFFFFFF);
            Assert.NotNull(call);
        }
        finally
        {
            System.Runtime.InteropServices.NativeMemory.Free(mem);
        }
    }

    /// <summary>The generated cache-maintenance helper (Linux/Android ARM64 __clear_cache) runs and returns.</summary>
    [Arm64SandboxFact]
    public void Arm64CacheFlushHelperRuns()
    {
        using IArm64Runner sb = Arm64Runner.Create();
        ExecutableMemory code = NativeRuntime.Instance.Code;
        byte* helper = code.Place(_ => Arm64Emitter.EmitCacheFlush());
        sb.Call((ulong)helper, (ulong)code.ExecBase, 4096);
        // returning at all is the check (the sandbox throws on a fault, a native host would crash)
    }
}
