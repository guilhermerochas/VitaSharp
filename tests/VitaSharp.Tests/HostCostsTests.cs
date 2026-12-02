using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The host costs a guest thread pays that its own cycles do not explain (Util/HostCosts.cs), as the log and the F8
/// capture show them: the JIT time on the thread and the runtime's pauses inside a gap between two HLE calls (the
/// thread descriptions of a STALL and the F8 report), the JIT time per thread on the PERF cycles line (named with the
/// thread's uid, since several threads share a name), and the process page faults per window (PERF host). Dead Space's
/// mixer worker spent 12-14 ms of its first job compiling 17 emulator methods (the VFP vector-mode interpreter), and no
/// line said so: the gap showed host time with 8 K guest cycles and nothing else.
/// </summary>
[Collection("guest")]
public sealed unsafe partial class HostCostsTests(GuestMemoryFixture fixture) : IDisposable
{
    private readonly HleHarness _harness = new(fixture, "hostcosts");

    public void Dispose() => _harness.Dispose();

    private GuestThread NewThread() => _harness.Emu.Kernel.CreateThread("HostCostsTest", 0, 0x40, 0x4000, 0, 0);

    /// <summary>Compiles and runs a method nobody ran before: the JIT runs on the calling thread.</summary>
    private static int CompileAFreshMethod(int seed)
    {
        var method = new DynamicMethod($"fresh{seed}_{Guid.NewGuid():N}", typeof(int), [typeof(int)]);
        ILGenerator il = method.GetILGenerator();
        for (int i = 0; i < 200; i++)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Starg_S, (byte)0);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        return ((Func<int, int>)method.CreateDelegate(typeof(Func<int, int>)))(seed);
    }

    [Fact]
    public void AGapKeepsTheJitTimeOfTheThreadAndAddsItToTheThread()
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled)
        {
            return; // NativeAOT: no JIT, nothing to keep
        }

        GuestThread thread = NewThread();
        thread.NoteHleReturn(1_000);
        Assert.NotEqual(0, CompileAFreshMethod(1));
        thread.NoteHleEntry(1_250);
        GuestThread.HleGap gap = thread.LongestHleGap;
        Assert.Equal(250, gap.Milliseconds);
        Assert.True(gap.JitMicroseconds > 0, $"jit {gap.JitMicroseconds} us");
        Assert.True(thread.Core.HostJitTicks > 0);
        Assert.Contains("host JIT", gap.ToString());

        // a gap with no JIT says nothing about it, and the thread's total keeps what it had
        long total = thread.Core.HostJitTicks;
        thread.NoteHleReturn(2_000);
        thread.NoteHleEntry(2_400);
        Assert.Equal(0, thread.LongestHleGap.JitMicroseconds);
        Assert.DoesNotContain("host JIT", thread.LongestHleGap.ToString());
        Assert.Equal(total, thread.Core.HostJitTicks);
    }

    [Fact]
    public void AGapKeepsTheRuntimePausesInIt()
    {
        GuestThread thread = NewThread();
        thread.NoteHleReturn(1_000);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        thread.NoteHleEntry(1_100);
        Assert.True(thread.LongestHleGap.GcPauseMicroseconds > 0);
        Assert.Contains("runtime pauses", thread.LongestHleGap.ToString());
    }

    [Fact]
    public void ThePerfCyclesLineGivesTheJitTimeOfTheWindow()
    {
        using var core = new CpuCore(new BlockCache());
        core.TakePerfWindow(0);
        core.BlockCycles += 1_000_000;
        core.HostJitTicks += System.Diagnostics.Stopwatch.Frequency / 80; // 12.5 ms
        CpuCore.PerfSample window = core.TakePerfWindow(10);
        Assert.Equal(System.Diagnostics.Stopwatch.Frequency / 80, window.HostJitTicks);
        string line = SessionReport.CycleLine("pthread 0x40010301", core, window, "since the last report", -1).Replace(',', '.');
        Assert.StartsWith("PERF cycles pthread 0x40010301:", line);
        Assert.Contains("host JIT on the thread 12.5 ms in the span", line);

        // the next window without JIT does not repeat it
        core.BlockCycles += 1_000_000;
        string next = SessionReport.CycleLine("pthread 0x40010301", core, core.TakePerfWindow(20), "since the last report", -1);
        Assert.DoesNotContain("host JIT", next);
    }

    [Fact]
    public void ProcStatFaultsAreTheMinorAndMajorFields()
    {
        // pid (comm with spaces and a parenthesis) state ppid pgrp session tty tpgid flags minflt cminflt majflt ...
        const string Stat = "1234 (Thread (pool) 1) S 1 1234 1234 0 -1 4194560 5000 77 42 3 10 20 0 0 20 0 30 0";
        Assert.Equal(5042, HostCosts.ParseProcStatFaults(Stat));
        Assert.Equal(-1, HostCosts.ParseProcStatFaults("garbage"));
        Assert.Equal(-1, HostCosts.ParseProcStatFaults("1 (x) S 1 2"));
    }

    [Fact]
    public void TouchingFreshMemoryCountsPageFaults()
    {
        if (OperatingSystem.IsMacOS())
        {
            Assert.Equal(-1, HostCosts.ProcessPageFaults()); // macOS does not tell; the line is left out
            return;
        }

        // A new anonymous mapping, never a heap block: NativeMemory.AlignedAlloc came from glibc's heap once its dynamic
        // mmap threshold had grown past 16 MB (every free of a large mmapped block raises it, up to 32 MB), and a block
        // other code had already touched faulted 0 times (ubuntu CI, 01/12/2026). Committed pages of a new mapping are
        // backed only on first touch, on every system; on Linux, no transparent huge pages either (one fault per 2 MB).
        const int Pages = 4096;
        const int PageSize = 4096;
        const nuint Size = (nuint)Pages * PageSize;
        byte* memory = HostVirtualMemory.Reserve(Size, out _);
        try
        {
            HostVirtualMemory.Commit(memory, Size);
            if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid())
            {
                const int MadviseNoHugePage = 15;
                madvise(memory, Size, MadviseNoHugePage); // fails only on kernels without THP, which fault per page anyway
            }

            long before = HostCosts.ProcessPageFaults();
            Assert.True(before >= 0);
            for (int at = 0; at < Pages; at++)
            {
                memory[at * PageSize] = 1;
            }

            long after = HostCosts.ProcessPageFaults();
            // each fresh page faults once on its first touch; other threads can only add to the count
            Assert.True(after - before >= Pages, $"{after - before} faults touching {Pages} fresh pages");
        }
        finally
        {
            HostVirtualMemory.Release(memory, Size);
        }
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int madvise(void* address, nuint length, int advice);

    [Fact]
    public void ThePerfHostLineGivesTheFaultsOfTheWindow()
    {
        Assert.Equal("PERF host: 1500 page faults since the last report (150/s, whole process)", HostCosts.FormatWindowLine(1500, 10, "since the last report"));
    }

    [Fact]
    public void TheThreadCpuTimeGrowsWithWork()
    {
        long before = HostCosts.ThreadCpu(out string unit);
        Assert.True(before >= 0, "thread CPU time unavailable");
        Assert.NotEmpty(unit);
        long sum = 0;
        long after = before;
        for (int round = 0; round < 1000 && after == before; round++)
        {
            for (int i = 0; i < 1_000_000; i++)
            {
                sum += i ^ round;
            }

            after = HostCosts.ThreadCpu(out _);
        }

        Assert.True(after > before, $"sum {sum}");
    }
}
