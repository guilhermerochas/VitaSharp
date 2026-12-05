using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Dead Space", PCSE00317; knowledge 13 B8): Dead Space is an
/// Android port run by so_loader, which copies and relocates the game's library into a memory block (rx_block,
/// 0xA0000000, outside every module) and runs it there. The EA mixer's workers run each block of a job a handful of
/// times, never the JIT's <see cref="Jit.MinExecutions"/>, so before 6a71f687 the code cache (which recorded compiled
/// blocks only) never had them and, with no precompile frontier outside the modules, the worker's first job ran
/// interpreted in every session (42k cycles, all interpreted): the first mixer round overran the output's 11.6 ms
/// grain. The contract frozen: every block that ran, compiled or only interpreted, is recorded, and in the next session
/// (the same bytes placed in a memory block again) the worker's first job runs compiled code from the record, with no
/// cycle interpreted. The port's audio protocol itself (the grain against the round in guest time, the lag clock) is
/// <see cref="DeadSpaceMixerProtocolTests"/>.
/// </summary>
[Collection("guest")]
public sealed unsafe class SoLoaderColdMixerCodeCacheTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int JobsPerSession = 3;
    private const uint SamplesPerJob = 16; // each loop block runs 16 times a job: 48 in the session, below the JIT's 64
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vitasharp-gsdeadspace-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static bool NativeHost => NativeX64Compiler.Instance.IsSupported || NativeArm64Compiler.Instance.IsSupported;

    /// <summary>
    /// A mixer job as the port's relocated library has it: r0 = 0, then <see cref="SamplesPerJob"/> calls of a mix step
    /// (r0 += 7) and SVC #2 (r0 ends at 112); at +0x80 the port's first code of a session (a stub: SVC #2), which runs
    /// before the mixer and makes the block a code region.
    /// </summary>
    private static void WriteMixerJob(uint block)
    {
        GuestMemory.Span(block, 0x1000).Clear();
        GuestMemory.W32(block + 0x00, 0xE3A00000);                  // mov r0, #0
        GuestMemory.W32(block + 0x04, 0xE3A01000 | SamplesPerJob);  // mov r1, #16
        GuestMemory.W32(block + 0x08, 0xEB000004);                  // loop: bl mix
        GuestMemory.W32(block + 0x0C, 0xE2511001);                  //       subs r1, r1, #1
        GuestMemory.W32(block + 0x10, 0x1AFFFFFC);                  //       bne loop
        GuestMemory.W32(block + 0x14, 0xEF000002);                  //       svc #2
        GuestMemory.W32(block + 0x20, 0xE2800007);                  // mix:  add r0, r0, #7
        GuestMemory.W32(block + 0x24, 0xE12FFF1E);                  //       bx lr
        GuestMemory.W32(block + 0x80, 0xEF000002);                  // the port's first code: svc #2
    }

    private static uint Run(CpuCore core, uint entry)
    {
        CpuState* s = core.State;
        s->R[0] = 0;
        s->R[15] = entry;
        s->Thumb = 0;
        Assert.Equal(ExitReason.Svc, core.Run());
        return s->R[0];
    }

    [Fact]
    public void TheMixerJobThatRanOnlyInterpretedComesFromTheCodeCacheNextSession()
    {
        if (!NativeHost)
        {
            return;
        }

        uint first = fixture.Memory.Alloc(0x1000, "rx_block (gsdeadspace session 1)");
        uint second = fixture.Memory.Alloc(0x1000, "rx_block (gsdeadspace session 2)");
        WriteMixerJob(first);
        WriteMixerJob(second);
        uint expected = 7 * SamplesPerJob;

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

            // session 1: the port starts, then the worker runs three jobs, every block below the JIT's threshold
            var cache1 = new BlockCache();
            var codeCache1 = new CodeCache(_directory, cache1);
            codeCache1.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core1 = new CpuCore(cache1))
            {
                Run(core1, first + 0x80);
                Assert.True(codeCache1.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache1.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                for (int job = 0; job < JobsPerSession; job++)
                {
                    Assert.Equal(expected, Run(core1, first));
                }

                Assert.True(Jit.WaitIdle(TimeSpan.FromSeconds(60)));
            }

            Assert.DoesNotContain(cache1.Blocks, b => b.JitState == 2 && b.Start - first < 0x80);
            codeCache1.Save();
            codeCache1.Stop();

            // session 2: the same library in another memory block; the worker's first job
            var cache2 = new BlockCache();
            var codeCache2 = new CodeCache(_directory, cache2);
            codeCache2.PrecompilePending(null, CancellationToken.None, wait: false);
            using (var core2 = new CpuCore(cache2))
            {
                Run(core2, second + 0x80);
                Assert.True(codeCache2.WaitHeapRegions(TimeSpan.FromSeconds(60)));
                Assert.All(codeCache2.Runs, run => Assert.True(run.WaitFinished(TimeSpan.FromSeconds(60))));
                long interpreted = core2.InterpCycles;
                Assert.Equal(expected, Run(core2, second));
                long interpretedInTheJob = core2.InterpCycles - interpreted;
                Assert.True(interpretedInTheJob == 0,
                    $"the mixer worker's first job of the second session interpreted {interpretedInTheJob} cycles ({core2.CachedBlocksActivated} blocks from "
                    + "the code cache): the blocks that ran only interpreted in the first session were not recorded, so Dead Space's first "
                    + "mixer round is cold in every session");
                Assert.True(core2.CachedBlocksActivated >= 4, $"{core2.CachedBlocksActivated} blocks of the job came from the code cache");
            }

            codeCache2.Stop();
        }
        finally
        {
            NativeX64Compiler.Instance.HotInstructions = oldX64;
            NativeArm64Compiler.Instance.HotInstructions = oldArm64;
            GuestClock.Turbo = oldTurbo;
            Jit.Select(oldMode);
        }
    }
}
