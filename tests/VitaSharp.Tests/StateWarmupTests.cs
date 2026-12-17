using VitaSharp.Core;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The blocks a game runs right after a save state have code before its first instruction (<see cref="StateWarmup"/>). On a
/// phone FIFA 13 asked for ~70 thousand blocks in the 10 s after a load and ran at half speed meanwhile, in every load. No
/// result depends on how long something takes: the time limits are waited for, or are zero.
/// </summary>
[Collection("guest")]
public sealed unsafe class StateWarmupTests(GuestMemoryFixture fixture) : IDisposable
{
    private const ulong Game = 0x6A3E;
    private const ulong State = 0x57A7E;
    private const ulong Image = 0x0A5C_0002;
    private const int Functions = 48;

    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(1);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vitasharp-statewarmup-" + Guid.NewGuid().ToString("N"));
    private readonly PrecompileSwitches _switches = new(on: true);
    private readonly bool _enabled = StateWarmup.Enabled;
    private readonly bool _hotCode = NativeRuntime.HotCode;

    public void Dispose()
    {
        StateWarmup.Enabled = _enabled;
        StateWarmup.Translating = null;
        StateWarmup.ForgetReport();
        StateLoadFrames.Reset();
        NativeRuntime.HotCode = _hotCode;
        _switches.Dispose();
        TempFolder.DeleteQuietly(_directory);
    }

    /// <summary>How a load of <see cref="AFailedLoadLeavesNothingOfTheNewState"/> fails.</summary>
    public enum Failure
    {
        /// <summary>A state whose processes are not the running ones: refused while the game still runs, with the translation going on.</summary>
        Refused,

        /// <summary>A module's section with one byte too many: found with the game stopped and half of the state in place.</summary>
        WhileRestoring,

        /// <summary>After everything, the translation with the game stopped too.</summary>
        AfterTheTranslation,
    }

    private static bool NativeHost => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    private static StateBlock BlockAt(uint offset, ulong image = Image) => new(image, new CodeCacheEntry(0, offset, false));

    /// <summary>Functions that add 1 and go on at the next one (two instructions each); the last one is SVC #2.</summary>
    private uint WriteProgram()
    {
        uint code = fixture.Memory.Alloc(0x1000, "state warm-up");
        for (uint i = 0; i < Functions; i++)
        {
            GuestMemory.W32(code + i * 8, 0xE2800001); // add r0, r0, #1
            GuestMemory.W32(code + i * 8 + 4, 0xEAFFFFFF); // b to the next word
        }

        GuestMemory.W32(code + Functions * 8, 0xEF000002);
        return code;
    }

    private CodeCache NewSession(BlockCache cache, uint code, ulong image = Image)
    {
        var codeCache = new CodeCache(_directory, cache, coveredDemandRuns: 2) { Analyze = false };
        codeCache.ModuleLoaded(new LoadedModule
        {
            Name = "state warm-up test",
            ImageHash = image,
            StartEntry = code,
            Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x1000) },
            SegmentFlags = { [0] = (5, 0x1000, 0x1000) },
        });
        return codeCache;
    }

    private static uint Run(BlockCache cache, uint entry, int times = 1)
    {
        using var core = new CpuCore(cache);
        for (int i = 0; i < times; i++)
        {
            core.State->R[0] = 0;
            core.State->R[15] = entry;
            core.State->Thumb = 0;
            Assert.Equal(ExitReason.Svc, core.Run());
        }

        return core.State->R[0];
    }

    private static int WithCode(BlockCache cache) => cache.Blocks.Count(static block => block.HasCode && !block.Invalidated);

    /// <summary>On an ARM64 host the code is where it runs, written once: nothing is left to move when the game reaches the
    /// block, which is what the switch does to the ones translated ahead.</summary>
    private static void AssertPlacedWhereTheyRun(IEnumerable<Block> blocks, long writtenAtOnceBefore)
    {
        Block[] placed = [.. blocks];
        Assert.All(placed, static block => Assert.Equal(0, block.NativeInfo!.Value.MoveRecord));
        Assert.All(placed, static block => Assert.True(block.FromState));
        if (NativeArm64Compiler.Instance.IsSupported)
        {
            Assert.True(NativeRuntime.PlacedInHotCode - writtenAtOnceBefore >= placed.Length, $"{NativeRuntime.PlacedInHotCode - writtenAtOnceBefore} of {placed.Length}");
        }
    }

    private static void WithNative(Action body)
    {
        if (!NativeHost)
        {
            return;
        }

        string oldMode = Jit.Mode;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        try
        {
            Assert.True(Jit.Select("native"));
            StateWarmup.Enabled = true;
            NativeRuntime.HotCode = true;
            body();
        }
        finally
        {
            Jit.Select(oldMode);
        }
    }

    /// <summary>A first session loads the state without a list and leaves one.</summary>
    private void RecordOnce(uint code)
    {
        var cache = new BlockCache();
        CodeCache session = NewSession(cache, code);
        session.StateLoading(Game, State);
        session.StatePaused();
        session.StateLoaded(s_limit);
        Assert.Equal(0, WithCode(cache)); // no list: as before
        Assert.Equal((uint)Functions, Run(cache, code, times: 3));
        Assert.True(Jit.WaitIdle(s_limit));
        session.RecordStateNow();
        session.Stop();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheNextLoadGivesEveryBlockCodeBeforeTheGameGoesOn(bool on)
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            RecordOnce(code);
            StateWarmup.Enabled = on;
            var cache = new BlockCache();
            CodeCache session = NewSession(cache, code);
            long aheadBefore = Jit.AheadBytes;
            long placedBefore = NativeRuntime.PlacedInHotCode;
            session.StateLoading(Game, State);
            session.StatePaused();
            session.StateLoaded(s_limit);
            int ready = WithCode(cache);
            AssertPlacedWhereTheyRun(cache.Blocks.Where(static block => block.HasCode), placedBefore);
            long asked = JitRequests.Shared.Asked;
            Assert.Equal((uint)Functions, Run(cache, code, times: 3));
            Assert.True(Jit.WaitIdle(s_limit));
            if (on)
            {
                Assert.True(ready >= Functions, $"{ready} blocks with code");
                Assert.Equal(asked, JitRequests.Shared.Asked);
                Assert.Equal(aheadBefore, Jit.AheadBytes); // not in the limit of the guesses
                Assert.Contains($" {ready} ", StateWarmup.Line);
            }
            else
            {
                Assert.Equal(0, ready);
                Assert.Null(session.Warmup); // nothing of it exists: no thread, no list, no second of the load counted
                Assert.True(JitRequests.Shared.Asked > asked);
            }

            session.Stop();
        });
    }

    /// <summary>The game goes on with no thread of the load next to it, whatever is left of the list: every worker is in a
    /// block when the time is over, ends with it and takes no other.</summary>
    [Fact]
    public void PastTheLimitTheRestIsDroppedAndNoThreadGoesOn()
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            var cache = new BlockCache();
            List<(uint Pc, bool Thumb)> blocks = [.. Enumerable.Range(0, Functions).Select(i => (code + (uint)i * 8, false))];
            using var warmup = new StateWarmup(cache, AddressSpace.Current);
            var workers = new System.Collections.Concurrent.ConcurrentBag<int>();
            StateWarmup.Translating = working =>
            {
                workers.Add(Environment.CurrentManagedThreadId);
                SpinWait.SpinUntil(() => working.Stopping, TimeSpan.FromSeconds(5));
            };
            int dropped = warmup.TranslateStopped(blocks, TimeSpan.Zero);
            Assert.True(warmup.Stopping, "the translation goes on after its time");
            Assert.True(SpinWait.SpinUntil(() => warmup.LiveThreads == 0, s_limit), "threads left next to the game");
            Assert.Equal(workers.Count, workers.Distinct().Count()); // one block each at most
            Assert.InRange(warmup.Translated, 0, Environment.ProcessorCount);
            Assert.InRange(dropped, Math.Max(0, Functions - Environment.ProcessorCount), Functions);
            StateWarmup.Translating = null;

            // what was dropped is translated when the game asks for it, as before
            Assert.Equal((uint)Functions, Run(cache, code, times: 3));
            Assert.True(Jit.WaitIdle(s_limit));
        });
    }

    /// <summary>A worker that does not come back from its block holds neither the load nor the end of the process; when it
    /// does come back it ends, also with a new translation going on in the same object.</summary>
    [Fact]
    public void StopReturnsWithAWorkerStuckInItsBlock()
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            var cache = new BlockCache();
            List<(uint Pc, bool Thumb)> blocks = [.. Enumerable.Range(0, Functions).Select(i => (code + (uint)i * 8, false))];
            using var warmup = new StateWarmup(cache, AddressSpace.Current);
            using var stuck = new ManualResetEventSlim();
            using var comesBack = new ManualResetEventSlim();
            Thread? worker = null;
            int calls = 0;
            StateWarmup.Translating = _ =>
            {
                Interlocked.Increment(ref calls);
                worker = Thread.CurrentThread;
                stuck.Set();
                comesBack.Wait();
            };
            try
            {
                warmup.Start([blocks[0]]);
                Assert.True(stuck.Wait(s_limit));
                Assert.True(Task.Run(warmup.Stop).Wait(s_limit), "Stop waits for the stuck worker");
                Assert.Equal(1, warmup.LiveThreads);

                StateWarmup.Translating = null;
                Assert.Equal(0, warmup.TranslateStopped(blocks, s_limit)); // the next load is whole
                Assert.True(worker!.IsAlive);
            }
            finally
            {
                comesBack.Set();
            }

            Assert.True(worker!.Join(s_limit));
            Assert.Equal(1, calls);
            Assert.Equal((uint)Functions, Run(cache, code));
        });
    }

    [Fact]
    public void AStoppedTranslationReadsNoMoreMemory()
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            var cache = new BlockCache();
            var warmup = new StateWarmup(cache, AddressSpace.Current);
            warmup.Start([.. Enumerable.Range(0, Functions).Select(i => (code + (uint)i * 8, false))]);
            warmup.Dispose();
            int translated = warmup.Translated;
            warmup.TranslateStopped([(code, false)], s_limit); // the process ended: nothing starts
            Assert.Equal(translated, warmup.Translated);
        });
    }

    [Fact]
    public void CodeTheStateChangedIsTranslatedAgain()
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            RecordOnce(code);
            var cache = new BlockCache();
            CodeCache session = NewSession(cache, code);
            session.StateLoading(Game, State);
            session.StatePaused();
            GuestMemory.W32(code, 0xE2800002); // the state's memory: the first function adds 2
            cache.Revalidate();
            session.StateLoaded(s_limit);
            Assert.Equal(Functions + 1u, Run(cache, code));
            session.Stop();
        });
    }

    [Fact]
    public void AnotherVersionOfTheGameFindsNoBlocks()
    {
        WithNative(() =>
        {
            uint code = WriteProgram();
            RecordOnce(code);
            var cache = new BlockCache();
            CodeCache session = NewSession(cache, code, Image + 1);
            session.StateLoading(Game, State);
            session.StatePaused();
            session.StateLoaded(s_limit);
            Assert.Equal(0, WithCode(cache));
            Assert.Equal((uint)Functions, Run(cache, code));
            session.Stop();
        });
    }

    [Fact]
    public void TheListKeepsTheOrderAndADamagedOrForeignOneIsNone()
    {
        StateBlock[] blocks = [BlockAt(0x40), BlockAt(8, Image + 5), new(Image, new CodeCacheEntry(1, 0x1002, true))];
        byte[] data = StateBlockList.Serialize(7, blocks);
        Assert.Equal(blocks, StateBlockList.Deserialize(data, 7));
        Assert.Null(StateBlockList.Deserialize(data, 8));
        for (int i = 0; i < data.Length; i++)
        {
            byte[] damaged = [.. data];
            damaged[i] ^= 0x10;
            Assert.Null(StateBlockList.Deserialize(damaged, 7));
            Assert.Null(StateBlockList.Deserialize(data[..i], 7));
        }
    }

    [Fact]
    public void AStateWithoutAListUsesTheNewestOfItsGameAndTheOldestOnesGo()
    {
        Assert.Empty(StateBlockList.Read(_directory, Game, State, 7));
        for (uint i = 0; i <= StateBlockList.KeptPerGame; i++)
        {
            StateBlockList.Write(_directory, Game, i, 7, [BlockAt(i * 4)]);
            File.SetLastWriteTimeUtc(StateBlockList.PathFor(_directory, Game, i), DateTime.UnixEpoch.AddDays(i));
        }

        StateBlockList.Write(_directory, Game + 1, State, 7, [BlockAt(0x800)]);
        Assert.Equal([BlockAt(4)], StateBlockList.Read(_directory, Game, 1, 7));
        Assert.Equal([BlockAt(StateBlockList.KeptPerGame * 4)], StateBlockList.Read(_directory, Game, State, 7));
        StateBlockList.Write(_directory, Game, State, 7, [BlockAt(0x900)]);
        Assert.Equal(StateBlockList.KeptPerGame, Directory.GetFiles(_directory, $"{Game:x16}-*").Length);
        Assert.False(File.Exists(StateBlockList.PathFor(_directory, Game, 0)));
        Assert.Equal([BlockAt(0x900)], StateBlockList.Read(_directory, Game, State, 7));
    }

    private const uint FunctionsAt = SyntheticTitle.Base + 0x800; // in the title's segment, between its data and its picture

    /// <summary><see cref="Functions"/> functions that add <paramref name="step"/> and go on at the next one; then SVC #2.</summary>
    private static void WriteFunctions(Emulator emu, uint step)
    {
        using (AddressSpace.Use(emu.Space))
        {
            for (uint i = 0; i < Functions; i++)
            {
                GuestMemory.W32(FunctionsAt + i * 8, 0xE2800000 | step); // add r0, r0, #step
                GuestMemory.W32(FunctionsAt + i * 8 + 4, 0xEAFFFFFF);
            }

            GuestMemory.W32(FunctionsAt + Functions * 8, 0xEF000002);
        }

        emu.Code.Invalidate(FunctionsAt, Functions * 8 + 4);
    }

    private static uint RunFunctions(Emulator emu)
    {
        using (ProcessScope.Enter(emu))
        {
            return Run(emu.Code, FunctionsAt);
        }
    }

    /// <summary>The state at <paramref name="path"/> written again with its sections as <paramref name="change"/> leaves them.</summary>
    private static void Rewrite(string path, string changed, Action<List<(string Name, byte[] Data)>> change)
    {
        var sections = new List<(string Name, byte[] Data)>();
        SaveStateHeader header;
        using (FileStream file = File.OpenRead(path))
        using (var reader = new SaveStateReader(file))
        {
            header = reader.Header;
            while (reader.Next(out string name, out _))
            {
                sections.Add((name, reader.ReadAll()));
            }
        }

        change(sections);
        using FileStream output = File.Create(changed);
        using var writer = new SaveStateWriter(output, header);
        foreach ((string name, byte[] data) in sections)
        {
            writer.Section(name, data);
        }
    }

    /// <summary>
    /// A load that fails with its translation in the middle (a worker is inside a block until it is told to stop): the game
    /// from before goes on with its memory, its code and its translations, no thread of the load is left, and nothing is
    /// recorded for the state that did not load. The state's functions add 1 and the running game's add 2.
    /// </summary>
    [Theory]
    [InlineData(Failure.Refused)]
    [InlineData(Failure.WhileRestoring)]
    [InlineData(Failure.AfterTheTranslation)]
    public void AFailedLoadLeavesNothingOfTheNewState(Failure failure)
    {
        if (!NativeHost)
        {
            return;
        }

        StateWarmup.Enabled = true;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
        using var h = new HleHarness(fixture, "statewarmupfail", cpuBackend: "native", codeCacheDir: _directory);
        Emulator emu = h.Emu;
        string saved = Path.Combine(h.Root, "saved.vss");
        string failing = Path.Combine(h.Root, "failing.vss");
        var seen = new System.Collections.Concurrent.ConcurrentDictionary<StateWarmup, bool>();
        using var working = new ManualResetEventSlim();
        void FailAfterTheTranslation(Emulator _)
        {
            throw new SnapshotException("the test's failure after the translation");
        }

        try
        {
            emu.LoadTitle(SyntheticTitle.Install(h.Root, "VSTS00003"));
            emu.Start();
            int Calls() => emu.Kernel.MainThread!.HleSequence;
            HleHarness.Until(() => Calls() > 30, "the title's first frames");
            WriteFunctions(emu, 1);
            SaveStates.Save(emu, saved, timeoutMs: 60_000);
            Rewrite(saved, failing, sections =>
            {
                int module = sections.FindIndex(static section => section.Name.StartsWith("hle:", StringComparison.Ordinal));
                switch (failure)
                {
                    case Failure.Refused:
                        // a state of no process: refused with the game still running
                        sections.RemoveAll(static section => section.Name == "processes");
                        sections.Add(("processes", [0, 0, 0, 0]));
                        break;
                    case Failure.WhileRestoring:
                        sections[module] = (sections[module].Name, [.. sections[module].Data, 0x5A]);
                        break;
                }
            });

            WriteFunctions(emu, 2);
            Assert.Equal(2u * Functions, RunFunctions(emu));
            ulong image = emu.MainModule!.ImageHash;
            uint first = FunctionsAt - emu.MainModule.Segments[0].Address;
            // one word into each function: no block of the running game starts there
            StateBlock[] listed = [.. Enumerable.Range(0, Functions).Select(i => BlockAt(first + (uint)i * 8 + 4, image))];
            StateBlockList.Write(_directory, StateBlockList.KeyOf(emu.TitleId), 1, CodeCacheFile.ConfigurationKey, listed);
            if (failure == Failure.AfterTheTranslation)
            {
                SaveStates.Restored += FailAfterTheTranslation;
            }

            StateWarmup.Translating = warmup =>
            {
                seen[warmup] = true;
                working.Set();
                SpinWait.SpinUntil(() => warmup.Stopping, s_limit);
            };
            SaveStates.LoadSectionsRead = () => Assert.True(working.Wait(s_limit), "no worker began while the state was read");
            Assert.ThrowsAny<SnapshotException>(() => SaveStates.Load(emu, failing));
            StateWarmup.Translating = null;

            StateWarmup used = Assert.Single(seen.Keys);
            Assert.True(used.Stopping);
            Assert.Null(emu.CodeCache!.Warmup);
            if (failure != Failure.AfterTheTranslation)
            {
                Assert.InRange(used.Translated, 0, Jit.WorkerCount); // each worker ended with the block it was in
            }

            int after = used.Translated;
            Assert.Equal(2u * Functions, RunFunctions(emu));
            int calls = Calls();
            HleHarness.Until(() => Calls() > calls + 30, "frames after the failed load");
            Assert.Equal(after, used.Translated);
            emu.CodeCache.RecordStateNow();
            Assert.Single(Directory.GetFiles(_directory, "*.vsjs")); // only the list written above

            // the same state without the fault still loads over it, with its own code
            SaveStates.Restored -= FailAfterTheTranslation;
            SaveStates.LoadSectionsRead = null;
            SaveStates.Load(emu, saved);
            Assert.Equal((uint)Functions, RunFunctions(emu));
        }
        finally
        {
            SaveStates.Restored -= FailAfterTheTranslation;
            SaveStates.LoadSectionsRead = null;
            StateWarmup.Translating = null;
            emu.Stop();
        }
    }

    /// <summary>The load's line is in the session report of the log and in the F8 capture's context.txt.</summary>
    [Fact]
    public void TheLoadsLineIsInTheLogAndInTheCapture()
    {
        using var h = new HleHarness(fixture, "statewarmupline");
        StateLoadFrames.Begin(0);
        StateLoadFrames.Present(System.Diagnostics.Stopwatch.Frequency / 10);
        StateLoadFrames.Present(StateLoadFrames.Seconds * System.Diagnostics.Stopwatch.Frequency);
        StateWarmup.Report(70_000, 20_000, 45_000, 5_000, 812.4, asked: 1200);
        const string Expected = "PERF load state: 70000 blocks in the list, 20000 translated with the game running and 45000 in 812 ms with it stopped, "
            + "0 in the background after it, 5000 dropped; 1200 asked for by the game in the 10 s after; "
            + "longest gap between frames 14900 ms and 2 of 2 frames over 50 ms in the 15 s after";
        Assert.Single(SessionReport.PeriodicLines(h.Emu), static line => line == Expected);
        string[] context = [.. Core.Capture.CaptureContext.Describe(h.Emu, "stop").Split('\n').Select(static line => line.TrimEnd('\r'))];
        Assert.Single(context, static line => line == Expected);
    }

    /// <summary>With the key at 0 a load translates and records nothing, and its line still has the frames to compare.</summary>
    [Fact]
    public void WithTheKeyOffALoadOnlyMeasuresItsFrames()
    {
        StateWarmup.Enabled = false;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
        using var h = new HleHarness(fixture, "statewarmupoff", cpuBackend: "native", codeCacheDir: _directory);
        Emulator emu = h.Emu;
        string path = Path.Combine(h.Root, "off.vss");
        StateWarmup.Report(1, 1, 1, 1, 1, asked: null); // of an earlier load
        try
        {
            emu.LoadTitle(SyntheticTitle.Install(h.Root, "VSTS00003"));
            emu.Start();
            int Calls() => emu.Kernel.MainThread!.HleSequence;
            HleHarness.Until(() => Calls() > 30, "the title's first frames");
            SaveStates.Save(emu, path);
            SaveStates.Load(emu, path);
            int calls = Calls();
            HleHarness.Until(() => Calls() > calls + 30, "frames after the load");
            Assert.Null(emu.CodeCache!.Warmup);
            Assert.Empty(Directory.Exists(_directory) ? Directory.GetFiles(_directory, "*.vsjs") : []);
            Assert.StartsWith("PERF load state: nothing translated during the load; longest gap between frames ", StateWarmup.Line, StringComparison.Ordinal);
        }
        finally
        {
            emu.Stop();
        }
    }

    /// <summary>A whole load of a running title: the list's blocks, which never ran, have code when the game goes on, and
    /// the game does go on.</summary>
    [Fact]
    public void ALoadedStateHasTheCodeOfItsList()
    {
        if (!NativeHost)
        {
            return;
        }

        StateWarmup.Enabled = true;
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
        using var h = new HleHarness(fixture, "statewarmup", cpuBackend: "native", codeCacheDir: _directory);
        Emulator emu = h.Emu;
        string path = Path.Combine(h.Root, "warm.vss");
        int ready = -1;
        uint[] starts = [];
        Block[] placed = [];
        NativeRuntime.HotCode = true;
        void AtRestored(Emulator restored)
        {
            ready = starts.Count(start => restored.Code.TryGet(start, false, out Block? block) && block!.HasCode);
            placed = [.. starts.Select(start => restored.Code.Get(start, false))];
        }

        try
        {
            emu.LoadTitle(SyntheticTitle.Install(h.Root, "VSTS00003"));
            emu.Start();
            uint counter = SaveStateBootFromStateTests.StartCounter(emu, "VsTestWarmCounter");
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(emu, counter) > 5, "the first counts");
            SaveStates.Save(emu, path);
            LoadedModule main = emu.MainModule!;
            uint first = main.Segments[0].Address;
            uint entry = (main.StartEntry & ~3u) - first;
            uint[] offsets = [entry + 4, entry + 8, entry + 12]; // inside the first block: no block of the game starts there
            starts = [.. offsets.Select(offset => first + offset)];
            StateBlockList.Write(_directory, StateBlockList.KeyOf(emu.TitleId), 1, CodeCacheFile.ConfigurationKey, [.. offsets.Select(offset => BlockAt(offset, main.ImageHash))]);
            SaveStates.Restored += AtRestored;
            long placedBefore = NativeRuntime.PlacedInHotCode;
            SaveStates.Load(emu, path);
            Assert.Equal(starts.Length, ready);
            AssertPlacedWhereTheyRun(placed, placedBefore);
            Assert.Matches("in the background after it, 0 dropped; .*; longest gap between frames ", StateWarmup.Line);
            uint loaded = SaveStateBootFromStateTests.Read(emu, counter);
            HleHarness.Until(() => SaveStateBootFromStateTests.Read(emu, counter) > loaded + 3, "the counting thread to run on after the load");
            WriteFunctions(emu, 1); // code that runs for the first time: the title may have run all of its own before
            Assert.Equal((uint)Functions, RunFunctions(emu));
            emu.CodeCache!.RecordStateNow();
            Assert.Equal(2, Directory.GetFiles(_directory, "*.vsjs").Length); // the loaded state has its own list now
        }
        finally
        {
            SaveStates.Restored -= AtRestored;
            emu.Stop();
        }
    }
}
