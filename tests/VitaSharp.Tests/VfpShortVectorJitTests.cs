using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// VFP short-vector mode (FPSCR LEN/STRIDE) as compiled code: a block that runs in the mode is expanded into the
/// scalar element instructions (<see cref="BlockBuilder.ForVectorMode"/>) and compiled by the native backends instead
/// of being interpreted. Dead Space (an Android port through so_loader) mixes its audio in this mode; interpreted, a mix
/// round took 20-30 ms instead of the console's few, the port's audio thread polled every 11 ms while the mixer was
/// still busy and the port's pthread semaphores kept a stale unit, so its audio thread stopped for good after a few
/// grains. Every expansion is checked against the interpreter's vector execution (<see cref="Vfp.VectorOp"/>) over the
/// LEN/STRIDE matrix, the register banks (scalar bank 0 destination, bank 0 scalar operand, wrapping inside a bank),
/// singles and doubles and every vector-capable operation.
/// </summary>
[Collection("guest")]
public sealed unsafe class VfpShortVectorJitTests(GuestMemoryFixture fx)
{
    private const uint CodeBase = 0x0010_0000;
    private const uint BaseFpscr = 0x0300_0000; // DN + FZ (the Vita runtime's mode)
    private const uint Svc = 0xEF000000;

    /// <summary>Vector-capable instructions (ARM encodings, condition AL) and what they exercise.</summary>
    public static readonly TheoryData<uint, string> Ops = new()
    {
        { 0xEE384A0C, "vadd.f32 s8, s16, s24" },
        { 0xEE384A4C, "vsub.f32 s8, s16, s24" },
        { 0xEE284A0C, "vmul.f32 s8, s16, s24" },
        { 0xEE284A00, "vmul.f32 s8, s16, s0 (bank 0 Vm: scalar for every element)" },
        { 0xEE084A0C, "vmla.f32 s8, s16, s24" },
        { 0xEE884A0C, "vdiv.f32 s8, s16, s24" },
        { 0xEE380A0C, "vadd.f32 s0, s16, s24 (bank 0 destination: scalar)" },
        { 0xEEB07A48, "vmov.f32 s14, s16 (wraps inside the bank)" },
        { 0xEEB04AC8, "vabs.f32 s8, s16" },
        { 0xEEB14A48, "vneg.f32 s8, s16" },
        { 0xEEB14AC8, "vsqrt.f32 s8, s16" },
        { 0xEEB74A00, "vmov.f32 s8, #1.0" },
        { 0xEE384B0C, "vadd.f64 d4, d8, d12" },
        { 0xEE284B00, "vmul.f64 d4, d8, d0 (bank 0 Vm)" },
        { 0xEEB06B48, "vmov.f64 d6, d8 (wraps inside the bank)" },
    };

    private void MapCode(uint[] words)
    {
        if (fx.Memory.FindBlock(CodeBase) == null)
        {
            fx.Memory.MapFixed(CodeBase, 0x1000, "fuzz code");
        }

        byte[] bytes = words.SelectMany(BitConverter.GetBytes).ToArray();
        bytes.CopyTo(GuestMemory.Span(CodeBase, bytes.Length));
    }

    /// <summary>s0..s31 = distinct values (1.5, 2.75, ...), the FPSCR in <paramref name="fpscr"/>.</summary>
    private static void Init(CpuState* s, uint fpscr)
    {
        *s = default;
        s->MemBase = GuestMemory.Base;
        for (int i = 0; i < 32; i++)
        {
            ((float*)s->D)[i] = 1.5f + i * 1.25f;
        }

        s->R[15] = CodeBase;
        s->Cpsr = 0x10;
        s->Fpscr = fpscr;
    }

    private static ulong[] Registers(CpuState* s)
    {
        ulong[] d = new ulong[32];
        for (int i = 0; i < 32; i++)
        {
            d[i] = s->D[i];
        }

        return d;
    }

    /// <summary>Every FPSCR vector mode: LEN 1-8 with STRIDE 1 and 2 (LEN 1 STRIDE 1 is scalar mode).</summary>
    private static IEnumerable<uint> Modes()
    {
        for (uint len = 0; len < 8; len++)
        {
            foreach (uint stride in new uint[] { 0, 3 })
            {
                if (len != 0 || stride != 0)
                {
                    yield return BaseFpscr | (stride << 20) | (len << 16);
                }
            }
        }
    }

    /// <summary>The registers after the interpreter's vector execution of <paramref name="ins"/> in <paramref name="fpscr"/>.</summary>
    private static ulong[] Reference(CpuState* s, Block b, uint fpscr)
    {
        Init(s, fpscr);
        ref DecodedInst d = ref b.Insts[0];
        Vfp.VectorOp(s, d.Op, d.Raw, d.Address);
        return Registers(s);
    }

    [Theory]
    [MemberData(nameof(Ops))]
    public void ExpansionMatchesTheVectorInterpreter(uint ins, string what)
    {
        MapCode([ins, Svc]);
        Block b = BlockBuilder.Build(CodeBase, false);
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (uint fpscr in Modes())
            {
                ulong[] expected = Reference(s, b, fpscr);
                Block vector = BlockBuilder.ForVectorMode(b, fpscr);
                Assert.Equal(fpscr & Vfp.FpscrVectorMask, vector.VectorFpscr);
                Init(s, fpscr);
                CpuCore.Interpret(s, vector); // the scalar interpreter: the expansion alone carries the vector rules
                Assert.True(expected.SequenceEqual(Registers(s)), $"{what}, FPSCR 0x{fpscr:X8}: scalar run of the expansion");
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [Theory]
    [MemberData(nameof(Ops))]
    public void X64CodeOfTheExpansionMatchesTheVectorInterpreter(uint ins, string what)
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || ExecutableMemory.UnsupportedReason != null)
        {
            return; // the x64 backend only runs on x64 hosts (the ARM64 one is checked below, in the sandbox elsewhere)
        }

        MapCode([ins, Svc]);
        Block b = BlockBuilder.Build(CodeBase, false);
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (uint fpscr in Modes())
            {
                ulong[] expected = Reference(s, b, fpscr);
                CompiledBlock cb = NativeX64Compiler.Instance.Compile(BlockBuilder.ForVectorMode(b, fpscr))!;
                Init(s, fpscr);
                s->CheckWindow = 0;
                s->LinkBreak = 1;
                NativeRuntime.Instance.Run(s, cb.NativeEntry);
                Assert.True(expected.SequenceEqual(Registers(s)), $"{what}, FPSCR 0x{fpscr:X8}: x64 code");
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    [Arm64SandboxTheory]
    [MemberData(nameof(Ops))]
    public void Arm64CodeOfTheExpansionMatchesTheVectorInterpreter(uint ins, string what)
    {
        MapCode([ins, Svc]);
        Block b = BlockBuilder.Build(CodeBase, false);
        using IArm64Runner runner = Arm64Runner.Create();
        CpuState* s = CpuState.Allocate();
        try
        {
            foreach (uint fpscr in Modes())
            {
                ulong[] expected = Reference(s, b, fpscr);
                CompiledBlock cb = NativeArm64Compiler.Instance.Compile(BlockBuilder.ForVectorMode(b, fpscr), runner.Stubs)!;
                Init(s, fpscr);
                s->CheckWindow = 0;
                s->LinkBreak = 1;
                runner.Run(s, cb.NativeEntry);
                // the FPSCR entry check must not send an expansion back to the interpreter (it runs in vector mode)
                Assert.Equal(0u, s->TierUpRequest);
                Assert.True(expected.SequenceEqual(Registers(s)), $"{what}, FPSCR 0x{fpscr:X8}: ARM64 code");
            }
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>
    /// A vector-mode block is compiled on its second run, not once it is as hot as any block: interpreted, every vector
    /// element goes through the managed VFP handler, and the blocks of a vector loop run only a few times each per pass
    /// (Dead Space's mixer). Three iterations of the loop are enough (before: at least 64 executions and 2000
    /// instructions).</summary>
    [HostCodeFact] // generated code on this host: skipped under a qemu-user that runs stale code
    public void VectorModeBlockCompilesOnItsSecondRun()
    {
        if (!Jit.Enabled || Jit.Chain.Length == 0)
        {
            return;
        }

        MapCode([0xEEE10A10, 0xEE384A0C, 0xE2522001, 0x1AFFFFFC, 0xEEE11A10, Svc]);
        using var core = new CpuCore(new BlockCache());
        CpuState* s = core.State;
        s->R[0] = BaseFpscr | (3 << 16);
        s->R[1] = BaseFpscr;
        s->R[2] = (uint)CpuCore.VectorCompileExecutions + 1;
        s->R[15] = CodeBase;
        s->Cpsr = 0x10;
        s->Fpscr = BaseFpscr;
        long compiled = CpuCore.VectorBlocksCompiled;
        long run = CpuCore.VectorBlocksRun;
        CpuCore.CompileVectorBlocksInline = true;
        try
        {
            Assert.Equal(ExitReason.Svc, core.Run());
        }
        finally
        {
            CpuCore.CompileVectorBlocksInline = false;
        }

        Assert.True(CpuCore.VectorBlocksCompiled > compiled, "the vector-mode block was not compiled on its second run");
        Assert.True(CpuCore.VectorBlocksRun > run, "the compiled vector-mode block never ran");
    }

    /// <summary>
    /// The dispatcher end to end: a loop that runs in vector mode (vmsr; loop: vadd.f32 s8, s16, s24; subs; bne;
    /// vmsr; svc) is compiled for the mode once hot and then runs as that code, with the interpreter's results. Before,
    /// every vector-mode block ran in the interpreter however hot it was.
    /// </summary>
    [HostCodeFact] // generated code on this host: skipped under a qemu-user that runs stale code
    public void HotVectorModeLoopRunsAsCompiledCode()
    {
        if (!Jit.Enabled || Jit.Chain.Length == 0)
        {
            return; // no backend on this host: only the interpreter exists
        }

        MapCode([0xEEE10A10, 0xEE384A0C, 0xE2522001, 0x1AFFFFFC, 0xEEE11A10, Svc]);
        uint vectorMode = BaseFpscr | (3 << 16); // LEN = 4
        using var core = new CpuCore(new BlockCache());
        CpuState* s = core.State;
        for (int i = 0; i < 32; i++)
        {
            ((float*)s->D)[i] = i + 1;
        }

        s->R[0] = vectorMode;
        s->R[1] = BaseFpscr;
        s->R[2] = 20_000;
        s->R[15] = CodeBase;
        s->Cpsr = 0x10;
        s->Fpscr = BaseFpscr;
        long compiled = CpuCore.VectorBlocksCompiled;
        CpuCore.CompileVectorBlocksInline = true;
        try
        {
            Assert.Equal(ExitReason.Svc, core.Run());
        }
        finally
        {
            CpuCore.CompileVectorBlocksInline = false;
        }

        Assert.Equal(BaseFpscr, s->Fpscr);
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal((17f + i) + (25f + i), ((float*)s->D)[8 + i]);
        }

        Assert.Equal(13f, ((float*)s->D)[12]);
        Assert.True(CpuCore.VectorBlocksCompiled > compiled, "the vector-mode loop block was never compiled");
        // most of the 20 000 iterations ran as compiled code, not in the interpreter
        Assert.True(core.NativeCycles + core.IlCycles > core.InterpCycles * 4,
            $"compiled {core.NativeCycles + core.IlCycles} cycles, interpreted {core.InterpCycles}");
    }

    /// <summary>
    /// The compile of a vector-mode block runs off the guest thread: a compile costs from hundreds of microseconds to
    /// milliseconds of host time (13 ms for a thread's first), which the guest clock would count as the thread's own
    /// time (Dead Space's audio thread woke from its 11 ms sleep in the middle of one). The thread interprets the block
    /// until the code is there, with the same results, and runs the code from then on.</summary>
    [Fact]
    public void VectorModeBlockCompilesInTheBackgroundAndRunsOnceReady()
    {
        if (!Jit.Enabled || Jit.Chain.Length == 0)
        {
            return;
        }

        MapCode([0xEEE10A10, 0xEE384A0C, 0xE2522001, 0x1AFFFFFC, 0xEEE11A10, Svc]);
        using var core = new CpuCore(new BlockCache());
        CpuState* s = core.State;
        for (int i = 0; i < 32; i++)
        {
            ((float*)s->D)[i] = i + 1;
        }

        void RunLoop(uint iterations)
        {
            s->R[0] = BaseFpscr | (3 << 16);
            s->R[1] = BaseFpscr;
            s->R[2] = iterations;
            s->R[15] = CodeBase;
            s->Cpsr = 0x10;
            s->Fpscr = BaseFpscr;
            Assert.Equal(ExitReason.Svc, core.Run());
        }

        long compiled = CpuCore.VectorBlocksCompiled;
        RunLoop(3); // the second run queues the compile; the thread goes on interpreting
        Assert.True(CpuCore.WaitVectorCompiles(TimeSpan.FromSeconds(60)), "the background compile did not finish");
        Assert.True(CpuCore.VectorBlocksCompiled > compiled, "the vector-mode block was not compiled in the background");
        long run = CpuCore.VectorBlocksRun;
        RunLoop(3);
        Assert.True(CpuCore.VectorBlocksRun >= run + 3, "the compiled vector-mode block did not run once ready");
        for (int i = 0; i < 4; i++)
        {
            Assert.Equal((17f + i) + (25f + i), ((float*)s->D)[8 + i]);
        }
    }

    /// <summary>The vector loop of these tests (vmsr fpscr, r0; loop: vadd.f32 s8, s16, s24; subs r2; bne; vmsr fpscr, r1;
    /// svc) as a module of its own, so the code cache records it.</summary>
    private static LoadedModule LoopModule(ulong imageHash) => new()
    {
        Name = "vector cache test",
        ImageHash = imageHash,
        Segments = { [0] = new SegmentInfo(CodeBase, CodeBase, 0x1000) },
        SegmentFlags = { [0] = (5, 0x1000, 0x1000) }, // R X
    };

    /// <summary>Runs the loop <paramref name="iterations"/> times in <paramref name="mode"/> with s0..s31 as
    /// <see cref="Init"/> sets them; returns the registers after it.</summary>
    private static ulong[] RunLoopOnce(CpuCore core, uint mode, uint iterations)
    {
        CpuState* s = core.State;
        for (int i = 0; i < 32; i++)
        {
            ((float*)s->D)[i] = 1.5f + i * 1.25f;
        }

        s->R[0] = mode;
        s->R[1] = BaseFpscr;
        s->R[2] = iterations;
        s->R[15] = CodeBase;
        s->Thumb = 0;
        s->Cpsr = 0x10;
        s->Fpscr = BaseFpscr;
        Assert.Equal(ExitReason.Svc, core.Run());
        Assert.Equal(BaseFpscr, s->Fpscr);
        return Registers(s);
    }

    /// <summary>
    /// The code cache keeps the short-vector expansions that ran compiled, with their FPSCR mode in the entry, and the
    /// next session translates them before they run: the first execution of the loop in the mode runs compiled (none of
    /// it interpreted) and gives what the interpreter's vector execution gives, in every LEN/STRIDE mode. Before, every
    /// session interpreted each expansion at its first runs (Dead Space's first mixer job: 15.5k of its 42k cycles in
    /// the vector interpreter, the music then froze on a phone). Another mode does not take the recorded expansion: it
    /// is interpreted at its first run, with the interpreter's results.
    /// </summary>
    [HostCodeFact] // generated code on this host: skipped under a qemu-user that runs stale code
    public void RecordedShortVectorExpansionsRunCompiledAtTheirFirstExecutionInTheNextSession()
    {
        if (!Jit.Enabled || Jit.Chain.Length == 0)
        {
            return;
        }

        MapCode([0xEEE10A10, 0xEE384A0C, 0xE2522001, 0x1AFFFFFC, 0xEEE11A10, Svc]);
        Block loop = BlockBuilder.Build(CodeBase + 4, false);
        string directory = Path.Combine(Path.GetTempPath(), "vitasharp-vector-cache-" + Guid.NewGuid().ToString("N"));
        CpuState* reference = CpuState.Allocate();
        try
        {
            ulong hash = 0x5EC7_0000_0000;
            foreach (uint mode in Modes())
            {
                LoadedModule module = LoopModule(++hash);
                uint vectorMode = mode & Vfp.FpscrVectorMask;
                // session 1: the loop runs in the mode and its expansions compile (on the thread, for the test)
                var cache1 = new BlockCache();
                var codeCache1 = new CodeCache(directory, cache1) { Analyze = false };
                codeCache1.ModuleLoaded(module);
                codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
                CpuCore.CompileVectorBlocksInline = true;
                try
                {
                    using var core1 = new CpuCore(cache1);
                    RunLoopOnce(core1, mode, 2);
                }
                finally
                {
                    CpuCore.CompileVectorBlocksInline = false;
                }

                codeCache1.Save();
                codeCache1.Stop();
                List<CodeCacheEntry>? entries = CodeCacheFile.Read(directory, module.ImageHash, CodeCacheFile.ConfigurationKey);
                Assert.NotNull(entries);
                Assert.Contains(new CodeCacheEntry(0, 4, false, vectorMode), entries);
                Assert.Contains(new CodeCacheEntry(0, 0x10, false, vectorMode), entries); // vmsr; svc: run in the mode too

                // session 2: translated before they run; the first execution of the loop body runs compiled
                var cache2 = new BlockCache();
                var codeCache2 = new CodeCache(directory, cache2) { Analyze = false };
                codeCache2.ModuleLoaded(module);
                codeCache2.PrecompilePending(null, CancellationToken.None, workers: 1);
                Assert.True(codeCache2.WaitVectors(TimeSpan.FromSeconds(60)), "the recorded expansions were not translated");
                Assert.Equal(2, codeCache2.VectorsPrecompiled);
                using var core2 = new CpuCore(cache2);
                ulong[] registers = RunLoopOnce(core2, mode, 1);
                Assert.True(core2.VectorInterpBlocks == 0, $"FPSCR 0x{mode:X8}: {core2.VectorInterpBlocks} vector-mode blocks interpreted at their first execution");
                Assert.Equal(2, core2.VectorCodeBlocks);
                Assert.True(Reference(reference, loop, mode).SequenceEqual(registers), $"FPSCR 0x{mode:X8}: the precompiled expansion against the vector interpreter");

                // another mode at its first run: not the recorded expansion; interpreted, with the interpreter's results
                uint other = BaseFpscr | (vectorMode == (3u << 16) ? 1u << 16 : 3u << 16);
                long interpreted = core2.VectorInterpBlocks;
                ulong[] otherRegisters = RunLoopOnce(core2, other, 1);
                Assert.True(core2.VectorInterpBlocks > interpreted, $"FPSCR 0x{other:X8} ran the expansion recorded for 0x{mode:X8}");
                Assert.True(Reference(reference, loop, other).SequenceEqual(otherRegisters), $"FPSCR 0x{other:X8} after 0x{mode:X8}");
                Assert.True(CpuCore.WaitVectorCompiles(TimeSpan.FromSeconds(60)));
                codeCache2.Stop();
            }
        }
        finally
        {
            CpuState.Free(reference);
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    /// <summary>The cache file keeps a short-vector entry's FPSCR mode (LEN and STRIDE) apart from the block's, and a
    /// build that does not know such entries sees a segment it does not have (it skips them).</summary>
    [Fact]
    public void ShortVectorEntriesKeepTheirModeInTheCacheFile()
    {
        ulong key = CodeCacheFile.KeyOf("native", Architecture.Arm64);
        var entries = new List<CodeCacheEntry> { new(0, 0x10, false), new(1, 0x24, true) };
        foreach (uint mode in Modes())
        {
            entries.Add(new CodeCacheEntry(1, 0x24, true, mode & Vfp.FpscrVectorMask));
            entries.Add(new CodeCacheEntry(0, 0x100, false, mode & Vfp.FpscrVectorMask));
        }

        byte[] data = CodeCacheFile.Serialize(77, key, entries);
        Assert.Equal(entries, CodeCacheFile.Deserialize(data, 77, key));
        // an older build reads the segment byte as is: 128 and above, no such segment in any module
        for (int i = 2; i < entries.Count; i++)
        {
            Assert.True(data[4 + 4 + 8 + 8 + 4 + 6 * i + 4] >= 0x80);
        }
    }
}
