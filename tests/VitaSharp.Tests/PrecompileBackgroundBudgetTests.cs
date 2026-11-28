using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The background code precompilation of a process stays within one budget of threads translating at once
/// (<see cref="CodePrecompiler.BackgroundBudget"/>), however many runs the module loads started: each run keeps its
/// own background threads, and a game that loaded a module after the boot step had twice as many translating as meant
/// (Dead Space on a phone: 4 "JIT precompile" threads with 3.4-4.4 s of CPU each in the first 17 s).
/// </summary>
[Collection("guest")]
public sealed class PrecompileBackgroundBudgetTests(GuestMemoryFixture fixture)
{
    private const int Blocks = 64;

    /// <summary>A chain of ARM blocks, each ending in a branch to the next.</summary>
    private uint WriteChain()
    {
        uint code = fixture.Memory.Alloc(Blocks * 8 + 16, "precompile budget chain");
        for (uint i = 0; i < Blocks; i++)
        {
            uint at = code + i * 8;
            GuestMemory.W32(at + 0x00, 0xE2800001); // add r0, r0, #1
            GuestMemory.W32(at + 0x04, 0xEAFFFFFF); // b next (at + 8)
        }

        GuestMemory.W32(code + Blocks * 8, 0xEF000002); // svc #2
        return code;
    }

    private static List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)> Seeds(uint code, int first, int count)
    {
        var seeds = new List<((uint Pc, bool Thumb) Target, CodePrecompiler.Priority Priority)>();
        for (int i = first; i < first + count; i++)
        {
            seeds.Add(((code + (uint)i * 8, false), CodePrecompiler.Priority.Frontier));
        }

        return seeds;
    }

    [Fact]
    public void RunsOfLaterModuleLoadsShareTheBackgroundBudget()
    {
        if (!NativeX64Compiler.Instance.IsSupported && !NativeArm64Compiler.Instance.IsSupported)
        {
            return;
        }

        uint code = WriteChain();
        using JitTestState.Scope jitOn = JitTestState.Enable();
        string oldMode = Jit.Mode;
        var budget = new CodePrecompiler.BackgroundBudget(1);
        using var gate = new ManualResetEventSlim(false);
        int inside = 0;
        int most = 0;
        budget.Translating = () =>
        {
            int now = Interlocked.Increment(ref inside);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen)
            {
            }

            gate.Wait();
            Interlocked.Decrement(ref inside);
        };
        var runs = new List<CodePrecompiler>();
        try
        {
            Assert.True(Jit.Select("native"));
            var cache = new BlockCache();
            // the boot step's run and a module loaded later: both in the background (nothing waits for them)
            runs.Add(CodePrecompiler.Run(cache, AddressSpace.Current, Seeds(code, 0, Blocks / 2), null, null, 1, null, CancellationToken.None, budget: budget));
            runs.Add(CodePrecompiler.Run(cache, AddressSpace.Current, Seeds(code, Blocks / 2, Blocks / 2), null, null, 1, null, CancellationToken.None, budget: budget));

            // one thread translates (held in the hook) and the other waits for the slot; without the shared budget
            // the second run's thread translates at the same time
            bool settled = SpinWait.SpinUntil(() => Volatile.Read(ref most) > 1 || (Volatile.Read(ref inside) == 1 && budget.Waiting == 1), TimeSpan.FromMinutes(1));
            Assert.True(settled, $"neither the second thread translating nor waiting: inside {inside}, waiting {budget.Waiting}");
            Assert.Equal(1, Volatile.Read(ref most));
            Assert.Equal(1, budget.Busy);

            gate.Set();
            foreach (CodePrecompiler run in runs)
            {
                Assert.True(run.WaitFinished(TimeSpan.FromMinutes(1)), "the precompilation did not finish");
            }

            Assert.Equal(1, Volatile.Read(ref most));
            Assert.Equal(Blocks, budget.Translated);
        }
        finally
        {
            gate.Set();
            foreach (CodePrecompiler run in runs)
            {
                run.Stop();
            }

            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void ThreadWindowLineCountsFromThePreviousReport()
    {
        var window = new ThreadCpuWindow();
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        window.Line(proc, 10);
        string? line = window.Line(proc, 25);
        Assert.NotNull(line);
        Assert.StartsWith("PERF thread window (last ", line);
        Assert.Contains(", 15 frames;", line);
    }
}
