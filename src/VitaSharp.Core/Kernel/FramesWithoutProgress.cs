using System.Globalization;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// A hang that still presents frames: the display keeps showing the same image (a logo, a loading screen) while a game
/// thread spins in a busy loop (<see cref="HangCause.IsBusyLoop"/>: over <see cref="HangCause.BusyLoopCalls"/> HLE calls
/// with no wait and no core release) for <see cref="StallMs"/> and more. The no-frame watchdog never fires there, so
/// without this the F8 capture of such a hang has no "hang cause" (Metal Gear Solid 3 at the collection logo: main polls
/// sceKernelGetProcessTime in its update loop for minutes with every FIOS thread idle, while frames keep coming).
/// Called about once a second (desktop watchdog) with the guest threads; returns the STALL line to log, at
/// <see cref="StallMs"/>, 30 s and 120 s of the same loop, else null.
/// </summary>
public sealed unsafe class FramesWithoutProgress
{
    /// <summary>Host ms a thread must stay in the same busy loop before it is reported: a long but finite run of calls
    /// (a sort calling memcmp a million times, about 1.5 s) is no hang.</summary>
    public const long StallMs = 5000;

    private static readonly long[] s_thresholds = [StallMs, 30_000, 120_000];

    private GuestThread? _thread;
    private long _sinceMs;
    private long _lastCalls;
    private int _reports;
    private bool _sampled;
    private long _sampleStartMs;

    /// <summary>Host ms a read sample may run before it is ended with what it has.</summary>
    public const long SampleMs = 2000;

    /// <summary>The STALL line when the longest busy loop among <paramref name="threads"/> has lasted past the next
    /// threshold at host time <paramref name="nowMs"/>, else null. A loop that waited (its count went down) or ended
    /// starts over.</summary>
    public string? Check(IReadOnlyList<GuestThread> threads, long frames, long nowMs)
    {
        GuestThread? busiest = null;
        long busiestCalls = 0;
        foreach (GuestThread thread in threads)
        {
            if (thread.Status is ThreadStatus.Dormant or ThreadStatus.Dead || !HangCause.IsBusyLoop(thread))
            {
                continue;
            }

            long calls = thread.CallsSinceLastBlock;
            if (calls > busiestCalls)
            {
                busiest = thread;
                busiestCalls = calls;
            }
        }

        if (busiest == null)
        {
            _thread = null;
            if (_sampled)
            {
                Cpu.LoopReads.Stop(); // the loop ended before its sample did: the other threads get their backends back
            }

            return null;
        }

        if (!ReferenceEquals(busiest, _thread) || busiestCalls < _lastCalls)
        {
            _thread = busiest;
            _sinceMs = nowMs;
            _reports = 0;
            busiest.LoopReadSample = null;
            _sampled = false;
        }

        if (!_sampled)
        {
            // what the loop polls: the words it reads most, for the STALL line and the F8 hang cause
            GuestThread sampled = busiest;
            _sampled = Cpu.LoopReads.Start(sampled.Core.State, words => sampled.LoopReadSample = words);
            _sampleStartMs = nowMs;
        }
        else if (busiest.LoopReadSample == null && nowMs - _sampleStartMs >= SampleMs)
        {
            Cpu.LoopReads.Stop(); // a loop that runs few blocks (most of its time in HLE): what it read so far
        }

        _lastCalls = busiestCalls;
        long elapsed = nowMs - _sinceMs;
        if (_reports >= s_thresholds.Length || elapsed < s_thresholds[_reports])
        {
            return null;
        }

        _reports++;
        string reads = HangCause.LoopReadText(busiest);
        return string.Create(CultureInfo.InvariantCulture,
            $"frames presented but the game does not advance: {WaitGraph.Named(busiest)} has been in a busy loop for {elapsed / 1000} s ({busiestCalls} HLE calls with no wait, pc=0x{busiest.Core.State->R[15]:X8}, calling {busiest.DescribeLoopCalls()}{reads}) (frame {frames})");
    }
}
