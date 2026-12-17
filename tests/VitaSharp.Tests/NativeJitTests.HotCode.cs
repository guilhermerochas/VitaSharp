using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// ARM64 blocks run from the hot code (<see cref="NativeRuntime.HotCode"/>): moved when they are first reached, their
/// executed part apart from the cold one. The code that was moved must give what the interpreter gives: registers, flags
/// and memory, a data abort through a host fault (its exit is in the cold part), links, guest calls and returns, an exit
/// unlinked again, and a block translated ahead that moves when the guest reaches it or is dropped before that.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    /// <summary>Turns the hot code on for a scope and counts the blocks it moved.</summary>
    private sealed class HotCodeScope : IDisposable
    {
        private readonly bool _was = NativeRuntime.HotCode;
        private readonly long _before;

        public HotCodeScope()
        {
            NativeRuntime.HotCode = true;
            _before = Total();
        }

        /// <summary>Blocks moved since the scope started, as the F8 report counts them.</summary>
        public long Moved => Total() - _before;

        public void Dispose() => NativeRuntime.HotCode = _was;

        private static long Total()
        {
            Match match = Regex.Match(NativeRuntime.HotCodeText(), @"hot code: (\d+) blocks moved");
            Assert.True(match.Success, "the backend report has no hot code part");
            return long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Random blocks, also in the phone's modes (fixed guest registers, native flags, 64-bit VFP accesses). The two
    /// rows that do not move are the same blocks where they were placed: a difference in both is not the hot code's.</summary>
    [Arm64SandboxTheory]
    [InlineData(false, 400, 3101, false, false, true)]
    [InlineData(true, 400, 3102, false, false, true)]
    [InlineData(false, 200, 3103, true, false, true)]
    [InlineData(false, 400, 3104, false, true, true)]
    [InlineData(true, 400, 3105, false, true, true)]
    [InlineData(false, 400, 3104, false, true, false)]
    [InlineData(true, 400, 3105, false, true, false)]
    public void MovedArm64BlocksMatchTheInterpreter(bool thumb, int iterations, int seed, bool spillStress, bool phoneModes, bool moves)
    {
        if (phoneModes && Arm64Runner.Native)
        {
            return; // an ARM64 host's modes are fixed for the process: the other cases run in them
        }

        bool wasWide = NativeArm64Compiler.WideVfp;
        using var modes = new Arm64Modes(phoneModes || Arm64Emitter.NativeFlags, phoneModes || Arm64Emitter.StaticRegs);
        using HotCodeScope? hot = moves ? new HotCodeScope() : null;
        try
        {
            NativeArm64Compiler.WideVfp = phoneModes || wasWide;
            Arm64Differential(thumb, iterations, seed, spillStress);
        }
        finally
        {
            NativeArm64Compiler.WideVfp = wasWide;
        }

        Assert.True(hot == null || hot.Moved > 50, $"only {hot?.Moved} blocks were moved");
    }

    [Arm64SandboxFact]
    public void MovedBlocksLinkCallAndReturn()
    {
        using var hot = new HotCodeScope();
        Arm64ReturnStackReturnsWithoutTheDispatcher();
        Arm64ReturnStackMatchesInterpreter();
        Assert.True(hot.Moved > 10, $"only {hot.Moved} blocks were moved");
    }

    /// <summary>The access that faults is in the executed part and its exit in the cold one, far from it: the fault sites
    /// of a moved block say where both are now.</summary>
    [Arm64SandboxTheory]
    [MemberData(nameof(AbortMatrixCases))]
    public void MovedBlocksTakeDataAbortsThroughTheirColdPart(bool thumb, string words, AbortBase r0, int r0Offset, AbortBase sp, int spOffset, int abortAt)
    {
        using var hot = new HotCodeScope();
        NativeArm64HostFaultDataAbortsMatchTheInterpreter(thumb, words, r0, r0Offset, sp, spOffset, abortAt);
        Arm64StaticRegsDataAbortsMatchTheInterpreter(thumb, words, r0, r0Offset, sp, spOffset, abortAt);
        if (!Arm64Runner.Native)
        {
            Assert.True(hot.Moved > 0, "no block was moved");
        }
    }

    /// <summary>Compiles <paramref name="block"/> as the precompilation does: it waits where it was placed.</summary>
    private static NativeCodeInfo TranslateAhead(Block block, IArm64Runner runner)
    {
        Jit.CompilingAhead = true;
        CompiledBlock code = NativeArm64Compiler.Instance.Compile(block, runner.Stubs)!;
        Assert.NotNull(code);
        Assert.False(Jit.CompilingAhead);
        NativeCodeInfo info = code.Native!.Value;
        Assert.True(info.MoveRecord > 0, "the block says nothing about how to move it");
        block.SetCode(code);
        Interlocked.Add(ref Jit.AheadBytes, info.Size); // dropping the block takes them off again
        block.JitState = Jit.AheadPending;
        return info;
    }

    [Arm64SandboxFact]
    public void ABlockTranslatedAheadMovesWhenTheGuestReachesItAndItsOldRangeCanBeTaken()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        Block block = AbortBlock(thumb: false, armed: false);
        NativeCodeInfo waiting = TranslateAhead(block, runner);
        nint old = block.CodeEntry;
        Assert.Equal(0, block.NativeEntry);
        CpuState* s = CpuState.Allocate();
        try
        {
            Assert.True(Jit.ActivateAhead(block));
            Assert.NotEqual(old, block.NativeEntry);
            Assert.Equal(block.CodeEntry, block.NativeEntry);
            Assert.Equal(0, block.NativeInfo!.Value.MoveRecord);

            // other code takes the range the block left: one placement from the freed ranges, one at the arena's end
            byte[] other = new byte[waiting.Size & ~15];
            Array.Fill(other, (byte)0xFF);
            NativeRuntime.Instance.Code.Place(other, reuseFreed: true);
            NativeRuntime.Instance.Code.Place(other, reuseFreed: false);

            AbortState(s, thumb: false, armed: false, DataBase + 0x400);
            CpuCore.Interpret(s, block);
            Snapshot expected = Take(s, null);
            AbortState(s, thumb: false, armed: false, DataBase + 0x400);
            RunArm64(runner, s, block.NativeEntry);
            Assert.Equal("", Diff(expected, Take(s, null)));
        }
        finally
        {
            block.Owner!.Clear();
            CpuState.Free(s);
        }
    }

    [Arm64SandboxFact]
    public void ABlockRewrittenBeforeItRunsGivesItsCodeBackAndNeverMoves()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        Block block = AbortBlock(thumb: false, armed: false);
        NativeCodeInfo waiting = TranslateAhead(block, runner);
        long free = NativeRuntime.Instance.Code.FreeBytes;
        long moved = hot.Moved;
        block.Owner!.Invalidate(CodeBase, 4);
        Assert.False(Jit.ActivateAhead(block));
        Assert.Equal(0, block.NativeEntry);
        Assert.Equal(moved, hot.Moved);
        Assert.Equal(waiting.Size & ~15, NativeRuntime.Instance.Code.FreeBytes - free); // the move record too
    }

    [Arm64SandboxFact]
    public void TwoThreadsReachingABlockMoveItOnce()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        for (int round = 0; round < 50; round++)
        {
            Block block = AbortBlock(thumb: false, armed: false);
            TranslateAhead(block, runner);
            int won = 0;
            using var start = new Barrier(2);
            var threads = new Thread[2];
            for (int t = 0; t < threads.Length; t++)
            {
                threads[t] = new Thread(() =>
                {
                    start.SignalAndWait();
                    if (Jit.ActivateAhead(block))
                    {
                        Interlocked.Increment(ref won);
                    }
                });
                threads[t].Start();
            }

            foreach (Thread thread in threads)
            {
                thread.Join();
            }

            Assert.Equal(1, won);
            Assert.Equal(block.CodeEntry, block.NativeEntry);
            Assert.Equal(0, block.NativeInfo!.Value.MoveRecord);
            block.Owner!.Clear();
        }
    }

    /// <summary>A linked exit of a moved block goes straight to its target; unlinked again (the target was rewritten), it
    /// goes back to the dispatcher with its slot. The word the site gets then is a short branch inside the executed
    /// part: it must not land in the code of the next block.</summary>
    [Arm64SandboxFact]
    public void AnExitOfAMovedBlockIsLinkedAndUnlinked()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        uint[] program =
        [
            0xE3A00001, // 00 mov r0, #1
            0xEA000001, // 04 b 10
            0xE320F000, // 08 nop
            0xE320F000, // 0C nop
            0xE2800004, // 10 add r0, r0, #4
            0xEF000042, // 14 svc #0x42
        ];
        Span<byte> code = GuestMemory.Span(CodeBase, 0x1000);
        code.Clear();
        for (int i = 0; i < program.Length; i++)
        {
            BitConverter.TryWriteBytes(code[(4 * i)..], program[i]);
        }

        CompiledBlock first = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase, false), runner.Stubs)!;
        CompiledBlock second = NativeArm64Compiler.Instance.Compile(BlockBuilder.Build(CodeBase + 0x10, false), runner.Stubs)!;
        CpuState* s = CpuState.Allocate();
        try
        {
            RunFresh(s, first.NativeEntry);
            nint slot = s->LastExitSlot;
            Assert.Equal((1u, CodeBase + 0x10), (s->R[0], s->R[15]));
            Assert.NotEqual(0, slot);
            nint site = ((nint*)slot)[1];
            if (!runner.Stubs.PatchLinks)
            {
                return;
            }

            int kind = (int)(site & Arm64Emitter.SiteKindMask);
            nint at = site & ~(nint)Arm64Emitter.SiteKindMask;
            Assert.InRange(at, first.NativeEntry, first.NativeEntry + first.Native!.Value.Size - 8); // its slot path's B follows it
            LinkSlot(runner, slot, second.NativeEntry);
            RunFresh(s, first.NativeEntry);
            Assert.Equal((5u, ExitReason.Svc), (s->R[0], s->Exit));

            *(nint*)slot = 0;
            NativeRuntime.Instance.Code.PatchWord((byte*)at, Arm64Emitter.SiteWord(at, kind, 0));
            RunFresh(s, first.NativeEntry);
            Assert.Equal((1u, CodeBase + 0x10, slot), (s->R[0], s->R[15], s->LastExitSlot));
        }
        finally
        {
            CpuState.Free(s);
        }
    }

    /// <summary>Runs from the start of the program in a new runner: the emulator keeps its translation of code that was
    /// patched through the arena's other view.</summary>
    private static void RunFresh(CpuState* s, nint entry)
    {
        using IArm64Runner runner = Arm64Runner.Create();
        *s = default;
        s->MemBase = GuestMemory.Base;
        s->Fpscr = 0x0300_0000;
        s->R[13] = DataBase + 0x100;
        s->R[15] = CodeBase;
        s->CheckWindow = 1L << 40;
        runner.Run(s, entry);
    }

    /// <summary>A block compiled while the guest waits only passes through the arena on its way to the hot code: what it
    /// took there is not lost (the JIT's threads never place code in freed ranges).</summary>
    [Arm64SandboxFact]
    public void CodeThatMovesAtOnceLeavesNoHoleInTheArena()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        Block block = AbortBlock(thumb: false, armed: false);
        NativeArm64Compiler.Instance.Compile(block, runner.Stubs);
        ExecutableMemory arena = NativeRuntime.Instance.Code;
        long free = arena.FreeBytes;
        long placed = NativeX64Compiler.CodeBytes;
        for (int i = 0; i < 400; i++)
        {
            NativeArm64Compiler.Instance.Compile(block, runner.Stubs);
        }

        free = arena.FreeBytes - free;
        placed = NativeX64Compiler.CodeBytes - placed;
        Assert.True(free < placed / 4, $"{free} bytes left free after placing {placed}");
    }

    /// <summary>Only the ARM64 backend reads the mark of a block translated ahead: after another backend took the block it
    /// must not be left for the thread's next compile, whose block would wait for a move nobody makes.</summary>
    [NativeFact]
    public void TheAheadMarkDoesNotOutliveItsCompile()
    {
        EnsureGuestPages();
        Block block = AbortBlock(thumb: false, armed: false);
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            Assert.True(Jit.CompileAheadOne(block));
            Assert.False(Jit.CompilingAhead);
        }
        finally
        {
            Jit.CompilingAhead = false;
            block.Owner!.Clear();
            Jit.Select(oldMode);
        }
    }

    /// <summary>A block the guest waits for is written once, where it runs; only one translated ahead is written again when
    /// the guest reaches it.</summary>
    [Arm64SandboxFact]
    public void ABlockTheGuestWaitsForIsWrittenOnce()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        ExecutableMemory arena = NativeRuntime.Instance.Code;
        Block block = AbortBlock(thumb: false, armed: false);
        long coded = NativeX64Compiler.CodeBytes;
        long before = arena.WrittenBytes;
        NativeCodeInfo asked = NativeArm64Compiler.Instance.Compile(block, runner.Stubs)!.Native!.Value;
        long written = arena.WrittenBytes - before;
        Assert.Equal(1, hot.Moved);
        Assert.Equal(0, asked.MoveRecord);
        Assert.Equal(NativeX64Compiler.CodeBytes - coded, written); // the code's bytes, without a move record

        before = arena.WrittenBytes;
        TranslateAhead(block, runner);
        Assert.True(Jit.ActivateAhead(block));
        Assert.True(arena.WrittenBytes - before >= 2 * written, $"{arena.WrittenBytes - before} bytes written ahead and moved, {written} at once");
        block.Owner!.Clear();
    }

    /// <summary>The F8 report says what moving blocks cost the threads that reached them.</summary>
    [Arm64SandboxFact]
    public void TheReportSaysWhatMovingBlocksCost()
    {
        EnsureGuestPages();
        using var hot = new HotCodeScope();
        using IArm64Runner runner = Arm64Runner.Create();
        NativeArm64Compiler.Instance.Compile(AbortBlock(thumb: false, armed: false), runner.Stubs);
        Assert.Matches(@"ms moving them \(slowest \d+ us\)", NativeRuntime.HotCodeText());
    }
}
