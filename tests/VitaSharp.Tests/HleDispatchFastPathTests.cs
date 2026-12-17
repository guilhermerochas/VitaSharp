using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The HLE dispatch (Kernel/GuestThread.cs DispatchHle) without the diagnostics' cost on every call: the host clock and
/// the runtime's counters (time split, HLE gaps' JIT/GC share, allocation ledger) are read on one call in about
/// <see cref="GuestThread.DefaultHleDiagnosticPeriod"/>, and every call with VITASHARP_HLE_SPLIT=full. On the phone the
/// reads cost ~1.4 µs per call, 3.3 ms per frame on FIFA 13's render thread (~2,400 calls a frame). What the guest sees
/// and what the scheduler and the hang report count must not change: 1,000 calls of a test function give the same
/// cycles charged, HLE sequence, call counts, return values and saved thread with both settings.
/// </summary>
[Collection("guest")]
public sealed unsafe class HleDispatchFastPathTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Calls = 1000;
    private const uint ReturnAddress = 0x81000000;
    private readonly HleHarness _harness = new(fixture, "hle-fast-path");
    private readonly int _period = GuestThread.HleDiagnosticPeriod;
    private byte[]? _kept;

    public void Dispose()
    {
        GuestThread.HleDiagnosticPeriod = _period;
        GuestClock.HostTimestampForTest = null;
        _harness.Dispose();
    }

    /// <summary>What a run of <see cref="Calls"/> HLE calls changed on the thread.</summary>
    private readonly record struct Run(long Charged, int Sequence, long CallsSinceBlock, long CodeStretches, long CallStretches,
        long FunctionCalls, long FunctionCharged, uint LastResult, long ResultSum, int Returned, long ClockReads, byte[] Saved);

    private Run Dispatch(GuestThread thread, uint index, HleFunction function, int period, Func<int> clockReads, ref int counter)
    {
        GuestThread.HleDiagnosticPeriod = period;
        counter = 0;
        CpuState* s = thread.Core.State;
        long charged0 = thread.Core.ChargedCycles;
        int sequence0 = thread.HleSequence;
        long sinceBlock0 = thread.CallsSinceLastBlock;
        GuestThread.TimeSplit split0 = thread.TimeSplitSoFar;
        long functionCalls0 = function.CallCount;
        long functionCharged0 = function.ChargedCycles;
        int returned = 0;
        void OnReturned(GuestThread t, HleFunction f)
        {
            if (ReferenceEquals(f, function))
            {
                returned++;
            }
        }

        Action<GuestThread, HleFunction>? previousHook = GuestThread.HleReturned;
        GuestThread.HleReturned = previousHook + OnReturned;
        long sum = 0;
        int reads0 = clockReads();
        try
        {
            for (int i = 0; i < Calls; i++)
            {
                s->SvcImm = index;
                s->R[14] = ReturnAddress;
                Assert.True(((CpuCore.ISvcHandler)thread).TryHandleSvc(s));
                sum += s->R[0];
            }
        }
        finally
        {
            GuestThread.HleReturned = previousHook;
        }

        int reads = clockReads() - reads0;
        GuestThread.TimeSplit split = thread.TimeSplitSoFar.Minus(split0);
        var writer = new SnapshotWriter();
        thread.WriteSnapshot(writer, GuestThread.SafeKind.HostBody);
        return new Run(thread.Core.ChargedCycles - charged0, thread.HleSequence - sequence0, thread.CallsSinceLastBlock - sinceBlock0,
            split.Code.Count, split.Calls.Count, function.CallCount - functionCalls0, function.ChargedCycles - functionCharged0,
            s->R[0], sum, returned, reads, writer.Data.ToArray());
    }

    private (Run Sampled, Run Full) BothSettings()
    {
        Run sampled = default;
        Run full = default;
        int counter = 0;
        uint index = _harness.Emu.Hle.RegisterHostFunction("sceTestFastPath", context => context.Return(counter++));
        HleFunction function = _harness.Emu.Hle.GetFunction(index);
        int guestThreadId = -1;
        int reads = 0;
        GuestClock.HostTimestampForTest = () =>
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref guestThreadId))
            {
                reads++;
            }

            return System.Diagnostics.Stopwatch.GetTimestamp();
        };
        _harness.OnGuest(thread =>
        {
            Volatile.Write(ref guestThreadId, Environment.CurrentManagedThreadId);
            CpuState* s = thread.Core.State;
            uint r14 = s->R[14];
            uint r15 = s->R[15];
            uint r0 = s->R[0];
            // a first call starts the stretches of both runs the same way
            s->SvcImm = index;
            s->R[14] = ReturnAddress;
            ((CpuCore.ISvcHandler)thread).TryHandleSvc(s);
            counter = 0;
            full = Dispatch(thread, index, function, 1, () => reads, ref counter);
            sampled = Dispatch(thread, index, function, GuestThread.DefaultHleDiagnosticPeriod, () => reads, ref counter);
            s->R[14] = r14;
            s->R[15] = r15;
            s->R[0] = r0;
        });

        return (sampled, full);
    }

    [Fact]
    public void TheDefaultReadsTheHostClockOnlyOnSampledCalls()
    {
        (Run sampled, Run full) = BothSettings();
        // =full: each call ends the guest code stretch and the call stretch (a host timestamp and a clock reading each)
        Assert.True(full.ClockReads >= 2 * Calls, $"=full: {full.ClockReads} host clock reads for {Calls} calls");
        // default: a sample reads at the return before it, its entry and its return (two reads each), one call in ~64
        long limit = 6L * Calls / GuestThread.DefaultHleDiagnosticPeriod * 2;
        Assert.True(sampled.ClockReads <= limit, $"default: {sampled.ClockReads} host clock reads for {Calls} calls (at most {limit})");
    }

    [Fact]
    public void TheGuestAndTheCountsSeeTheSameWithBothSettings()
    {
        (Run sampled, Run full) = BothSettings();
        Assert.Equal(full.Charged, sampled.Charged);
        Assert.Equal(2 * Calls, full.Sequence);
        Assert.Equal(full.Sequence, sampled.Sequence);
        Assert.Equal(full.CallsSinceBlock, sampled.CallsSinceBlock);
        Assert.Equal(Calls, full.CodeStretches);
        Assert.Equal(full.CodeStretches, sampled.CodeStretches);
        Assert.Equal(Calls, full.CallStretches);
        Assert.Equal(full.CallStretches, sampled.CallStretches);
        Assert.Equal(Calls, full.FunctionCalls);
        Assert.Equal(full.FunctionCalls, sampled.FunctionCalls);
        Assert.Equal(full.FunctionCharged, sampled.FunctionCharged);
        Assert.Equal(full.LastResult, sampled.LastResult);
        Assert.Equal(full.ResultSum, sampled.ResultSum);
        Assert.Equal(Calls, full.Returned);
        Assert.Equal(full.Returned, sampled.Returned);
        Assert.Equal(full.Saved, sampled.Saved);
    }

    /// <summary>A worker's frame: it waits, works 10 ms in guest code, waits again and makes 1,000 short calls. Both ends
    /// of the stretch between two waits are always timed, so it counts once; only the stretches a sample was drawn for
    /// stand for the others (scaled like them, the 10 ms came out as ~550).</summary>
    [Fact]
    public void TheCodeBetweenTwoWaitsIsNotScaledAsASample()
    {
        const int Rounds = 8;
        uint callIndex = _harness.Emu.Hle.RegisterHostFunction("sceTestShortCall", context => context.Return(0));
        uint waitIndex = _harness.Emu.Hle.RegisterHostFunction("sceTestWaitCall", context => context.Return(0));
        _harness.Emu.Hle.GetFunction(waitIndex).CostClass = HleCost.SchedulerWait;
        GuestThread.HleDiagnosticPeriod = GuestThread.DefaultHleDiagnosticPeriod;
        string text = "";
        using var host = new VirtualHostTime(lagClock: false);
        _harness.OnGuest(thread =>
        {
            CpuState* s = thread.Core.State;
            uint r14 = s->R[14];
            uint r15 = s->R[15];
            void Call(uint index, long codeMicroseconds)
            {
                host.Advance(codeMicroseconds * VirtualHostTime.Us);
                s->SvcImm = index;
                s->R[14] = ReturnAddress;
                Assert.True(((CpuCore.ISvcHandler)thread).TryHandleSvc(s));
            }

            Call(waitIndex, 0);
            GuestThread.TimeSplit before = thread.TimeSplitSoFar;
            for (int round = 0; round < Rounds; round++)
            {
                Call(waitIndex, 10_000);
                for (int i = 0; i < Calls; i++)
                {
                    Call(callIndex, 1);
                }

                Call(waitIndex, 1);
            }

            text = thread.TimeSplitSoFar.Minus(before).Format();
            s->R[14] = r14;
            s->R[15] = r15;
        });

        // "code n host/guest/lag, ...": 8 x (10 ms + 1,001 x 1 us)
        string code = text.Split(',')[0];
        Assert.StartsWith($"code {Rounds * (Calls + 2)} ", code, StringComparison.Ordinal);
        double milliseconds = double.Parse(code.Split(' ')[2].Split('/')[0], System.Globalization.CultureInfo.CurrentCulture);
        Assert.InRange(milliseconds, 87.9, 88.2);
    }

    /// <summary>A game that starts a thread per task, each with two HLE calls that allocate: the allocations counted are
    /// near the real ones (with a sample on every thread's first two calls, 64 times as many).</summary>
    [Fact]
    public void TheFirstCallsOfAThreadAreNotAllSamples()
    {
        const int Threads = 256;
        const int Bytes = 1 << 14;
        uint index = _harness.Emu.Hle.RegisterHostFunction("sceTestAllocates", context =>
        {
            _kept = new byte[Bytes]; // kept: the optimised code of an array nobody reads allocates nothing
            context.Return(0);
        });
        HleFunction function = _harness.Emu.Hle.GetFunction(index);
        GuestThread.HleDiagnosticPeriod = GuestThread.DefaultHleDiagnosticPeriod;
        for (int i = 0; i < Threads; i++)
        {
            // the same samples in every run: from where the tests before this one left the sequence, 1 run in 500 drew too few
            GuestThread.s_hleSampleSeed = (uint)i;
            _harness.OnGuest(thread =>
            {
                CpuState* s = thread.Core.State;
                uint r14 = s->R[14];
                uint r15 = s->R[15];
                for (int call = 0; call < 2; call++)
                {
                    s->SvcImm = index;
                    s->R[14] = ReturnAddress;
                    Assert.True(((CpuCore.ISvcHandler)thread).TryHandleSvc(s));
                }

                s->R[14] = r14;
                s->R[15] = r15;
            });
        }

        Assert.Equal(2 * Threads, function.CallCount);
        Assert.InRange(function.AllocatedBytes, Threads * Bytes / 2, 2L * Threads * Bytes * 3);
    }

    [Fact]
    public void ThePerfWindowLineSaysHowTheDiagnosticsAreSampled()
    {
        int period = GuestThread.HleDiagnosticPeriod;
        try
        {
            GuestThread.HleDiagnosticPeriod = GuestThread.DefaultHleDiagnosticPeriod;
            Assert.Equal($", diag sample 1/{GuestThread.DefaultHleDiagnosticPeriod}", HleTimeReport.DiagnosticsPart());
            GuestThread.HleDiagnosticPeriod = 1;
            Assert.Equal(", diag full", HleTimeReport.DiagnosticsPart());
        }
        finally
        {
            GuestThread.HleDiagnosticPeriod = period;
        }
    }
}
