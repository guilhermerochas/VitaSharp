using Iced.Intel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;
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
        var decoder = Iced.Intel.Decoder.Create(64, new ByteArrayCodeReader(trampoline), 0x10000);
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

    // RtlCaptureStackBackTrace is not used: it stops at the first frame of the runtime's JIT code (it returned only the
    // callback's own frame here, registered arena or not), so it shows nothing about the arena. The walk is the one a
    // debugger or ETW does, RtlLookupFunctionEntry + RtlVirtualUnwind, through the crash log's walker.
    private static readonly ulong[] s_walk = new ulong[NativeCrashLog.CallChainFrames];
    private static int s_walkCount;

    /// <summary>The system unwinder's walk from the calling thread's registers here (<see cref="NativeCrashLog.WalkCallChain"/>,
    /// the walk of the crash log's call chain line).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int WalkFromHere(Span<ulong> pcs)
    {
        byte* context = stackalloc byte[0x4D0 + 16]; // CONTEXT (x64), 16-byte aligned
        byte* aligned = (byte*)(((ulong)context + 15) & ~15UL);
        RtlCaptureContext(aligned);
        return NativeCrashLog.WalkCallChain((ulong)aligned, pcs, out _);
    }

    [UnmanagedCallersOnly]
    private static void CaptureStack()
    {
        s_walkCount = WalkFromHere(s_walk);
    }

    [DllImport("kernel32.dll")]
    private static extern void RtlCaptureContext(void* contextRecord);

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

    /// <summary>Calls the trampoline into the block; returns the walk from here, just before the call.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ulong[] RunThroughTheArena(nint trampoline, nint block)
    {
        ulong[] callerStack = new ulong[NativeCrashLog.CallChainFrames];
        int callerCount = WalkFromHere(callerStack);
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

    /// <summary>The frames of a walk, as text (test output).</summary>
    private static string Describe(ulong[] walk, ExecutableMemory code)
    {
        var text = new StringBuilder();
        foreach (ulong pc in walk)
        {
            long offset = (long)pc - (long)code.ExecBase;
            text.Append(offset >= 0 && offset < ExecutableMemory.ReserveSize ? $"arena+0x{offset:X} " : $"0x{pc:X} ");
        }

        return text.ToString();
    }

    /// <summary>
    /// A generated block calls back into C#, which walks the stack from its own registers: the walk passes the block
    /// (the return address in the arena), RunThroughTheArena, and goes on with the same frames the caller's walk had
    /// before entering the trampoline. This is the crash log's call chain line (NativeCrashLog.FormatCallChain) and the
    /// walk of ETW, WER and debuggers. Without the registration the arena frame is read as a leaf and the walk goes
    /// astray there.
    /// </summary>
    [Fact]
    public void AStackWalkInsideGeneratedCodeReachesTheTrampolinesCaller()
    {
        if (!WindowsX64)
        {
            return; // the Windows x64 unwinder; Linux and macOS are covered by the perf map (docs/notes/native-jit.md)
        }

        using var code = new ExecutableMemory();
        (nint trampoline, nint block) = BuildArena(code, register: true);
        s_walkCount = 0;
        ulong[] caller = RunThroughTheArena(trampoline, block);
        ulong[] walk = s_walk[..s_walkCount];
        string described = Describe(walk, code);

        int arenaFrame = Array.IndexOf(walk, (ulong)block + 12); // the return address of the call (mov rax, imm64 + call rax)
        Assert.True(arenaFrame >= 0, $"the walk has no frame in the block: {described}");
        // after the arena: RunThroughTheArena (another pc than at its own walk), then its caller and the same frames as
        // the caller's walk, as many as the frame budget leaves
        Assert.True(walk.Length > arenaFrame + 2, $"the walk stops after the arena: {described}");
        int callerFrame = Array.IndexOf(caller, walk[arenaFrame + 2]);
        Assert.True(callerFrame >= 0, $"the walk leaves the arena into frames the caller does not have: {described}");
        int shared = Math.Min(caller.Length - callerFrame, walk.Length - arenaFrame - 2);
        Assert.True(shared >= 3, $"the walk stops {shared} frames after the arena's caller: {described}");
        Assert.Equal(caller[callerFrame..(callerFrame + shared)], walk[(arenaFrame + 2)..(arenaFrame + 2 + shared)]);
    }

    [Fact]
    public void TheCrashLogCallChainLineNamesEveryFrame()
    {
        if (!WindowsX64)
        {
            return;
        }

        Assert.Equal("FATAL native exception call chain (innermost first): none (no context)", NativeCrashLog.FormatCallChain(0));
        byte* context = stackalloc byte[0x4D0 + 16];
        byte* aligned = (byte*)(((ulong)context + 15) & ~15UL);
        RtlCaptureContext(aligned);
        string line = NativeCrashLog.FormatCallChain((ulong)aligned);
        // managed frames are addresses, native ones module+offset
        Assert.Matches(@"^FATAL native exception call chain \(innermost first\): 0x[0-9A-F]+( <- (0x[0-9A-F]+|[^ ]+\+0x[0-9A-F]+))+", line);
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
