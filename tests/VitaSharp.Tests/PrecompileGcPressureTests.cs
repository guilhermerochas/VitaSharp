using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The per-call allocations of the code precompilation's threads, which a trace of a Dead Space boot on the PC (phone
/// profile, dotnet-trace gc-verbose) found triggering 83 of the 129 collections and allocating 60% of the bytes: the
/// module queries asked for every followed exit (a closure and a predicate per call), the second data abort guard of a
/// multi-access instruction (two arrays per instruction, x64), the register allocator's closure (one per block) and
/// one node object per queued block. A young collection pauses every managed thread, and on the phone it ran on the
/// precompilation thread that triggered it.
/// </summary>
[Collection("guest")]
public sealed class PrecompileGcPressureTests(GuestMemoryFixture fixture)
{
    /// <summary>A module with code at [code, code + 0x1000) and functions at +0x100 and +0x200 (exception index).</summary>
    private LoadedModule CodeModule(string name, out uint code)
    {
        code = fixture.Memory.Alloc(0x1000, "precompile queries " + name);
        var module = new LoadedModule
        {
            Name = name,
            Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x1000) },
            SegmentFlags = { [0] = (5, 0x1000, 0x1000) },
            ExidxTop = code + 0x800,
            ExidxEnd = code + 0x810,
        };
        GuestMemory.W32(code + 0x800, unchecked((uint)(0x100 - 0x800)) & 0x7FFFFFFF);
        GuestMemory.W32(code + 0x804, 1);
        GuestMemory.W32(code + 0x808, unchecked((uint)(0x200 - 0x808)) & 0x7FFFFFFF);
        GuestMemory.W32(code + 0x80C, 1);
        return module;
    }

    [Fact]
    public void ModuleQueriesOfThePrecompilationAllocateNothing()
    {
        LoadedModule first = CodeModule("first", out uint firstCode);
        LoadedModule second = CodeModule("second", out uint secondCode);
        ModuleCodeMap[] maps = [ModuleCodeMap.Build(first), ModuleCodeMap.Build(second)];
        (Func<uint, bool> follow, Func<uint, uint> functionStart, Action<uint, List<(uint Pc, bool Thumb)>> pointersOf) = CodeCache.PrecompileQueries(maps);
        var targets = new List<(uint Pc, bool Thumb)>(16);

        // what they answer: in the second module's code, its function; outside every module, nothing
        Assert.True(follow(secondCode + 0x204));
        Assert.Equal(secondCode + 0x200, functionStart(secondCode + 0x204));
        Assert.Equal(firstCode + 0x100, functionStart(firstCode + 0x180));
        Assert.False(follow(0x10));
        Assert.Equal(0u, functionStart(0x10));
        pointersOf(0x10, targets);
        Assert.Empty(targets);

        long before = GC.GetAllocatedBytesForCurrentThread();
        uint sum = 0;
        for (uint i = 0; i < 4096; i++)
        {
            uint pc = (i & 1) == 0 ? secondCode + 0x200 + (i & 0x3F) * 4 : 0x10 + i;
            if (follow(pc))
            {
                sum += functionStart(pc);
            }

            targets.Clear();
            pointersOf(pc, targets);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotEqual(0u, sum);
        // before: a closure (the captured address) and a predicate per call, ~64 B each, 786 KB for these calls
        Assert.Equal(0, allocated);
    }

    /// <summary>Emits an instruction with two loads (an LDM of two registers) at <paramref name="pc"/>.</summary>
    private static void TwoAccesses(IrBuilder builder, uint pc)
    {
        builder.MarkInstruction(pc);
        int address = builder.Reg(1);
        builder.Load(IrOp.Load32, address);
        int next = builder.Const(4);
        builder.Load(IrOp.Load32, next);
        builder.FinishInstruction();
    }

    [Fact]
    public void SecondGuardOfAMultiAccessInstructionAllocatesNothing()
    {
        var builder = new IrBuilder(0x81000000, false) { AbortGuards = true, FaultExits = false };
        // warm up: the block's lists reach their size
        for (int round = 0; round < 4; round++)
        {
            builder.Reset(0x81000000, false);
            for (uint i = 0; i < 32; i++)
            {
                TwoAccesses(builder, 0x81000000 + i * 4);
            }
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < 64; round++)
        {
            builder.Reset(0x81000000, false);
            for (uint i = 0; i < 32; i++)
            {
                TwoAccesses(builder, 0x81000000 + i * 4);
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // before: GetRange + ToArray, two arrays per instruction (~1 KB per instruction, 2 MB for these 2,048)
        Assert.Equal(0, allocated);

        // the guard still sits right before the instruction's last access: an And of the address (its page), the
        // guard's test, then the last load
        List<IrInst> insts = builder.Block.Insts;
        int lastLoad = insts.FindLastIndex(x => x.Op == IrOp.Load32);
        int pageAnd = insts.FindLastIndex(lastLoad, x => x.Op == IrOp.And);
        Assert.True(pageAnd >= 0 && pageAnd < lastLoad);
        Assert.NotEqual(IrOp.Load32, insts[lastLoad - 1].Op);
        Assert.True(insts.FindIndex(lastLoad + 1, x => x.Op == IrOp.And) < 0, "nothing of the guard is left after the last access");
    }

    [Fact]
    public void RegisterAllocationOfAWarmThreadAllocatesNothing()
    {
        var builder = new IrBuilder(0x81000000, false);
        for (uint i = 0; i < 16; i++)
        {
            int value = builder.Load(IrOp.Load32, builder.Reg(1));
            builder.Store(IrOp.Store32, builder.Reg(2), value);
        }

        int[] callerSaved = [0, 1, 2, 3];
        int[] calleeSaved = [4, 5];
        Assert.NotNull(LinearScan.Allocate(builder.Block, callerSaved, calleeSaved, 8, 6, verify: false, reuse: true));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; i++)
        {
            Assert.NotNull(LinearScan.Allocate(builder.Block, callerSaved, calleeSaved, 8, 6, verify: false, reuse: true));
        }

        // before: the closure the verification's lambda made the compiler create for the whole method, on every call
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        // the verification itself still runs (and finds no overlap)
        Assert.NotNull(LinearScan.Allocate(builder.Block, callerSaved, calleeSaved, 8, 6, verify: true, reuse: true));
    }

    [Fact]
    public void ConcurrentULongSetAddsOnceAcrossThreads()
    {
        var set = new ConcurrentULongSet();
        int added = 0;
        Parallel.For(0, 8, _ =>
        {
            for (ulong key = 0; key < 20000; key++)
            {
                if (set.TryAdd((key << 32) | (key & 1)))
                {
                    Interlocked.Increment(ref added);
                }
            }
        });

        Assert.Equal(20000, added);
        Assert.Equal(20000, set.Count);
        Assert.True(set.Contains((7ul << 32) | 1));
        Assert.False(set.Contains(7ul << 32));
        Assert.False(set.TryAdd(5ul << 32 | 1));
    }
}
