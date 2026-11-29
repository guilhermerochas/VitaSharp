using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// "Precompilar código ARM" (<see cref="CodeCache"/>, <see cref="CodePrecompiler"/>): a module's code is translated
/// before the process runs, from the code cache of earlier sessions (per module image, valid at any load address) and
/// from the static analysis of its entry points. The precompiled code must give what the interpreter gives, the game
/// must then compile nothing for that code, rewritten code must still be dropped, and a cache file of another
/// translator configuration (an older build), image or a corrupted one must be ignored.
/// </summary>
[Collection("guest")]
public sealed unsafe class CodeCacheTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vitasharp-codecache-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static bool NativeHost => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    /// <summary>
    /// A loop calling a function: main (C+0) sets r0 = 0, r1 = 100; loop (C+8) calls func (C+0x20, r0 += 3) and counts r1
    /// down; then SVC #2. r0 ends at 300. Blocks: C+0, C+8 (the BL), C+0xC (the return point), C+0x14 (SVC), C+0x20.
    /// </summary>
    private static void WriteProgram(uint code, uint addend = 3)
    {
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE3A01064); // mov r1, #100
        GuestMemory.W32(code + 0x08, 0xEB000004); // loop: bl func
        GuestMemory.W32(code + 0x0C, 0xE2511001); //       subs r1, r1, #1
        GuestMemory.W32(code + 0x10, 0x1AFFFFFC); //       bne loop
        GuestMemory.W32(code + 0x14, 0xEF000002); //       svc #2
        GuestMemory.W32(code + 0x18, 0xE12FFF1E); //       bx lr (never reached)
        GuestMemory.W32(code + 0x20, 0xE2800000 | addend); // func: add r0, r0, #addend
        GuestMemory.W32(code + 0x24, 0xE12FFF1E); //       bx lr
    }

    private static LoadedModule Module(uint code, ulong imageHash) => new()
    {
        Name = "codecache test",
        ImageHash = imageHash,
        StartEntry = code, // ARM (bit 0 clear)
        Segments = { [0] = new SegmentInfo(code, 0x81000000, 0x100) },
        SegmentFlags = { [0] = (5, 0x100, 0x100) }, // R X
    };

    private static uint Run(CpuCore core, uint entry)
    {
        CpuState* s = core.State;
        s->R[0] = 0;
        s->R[15] = entry;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        return s->R[0];
    }

    /// <summary>Blocks the JIT compiled while the program ran (not precompiled).</summary>
    private static HashSet<uint> Compiled(BlockCache cache) =>
        cache.Blocks.Where(b => b.JitState == 2 && !b.Ahead && !b.Invalidated).Select(b => b.Start).ToHashSet();

    /// <summary>Blocks the program ran, compiled or only interpreted (what the code cache records).</summary>
    private static HashSet<uint> Ran(BlockCache cache) =>
        cache.Blocks.Where(b => !b.Invalidated && (b.JitState == 2 || b.FirstRan != 0)).Select(b => b.Start).ToHashSet();

    /// <summary>Blocks that have compiled code, run or not (precompiled ones wait unpublished until first reached).</summary>
    private static HashSet<uint> Translated(BlockCache cache) =>
        cache.Blocks.Where(b => b.JitState is 2 or Jit.AheadPending && !b.Invalidated).Select(b => b.Start).ToHashSet();
    /// <summary>Runs <paramref name="body"/> with the native backend selected (fast pacing, every block hot at once).</summary>
    private static void WithNative(Action body)
    {
        long oldX64 = NativeX64Compiler.Instance.HotInstructions;
        long oldArm64 = NativeArm64Compiler.Instance.HotInstructions;
        string oldMode = Jit.Mode;
        bool oldTurbo = GuestClock.Turbo;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        try
        {
            NativeX64Compiler.Instance.HotInstructions = 1;
            NativeArm64Compiler.Instance.HotInstructions = 1;
            GuestClock.Turbo = true;
            Assert.True(Jit.Select("native"));
            body();
        }
        finally
        {
            NativeX64Compiler.Instance.HotInstructions = oldX64;
            NativeArm64Compiler.Instance.HotInstructions = oldArm64;
            GuestClock.Turbo = oldTurbo;
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void FileRoundTripsAndRejectsOtherBuildsImagesAndCorruption()
    {
        ulong key = CodeCacheFile.KeyOf("native", Architecture.X64);
        CodeCacheEntry[] entries = [new(0, 0x10, true), new(1, 0x2000, false), new(0, 0xFFFC, true)];
        byte[] data = CodeCacheFile.Serialize(0xABCDEF, key, entries);
        Assert.Equal(entries, CodeCacheFile.Deserialize(data, 0xABCDEF, key));

        // a file of an older translator (block splitting rules), another backend or host: rejected
        Assert.Null(CodeCacheFile.Deserialize(data, 0xABCDEF, CodeCacheFile.KeyOf("native", Architecture.X64, CodeCacheFile.TranslatorVersion + 1)));
        Assert.Null(CodeCacheFile.Deserialize(CodeCacheFile.Serialize(0xABCDEF, CodeCacheFile.KeyOf("native", Architecture.X64, CodeCacheFile.TranslatorVersion - 1), entries), 0xABCDEF, key));
        Assert.Null(CodeCacheFile.Deserialize(data, 0xABCDEF, CodeCacheFile.KeyOf("native", Architecture.Arm64)));
        Assert.Null(CodeCacheFile.Deserialize(data, 0xABCDEF, CodeCacheFile.KeyOf("il", Architecture.X64)));
        // another module image
        Assert.Null(CodeCacheFile.Deserialize(data, 0xABCDEE, key));
        // a flipped bit anywhere, a truncated file, an empty one
        for (int i = 0; i < data.Length; i++)
        {
            byte[] corrupt = (byte[])data.Clone();
            corrupt[i] ^= 0x10;
            Assert.Null(CodeCacheFile.Deserialize(corrupt, 0xABCDEF, key));
        }

        Assert.Null(CodeCacheFile.Deserialize(data.AsSpan(0, data.Length - 1), 0xABCDEF, key));
        Assert.Null(CodeCacheFile.Deserialize([], 0xABCDEF, key));

        // on disk, through the module's file name
        CodeCacheFile.Write(_directory, 0xABCDEF, key, entries);
        Assert.Equal(entries, CodeCacheFile.Read(_directory, 0xABCDEF, key));
        Assert.Null(CodeCacheFile.Read(_directory, 0xABCDEE, key));
    }

    [Fact]
    public void StaticAnalysisTranslatesTheModuleBeforeItRunsAndTheGameCompilesNothing()
    {
        if (!NativeHost)
        {
            return; // native code runs in this dispatcher only on an x64 or ARM64 host
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache analysis");
        WriteProgram(code);
        uint interpreted;
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("interp"));
            using var interpreterCore = new CpuCore(new BlockCache());
            interpreted = Run(interpreterCore, code);
        }
        finally
        {
            Jit.Select(oldMode);
        }

        Assert.Equal(300u, interpreted);
        WithNative(() =>
        {
            // without the precompilation the game compiles its blocks while it runs
            var control = new BlockCache();
            using (var controlCore = new CpuCore(control))
            {
                Assert.Empty(Compiled(control));
                Assert.Equal(interpreted, Run(controlCore, code));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
                Assert.NotEmpty(Compiled(control));
            }

            var cache = new BlockCache();
            var codeCache = new CodeCache(_directory, cache);
            codeCache.ModuleLoaded(Module(code, 1));
            // a first session: the boot step waits for the code reached from the module's entry point
            CodePrecompiler.Result result = codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            HashSet<uint> before = Translated(cache);
            // every block the program runs: the call target, the return point after the call (no static exit names it)
            // and both ways of the loop's branch
            Assert.Superset(new HashSet<uint> { code, code + 0x08, code + 0x0C, code + 0x14, code + 0x20 }, before);
            Assert.True(result.Translated >= 5 && result.Found >= 4, result.ToString());
            Assert.All(before, start => Assert.InRange(start, code, code + 0xFF));
            // precompiled code is published when the guest first reaches it
            Assert.All(cache.Blocks.Where(b => b.Ahead), b => Assert.Equal(0, b.NativeEntry));

            using (var core = new CpuCore(cache))
            {
                Assert.Equal(interpreted, Run(core, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.Empty(Compiled(cache)); // nothing compiled while the program ran
            Assert.NotEqual(0, cache.Get(code + 0x20, false).NativeEntry);

            // the cache records what ran, in the order it first ran; not the precompiled code that never ran
            codeCache.Save();
            List<CodeCacheEntry>? recorded = CodeCacheFile.Read(_directory, 1, CodeCacheFile.ConfigurationKey);
            Assert.NotNull(recorded);
            Assert.Equal([0x00u, 0x20, 0x0C, 0x08, 0x14], recorded.Select(e => e.Offset));
            codeCache.Stop();
        });
    }

    [Fact]
    public void BackgroundPrecompilationDoesNotWaitAndStillFillsIn()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache background");
        WriteProgram(code);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(Module(code, 3));
            codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.Superset(new HashSet<uint> { code, code + 0x08, code + 0x0C, code + 0x14, code + 0x20 }, Translated(cache));
            using var core = new CpuCore(cache);
            Assert.Equal(300u, Run(core, code));
            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.Empty(Compiled(cache));

            // a module loaded while the process runs is analysed in the background too; a stopped cache starts nothing
            uint late = fixture.Memory.Alloc(0x1000, "codecache late module");
            WriteProgram(late);
            codeCache.ModuleLoaded(Module(late, 4));
            Assert.Equal(2, codeCache.Runs.Count);
            Assert.True(codeCache.Runs[1].WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.Contains(late + 0x20, Translated(cache));
            codeCache.Stop();
            codeCache.ModuleLoaded(Module(fixture.Memory.Alloc(0x1000, "codecache after stop"), 5));
            Assert.Equal(2, codeCache.Runs.Count);
        });
    }
    /// <summary>
    /// The static analysis from a module's entry points belongs to a module no session ran yet. Once a session recorded
    /// what the module runs, the next one translates that and the frontier around what runs, not every function the
    /// entry points reach: an exported function the game never calls is translated in the first session only (God of
    /// War II on a phone: 138k blocks with the walk, 53k without it, the same frame rate, 1.4 s more at the load).
    /// </summary>
    [Fact]
    public void WithARecordTheEntryPointWalkIsLeftOutAndUnreachedExportsStayUntranslated()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache recorded walk");
        // the module's bytes are all known (the allocation may hold an earlier test's code): bx lr everywhere else, so
        // nothing but the export's own entry leads into it
        for (uint at = 0; at < 0x100; at += 4)
        {
            GuestMemory.W32(code + at, 0xE12FFF1E);
        }

        WriteProgram(code);
        GuestMemory.W32(code + 0x80, 0xE3500000); // export, never called: cmp r0, #0
        GuestMemory.W32(code + 0x84, 0x1A000001); //   bne +0x10
        GuestMemory.W32(code + 0x88, 0xE2800001); //   add r0, r0, #1
        GuestMemory.W32(code + 0x8C, 0xE12FFF1E); //   bx lr
        GuestMemory.W32(code + 0x90, 0xE2800002); //   add r0, r0, #2
        GuestMemory.W32(code + 0x94, 0xE12FFF1E); //   bx lr
        LoadedModule Loaded()
        {
            LoadedModule module = Module(code, 0xA11C);
            module.ExportedFunctionEntries.Add(code + 0x80);
            return module;
        }

        WithNative(() =>
        {
            // session 1, no record: the walk from the entry points translates the export too
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.ModuleLoaded(Loaded());
            codeCache1.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run1 = Assert.Single(codeCache1.Runs);
            Assert.True(run1.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.Contains(code + 0x80, Translated(cache1));
            Assert.Contains(code + 0x90, Translated(cache1));
            using (var core1 = new CpuCore(cache1))
            {
                Assert.Equal(300u, Run(core1, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            codeCache1.Stop();
            codeCache1.Save();

            // session 2, with the record: what ran is translated ahead, the export the game never called is not
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2);
            codeCache2.ModuleLoaded(Loaded());
            Assert.True(codeCache2.PendingCount > 0);
            codeCache2.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run2 = Assert.Single(codeCache2.Runs);
            Assert.True(run2.WaitFinished(TimeSpan.FromSeconds(60)));
            HashSet<uint> before = Translated(cache2);
            Assert.Superset(new HashSet<uint> { code, code + 0x08, code + 0x0C, code + 0x14, code + 0x20 }, before);
            Assert.DoesNotContain(code + 0x80, before);
            Assert.DoesNotContain(code + 0x90, before);
            using (var core2 = new CpuCore(cache2))
            {
                Assert.Equal(300u, Run(core2, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run2.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.Empty(Compiled(cache2)); // the game still compiles nothing while it runs
            Assert.DoesNotContain(code + 0x80, Translated(cache2));
            codeCache2.Stop();
        });
    }

    [Fact]
    public void RecordedBlocksPrecompileInTheNextSessionAtAnotherLoadAddress()
    {
        if (!NativeHost)
        {
            return;
        }

        uint first = fixture.Memory.Alloc(0x1000, "codecache session 1");
        uint second = fixture.Memory.Alloc(0x1000, "codecache session 2");
        Assert.NotEqual(first, second);
        WriteProgram(first);
        WriteProgram(second);
        WithNative(() =>
        {
            // session 1: the JIT compiles the hot blocks; the session end records them
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.ModuleLoaded(Module(first, 0x5EED));
            codeCache1.Analyze = false;
            codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core1 = new CpuCore(cache1))
            {
                Assert.Equal(300u, Run(core1, first));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            var recorded = Ran(cache1).Select(start => start - first).ToHashSet();
            Assert.Empty(Translated(cache1).Except(Compiled(cache1)));
            Assert.NotEmpty(recorded);
            codeCache1.Save();
            Assert.True(File.Exists(CodeCacheFile.PathFor(_directory, 0x5EED)));

            // session 2: the same module image somewhere else; the boot step waits for the recorded blocks only
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2) { Analyze = false };
            codeCache2.ModuleLoaded(Module(second, 0x5EED));
            Assert.Equal(recorded.Count, codeCache2.PendingCount);
            CodePrecompiler.Result result = codeCache2.PrecompilePending(null, CancellationToken.None, workers: 2);
            Assert.Equal(recorded.Count, result.Translated);
            HashSet<uint> before = Translated(cache2);
            Assert.Equal(recorded, before.Select(start => start - second).ToHashSet());
            using var core2 = new CpuCore(cache2);
            Assert.Equal(300u, Run(core2, second));
            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.Empty(Compiled(cache2));
            Assert.Equal(before, Translated(cache2));
            codeCache1.Stop();
            codeCache2.Stop();

            // another image (an updated module) finds nothing; a file of an older build is ignored
            var cache3 = new BlockCache();
            var otherImage = new CodeCache(_directory, cache3);
            otherImage.ModuleLoaded(Module(second, 0x5EEE));
            Assert.Equal(0, otherImage.PendingCount);
            var olderBuild = new CodeCache(_directory, cache3, CodeCacheFile.KeyOf(Jit.Mode, RuntimeInformation.ProcessArchitecture, CodeCacheFile.TranslatorVersion + 1));
            olderBuild.ModuleLoaded(Module(second, 0x5EED));
            Assert.Equal(0, olderBuild.PendingCount);
        });
    }

    [Fact]
    public void IndexFunctionsAreNotTranslatedWholesaleButTheFrontierFillsInWhatRuns()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache frontier");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F, set by the caller: a function reached only through a register)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr (never reached: ends the flow after the SVC)
        GuestMemory.W32(code + 0x400, 0xE3500000); // F: cmp r0, #0
        GuestMemory.W32(code + 0x404, 0x1A000001); //    bne rare
        GuestMemory.W32(code + 0x408, 0xE2800005); //    add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x410, 0xE2800009); // rare: add r0, r0, #9 (never runs)
        GuestMemory.W32(code + 0x414, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x800, unchecked((uint)(0x400 - 0x800)) & 0x7FFFFFFF); // .ARM.exidx: F
        GuestMemory.W32(code + 0x804, 1);
        LoadedModule module = Module(code, 6);
        module.Segments[0] = new SegmentInfo(code, 0x81000000, 0x1000);
        module.SegmentFlags[0] = (5, 0x1000, 0x1000);
        module.ExidxTop = code + 0x800;
        module.ExidxEnd = code + 0x808;
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            HashSet<uint> boot = Translated(cache);
            Assert.Contains(code, boot);
            Assert.Contains(code + 0x0C, boot); // the return point after the call through the register
            // the index only names F: its code is not translated before anything runs it
            Assert.DoesNotContain(code + 0x400, boot);
            Assert.DoesNotContain(code + 0x410, boot);

            // F runs until the JIT compiles it: the frontier then translates the rest of F, the branch it never takes too
            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            for (int i = 0; i < 2 * Jit.MinExecutions; i++)
            {
                Assert.Equal(5u, Run(core, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Block rare = cache.Get(code + 0x410, false);
            Assert.True(rare.Ahead);
            Assert.Equal(Jit.AheadPending, rare.JitState);
            codeCache.Stop();
        });
    }
    [Fact]
    public void TheFrontierTranslatesTheWholeFunctionAndTheFunctionsItPointsTo()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache whole function");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        // F: the path that runs is its first block; the others are a chain of branches never taken, deeper than
        // MaxFrontierDepth blocks from it
        GuestMemory.W32(code + 0x400, 0xE3500000); // F: cmp r0, #0
        GuestMemory.W32(code + 0x404, 0x1A000005); //    bne 0x420
        GuestMemory.W32(code + 0x408, 0xE2800005); //    add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //    bx lr
        for (uint level = 0; level < 4; level++)
        {
            uint at = code + 0x420 + level * 0x10;
            GuestMemory.W32(at, 0xE3500001 + level); //  cmp r0, #level + 1
            GuestMemory.W32(at + 4, 0x1A000001); //       bne next level (at + 0x10)
            GuestMemory.W32(at + 8, 0xE12FFF1E); //       bx lr
        }

        GuestMemory.W32(code + 0x460, 0xE2800007); //    deepest: add r0, r0, #7
        GuestMemory.W32(code + 0x464, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x470, code + 0x600); //  F's literal pool: the address of G (a relocation)
        GuestMemory.W32(code + 0x600, 0xE92D4010); // G: push {r4, lr}
        GuestMemory.W32(code + 0x604, 0xE8BD8010); //    pop {r4, pc}
        GuestMemory.W32(code + 0x800, unchecked((uint)(0x400 - 0x800)) & 0x7FFFFFFF); // .ARM.exidx: F, G
        GuestMemory.W32(code + 0x804, 1);
        GuestMemory.W32(code + 0x808, unchecked((uint)(0x600 - 0x808)) & 0x7FFFFFFF);
        GuestMemory.W32(code + 0x80C, 1);
        LoadedModule module = Module(code, 7);
        module.Segments[0] = new SegmentInfo(code, 0x81000000, 0x1000);
        module.SegmentFlags[0] = (5, 0x1000, 0x1000);
        module.ExidxTop = code + 0x800;
        module.ExidxEnd = code + 0x810;
        module.AbsoluteRelocations.Add((code + 0x470, code + 0x600));
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.DoesNotContain(code + 0x600, Translated(cache)); // G: only a pointer names it

            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            for (int i = 0; i < 2 * Jit.MinExecutions; i++)
            {
                Assert.Equal(5u, Run(core, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            HashSet<uint> translated = Translated(cache);
            // the whole of F, however deep the branch that never ran
            Assert.Contains(code + 0x450, translated);
            Assert.Contains(code + 0x460, translated);
            // the function F points to, before anything calls it
            Block pointed = cache.Get(code + 0x600, false);
            Assert.True(pointed.Ahead);
            Assert.Equal(Jit.AheadPending, pointed.JitState);
            // the rest of the running function comes first (Running); the functions it points to, after (Frontier)
            Assert.Equal((byte)CodePrecompiler.Priority.Running, cache.Get(code + 0x460, false).AheadPriority);
            Assert.Equal((byte)CodePrecompiler.Priority.Frontier, pointed.AheadPriority);
            codeCache.Stop();
        });
    }

    /// <summary>Writes an exception index naming <paramref name="functions"/> (offsets from <paramref name="code"/>) at
    /// code + 0x800 and returns a module with that code (segment 0, 4 KiB) and <paramref name="data"/> (segment 1).</summary>
    private static LoadedModule ModuleWithData(uint code, uint data, ulong imageHash, params uint[] functions)
    {
        for (int i = 0; i < functions.Length; i++)
        {
            uint at = code + 0x800 + 8 * (uint)i;
            GuestMemory.W32(at, (code + functions[i] - at) & 0x7FFFFFFF);
            GuestMemory.W32(at + 4, 1);
        }

        LoadedModule module = Module(code, imageHash);
        module.Segments[0] = new SegmentInfo(code, 0x81000000, 0x1000);
        module.SegmentFlags[0] = (5, 0x1000, 0x1000);
        module.Segments[1] = new SegmentInfo(data, 0x81001000, 0x1000);
        module.SegmentFlags[1] = (6, 0x1000, 0x1000); // R W: data
        module.ExidxTop = code + 0x800;
        module.ExidxEnd = code + 0x800 + 8 * (uint)functions.Length;
        return module;
    }

    /// <summary>ARM MOVW (<paramref name="top"/> false) or MOVT of the low or high half of <paramref name="value"/> into <paramref name="register"/>.</summary>
    private static uint ArmMoveWide(bool top, uint register, uint value)
    {
        uint half = top ? value >> 16 : value & 0xFFFF;
        return (top ? 0xE3400000u : 0xE3000000u) | ((half >> 12) << 16) | (register << 12) | (half & 0xFFF);
    }

    [Fact]
    public void TheFrontierFollowsTheTablesAFixedAddressExecutableBuildsWithMovwMovt() => FrontierFollowsFixedAddressTables(translationLandsLate: false);

    /// <summary>The interleaving the test above meets under load, forced: the precompile worker holds F mid-translation
    /// through every run, and its translation lands after the last one (translated ahead, not reached yet).</summary>
    [Fact]
    public void TheFrontierFollowsTheTablesOfAFunctionWhoseTranslationLandsAfterItsLastRun() => FrontierFollowsFixedAddressTables(translationLandsLate: true);

    private void FrontierFollowsFixedAddressTables(bool translationLandsLate)
    {
        if (!NativeHost)
        {
            return;
        }

        // an executable at a fixed address has no relocations: the vtable F stores is only an address F builds
        uint code = fixture.Memory.Alloc(0x1000, "codecache fixed tables code");
        uint data = fixture.Memory.Alloc(0x1000, "codecache fixed tables data");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        GuestMemory.W32(code + 0x400, ArmMoveWide(false, 3, data + 0x20)); // F: movw r3, #:lower16:table
        GuestMemory.W32(code + 0x404, ArmMoveWide(true, 3, data + 0x20)); //     movt r3, #:upper16:table
        GuestMemory.W32(code + 0x408, 0xE2800005); //                          add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //                          bx lr
        GuestMemory.W32(code + 0x600, 0xE92D4010); // G: push {r4, lr} (only the table names it)
        GuestMemory.W32(code + 0x604, 0xE8BD8010); //    pop {r4, pc}
        GuestMemory.W32(data + 0x20, code + 0x600); // the table: G, then something that is not a function
        GuestMemory.W32(data + 0x24, 0x12345678);
        LoadedModule module = ModuleWithData(code, data, 11, 0x000, 0x400, 0x600);
        Assert.Empty(module.AbsoluteRelocations);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.DoesNotContain(code + 0x600, Translated(cache));

            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            Block function = cache.Get(code + 0x400, false);
            if (translationLandsLate)
            {
                function.JitState = 1; // the precompile worker holds F mid-translation: the core interprets it and cannot queue it
            }

            for (int i = 0; i < 2 * Jit.MinExecutions; i++)
            {
                Assert.Equal(5u, Run(core, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            if (translationLandsLate)
            {
                function.JitState = 0;
                Assert.True(Jit.CompileAheadOne(function, (byte)CodePrecompiler.Priority.Running));
            }

            // the frontier widens when F's compiled code first runs. F ran interpreted first, which queued its
            // translation on the (lowest priority) precompile worker; under load that translation can finish after the
            // last run above, leaving it translated ahead but not reached yet: run F until its code is published
            function = cache.Get(code + 0x400, false);
            for (int i = 0; i < 8 && function.JitState != 2; i++)
            {
                Assert.Equal(5u, Run(core, code));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
                Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
                function = cache.Get(code + 0x400, false);
            }

            Assert.Equal(2, function.JitState);
            // once F runs, the function of the table it builds, before anything calls it
            Block pointed = cache.Get(code + 0x600, false);
            Assert.True(pointed.Ahead);
            Assert.Equal(Jit.AheadPending, pointed.JitState);
            Assert.Equal((byte)CodePrecompiler.Priority.Frontier, pointed.AheadPriority);
            codeCache.Stop();
        });
    }

    /// <summary>An ARM BL at <paramref name="at"/> to <paramref name="target"/>.</summary>
    private static void Bl(uint at, uint target) => GuestMemory.W32(at, 0xEB000000 | (((target - (at + 8)) >> 2) & 0xFFFFFF));

    [Fact]
    public void TheFrontierTranslatesTheFunctionsARunningFunctionCallsButNotTheirCallees()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache frontier depth code");
        uint data = fixture.Memory.Alloc(0x1000, "codecache frontier depth data");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        GuestMemory.W32(code + 0x400, 0xE3500000); // F: cmp r0, #0
        GuestMemory.W32(code + 0x404, 0x1A000001); //    bne rare
        GuestMemory.W32(code + 0x408, 0xE2800005); //    add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x410, 0xE92D4010); // rare: push {r4, lr} (never runs)
        Bl(code + 0x414, code + 0x500); //                  bl G
        GuestMemory.W32(code + 0x418, 0xE8BD8010); //    pop {r4, pc}
        GuestMemory.W32(code + 0x500, 0xE92D4010); // G: push {r4, lr}
        Bl(code + 0x504, code + 0x600); //                  bl H
        GuestMemory.W32(code + 0x508, 0xE8BD8010); //    pop {r4, pc}
        GuestMemory.W32(code + 0x600, 0xE2800001); // H: add r0, r0, #1
        GuestMemory.W32(code + 0x604, 0xE12FFF1E); //    bx lr
        LoadedModule module = ModuleWithData(code, data, 12, 0x000, 0x400, 0x500, 0x600);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            for (int i = 0; i < 2 * Jit.MinExecutions; i++)
            {
                Assert.Equal(5u, Run(core, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            HashSet<uint> translated = Translated(cache);
            // the rest of F, and G, which F calls (MaxFrontierDepth calls away)
            Assert.Contains(code + 0x410, translated);
            Assert.Contains(code + 0x500, translated);
            Assert.Equal(1, CodePrecompiler.MaxFrontierDepth);
            Assert.Equal(Jit.DefaultAheadBudget(OperatingSystem.IsAndroid()), Jit.AheadBudget); // what runs of a large game fits
            // not H, which only G calls: a function two calls away from running code seldom runs soon, and translating
            // it cost more arena than it saved (Assassin's Creed III: Liberation)
            Assert.DoesNotContain(code + 0x600, translated);
            codeCache.Stop();
        });
    }

    [Fact]
    public void SpeculativeCodeStaysWithinItsBudgetEvictingTheDeepestGuessesAndNeverWhatRan()
    {
        if (!NativeHost)
        {
            return;
        }

        // main: r0 = 0; with r1 == 1 it runs a chain of 120 blocks that add 1 each, else it adds 5; then SVC #2. The flow
        // from the entry point translates all of it before anything runs.
        const int ChainBlocks = 120;
        uint code = fixture.Memory.Alloc(0x1000, "codecache speculative budget");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE3510001); // cmp r1, #1
        GuestMemory.W32(code + 0x08, 0x0A00003C); // beq chain (code + 0x100)
        GuestMemory.W32(code + 0x0C, 0xE2800005); // add r0, r0, #5
        GuestMemory.W32(code + 0x10, 0xEF000002); // svc #2
        for (uint i = 0; i < ChainBlocks; i++)
        {
            uint at = code + 0x100 + 8 * i;
            GuestMemory.W32(at, 0xE2800001); //          add r0, r0, #1
            GuestMemory.W32(at + 4, 0xEAFFFFFF); //      b at + 8
        }

        GuestMemory.W32(code + 0x100 + 8 * ChainBlocks, 0xEF000002); // svc #2
        LoadedModule module = Module(code, 13);
        module.Segments[0] = new SegmentInfo(code, 0x81000000, 0x1000);
        module.SegmentFlags[0] = (5, 0x1000, 0x1000);
        long oldBudget = Jit.SpeculativeBudget;
        WithNative(() =>
        {
            try
            {
                // room for a few blocks beyond what earlier tests left waiting
                const long Room = 2048;
                Jit.SpeculativeBudget = Volatile.Read(ref Jit.SpeculativeBytes) + Room;
                var cache = new BlockCache();
                var codeCache = new CodeCache(null, cache);
                codeCache.ModuleLoaded(module);
                codeCache.PrecompilePending(null, CancellationToken.None, workers: 1);
                CodePrecompiler run = Assert.Single(codeCache.Runs);
                Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
                Assert.True(run.Statistics.Evicted > 0, $"nothing evicted ({run.Statistics})");
                // over the budget by at most the last block translated (the room is made before each translation)
                int largest = cache.Blocks.Max(b => b.NativeInfo is { } info ? info.Size : 0);
                Assert.True(Volatile.Read(ref Jit.SpeculativeBytes) <= Jit.SpeculativeBudget + largest, $"{Jit.SpeculativeBytes} > {Jit.SpeculativeBudget} + {largest}");
                // the deepest guesses went first: the start of the flow (main) is still translated, the end of the
                // chain is not even cached any more, and its code went back to the arena
                HashSet<uint> translated = Translated(cache);
                Assert.Contains(code, translated);
                Assert.Contains(code + 0x0C, translated);
                Assert.False(cache.TryGet(code + 0x100 + 8 * (ChainBlocks - 1), false, out _));
                Assert.True(Jit.EvictedBytes > 0);

                using var core = new CpuCore(cache);
                core.State->R[1] = 0;
                Assert.Equal(5u, Run(core, code));
                Assert.DoesNotContain(code, Compiled(cache)); // precompiled, kept
                // what ran is never evicted
                Block ran = cache.Get(code, false);
                Assert.Equal(2, ran.JitState);
                Assert.False(Jit.EvictAhead(ran));
                Assert.Equal(2, ran.JitState);

                // the evicted chain still runs right: decoded again, interpreted, then compiled while running
                for (int i = 0; i < 2 * Jit.MinExecutions; i++)
                {
                    core.State->R[1] = 1;
                    Assert.Equal((uint)ChainBlocks, Run(core, code));
                }

                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
                core.State->R[1] = 1;
                Assert.Equal((uint)ChainBlocks, Run(core, code));
                // an evicted guess is not translated ahead again when the frontier reaches it (that churned): at most
                // one translation per block as a guess, and one more for a block the game then reached first (it ran:
                // no longer a guess, so it is never evicted again)
                Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
                Assert.True(run.Statistics.Translated <= 2 * ChainBlocks + 8, $"{run.Statistics}");
                codeCache.Stop();
            }
            finally
            {
                Jit.SpeculativeBudget = oldBudget;
            }
        });
    }

    [Fact]
    public void WithACodeCacheTheFrontierStaysNarrowInRecordedFunctionsAndWholeInNewOnes()
    {
        if (!NativeHost)
        {
            return;
        }

        // main calls the function in r2. F and G: their first block runs (r0 == 0); the rest is a branch two blocks deep
        // that never runs.
        uint code = fixture.Memory.Alloc(0x1000, "codecache narrow frontier");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F or G)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        foreach ((uint function, uint addend) in new[] { (0x400u, 5u), (0x500u, 7u), (0x600u, 3u) })
        {
            uint at = code + function;
            GuestMemory.W32(at + 0x00, 0xE3500000); // cmp r0, #0
            GuestMemory.W32(at + 0x04, 0x1A000001); // bne +0x10
            GuestMemory.W32(at + 0x08, 0xE2800000 | addend); // add r0, r0, #addend
            GuestMemory.W32(at + 0x0C, 0xE12FFF1E); // bx lr
            GuestMemory.W32(at + 0x10, 0xE3500001); // cmp r0, #1
            GuestMemory.W32(at + 0x14, 0x1A000001); // bne +0x20 (deep)
            GuestMemory.W32(at + 0x18, 0xE12FFF1E); // bx lr
            GuestMemory.W32(at + 0x20, 0xE2800009); // deep: add r0, r0, #9
            GuestMemory.W32(at + 0x24, 0xE12FFF1E); // bx lr
        }

        LoadedModule Loaded() => ModuleWithData(code, fixture.Memory.Alloc(0x1000, "codecache narrow data"), 14, 0x000, 0x400, 0x500, 0x600);
        WithNative(() =>
        {
            // session 1 runs F only: the frontier fills in all of F, and the cache records what ran
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.ModuleLoaded(Loaded());
            codeCache1.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run1 = Assert.Single(codeCache1.Runs);
            Assert.True(run1.WaitFinished(TimeSpan.FromSeconds(60)));
            using (var core1 = new CpuCore(cache1))
            {
                core1.State->R[2] = code + 0x400;
                for (int i = 0; i < 2 * Jit.MinExecutions; i++)
                {
                    Assert.Equal(5u, Run(core1, code));
                }
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run1.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.Contains(code + 0x420, Translated(cache1));
            codeCache1.Stop();
            codeCache1.Save();

            // session 2 runs F and G: F was recorded, so only what ran and the blocks right after it; G is new code,
            // so all of it, as in a first session
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2);
            codeCache2.ModuleLoaded(Loaded());
            Assert.True(codeCache2.PendingCount > 0);
            codeCache2.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run2 = Assert.Single(codeCache2.Runs);
            Assert.True(run2.WaitFinished(TimeSpan.FromSeconds(60)));
            using (var core2 = new CpuCore(cache2))
            {
                for (int i = 0; i < 2 * Jit.MinExecutions; i++)
                {
                    core2.State->R[2] = code + 0x400;
                    Assert.Equal(5u, Run(core2, code));
                    core2.State->R[2] = code + 0x500;
                    Assert.Equal(7u, Run(core2, code));
                }

                // H runs once, interpreted: in a session with a code cache only the blocks right after it
                core2.State->R[2] = code + 0x600;
                Assert.Equal(3u, Run(core2, code));
            }

            Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            Assert.True(run2.WaitFinished(TimeSpan.FromSeconds(60)));
            HashSet<uint> translated = Translated(cache2);
            Assert.Contains(code + 0x410, translated); // right after a block that ran
            Assert.DoesNotContain(code + 0x420, translated); // two blocks away in a recorded function: not a guess worth its arena
            Assert.Contains(code + 0x520, translated); // the whole of the new function
            Assert.Contains(code + 0x610, translated);
            Assert.DoesNotContain(code + 0x620, translated); // interpreted code is no stronger a guess than recorded code
            codeCache2.Stop();
        });
    }

    [Fact]
    public void CodeTheGameRunsOnlyInterpretedStillOpensTheFrontier()
    {
        if (!NativeHost)
        {
            return;
        }

        // F runs once (interpreted: it never gets hot), reached through a register; the rest of F must still be
        // translated before the game gets there, as when F is compiled
        uint code = fixture.Memory.Alloc(0x1000, "codecache first run");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        GuestMemory.W32(code + 0x400, 0xE3500000); // F: cmp r0, #0
        GuestMemory.W32(code + 0x404, 0x1A000001); //    bne rare
        GuestMemory.W32(code + 0x408, 0xE2800005); //    add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x410, 0xE2800009); // rare: add r0, r0, #9
        GuestMemory.W32(code + 0x414, 0xE12FFF1E); //    bx lr
        LoadedModule module = ModuleWithData(code, fixture.Memory.Alloc(0x1000, "codecache first run data"), 15, 0x000, 0x400);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.DoesNotContain(code + 0x410, Translated(cache));
            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            Assert.Equal(5u, Run(core, code));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.True(cache.TryGet(code + 0x400, false, out Block? first) && first!.JitState != 2); // not compiled
            Block rare = cache.Get(code + 0x410, false);
            Assert.True(rare.Ahead);
            Assert.Equal(Jit.AheadPending, rare.JitState);
            codeCache.Stop();
        });
    }

    [Fact]
    public void ABlockTheGameReachesFirstIsTranslatedAheadAtOnce()
    {
        if (!NativeHost)
        {
            return;
        }

        // F runs once, interpreted, before any analysis found it (reached through a register): the block itself is
        // translated ahead right away, at the top of the running work, instead of waiting to get hot (64 runs) for the
        // JIT. In Assassin's Creed III: Liberation 94% of the blocks still compiled while the game ran had been reached
        // by the game before the precompilation got to them (12.8k of 13.6k in a first session)
        uint code = fixture.Memory.Alloc(0x1000, "codecache reached first");
        GuestMemory.W32(code + 0x00, 0xE3A00000); // mov r0, #0
        GuestMemory.W32(code + 0x04, 0xE1A00000); // nop (r2 = F)
        GuestMemory.W32(code + 0x08, 0xE12FFF32); // blx r2
        GuestMemory.W32(code + 0x0C, 0xEF000002); // svc #2
        GuestMemory.W32(code + 0x10, 0xE12FFF1E); // bx lr
        GuestMemory.W32(code + 0x400, 0xE3500000); // F: cmp r0, #0
        GuestMemory.W32(code + 0x404, 0x1A000001); //    bne rare
        GuestMemory.W32(code + 0x408, 0xE2800005); //    add r0, r0, #5
        GuestMemory.W32(code + 0x40C, 0xE12FFF1E); //    bx lr
        GuestMemory.W32(code + 0x410, 0xE2800009); // rare: add r0, r0, #9
        GuestMemory.W32(code + 0x414, 0xE12FFF1E); //    bx lr
        LoadedModule module = ModuleWithData(code, fixture.Memory.Alloc(0x1000, "codecache reached first data"), 16, 0x000, 0x400);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            CodePrecompiler run = Assert.Single(codeCache.Runs);
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));
            Assert.False(cache.TryGet(code + 0x400, false, out _)); // the analysis did not reach F
            using var core = new CpuCore(cache);
            core.State->R[2] = code + 0x400;
            Assert.Equal(5u, Run(core, code));
            Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60)));

            Block entry = cache.Get(code + 0x400, false);
            Assert.True(entry.Ahead);
            Assert.Equal(Jit.AheadPending, entry.JitState);
            Assert.False(entry.Speculative); // it ran: no guess for the speculative budget to evict
            // the second run uses the translation: published, and counted as precompiled code that ran
            Assert.Equal(5u, Run(core, code));
            Assert.Equal(2, entry.JitState);
            Assert.True(entry.FirstUse > 0);
            codeCache.Stop();
        });
    }

    [Fact]
    public void WorkAroundRunningCodeIsTakenNewestFirst()
    {
        // the code the game reached last is the code it runs next (Ryujinx's translator queue is a stack for the same
        // reason); the recorded blocks keep the order they first ran in, and the flow stays breadth first
        Assert.True(CodePrecompiler.NewestFirst(CodePrecompiler.Priority.Running));
        Assert.True(CodePrecompiler.NewestFirst(CodePrecompiler.Priority.Frontier));
        Assert.False(CodePrecompiler.NewestFirst(CodePrecompiler.Priority.Cached));
        Assert.False(CodePrecompiler.NewestFirst(CodePrecompiler.Priority.Flow));
    }

    [Fact]
    public void TheWeakestGuessesAreEvictedFirst()
    {
        // the flow from the entry points ran least (17% in Assassin's Creed III: Liberation), then the frontier (32%),
        // then the rest of the functions the game is running (67%); what the code cache recorded is never a guess
        Assert.Equal([CodePrecompiler.Priority.Flow, CodePrecompiler.Priority.Frontier, CodePrecompiler.Priority.Running], CodePrecompiler.EvictionOrder);
        Assert.DoesNotContain(CodePrecompiler.Priority.Cached, CodePrecompiler.EvictionOrder);
    }

    [Fact]
    public void TheBootStepReportsItsProgressToTheGameScreenAndAlwaysItsEnd()
    {
        if (!NativeHost)
        {
            return; // native code runs in this dispatcher only on an x64 or ARM64 host
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache report");
        WriteProgram(code);
        var seen = new List<CodePrecompileProgress>();
        void OnReported(CodePrecompileProgress progress)
        {
            lock (seen)
            {
                seen.Add(progress);
            }
        }

        CodePrecompileLog.Reported += OnReported;
        try
        {
            WithNative(() =>
            {
                // the boot step as Emulator.PrecompileCode runs it: progress while it waits, then the end
                var codeCache = new CodeCache(null, new BlockCache());
                codeCache.ModuleLoaded(Module(code, 11));
                var reporter = new CodePrecompileLog.Reporter();
                codeCache.PrecompilePending(reporter.Progress, CancellationToken.None, workers: 2);
                reporter.End();
                codeCache.Stop();
                lock (seen)
                {
                    Assert.NotEmpty(seen);
                    Assert.True(seen[^1].Finished);
                    Assert.Single(seen, p => p.Finished);
                    seen.Clear();
                }

                // cancelled before it starts (the banner's "Cancelar"): the end is still reported, once
                var cancelledCache = new CodeCache(null, new BlockCache());
                cancelledCache.ModuleLoaded(Module(code, 12));
                using var cancel = new CancellationTokenSource();
                cancel.Cancel();
                var cancelledReporter = new CodePrecompileLog.Reporter();
                cancelledCache.PrecompilePending(cancelledReporter.Progress, cancel.Token, workers: 2);
                cancelledReporter.End();
                cancelledCache.Stop();
                lock (seen)
                {
                    Assert.NotEmpty(seen);
                    Assert.True(seen[^1].Finished);
                    Assert.Single(seen, p => p.Finished);
                }
            });
        }
        finally
        {
            CodePrecompileLog.Reported -= OnReported;
        }
    }

    [Fact]
    public void TheBootStepWaitsForTheFirstRecordedBlocksOnly()
    {
        // with a code cache, the first BootCachedBlocks recorded blocks (in the order they first ran) are enough to
        // start; the rest follow while the game starts
        Assert.False(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, false, CodePrecompiler.BootCachedBlocks - 1));
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, false, CodePrecompiler.BootCachedBlocks));
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Cached, true, 0));
        // a first session waits for the whole flow from the entry points, however many blocks that is
        Assert.False(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Flow, false, 10 * CodePrecompiler.BootCachedBlocks));
        Assert.True(CodePrecompiler.BootStepDone(CodePrecompiler.Priority.Flow, true, 0));
    }

    [Fact]
    public void TheFlowTranslatesTheCasesOfASwitch()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache switch");
        GuestMemory.Write<ushort>(code + 0x100, 0x2802); // cmp r0, #2
        GuestMemory.Write<ushort>(code + 0x102, 0xD806); // bhi default (0x112)
        GuestMemory.Write<ushort>(code + 0x104, 0xE8DF); // tbb [pc, r0]
        GuestMemory.Write<ushort>(code + 0x106, 0xF000);
        GuestMemory.Write<byte>(code + 0x108, 2); // cases 0x10C, 0x10E, 0x110
        GuestMemory.Write<byte>(code + 0x109, 3);
        GuestMemory.Write<byte>(code + 0x10A, 4);
        GuestMemory.Write<byte>(code + 0x10B, 0);
        for (uint at = 0x10C; at <= 0x112; at += 2)
        {
            GuestMemory.Write<ushort>(code + at, 0x4770); // bx lr
        }

        LoadedModule module = Module(code, 8);
        module.StartEntry = code + 0x101; // Thumb
        module.Segments[0] = new SegmentInfo(code, 0x81000000, 0x1000);
        module.SegmentFlags[0] = (5, 0x1000, 0x1000);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(module);
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 2);
            HashSet<uint> boot = Translated(cache);
            Assert.Superset(new HashSet<uint> { code + 0x100, code + 0x104, code + 0x10C, code + 0x10E, code + 0x110, code + 0x112 }, boot);
            codeCache.Stop();
        });
    }

    [Fact]
    public void CodeOutsideTheModulesIsRecordedByItsBytesAndPrecompiledNextSession()
    {
        if (!NativeHost)
        {
            return;
        }

        // code the emulator writes into the process (the HLE routines written as guest code): no module, no ELF
        uint first = fixture.Memory.Alloc(0x1000, "codecache region 1");
        uint second = fixture.Memory.Alloc(0x1000, "codecache region 2");
        WriteProgram(first);
        WriteProgram(second);
        WithNative(() =>
        {
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1) { Analyze = false };
            LoadedModule region1 = codeCache1.CodeRegionPlaced("routines", first, 0x100);
            codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core1 = new CpuCore(cache1))
            {
                Assert.Equal(300u, Run(core1, first));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            var ran = Ran(cache1).Select(start => start - first).ToHashSet();
            Assert.NotEmpty(ran);
            codeCache1.Save();
            Assert.True(File.Exists(CodeCacheFile.PathFor(_directory, region1.ImageHash)));
            codeCache1.Stop();

            // the same bytes elsewhere in the next session: what ran is translated before it runs, and nothing compiles
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2) { Analyze = false };
            LoadedModule region2 = codeCache2.CodeRegionPlaced("routines", second, 0x100);
            Assert.Equal(region1.ImageHash, region2.ImageHash);
            Assert.Equal(ran.Count, codeCache2.PendingCount);
            codeCache2.PrecompilePending(null, CancellationToken.None, workers: 2);
            using (var core2 = new CpuCore(cache2))
            {
                Assert.Equal(300u, Run(core2, second));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            Assert.Empty(Compiled(cache2));
            codeCache2.Stop();

            // other bytes (another build's routines): another hash, nothing recorded for them
            WriteProgram(second, addend: 4);
            var codeCache3 = new CodeCache(_directory, new BlockCache());
            Assert.NotEqual(region1.ImageHash, codeCache3.CodeRegionPlaced("routines", second, 0x100).ImageHash);
            Assert.Equal(0, codeCache3.PendingCount);
        });
    }

    /// <summary>
    /// Code in a memory block the guest maps and fills itself, outside every module (the library text an Android
    /// port's so_loader copies, relocates and patches into a memory block before calling it: Dead Space's whole game).
    /// Its first run makes the block a code region, recorded by the hash of its bytes like a module image: what ran
    /// compiled is saved, and the next session (the same bytes in
    /// another block) translates it before it runs, so nothing compiles while the game runs. Before, such code was
    /// outside the code cache and every analysis: interpreted until each block got hot, in every session. The
    /// translations stay ordinary blocks: a rewrite drops them (cache maintenance, or a save state whose code differs),
    /// and other bytes find no record.
    /// </summary>
    [Fact]
    public void CodeInMemoryTheGuestFillsIsRecordedByItsBytesAndPrecompiledNextSession()
    {
        if (!NativeHost)
        {
            return;
        }

        uint first = fixture.Memory.Alloc(0x1000, "codecache heap 1");
        uint second = fixture.Memory.Alloc(0x1000, "codecache heap 2");
        uint third = fixture.Memory.Alloc(0x1000, "codecache heap 3");
        foreach (uint block in new[] { first, second, third })
        {
            GuestMemory.Span(block, 0x1000).Clear();
            WriteProgram(block);
            GuestMemory.W32(block + 0x80, 0xEF000002); // stub: svc #2 (the first code to run there in the next session)
        }

        WithNative(() =>
        {
            // session 1: nothing recorded, no module; the program runs and its block becomes a code region
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
            Assert.False(codeCache1.Covers(first));
            using (var core1 = new CpuCore(cache1))
            {
                Assert.Equal(300u, Run(core1, first));
                Assert.True(codeCache1.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.True(codeCache1.Covers(first));
                Assert.Equal(1, codeCache1.HeapRegions);
                Assert.All(codeCache1.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                Assert.Equal(300u, Run(core1, first));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            ulong hash = System.IO.Hashing.XxHash64.HashToUInt64(GuestMemory.ReadSpan(first, 0x1000));
            var ran = cache1.Blocks.Where(b => b.JitState == 2 && !b.Invalidated && b.Start - first < 0x1000).Select(b => b.Start - first).ToHashSet();
            Assert.Contains(0x20u, ran);
            codeCache1.Save();
            Assert.True(File.Exists(CodeCacheFile.PathFor(_directory, hash)));
            codeCache1.Stop();

            // session 2: the same bytes in another block; the first code to run there (the stub) finds the record, and
            // the program then runs from translations made before it ran: nothing compiles while it runs
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2);
            codeCache2.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core2 = new CpuCore(cache2))
            {
                Run(core2, second + 0x80);
                long outsideBefore = core2.InterpOutsideCycles; // the stub's run, before the region was found
                Assert.True(codeCache2.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache2.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                foreach (uint offset in ran)
                {
                    Assert.True(cache2.TryGet(second + offset, false, out Block? block) && block!.Ahead
                        && block.AheadPriority == (byte)CodePrecompiler.Priority.Cached, $"+0x{offset:X} was not precompiled from the record");
                }

                Assert.Equal(300u, Run(core2, second));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
                Assert.Empty(Compiled(cache2));
                Assert.Equal(outsideBefore, core2.InterpOutsideCycles); // every later first run was inside the record

                // a save state with the same code keeps the translations; one whose func differs drops it
                Assert.Equal(0, cache2.Revalidate().Dropped);
                GuestMemory.W32(second + 0x20, 0xE2800007); // add r0, r0, #7
                Assert.True(cache2.Revalidate().Dropped > 0);
                Assert.Equal(700u, Run(core2, second));
                // the guest rewrites func again and cleans the caches (the instruction-cache invalidation)
                GuestMemory.W32(second + 0x20, 0xE2800002); // add r0, r0, #2
                cache2.Invalidate(second + 0x20, 4);
                Assert.Equal(200u, Run(core2, second));
            }

            codeCache2.Stop();

            // other bytes (another build of the library): another hash, nothing recorded for them
            GuestMemory.W32(third + 0x24, 0xE1A00000); // nop after func's return
            var cache3 = new BlockCache();
            var codeCache3 = new CodeCache(_directory, cache3);
            codeCache3.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core3 = new CpuCore(cache3))
            {
                Run(core3, third + 0x80);
                Assert.True(codeCache3.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache3.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
            }

            Assert.DoesNotContain(cache3.Blocks, b => b.Ahead && b.AheadPriority == (byte)CodePrecompiler.Priority.Cached);
            codeCache3.Stop();
        });
    }

    /// <summary>
    /// Code that runs a few times per task never reaches the JIT's threshold (<see cref="Jit.MinExecutions"/>): Dead
    /// Space's mixer workers run their blocks a handful of times per job, in a library so_loader copied and relocated
    /// into a memory block. Such a block was recorded only once compiled, so it ran interpreted again in every session:
    /// the worker's first job had 42k cycles, 42k interpreted, none from the code cache. A block that ran, interpreted
    /// or not, is recorded, and the next session (the same bytes placed at another address) translates it before it
    /// runs: its first run is compiled code from the record, and the GAPTRACE/F8 counters say so.
    /// </summary>
    [Fact]
    public void CodeThatRanOnlyInterpretedInACodeRegionIsPrecompiledNextSession()
    {
        if (!NativeHost)
        {
            return;
        }

        uint first = fixture.Memory.Alloc(0x1000, "codecache cold heap 1");
        uint second = fixture.Memory.Alloc(0x1000, "codecache cold heap 2");
        foreach (uint block in new[] { first, second })
        {
            GuestMemory.Span(block, 0x1000).Clear();
            GuestMemory.W32(block + 0x00, 0xE3A00005); // mov r0, #5
            GuestMemory.W32(block + 0x04, 0xEA00000D); // b +0x40
            GuestMemory.W32(block + 0x40, 0xE2800001); // add r0, r0, #1
            GuestMemory.W32(block + 0x44, 0xEF000002); // svc #2
            GuestMemory.W32(block + 0x80, 0xEF000002); // stub: svc #2 (the first code to run there in the next session)
        }

        WithNative(() =>
        {
            // session 1: each block runs once, interpreted (below the JIT's threshold), never compiled
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core1 = new CpuCore(cache1))
            {
                Assert.Equal(6u, Run(core1, first));
                Assert.True(codeCache1.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache1.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
                Assert.Equal(0, core1.CachedBlocksActivated);
            }

            Assert.DoesNotContain(cache1.Blocks, b => b.JitState == 2 && b.Start - first < 0x1000);
            codeCache1.Save();
            codeCache1.Stop();

            // session 2: the same bytes at another address; the stub finds the region and its record
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2);
            codeCache2.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core2 = new CpuCore(cache2))
            {
                Run(core2, second + 0x80);
                Assert.True(codeCache2.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache2.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                foreach (uint offset in new uint[] { 0x00, 0x40 })
                {
                    Assert.True(cache2.TryGet(second + offset, false, out Block? block) && block!.Ahead
                        && block.AheadPriority == (byte)CodePrecompiler.Priority.Cached, $"+0x{offset:X} was not precompiled from the record");
                }

                long interpreted = core2.InterpCycles;
                Assert.Equal(6u, Run(core2, second));
                Assert.Equal(interpreted, core2.InterpCycles); // its first run: no cycle interpreted
                Assert.Equal(2, core2.CachedBlocksActivated);
                Assert.Contains("blocks-from-code-cache=2", core2.DescribeInterpretedReasons());
            }

            codeCache2.Stop();
        });
    }

    /// <summary>The F8 report says why code ran in the interpreter: outside every record of the code cache (no module
    /// or code region covers it yet) or below the JIT's threshold in covered code.</summary>
    [Fact]
    public void InterpretedCyclesSayWhetherTheCodeWasOutsideTheCodeCache()
    {
        if (!NativeHost)
        {
            return;
        }

        uint inside = fixture.Memory.Alloc(0x1000, "codecache reason module");
        uint outside = fixture.Memory.Alloc(0x1000, "codecache reason heap");
        WriteProgram(inside);
        WriteProgram(outside);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache) { Analyze = false };
            codeCache.ModuleLoaded(Module(inside, 21));
            codeCache.PrecompilePending(null, CancellationToken.None, wait: false);
            using var core = new CpuCore(cache);
            Assert.Equal(300u, Run(core, inside));
            Assert.Equal(0, core.InterpOutsideCycles);
            Assert.True(core.InterpColdCycles > 0);
            Assert.Equal(300u, Run(core, outside));
            Assert.True(core.InterpOutsideCycles > 0, core.DescribeInterpretedReasons());
            Assert.Contains("outside-code-cache", core.DescribeInterpretedReasons());
            Assert.True(codeCache.WaitHeapRegions(TimeSpan.FromSeconds(60)));
            codeCache.Stop();
        });
    }

    [Fact]
    public void PrecompiledCodeThatTheGameRewritesIsDropped()
    {
        if (!NativeHost)
        {
            return;
        }

        uint code = fixture.Memory.Alloc(0x1000, "codecache rewrite");
        WriteProgram(code);
        WithNative(() =>
        {
            var cache = new BlockCache();
            var codeCache = new CodeCache(null, cache);
            codeCache.ModuleLoaded(Module(code, 2));
            codeCache.PrecompilePending(null, CancellationToken.None, workers: 1);
            Block func = cache.Get(code + 0x20, false);
            Assert.Equal(Jit.AheadPending, func.JitState);

            // the game writes another addend into func (the emulator drops the translations of the written range)
            GuestMemory.W32(code + 0x20, 0xE2800007);
            long speculative = Volatile.Read(ref Jit.SpeculativeBytes);
            long evicted = Volatile.Read(ref Jit.EvictedBlocks);
            cache.Invalidate(code + 0x20, 4);
            Assert.True(func.Invalidated);
            // never published: its code goes back to the arena and leaves the speculative budget at once
            Assert.False(func.HasCode);
            Assert.True(Volatile.Read(ref Jit.SpeculativeBytes) < speculative);
            Assert.True(Volatile.Read(ref Jit.EvictedBlocks) > evicted);
            using var core = new CpuCore(cache);
            Assert.Equal(700u, Run(core, code));
            codeCache.Stop();
        });
    }

    [Fact]
    public void EntryPointsComeFromTheModuleInfoExportsAndExceptionIndex()
    {
        uint code = fixture.Memory.Alloc(0x1000, "codecache entries");
        var module = new LoadedModule
        {
            StartEntry = code + 0x101, // Thumb
            StopEntry = code + 0x201,
            ExidxTop = code + 0x800,
            ExidxEnd = code + 0x818,
            Segments = { [0] = new SegmentInfo(code, code, 0x1000) },
            SegmentFlags = { [0] = (5, 0x1000, 0x1000) },
        };
        module.ExportedFunctionEntries.Add(code + 0x301);
        // .ARM.exidx: prel31 offsets from each entry to its function, then the unwind word
        GuestMemory.W32(code + 0x800, unchecked((uint)(0x400 - 0x800)) & 0x7FFFFFFF);
        GuestMemory.W32(code + 0x804, 1); // EXIDX_CANTUNWIND
        GuestMemory.W32(code + 0x808, unchecked((uint)(0x500 - 0x808)) & 0x7FFFFFFF);
        GuestMemory.W32(code + 0x80C, 1);
        GuestMemory.W32(code + 0x810, 0x80000000); // not a function offset
        GuestMemory.W32(code + 0x814, 1);
        List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> entries = CodePrecompiler.ModuleEntryPoints(module);
        Assert.Equal(
            [(code + 0x100, true), (code + 0x200, true), (code + 0x300, true), (code + 0x400, true), (code + 0x500, true)],
            entries.Select(e => e.Target));
        // the module's own entry points are followed first; the exception index only names functions
        Assert.Equal(
            [CodePrecompiler.Priority.Flow, CodePrecompiler.Priority.Flow, CodePrecompiler.Priority.Flow, CodePrecompiler.Priority.Index, CodePrecompiler.Priority.Index],
            entries.Select(e => e.Priority));
        Assert.True(CodePrecompiler.InCode(module, code + 0xFFF));
        Assert.False(CodePrecompiler.InCode(module, code + 0x1000));
        module.SegmentFlags[0] = (6, 0x1000, 0x1000); // R W: data
        Assert.False(CodePrecompiler.InCode(module, code + 0x100));
    }
}
