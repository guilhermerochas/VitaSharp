using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// What the background code precompilation wasted in FIFA 13 on a phone: each block the game reached went to every run
/// (one per module loaded after the boot: 76.7 thousand blocks, 312 thousand queue items in 10 s), and once the code
/// translated ahead was at its limit the threads went on emptying the queue without translating (8.1 s of CPU in 10 s).
/// A block goes to one run, and at the limit the threads sleep, with the queue kept, until there is room.
/// </summary>
[Collection("guest")]
public sealed class PrecompileOwnerAndLimitTests(GuestMemoryFixture fixture, ITestOutputHelper output) : IDisposable
{
    private readonly PrecompileSwitches _switches = new(on: true);

    public void Dispose() => _switches.Dispose();

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(1);

    /// <summary>Where the block under test is in each module: nothing the analysis reaches leads there.</summary>
    private const uint ReachedOffset = 0x40;

    /// <summary>The module's entry point: a lone SVC.</summary>
    private const uint EntryOffset = 0x80;

    private static bool Supported => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    private LoadedModule NewModule(int index)
    {
        uint code = fixture.Memory.Alloc(0x1000, $"precompile owner module {index}");
        GuestMemory.W32(code + ReachedOffset, 0xE2800003); // add r0, r0, #3
        GuestMemory.W32(code + ReachedOffset + 4, 0xE12FFF1E); // bx lr
        GuestMemory.W32(code + EntryOffset, 0xEF000002); // svc #2
        return new LoadedModule
        {
            Name = $"precompile owner {index}",
            ImageHash = 0x0517_0000UL + (uint)index,
            StartEntry = code + EntryOffset,
            Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x100) },
            SegmentFlags = { [0] = (5, 0x100, 0x100) }, // R X
        };
    }

    private static bool Quiet(CodePrecompiler run) =>
        CodePrecompiler.BackgroundBudget.Shared.Policy == CodePrecompiler.GameplayPolicy.Demand ? run.DemandIdle : run.Finished;

    /// <summary>Three modules, the first loaded before the boot step and two after it: three runs.</summary>
    private void WithThreeRuns(Action<CodeCache, BlockCache, LoadedModule[]> test)
    {
        if (!Supported)
        {
            return;
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        CodeCache? codeCache = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            codeCache = new CodeCache(null, cache);
            LoadedModule[] modules = [NewModule(0), NewModule(1), NewModule(2)];
            codeCache.ModuleLoaded(modules[0]);
            codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
            codeCache.ModuleLoaded(modules[1]);
            codeCache.ModuleLoaded(modules[2]);
            Assert.Equal(3, codeCache.Runs.Count);
            Assert.True(SpinWait.SpinUntil(() => codeCache.Runs.All(Quiet), s_limit), "the modules' own work did not end");
            test(codeCache, cache, modules);
        }
        finally
        {
            codeCache?.Stop();
            Jit.Select(oldMode);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void ABlockGoesToTheRunOfItsModuleOnly(int owner)
    {
        WithThreeRuns((codeCache, cache, modules) =>
        {
            long queued = codeCache.Runs.Sum(run => run.KnownBlocks);
            uint pc = modules[owner].Segments[0].Address + ReachedOffset;
            cache.FirstRun!(cache.Get(pc, false));
            Assert.Equal(1, codeCache.Runs.Sum(run => run.ReachedBlocks));
            Assert.True(SpinWait.SpinUntil(() => codeCache.Runs.All(Quiet), s_limit), "the block's work did not end");
            Assert.Equal(queued + 1, codeCache.Runs.Sum(run => run.KnownBlocks));
            Assert.True(codeCache.Runs[owner].Queued(pc, false), "another module's run took the block");
            Assert.NotEqual(0, cache.Get(pc, false).JitState);
        });
    }

    /// <summary>Code outside every module (memory the game wrote it into) is still translated, by one run, and what it
    /// leads to inside a module is queued by that module's run.</summary>
    [Fact]
    public void ABlockOutsideTheModulesGoesToOneRunAndItsExitsToTheirs()
    {
        WithThreeRuns((codeCache, cache, modules) =>
        {
            uint target = modules[1].Segments[0].Address + ReachedOffset;
            uint outside = fixture.Memory.Alloc(0x1000, "precompile owner outside");
            int distance = (int)(target - (outside + 8)) >> 2;
            Assert.InRange(distance, -0x800000, 0x7FFFFF);
            GuestMemory.W32(outside, 0xEA000000 | ((uint)distance & 0xFFFFFF)); // b target
            cache.FirstRun!(cache.Get(outside, false));
            Assert.Equal(1, codeCache.Runs.Sum(run => run.ReachedBlocks));
            Assert.True(SpinWait.SpinUntil(() => codeCache.Runs.All(Quiet), s_limit), "the block's work did not end");
            Assert.NotEqual(0, cache.Get(outside, false).JitState);
            Assert.True(codeCache.Runs[1].Queued(target, false), "the module's run did not get the exit");
            Assert.NotEqual(0, cache.Get(target, false).JitState);
            Assert.True(codeCache.WaitHeapRegions(s_limit));
        });
    }

    private const int Blocks = 16;

    /// <summary>
    /// Code ahead exactly at its limit, with no guess left and one block (the last argument of <paramref name="test"/>)
    /// that gives room back when it is evicted. No clock takes part: the test makes the room.
    /// </summary>
    private void AtTheLimit(CodePrecompiler.GameplayPolicy policy, Action<CodePrecompiler.BackgroundBudget, BlockCache, uint, Block> test)
    {
        if (!Supported)
        {
            return;
        }

        uint code = fixture.Memory.Alloc((Blocks + 1) * 16, "precompile limit chain");
        for (uint i = 0; i < Blocks; i++)
        {
            GuestMemory.W32(code + i * 16, 0xE5910000); // ldr r0, [r1]
            GuestMemory.W32(code + i * 16 + 4, 0xE0800002); // add r0, r0, r2
            GuestMemory.W32(code + i * 16 + 8, 0xE5810004); // str r0, [r1, #4]
            GuestMemory.W32(code + i * 16 + 12, 0xEAFFFFFF); // b next
        }

        GuestMemory.W32(code + Blocks * 16, 0xEF000002); // svc #2
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        long oldBudget = Jit.AheadBudget;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            Block held = cache.Get(code, false);
            Assert.True(Jit.CompileAheadOne(held));
            Jit.AheadBudget = 0;
            Assert.False(CodePrecompiler.RoomAhead()); // gives up the guesses other tests left
            Jit.AheadBudget = Volatile.Read(ref Jit.AheadBytes);
            test(new CodePrecompiler.BackgroundBudget(1, policy), cache, code, held);
        }
        finally
        {
            Jit.AheadBudget = oldBudget;
            Jit.Select(oldMode);
        }
    }

    private static CodePrecompiler Run(CodePrecompiler.BackgroundBudget budget, BlockCache cache, uint code, int count)
    {
        var seeds = new List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)>();
        for (int i = 1; i <= count; i++)
        {
            seeds.Add(((code + (uint)i * 16, false), CodePrecompiler.Priority.Cached));
        }

        return CodePrecompiler.Run(cache, AddressSpace.Current, seeds, _ => true, null, 1, null, CancellationToken.None, budget: budget);
    }

    [Fact]
    public void AtTheLimitTheThreadSleepsWithTheQueueKeptAndWakesWhenThereIsRoom()
    {
        AtTheLimit(CodePrecompiler.GameplayPolicy.Full, (budget, cache, code, held) =>
        {
            CodePrecompiler run = Run(budget, cache, code, 8);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => budget.AsleepAtLimit == 1 || run.Finished, s_limit), "the thread neither slept nor ended");
                output.WriteLine(budget.Line());
                Assert.Equal(1, budget.AsleepAtLimit);
                Assert.Equal(0, budget.Translated);
                Assert.Equal(8, run.QueuedBlocks);
                Assert.Contains("stopped at that limit, 1 threads asleep", budget.Line());

                Assert.True(Jit.EvictAhead(held));
                Assert.True(SpinWait.SpinUntil(() => budget.Translated > 0, s_limit), "the thread did not wake when there was room");
            }
            finally
            {
                run.Stop();
            }

            Assert.True(SpinWait.SpinUntil(() => budget.AsleepAtLimit == 0, s_limit), "a stopped run stayed asleep");
        });
    }

    /// <summary>The forced order: the room is made after the thread saw none and before it sleeps.</summary>
    [Fact]
    public void RoomMadeRightBeforeTheSleepIsNotMissed()
    {
        AtTheLimit(CodePrecompiler.GameplayPolicy.Full, (budget, cache, code, held) =>
        {
            int sleeps = 0;
            budget.GoingToSleep = () =>
            {
                if (Interlocked.Increment(ref sleeps) == 1)
                {
                    Jit.EvictAhead(held);
                }
            };
            CodePrecompiler run = Run(budget, cache, code, 8);
            try
            {
                Assert.True(SpinWait.SpinUntil(() => budget.Translated > 0 || run.Finished, s_limit), "the thread slept through the room made for it");
                Assert.True(Volatile.Read(ref sleeps) > 0, "the thread never went to sleep at the limit");
                Assert.True(budget.Translated > 0, "the queue was emptied without translating");
            }
            finally
            {
                run.Stop();
            }
        });
    }

    /// <summary>What the game reaches while the threads sleep is left to the JIT, not piled up; with room again, the next
    /// block it reaches is translated.</summary>
    [Fact]
    public void AtTheLimitABlockTheGameReachesIsNotQueued()
    {
        AtTheLimit(CodePrecompiler.GameplayPolicy.Demand, (budget, cache, code, held) =>
        {
            CodePrecompiler run = Run(budget, cache, code, 0);
            try
            {
                SpinWait.SpinUntil(() => budget.AsleepAtLimit == 1, TimeSpan.FromSeconds(10)); // never, without the fix
                run.Expand(cache.Get(code + 5 * 16, false), interpreted: true);
                Assert.True(SpinWait.SpinUntil(() => run.DemandIdle, s_limit));
                Assert.Equal(0, run.KnownBlocks);
                Assert.Equal(1, budget.LeftToTheJit);

                Assert.True(Jit.EvictAhead(held));
                Assert.True(SpinWait.SpinUntil(() => budget.AsleepAtLimit == 0, s_limit), "the thread did not wake when there was room");
                run.Expand(cache.Get(code + 9 * 16, false), interpreted: true);
                Assert.True(SpinWait.SpinUntil(() => budget.Translated > 0, s_limit), "the block reached with room again was not translated");
            }
            finally
            {
                run.Stop();
            }
        });
    }
}
