using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="CpuCore.BlockHook"/> is a static another host thread sets and clears while guest threads run: the F8
/// busy-loop sample (<see cref="LoopReads"/>, started by the frames-without-progress watch on a static screen) ends on
/// the sampled thread or the watch's, at any moment of every other thread's block loop. The loop read the field twice
/// ("hook != null", then the call), so a sample ending between the two reads crashed an unrelated guest thread with a
/// host NullReferenceException in <c>CpuCore.RunBlocks</c> (Jak and Daxter Collection, F3DPlaybackThread, on the menu
/// while the screen waited for input). The guest PC was in valid code; its lr (0x10, 0x4) was only lr reused as a
/// scratch register. A real jump to an unmapped address is a different exit, already a prefetch abort (neighbours).
/// </summary>
[Collection("guest")]
public sealed unsafe class BlockHookRaceTests(GuestMemoryFixture fixture)
{
    private const uint CodeBase = 0x0037_0000;
    private const uint Loop = CodeBase;
    private const uint Svc = CodeBase + 0x08;
    private const uint Jump = CodeBase + 0x20;

    private void Map()
    {
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "block hook race code");
        }

        GuestMemory.Write(Loop, 0xE2533001u); // 00 loop: subs r3, r3, #1
        GuestMemory.Write(Loop + 4, 0x1AFFFFFDu); // 04 bne loop
        GuestMemory.Write(Svc, 0xEF000000u); // 08 svc 0
        GuestMemory.Write(Jump, 0xE12FFF10u); // 20 bx r0
    }

    private static void WithBackend(string mode, Action body)
    {
        string oldMode = Jit.Mode;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        try
        {
            Assert.True(Jit.Select(mode), Jit.WhyUnavailable(mode));
            body();
        }
        finally
        {
            CpuCore.BlockHook = null;
            Jit.Select(oldMode);
        }
    }

    /// <summary>Compiles the block at <paramref name="pc"/> of <paramref name="cache"/> for the selected backend now, so
    /// the run takes that backend's path (not the interpreter's until the block is hot).</summary>
    private static Block Compiled(BlockCache cache, uint pc, string mode)
    {
        Block b = cache.Get(pc, false);
        if (mode != "interp")
        {
            Jit.Compile(b);
            Assert.True(mode == "native" ? b.NativeEntry != 0 : b.Compiled != null, $"{mode} did not compile 0x{pc:X8}");
        }

        return b;
    }

    /// <summary>The reproduction: another thread installs and clears the hook as fast as it can while this core runs
    /// a loop. Without reading the hook once, the core calls a hook cleared after its null check (NRE); with it, every
    /// run reaches its SVC.</summary>
    [Theory]
    [InlineData("interp")]
    [InlineData("il")]
    public void AHookClearedByAnotherThreadMidTurnDoesNotCrashTheCore(string mode) => RunRace(mode);

    [NativeFact]
    public void AHookClearedByAnotherThreadMidTurnDoesNotCrashTheNativeCore() => RunRace("native");

    private void RunRace(string mode)
    {
        Map();
        WithBackend(mode, () =>
        {
            var cache = new BlockCache();
            Compiled(cache, Loop, mode);
            Compiled(cache, Svc, mode);
            using var core = new CpuCore(cache);
            CpuCore.BlockFn pass = (_, _, _) => false; // runs nothing itself: the backend runs the block
            using var stop = new ManualResetEventSlim();
            var toggler = new Thread(() =>
            {
                while (!stop.IsSet)
                {
                    CpuCore.BlockHook = pass;
                    CpuCore.BlockHook = null;
                }
            })
            { IsBackground = true, Name = "block hook toggler" };
            toggler.Start();
            try
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                int runs = 0;
                while (clock.ElapsedMilliseconds < 500)
                {
                    CpuState* s = core.State;
                    s->R[3] = 2000;
                    s->R[15] = Loop;
                    s->Thumb = 0;
                    Assert.Equal(ExitReason.Svc, core.Run());
                    Assert.Equal(0u, s->R[3]);
                    runs++;
                }

                Assert.True(runs > 0);
            }
            finally
            {
                stop.Set();
                toggler.Join();
            }
        });
    }

    /// <summary>Neighbours on every backend: a jump into valid code runs it to its SVC (the thread then returns
    /// normally), and a jump to an unmapped address (lr = 0x10 as in the report) is a prefetch abort at that address
    /// (<see cref="ExitReason.Undefined"/> with SvcPc = the target, which GuestThread turns into "Prefetch abort: jump
    /// to unmapped address" with lr and delivers to the process's handler), never a host exception.</summary>
    [Theory]
    [InlineData("interp")]
    [InlineData("il")]
    public void JumpsToCodeAndToUnmappedAddressesExitAsOnTheConsole(string mode) => RunJumps(mode);

    [NativeFact]
    public void JumpsToCodeAndToUnmappedAddressesExitAsOnTheConsoleNative() => RunJumps("native");

    private void RunJumps(string mode)
    {
        Map();
        Assert.False(GuestMemory.IsMapped(0x10));
        WithBackend(mode, () =>
        {
            var cache = new BlockCache();
            Compiled(cache, Jump, mode);
            Compiled(cache, Svc, mode);
            using var core = new CpuCore(cache);
            CpuState* s = core.State;
            for (int i = 0; i < 3; i++)
            {
                s->R[0] = Svc;
                s->R[14] = 0x10;
                s->R[15] = Jump;
                s->Thumb = 0;
                Assert.Equal(ExitReason.Svc, core.Run());
                Assert.Equal(Svc, s->SvcPc);

                s->R[0] = 0x10;
                s->R[15] = Jump;
                s->Thumb = 0;
                Assert.Equal(ExitReason.Undefined, core.Run());
                Assert.Equal(0x10u, s->SvcPc);
                Assert.Equal(0x10u, s->R[14]);
            }
        });
    }
}
