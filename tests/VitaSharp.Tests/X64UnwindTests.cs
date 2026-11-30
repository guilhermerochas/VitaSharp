using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Iced.Intel;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace VitaSharp.Tests;

/// <summary>
/// Unwind data of the code arena (<see cref="X64Unwind"/>, <see cref="ExecutableMemory.RegisterX64Unwind"/>) and the
/// perf map (<see cref="PerfMapWriter"/>): a CPU profiler or a crash handler that samples inside generated code walks
/// up to the trampoline's caller instead of losing the rest of the stack.
/// </summary>
public sealed unsafe class X64UnwindTests
{
    [Fact]
    public void TheUnwindInfoDescribesTheTrampolinePrologue()
    {
        byte[] trampoline = X64Emitter.EmitTrampoline(0x10000, out _, out X64Prologue prologue);

        // push rbx/rbp/rsi/rdi are 1 byte, push r12-r15 2 (REX.B), then sub rsp, 552 (7 bytes)
        Assert.Equal([1, 2, 3, 4, 6, 8, 10, 12], prologue.PushEnds);
        Assert.Equal([3, 5, 6, 7, 12, 13, 14, 15], prologue.PushRegisters);
        Assert.Equal(19, prologue.AllocEnd);
        Assert.Equal(X64Emitter.ShadowSpace + 8 * X64Emitter.SpillSlots + 8, prologue.FrameSize);
        var decoder = Decoder.Create(64, new ByteArrayCodeReader(trampoline), 0x10000);
        int offset = 0;
        for (int i = 0; i < 9; i++)
        {
            decoder.Decode(out Instruction instruction);
            offset += instruction.Length;
            if (i < 8)
            {
                Assert.Equal(Mnemonic.Push, instruction.Mnemonic);
                Assert.Equal(prologue.PushEnds[i], offset);
            }
            else
            {
                Assert.Equal(Mnemonic.Sub, instruction.Mnemonic);
                Assert.Equal(Register.RSP, instruction.Op0Register);
                Assert.Equal((ulong)prologue.FrameSize, instruction.Immediate32);
                Assert.Equal(prologue.AllocEnd, offset);
            }
        }

        Span<byte> info = stackalloc byte[64];
        int length = X64Unwind.WriteUnwindInfo(prologue, info);
        byte[] expected =
        [
            1, 19, 10, 0,  // version 1, prologue 19 bytes, 10 code slots, no frame register
            19, 0x01, 69, 0, // UWOP_ALLOC_LARGE (info 0) at 19: 552 / 8 in the next slot
            12, 0xF0, 10, 0xE0, 8, 0xD0, 6, 0xC0, // pushes r15, r14, r13, r12 (reverse order)
            4, 0x70, 3, 0x60, 2, 0x50, 1, 0x30, // pushes rdi, rsi, rbp, rbx
        ];
        Assert.Equal(expected, info[..length].ToArray());
    }

    [Fact]
    public void SmallAndHugeFramesUseTheirOwnAllocationCodes()
    {
        var small = new X64Prologue { PushEnds = [1], PushRegisters = [3], AllocEnd = 5, FrameSize = 40 };
        Span<byte> info = stackalloc byte[64];
        int length = X64Unwind.WriteUnwindInfo(small, info);
        Assert.Equal([1, 5, 2, 0, 5, 0x42, 1, 0x30], info[..length].ToArray()); // UWOP_ALLOC_SMALL (40 - 8) / 8 = 4

        var huge = new X64Prologue { PushEnds = [1], PushRegisters = [3], AllocEnd = 8, FrameSize = 0x100008 };
        length = X64Unwind.WriteUnwindInfo(huge, info);
        // UWOP_ALLOC_LARGE info 1: the size in two slots, then the push; 4 slots
        Assert.Equal([1, 8, 4, 0, 8, 0x11, 0x08, 0x00, 0x10, 0x00, 1, 0x30], info[..length].ToArray());
    }

    // ------------------------------------------------------------------ Windows x64: a real walk

    private const int MaxFrames = 512;
    private static readonly nint[] s_walk = new nint[MaxFrames];
    private static int s_walkCount;

    [UnmanagedCallersOnly]
    private static void CaptureStack()
    {
        fixed (nint* frames = s_walk)
        {
            s_walkCount = RtlCaptureStackBackTrace(0, MaxFrames, frames, null);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern ushort RtlCaptureStackBackTrace(uint framesToSkip, uint framesToCapture, nint* backTrace, uint* backTraceHash);

    [DllImport("kernel32.dll")]
    private static extern void* RtlLookupFunctionEntry(ulong controlPc, ulong* imageBase, void* historyTable);

    private static bool WindowsX64 => OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;

    /// <summary>The arena of a native runtime: the trampoline (registered or not) and a block that calls
    /// <see cref="CaptureStack"/> and leaves through the trampoline's epilogue.</summary>
    private static (nint Trampoline, nint Block) BuildArena(ExecutableMemory code, bool register)
    {
        int epilogueOffset = 0;
        X64Prologue? prologue = null;
        byte* trampoline = code.Place(rip => X64Emitter.EmitTrampoline(rip, out epilogueOffset, out prologue));
        if (register)
        {
            Span<byte> info = stackalloc byte[64];
            int length = X64Unwind.WriteUnwindInfo(prologue!, info);
            Assert.True(code.RegisterX64Unwind(trampoline, info[..length]));
        }

        ulong epilogue = (ulong)(trampoline + epilogueOffset);
        ulong probe = (ulong)(delegate* unmanaged<void>)&CaptureStack;
        byte* block = code.Place(rip =>
        {
            var a = new Assembler(64);
            a.mov(rax, probe);
            a.call(rax);
            a.mov(rax, epilogue);
            a.jmp(rax);
            using var stream = new MemoryStream();
            a.Assemble(new StreamCodeWriter(stream), rip);
            return stream.ToArray();
        });
        return ((nint)trampoline, (nint)block);
    }

    /// <summary>Calls the trampoline into the block; returns the stack captured here, just before the call.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint[] RunThroughTheArena(nint trampoline, nint block)
    {
        var callerStack = new nint[MaxFrames];
        int callerCount;
        fixed (nint* frames = callerStack)
        {
            callerCount = RtlCaptureStackBackTrace(0, MaxFrames, frames, null);
        }

        CpuState* state = CpuState.Allocate();
        try
        {
            state->MemBase = null;
            ((delegate* unmanaged<CpuState*, nint, void>)trampoline)(state, block);
        }
        finally
        {
            CpuState.Free(state);
        }

        return callerStack[..callerCount];
    }

    /// <summary>The frames of the walk captured inside the block, as text (test output).</summary>
    private static string Describe(nint[] walk, ExecutableMemory code)
    {
        var text = new StringBuilder();
        foreach (nint pc in walk)
        {
            long offset = (long)pc - (long)code.ExecBase;
            text.Append(offset >= 0 && offset < ExecutableMemory.ReserveSize ? $"arena+0x{offset:X} " : $"0x{pc:X} ");
        }

        return text.ToString();
    }

    [Fact]
    public void AStackWalkInsideGeneratedCodeReachesTheTrampolinesCaller()
    {
        if (!WindowsX64)
        {
            return; // the Windows x64 unwinder; Linux and macOS are covered by the perf map (docs/notes/native-jit.md)
        }

        using var code = new ExecutableMemory();
        (nint trampoline, nint block) = BuildArena(code, register: true);
        Array.Clear(s_walk);
        s_walkCount = 0;
        nint[] caller = RunThroughTheArena(trampoline, block);
        nint[] walk = s_walk[..s_walkCount];
        string described = Describe(walk, code);

        // the walk goes callback -> block (arena) -> RunThroughTheArena -> ... the same frames as the caller's capture
        int arenaFrame = Array.FindIndex(walk, pc => (ulong)pc >= (ulong)code.ExecBase && (ulong)pc < (ulong)code.ExecBase + ExecutableMemory.ReserveSize);
        Assert.True(arenaFrame >= 0, $"no frame in the arena: {described}");
        Assert.Equal((ulong)block + 12, (ulong)walk[arenaFrame]); // the return address of the call in the block (mov rax, imm64 + call rax)
        // RunThroughTheArena's own frame has another pc in each capture (and an inlined P/Invoke may add a stub
        // frame there): every frame above it must be the same in both
        int shared = caller.Length - 2;
        int afterArena = walk.Length - arenaFrame - 1;
        Assert.True(shared > 0 && caller.Length < MaxFrames, $"the caller's stack is not usable: {caller.Length} frames");
        Assert.True(afterArena >= shared + 1,
            $"the walk stops after the arena ({afterArena} frames after it, the caller has {caller.Length}): {described}");
        Assert.Equal(caller[^shared..], walk[^shared..]);
    }

    [Fact]
    public void EveryBlockPlacedAfterTheRegistrationIsCoveredWithoutWorkOrAllocation()
    {
        if (!WindowsX64)
        {
            return;
        }

        using var code = new ExecutableMemory();
        (nint trampoline, _) = BuildArena(code, register: true);
        byte[] blockBytes = new byte[64];
        blockBytes.AsSpan().Fill(0xCC);
        code.Place(blockBytes); // warm the placement path
        long before = GC.GetAllocatedBytesForCurrentThread();
        byte* last = null;
        for (int i = 0; i < 1000; i++)
        {
            last = code.Place(blockBytes);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);

        ulong imageBase;
        void* entry = RtlLookupFunctionEntry((ulong)last + 10, &imageBase, null);
        Assert.True(entry != null, "a block placed after the registration has no function entry");
        Assert.Equal((ulong)code.ExecBase, imageBase);
        Assert.Equal((uint)((byte*)trampoline - code.ExecBase), *(uint*)entry); // the one entry: trampoline to arena end
        Assert.Equal((uint)ExecutableMemory.ReserveSize, ((uint*)entry)[1]);
    }

    // ------------------------------------------------------------------ perf map (Linux, macOS)

    [Fact]
    public void PerfMapLinesUsePerfsFormat()
    {
        using var stream = new MemoryStream(1 << 16);
        var writer = new PerfMapWriter(stream, flushPeriodMs: 0);
        writer.Add(0x7f12_3456_7000, 0x1a0, 0x8100_0040, thumb: true);
        writer.Add(0x7f12_3456_7200, 64, 0x8100_0100, thumb: false);
        writer.Add(0x7f12_3456_0000, 300, 0, false, "trampoline");
        writer.Flush();
        string text = Encoding.ASCII.GetString(stream.ToArray());
        Assert.Equal("7f1234567000 1a0 vita_81000040_thumb\n7f1234567200 40 vita_81000100_arm\n7f1234560000 12c vita_trampoline\n", text);

        writer.Add(0x1000, 16, 0x8100_0000, thumb: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            writer.Add(0x1000 + (ulong)i * 16, 16, 0x8100_0000 + (uint)i * 4, thumb: (i & 1) != 0);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void ThePerfMapMovesAsideWhenTheRuntimeWritesIts()
    {
        Assert.Equal("/tmp/perf-1234.map", PerfMapWriter.PathFor(1234, runtimeWritesTheMap: false));
        Assert.Equal("/tmp/perf-1234-vitasharp.map", PerfMapWriter.PathFor(1234, runtimeWritesTheMap: true));
    }
}
