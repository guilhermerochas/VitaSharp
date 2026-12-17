using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// What the background translates after a block the game reached, when the code cache has a list of what ran
/// (<see cref="AheadCounts"/>, <c>VITASHARP_PRECOMPILE_LISTED_ONLY</c>). FIFA 13 on a phone: 104 of 175 thousand blocks
/// translated ahead never ran, most of them right after a block that did.
/// </summary>
[Collection("guest")]
public sealed unsafe class PrecompileListedOnlyTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private const uint First = 0x000;
    private const uint Usual = 0x008;
    private const uint Other = 0x100;
    private const uint NewCode = 0x200;
    private const uint NewNext = 0x208;
    private const uint NewOther = 0x300;

    private static bool Supported => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    /// <summary>Two functions with the same shape: a block that goes on or branches away, and the block of each way.</summary>
    private uint WriteBranches(uint farOther = 0)
    {
        uint code = fixture.Memory.Alloc(0x1000, "listed only");
        foreach (uint function in new[] { First, NewCode })
        {
            uint other = function == First && farOther != 0 ? farOther : code + function + 0x100;
            uint at = code + function;
            GuestMemory.W32(at + 0x00, 0xE3500000); // cmp r0, #0
            GuestMemory.W32(at + 0x04, 0x1A000000 | (((other - (at + 0x0C)) >> 2) & 0xFFFFFF)); // bne other
            GuestMemory.W32(at + 0x08, 0xE2800001); // add r0, r0, #1
            GuestMemory.W32(at + 0x0C, 0xE12FFF1E); // bx lr
            GuestMemory.W32(other + 0x00, 0xE2800005); // add r0, r0, #5
            GuestMemory.W32(other + 0x04, 0xE12FFF1E); // bx lr
        }

        return code;
    }

    private static List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> List(uint code, params uint[] offsets) =>
        [.. offsets.Select(offset => ((code + offset, false), CodePrecompiler.Priority.Cached))];

    private static LoadedModule Module(string name, uint start, uint size, ulong hash) => new()
    {
        Name = name,
        ImageHash = hash,
        Segments = { [0] = new SegmentInfo(start, 0x81000000, size) },
        SegmentFlags = { [0] = (5, size, size) },
    };

    /// <summary>Runs <paramref name="test"/> with a run that started from <paramref name="list"/> and left it all to the
    /// game: the state in which a phone's game begins to run.</summary>
    private void WithRun(uint code, string name, List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> list,
        CodePrecompiler.GameplayPolicy policy, Action<CodePrecompiler, BlockCache, int> test)
    {
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1, policy);
        CodePrecompiler? run = null;
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            cache.AheadModules.Add(Module(name, code, 0x1000, code));
            run = CodePrecompiler.Run(cache, AddressSpace.Current, list, pc => pc - code < 0x1000, null, 1, null, CancellationToken.None, budget: budget);
            test(run, cache, AheadCounts.ModuleOf(name, code));
            foreach (string line in AheadCounts.Lines())
            {
                output.WriteLine(line);
            }
        }
        finally
        {
            run?.Stop();
            Jit.Select(oldMode);
        }
    }

    private static void Reach(CodePrecompiler run, BlockCache cache, uint pc)
    {
        run.Expand(cache.Get(pc, false), interpreted: true);
        WaitIdle(run);
    }

    private static void WaitIdle(CodePrecompiler run) =>
        Assert.True(SpinWait.SpinUntil(() => run.DemandIdle, TimeSpan.FromMinutes(1)), "the demand work did not end");

    private static bool HasCode(BlockCache cache, uint pc) => cache.TryGet(pc, false, out Block? block) && block is { JitState: 2 or Jit.AheadPending };

    /// <summary>The counters say which blocks were guesses past the list, how many of them ran, and which were given up.</summary>
    [Fact]
    public void TheCountersTellTheListFromTheGuessesAndWhatRan()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteBranches();
        WithRun(code, "listed counters", List(code, First, Usual), CodePrecompiler.GameplayPolicy.Demand, (run, cache, module) =>
        {
            Reach(run, cache, code + First);
            Reach(run, cache, code + NewCode);
            Assert.Equal((2L, 0L, 0L), AheadCounts.Read(module, AheadOrigin.Reached));
            Assert.Equal((1L, 0L, 0L), AheadCounts.Read(module, AheadOrigin.NextListed));
            Assert.Equal((1L, 0L, 0L), AheadCounts.Read(module, AheadOrigin.NextPastList));
            Assert.Equal((2L, 0L, 0L), AheadCounts.Read(module, AheadOrigin.NextNew));

            Assert.True(Jit.ActivateAhead(cache.Get(code + Other, false)));
            Assert.True(Jit.EvictAhead(cache.Get(code + NewOther, false)));
            WaitIdle(run);
            Assert.Equal((1L, 1L, 0L), AheadCounts.Read(module, AheadOrigin.NextPastList));
            Assert.Equal((2L, 0L, 1L), AheadCounts.Read(module, AheadOrigin.NextNew));
            string all = string.Join('\n', AheadCounts.Lines());
            Assert.StartsWith("PERF ahead, all ", all);
            Assert.Contains("next, past the list ", all);
            Assert.Contains("next, new code ", all);
        });
    }

    /// <summary>The boot work: the list, or what is reached from the entry points of a module without one.</summary>
    [Fact]
    public void TheCountersTellTheStartOfAModuleWithAListFromOneWithout()
    {
        if (!Supported)
        {
            return;
        }

        uint code = WriteBranches();
        List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> seeds = List(code, First);
        seeds.Add(((code + NewCode, false), CodePrecompiler.Priority.Flow));
        WithRun(code, "listed start", seeds, CodePrecompiler.GameplayPolicy.Full, (run, _, module) =>
        {
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)));
            Assert.Equal(1, AheadCounts.Read(module, AheadOrigin.StartListed).Translated);
            Assert.Equal(3, AheadCounts.Read(module, AheadOrigin.StartNew).Translated);
        });
    }

    /// <summary>The game's thread reaches its blocks without allocating for the counters.</summary>
    [Fact]
    public void CountingABlockThatRanAllocatesNothing()
    {
        int module = AheadCounts.ModuleOf("listed allocation", 1);
        uint code = WriteBranches();
        Block block = new BlockCache().Get(code, false);
        block.AheadGroup = AheadCounts.GroupOf(module, AheadOrigin.NextNew);
        AheadCounts.Ran(block, 16);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            AheadCounts.Ran(block, 16);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(1001, AheadCounts.Read(module, AheadOrigin.NextNew).Ran);
    }

    /// <summary>A module loaded again keeps its counters; one that takes the addresses of another counts apart.</summary>
    [Fact]
    public void AModuleKeepsItsCountersWhereverItIsLoaded()
    {
        var modules = new AheadModules();
        modules.Add(Module("listed first", 0x81000000, 0x1000, 11));
        int first = modules.Of(0x81000800);
        modules.Add(Module("listed second", 0x81000000, 0x2000, 12));
        Assert.NotEqual(first, modules.Of(0x81000800));
        modules.Add(Module("listed first", 0x82000000, 0x1000, 11));
        Assert.Equal(first, modules.Of(0x82000000));
        Assert.Equal(0, modules.Of(0x82001000));
    }

    /// <summary>With the list only: the way the list does not have is not translated after a block that is in it, and the
    /// game still gets its code when it goes there. Without: as before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterABlockOfTheListOnlyTheListIsTranslated(bool listedOnly)
    {
        if (!Supported)
        {
            return;
        }

        using var rule = new ListedOnlyScope(listedOnly);
        uint code = WriteBranches();
        WithRun(code, $"listed rule {listedOnly}", List(code, First, Usual), CodePrecompiler.GameplayPolicy.Demand, (run, cache, module) =>
        {
            Reach(run, cache, code + First);
            Reach(run, cache, code + First); // again, as compiled code: counted once
            Assert.True(HasCode(cache, code + Usual));
            Assert.Equal(!listedOnly, HasCode(cache, code + Other));
            Assert.Equal((listedOnly ? 1L : 0L, 0L), AheadCounts.ReadCut(module));

            Reach(run, cache, code + Other); // the other way this time
            Assert.True(HasCode(cache, code + Other), "a block that was left out never got its code");
            Reach(run, cache, code + Other);
            Assert.Equal((listedOnly ? 1L : 0L, listedOnly ? 1L : 0L), AheadCounts.ReadCut(module));
        });
    }

    /// <summary>Code no session was recorded in is followed as before: after a block outside the list, and in a module
    /// with no list.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CodeOutsideTheListIsFollowedAsBefore(bool withList)
    {
        if (!Supported)
        {
            return;
        }

        using var rule = new ListedOnlyScope(true);
        uint code = WriteBranches();
        WithRun(code, $"listed new {withList}", withList ? List(code, First, Usual) : [], CodePrecompiler.GameplayPolicy.Demand, (run, cache, module) =>
        {
            Reach(run, cache, code + NewCode);
            Assert.True(HasCode(cache, code + NewNext));
            Assert.True(HasCode(cache, code + NewOther));
            Assert.Equal((0L, 0L), AheadCounts.ReadCut(module));
        });
    }

    /// <summary>An exit into another module is looked up in that module's list.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnExitIntoAnotherModuleAsksThatModulesList(bool listedThere)
    {
        if (!Supported)
        {
            return;
        }

        using var rule = new ListedOnlyScope(true);
        uint far = fixture.Memory.Alloc(0x1000, "listed only, the other module");
        uint code = WriteBranches(far);
        WithRun(code, $"listed near {listedThere}", List(code, First, Usual), CodePrecompiler.GameplayPolicy.Demand, (run, cache, _) =>
        {
            var other = CodePrecompiler.Run(cache, AddressSpace.Current, listedThere ? List(far, 0) : [], pc => pc - far < 0x1000, null, 1, null,
                CancellationToken.None, budget: new CodePrecompiler.BackgroundBudget(1, CodePrecompiler.GameplayPolicy.Demand));
            try
            {
                run.OwnerOf = pc => pc - far < 0x1000 ? other : null;
                Reach(run, cache, code + First);
                WaitIdle(other);
                Assert.Equal(listedThere, HasCode(cache, far));
            }
            finally
            {
                other.Stop();
            }
        });
    }

    /// <summary>Where everything queued is translated (the desktop) the key changes nothing.</summary>
    [Fact]
    public void WithoutTheDemandPolicyNothingIsLeftOut()
    {
        if (!Supported)
        {
            return;
        }

        using var rule = new ListedOnlyScope(true);
        uint code = WriteBranches();
        WithRun(code, "listed full", List(code, First, Usual), CodePrecompiler.GameplayPolicy.Full, (run, cache, module) =>
        {
            run.Expand(cache.Get(code + First, false), interpreted: true);
            Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)));
            Assert.True(HasCode(cache, code + Other));
            Assert.Equal((0L, 0L), AheadCounts.ReadCut(module));
        });
    }

    /// <summary>Off unless it is asked for; the log's line of keys says which.</summary>
    [Fact]
    public void TheKeyIsOffByDefaultAndInTheLineOfKeys()
    {
        bool asked = IdleSavings.AskedFor(Environment.GetEnvironmentVariable(EnvVars.PrecompileListedOnly));
        Assert.Equal(asked, CodePrecompiler.ListedOnly);
        using var rule = new ListedOnlyScope(true);
        Assert.Contains($", {EnvVars.PrecompileListedOnly} on", MeasureKeys.Line(null));
    }

    private sealed class ListedOnlyScope : IDisposable
    {
        private readonly bool _before = CodePrecompiler.ListedOnly;

        public ListedOnlyScope(bool on)
        {
            CodePrecompiler.ListedOnly = on;
        }

        public void Dispose()
        {
            CodePrecompiler.ListedOnly = _before;
        }
    }
}
