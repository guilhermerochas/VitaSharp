using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The block the game is running has code before any guess. On a phone, in the first minute of a match, the game's main
/// thread spent 180 to 320 ms of each second outside translated code: the block it asked for waited behind up to 1.2
/// million queued items (no block came out for 10 s), and once the code translated ahead filled its 64 MB the request was
/// dropped. The order is forced by events: no result depends on how long something takes.
/// </summary>
[Collection("guest")]
public sealed class PrecompileGameRequestTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly PrecompileSwitches _switches = new(on: true);

    public void Dispose() => _switches.Dispose();

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(1);
    private const int Blocks = 64;

    /// <summary>The module's entry point: a lone SVC, so the analysis reaches none of the blocks.</summary>
    private const uint EntryOffset = 0x800;

    private static bool Supported => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    /// <summary>Blocks of two instructions: add r0, r0, #1; bx lr.</summary>
    private uint WriteBlocks()
    {
        uint code = fixture.Memory.Alloc(0x1000, "game request blocks");
        for (uint i = 0; i < Blocks; i++)
        {
            GuestMemory.W32(code + i * 8, 0xE2800001);
            GuestMemory.W32(code + i * 8 + 4, 0xE12FFF1E);
        }

        GuestMemory.W32(code + EntryOffset, 0xEF000002);
        return code;
    }

    private static Block[] Decode(BlockCache cache, uint code)
    {
        var blocks = new Block[Blocks];
        for (int i = 0; i < Blocks; i++)
        {
            blocks[i] = cache.Get(code + (uint)i * 8, false);
        }

        return blocks;
    }

    private static LoadedModule ModuleOf(uint code) => new()
    {
        Name = "game request test",
        ImageHash = 0x0A5C_0001,
        StartEntry = code + EntryOffset,
        Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x1000) },
        SegmentFlags = { [0] = (5, 0x1000, 0x1000) }, // R X
    };

    private static bool Quiet(CodePrecompiler run) =>
        CodePrecompiler.BackgroundBudget.Shared.Policy == CodePrecompiler.GameplayPolicy.Demand ? run.DemandIdle : run.Finished;

    private static void WithTheJit(Action test)
    {
        if (!Supported)
        {
            return;
        }

        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("native"));
            test();
        }
        finally
        {
            Jit.Select(oldMode);
        }
    }

    /// <summary>A module whose background translation stands still at its first block until <paramref name="test"/> returns,
    /// then empties its queue; <paramref name="after"/> looks at the blocks once it did.</summary>
    private void WithTheBackgroundHeld(Action<BlockCache, Block[]> test, Action<Block[]> after)
    {
        WithTheJit(() =>
        {
            CodePrecompiler.BackgroundBudget budget = CodePrecompiler.BackgroundBudget.Shared;
            Action? before = budget.Translating;
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            CodeCache? codeCache = null;
            budget.Translating = () =>
            {
                held.Set();
                release.Wait(s_limit);
            };
            try
            {
                uint code = WriteBlocks();
                var cache = new BlockCache();
                codeCache = new CodeCache(null, cache, coveredDemandRuns: 2);
                codeCache.ModuleLoaded(ModuleOf(code));
                codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
                Block[] blocks = Decode(cache, code);
                cache.FirstRun!(blocks[0]); // work the background takes under every policy
                Assert.True(held.Wait(s_limit), "the background took no work");
                test(cache, blocks);
                budget.Translating = before;
                release.Set();
                Assert.True(SpinWait.SpinUntil(() => codeCache.Runs.All(Quiet), s_limit), "the background did not empty its queue");
                after(blocks);
            }
            finally
            {
                budget.Translating = before;
                release.Set();
                codeCache?.Stop();
            }
        });
    }

    [Fact]
    public void WithTheSpeculativeQueueFullTheGamesBlockIsTheNextTranslated()
    {
        const int Asked = 40;
        WithTheBackgroundHeld((cache, blocks) =>
        {
            foreach (Block block in blocks)
            {
                cache.FirstRun!(block);
            }

            cache.CoveredDemand!(blocks[Asked]);
            Assert.True(Jit.WaitIdle(s_limit), "the JIT workers did not end");
            Assert.Equal(2, blocks[Asked].JitState);
            Assert.NotEqual(0, blocks[Asked].NativeEntry);
            for (int i = 0; i < Blocks; i++)
            {
                if (i != Asked)
                {
                    Assert.Equal(0, blocks[i].JitState); // all the rest still waits
                }
            }
        }, blocks => Assert.All(blocks, block => Assert.NotEqual(0, block.JitState))); // and is translated afterwards, as before
    }

    /// <summary>Without VITASHARP_JIT_GAME_FIRST=1 the block waits with the guesses.</summary>
    [Fact]
    public void WithTheSwitchOffTheGamesBlockWaitsInTheBackgroundsQueue()
    {
        const int Asked = 40;
        using var off = new PrecompileSwitches(on: false);
        WithTheBackgroundHeld((cache, blocks) =>
        {
            cache.CoveredDemand!(blocks[Asked]);
            Assert.True(Jit.WaitIdle(s_limit), "the JIT workers did not end");
            Assert.Equal(0, blocks[Asked].JitState);
        }, blocks => Assert.NotEqual(0, blocks[Asked].JitState));
    }

    /// <summary>Without it the arena is as before too: no end kept for the game, and no guess gives its code up.</summary>
    [Fact]
    public void WithTheSwitchOffTheGuessesKeepTheirCodeAndTheWholeArena()
    {
        WithTheJit(() =>
        {
            using var off = new PrecompileSwitches(on: false);
            Assert.True(Jit.LeavesRoomForRequests(0));
            uint code = WriteBlocks();
            var cache = new BlockCache();
            Block[] guesses = Guesses(cache, code);
            Block asked = cache.Get(code + 16, false);
            asked.JitState = 1;
            int tries = 0;
            Jit.CompileOnWorker(asked, _ =>
            {
                tries++;
                throw new OutOfMemoryException("JIT code arena full");
            });
            Assert.Equal(1, tries);
            Assert.Equal(3, asked.JitState);
            Assert.All(guesses, guess => Assert.Equal(Jit.AheadPending, guess.JitState));
        });
    }

    [Fact]
    public void TwoThreadsOfTheGameAskingForTheSameBlocksGetOneTranslationEach()
    {
        nint[] entries = [];
        WithTheBackgroundHeld((cache, blocks) =>
        {
            for (int i = 0; i < Blocks; i += 2)
            {
                cache.FirstRun!(blocks[i]); // half of them are in the background's queue too
            }

            using var together = new Barrier(2);
            var threads = new Thread[2];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    foreach (Block block in blocks)
                    {
                        together.SignalAndWait();
                        cache.CoveredDemand!(block);
                    }
                });
                threads[i].Start();
            }

            Assert.All(threads, thread => Assert.True(thread.Join(s_limit)));
            Assert.True(Jit.WaitIdle(s_limit), "the JIT workers did not end");
            Assert.All(blocks, block => Assert.Equal(2, block.JitState));
            entries = [.. blocks.Select(block => block.NativeEntry)];
        }, blocks =>
        {
            // the background went through its queue and translated none of them again
            Assert.All(blocks, block => Assert.False(block.Ahead));
            Assert.Equal(entries, blocks.Select(block => block.NativeEntry));
        });
    }

    [Fact]
    public void OneOfTwoRequestsForABlockIsTaken()
    {
        WithTheJit(() =>
        {
            Block[] blocks = Decode(new BlockCache(), WriteBlocks());
            int taken = 0;
            using var together = new Barrier(2);
            var threads = new Thread[2];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new Thread(() =>
                {
                    foreach (Block block in blocks)
                    {
                        together.SignalAndWait();
                        if (Jit.Request(block))
                        {
                            Interlocked.Increment(ref taken);
                        }
                    }
                });
                threads[i].Start();
            }

            Assert.All(threads, thread => Assert.True(thread.Join(s_limit)));
            Assert.True(Jit.WaitIdle(s_limit));
            Assert.Equal(Blocks, taken);
        });
    }

    [Fact]
    public void WithTheCodeAheadAtItsLimitTheGamesBlockIsTranslated()
    {
        WithTheJit(() =>
        {
            long oldBudget = Jit.AheadBudget;
            CodeCache? codeCache = null;
            try
            {
                Jit.AheadBudget = 0;
                Assert.False(CodePrecompiler.RoomAhead()); // full, and no guess left to give up
                uint code = WriteBlocks();
                var cache = new BlockCache();
                codeCache = new CodeCache(null, cache, coveredDemandRuns: 2);
                codeCache.ModuleLoaded(ModuleOf(code));
                codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
                CodePrecompiler.BackgroundBudget budget = CodePrecompiler.BackgroundBudget.Shared;
                Assert.True(SpinWait.SpinUntil(() => budget.AsleepAtLimit > 0, s_limit), "the background did not stop at the limit");

                Block asked = cache.Get(code + 8, false);
                cache.CoveredDemand!(asked);
                Assert.True(Jit.WaitIdle(s_limit), "the JIT workers did not end");
                Assert.Equal(2, asked.JitState);
                Assert.False(asked.Ahead); // it does not count in the code translated ahead
            }
            finally
            {
                codeCache?.Stop();
                Jit.AheadBudget = oldBudget;
            }
        });
    }

    /// <summary>Translates two guesses (blocks 0 and 1 of <paramref name="code"/>) that never run.</summary>
    private static Block[] Guesses(BlockCache cache, uint code)
    {
        List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> seeds =
            [((code, false), CodePrecompiler.Priority.Flow), ((code + 8, false), CodePrecompiler.Priority.Flow)];
        var budget = new CodePrecompiler.BackgroundBudget(1);
        CodePrecompiler run = CodePrecompiler.Run(cache, AddressSpace.Current, seeds, null, null, 1, null, CancellationToken.None, budget: budget);
        Assert.True(run.WaitFinished(s_limit));
        run.Stop();
        Block[] guesses = [cache.Get(code, false), cache.Get(code + 8, false)];
        Assert.All(guesses, guess => Assert.Equal(Jit.AheadPending, guess.JitState));
        return guesses;
    }

    [Fact]
    public void WithTheArenaFullTheGuessesGoAndTheGamesBlockGetsCode()
    {
        WithTheJit(() =>
        {
            bool oldReuse = Jit.ReuseFreedCode;
            try
            {
                uint code = WriteBlocks();
                var cache = new BlockCache();
                Block[] guesses = Guesses(cache, code);
                Block asked = cache.Get(code + 16, false);
                asked.JitState = 1;
                int tries = 0;
                Jit.CompileOnWorker(asked, block =>
                {
                    tries++;
                    if (guesses.All(guess => guess.JitState == Jit.AheadPending))
                    {
                        throw new OutOfMemoryException("JIT code arena full");
                    }

                    Assert.True(Jit.ReuseFreedCode); // it goes where the guesses were
                    Jit.Compile(block);
                });
                Assert.Equal(2, asked.JitState);
                Assert.Equal(2, tries);
            }
            finally
            {
                Jit.ReuseFreedCode = oldReuse;
            }
        });
    }

    [Fact]
    public void WithTheArenaFullAndNoGuessLeftTheBlockStaysInterpreted()
    {
        WithTheJit(() =>
        {
            long oldBudget = Jit.AheadBudget;
            bool oldReuse = Jit.ReuseFreedCode;
            try
            {
                Jit.AheadBudget = 0;
                Assert.False(CodePrecompiler.RoomAhead());
                Block asked = new BlockCache().Get(WriteBlocks(), false);
                asked.JitState = 1;
                int tries = 0;
                Jit.CompileOnWorker(asked, _ =>
                {
                    tries++;
                    throw new OutOfMemoryException("JIT code arena full");
                });
                Assert.Equal(3, asked.JitState);
                Assert.Equal(1, tries);
            }
            finally
            {
                Jit.AheadBudget = oldBudget;
                Jit.ReuseFreedCode = oldReuse;
            }
        });
    }

    [Fact]
    public void TheGuessesLeaveTheEndOfTheArenaToTheGame()
    {
        Assert.True(Jit.LeavesRoomForRequests(Jit.ArenaKeptForRequests + 1));
        Assert.False(Jit.LeavesRoomForRequests(Jit.ArenaKeptForRequests));
        Assert.False(Jit.LeavesRoomForRequests(0));
    }

    /// <summary>An ended game's code no longer counts: what ran, what never ran, and what the game rewrote.
    /// <paramref name="clear"/>: the game starts another program (the cache is cleared); else the system ends.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheNextGameStartsWithTheWholeLimit(bool clear)
    {
        WithTheJit(() =>
        {
            long before = Volatile.Read(ref Jit.AheadBytes);
            for (int game = 0; game < 2; game++)
            {
                uint code = WriteBlocks();
                var cache = new BlockCache();
                Block[] blocks = Decode(cache, code);
                for (int i = 0; i < 12; i++)
                {
                    Assert.True(Jit.CompileAheadOne(blocks[i]));
                }

                for (int i = 0; i < 8; i++)
                {
                    Assert.True(Jit.ActivateAhead(blocks[i]));
                }

                cache.Invalidate(code, 16);
                Assert.True(Volatile.Read(ref Jit.AheadBytes) > before);
                if (clear)
                {
                    cache.Clear();
                }
                else
                {
                    cache.ForgetAhead();
                }

                Assert.Equal(before, Volatile.Read(ref Jit.AheadBytes));
                cache.ForgetAhead(); // the end of a game may come twice
                Assert.Equal(before, Volatile.Read(ref Jit.AheadBytes));
            }
        });
    }

    [Fact]
    public void TheTranslatorsThreadsAndPriorityAreTheSame()
    {
        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 4, 1, 3), Jit.WorkerCount);
        Assert.Equal(HostThreads.PriorityOf(HostThreads.Role.JitWorker), Jit.WorkerPriority);
        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 4, 1, 3), CodePrecompiler.BackgroundWorkers);
    }

    [Fact]
    public void ARequestIsCounted()
    {
        WithTheJit(() =>
        {
            long asked = JitRequests.Shared.Asked;
            Assert.True(Jit.Request(new BlockCache().Get(WriteBlocks(), false)));
            Assert.True(Jit.WaitIdle(s_limit));
            Assert.True(JitRequests.Shared.Asked > asked);
        });
    }

    [Fact]
    public void TheDelaysOfTheLineAreTheOnesOfItsWindow()
    {
        var requests = new JitRequests();
        long millisecond = System.Diagnostics.Stopwatch.Frequency / 1000;
        for (int i = 0; i < 100; i++)
        {
            requests.Ask();
            requests.End((i < 90 ? 1 : 100) * millisecond, ready: i != 99);
        }

        Assert.Contains("since the last report 100 blocks asked for by the game, 99 got code, delay p50 1.02 ms, p95 100.00 ms, worst 100.00 ms, 1 refused; 3 waiting now",
            requests.Line(3));
        string quiet = requests.Line(0);
        Assert.Contains("since the last report 0 blocks asked for by the game, 0 got code, delay p50 0.00 ms, p95 0.00 ms, worst 0.00 ms, 0 refused", quiet);
        Assert.Contains("over the run 100 asked, 99 got code, p50 1.02 ms, p95 100.00 ms, worst 100.00 ms, 1 refused", quiet);
        for (long delay = 0; delay < 100_000; delay++)
        {
            int index = JitRequests.ClassOf(delay);
            Assert.True(delay <= JitRequests.LongestOf(index) && (index == 0 || delay > JitRequests.LongestOf(index - 1)), $"{delay} us in class {index}");
        }
    }

    [Fact]
    public void CountingARequestAllocatesNothing()
    {
        var requests = new JitRequests();
        requests.Ask();
        requests.End(1, ready: true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            requests.Ask();
            requests.End(i * 1000L, ready: true);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>The time a thread spends outside translated code is measured with the phase profile off, and the PERF
    /// cycles line gives it.</summary>
    [Fact]
    public unsafe void TheTimeOutsideTranslatedCodeIsInTheCyclesLine()
    {
        bool oldEnabled = Jit.Enabled;
        bool oldProfile = PhaseProfile.Enabled;
        Jit.Enabled = false;
        PhaseProfile.Enabled = false;
        try
        {
            uint code = fixture.Memory.Alloc(0x1000, "outside translated code loop");
            GuestMemory.W32(code, 0xE3A01FFA); // mov r1, #1000
            GuestMemory.W32(code + 4, 0xE2511001); // loop: subs r1, r1, #1
            GuestMemory.W32(code + 8, 0x1AFFFFFD); // bne loop
            GuestMemory.W32(code + 12, 0xEF000002); // svc #2
            using var core = new CpuCore(new BlockCache());
            core.State->R[15] = code;
            Assert.Equal(ExitReason.Svc, core.Run());
            Assert.True(core.OutsideInterpretTicks + core.OutsideDispatchTicks > 0, "no turn was timed");
            Assert.Equal(0, PhaseProfile.TotalCycles(core.Phases.Snapshot())); // the profile stayed off
            string line = SessionReport.CycleLine("main", core, core.PerfTotals(10), "test", -1);
            Assert.Contains("outside translated code", line);
        }
        finally
        {
            Jit.Enabled = oldEnabled;
            PhaseProfile.Enabled = oldProfile;
        }
    }
}
