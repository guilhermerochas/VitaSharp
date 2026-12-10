using System.Globalization;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// A hang that still presents frames: the display keeps showing the same image (a logo, a loading screen) while a game
/// thread spins in a loop that does not advance, for <see cref="StallMs"/> and more. The no-frame watchdog never fires
/// there, so without this the F8 capture of such a hang has no "hang cause". Two kinds of loop are caught:
/// <list type="bullet">
/// <item>a busy loop (<see cref="HangCause.IsBusyLoop"/>: over <see cref="HangCause.BusyLoopCalls"/> HLE calls with no
/// wait): Metal Gear Solid 2's main polling a word under a lock;</item>
/// <item>a hot loop that still waits every frame: the thread's HLE calls per presented frame stay at
/// <see cref="HotFactor"/> times its own average and at least <see cref="HotCallsPerFrame"/> (Metal Gear Solid 3 at the
/// collection logo: main polls an FIOS operation with sceKernelGetProcessTime about 15,000 times between its 3-4 waits
/// of each frame, 31-40 million calls in a minute against 1.4 million in a good boot, so its count since the last wait
/// never reaches the busy-loop limit).</item>
/// </list>
/// Called about once a second (desktop watchdog) with the guest threads and the frames presented; returns the STALL line
/// to log, at <see cref="StallMs"/>, 30 s and 120 s of the same loop, else null. Only reads counters the threads keep
/// anyway: nothing is added to the HLE call path.
/// </summary>
public sealed unsafe class FramesWithoutProgress
{
    /// <summary>Host ms a thread must stay in the same loop before it is reported: a long but finite run of calls (a
    /// sort calling memcmp a million times, about 1.5 s) is no hang.</summary>
    public const long StallMs = 5000;

    /// <summary>HLE calls per presented frame below which a thread is never named a hot loop, and only windows below it
    /// (quiet ones) make the thread's average: Metal Gear Solid 3's main makes 500-900 calls a frame in a normal boot
    /// (single one-second bursts of 5,000-9,000 at the title), its render thread about 550; stuck at the logo, main makes
    /// about 15,000 for minutes.</summary>
    public const long HotCallsPerFrame = 5000;

    /// <summary>How many times its own average (over its earlier quiet windows) a thread's HLE calls per frame must be
    /// to be named a hot loop. A thread with fewer than <see cref="AverageWindows"/> quiet windows (it entered the loop
    /// as it started, or right after its loading: Metal Gear Solid 3's main) is judged by
    /// <see cref="HotCallsPerFrame"/> alone. Loading windows are never averaged: at a few frames a second they reach
    /// 13,000-17,000 calls a frame and would hide the hang behind a high average.</summary>
    public const long HotFactor = 10;

    /// <summary>Frames per host second below which a window is a slow one (loading): it ends any hot loop and is not
    /// averaged. A hang that presents frames presents them at the game's pace; a loading screen at 1-2 frames a second
    /// makes any busy loader (a sort calling memcmp a million times) look hot per frame.</summary>
    public const long MinFramesPerSecond = 10;

    /// <summary>Quiet windows (about seconds) a thread needs before its average counts (<see cref="HotFactor"/>).</summary>
    public const int AverageWindows = 8;

    /// <summary>A window whose HLE calls are at least one draw in this many (sceGxmDraw*, <see cref="GuestThread.GpuDraws"/>)
    /// is a thread drawing, never a hot loop: Jak and Daxter Collection's F3DPlaybackThread makes 29,000-36,000 calls a
    /// frame on its menus, mostly sceGxmDraw and its uniform reservations, while the frames come at the game's pace;
    /// Metal Gear Solid 3's main stuck at the logo draws nothing.</summary>
    public const long CallsPerDraw = 16;

    /// <summary>Host ms a read sample may run before it is ended with what it has.</summary>
    public const long SampleMs = 2000;

    /// <summary>Host ms a loop must last before its reads are sampled: late enough that a busy but advancing thread
    /// (Jak and Daxter Collection's F3DPlaybackThread at 9,100 HLE calls a frame on its menus) is rarely sampled at all,
    /// early enough that the sample ends (<see cref="SampleMs"/>) by the first report at <see cref="StallMs"/>.</summary>
    public const long SampleAfterMs = StallMs - SampleMs;

    /// <summary>Blocks a hot loop's sample may interpret (a busy loop's: <see cref="Cpu.LoopReads.SampleBlocks"/>):
    /// several frames of a loop polling 15,000 times a frame (Metal Gear Solid 3), a bounded cost for the sampled
    /// thread.</summary>
    public const int HotSampleBlocks = 1_000_000;

    /// <summary>Host ms after a sample during which the same thread's loop is not sampled again: a slow window (often
    /// the sample's own) ends a hot loop, and sampling it again as it resumed kept Jak's menus at 7-13 frames a second.
    /// Its words from the last sample are kept for the STALL line.</summary>
    public const long ResampleAfterMs = 120_000;

    private static readonly long[] s_thresholds = [StallMs, 30_000, 120_000];

    /// <summary>One thread's HLE call rate between two checks.</summary>
    private sealed class Rate
    {
        public long Calls;
        public long Waits;
        public long Frames;
        public long AtMs;
        public long AveragePerFrame;
        public int NormalWindows;
        public long HotSinceMs = -1;
        public long PerFrame;
        public long WaitsPerFrame;
        public long Draws;
        public long DrawsPerFrame;
        public bool Drawing;
        public bool Seen;
    }

    private readonly Dictionary<GuestThread, Rate> _rates = new(ReferenceEqualityComparer.Instance);
    private GuestThread? _thread;
    private bool _hot;
    private long _sinceMs;
    private long _lastCalls;
    private int _reports;
    private bool _sampled;
    private long _sampleStartMs;
    private GuestThread? _lastSampled;
    private long _lastSampledMs;
    private Cpu.LoopReads.Sample? _lastSample;
    private string? _sampleNote;
    private string? _drawingNote;

    /// <summary>The line about a thread found busy but drawing (no hot loop, no STALL), once per time it starts; null
    /// when there is none. The watchdog logs it, so the log and the F8 capture say why a busy thread was not reported.</summary>
    public string? TakeDrawingNote()
    {
        string? note = _drawingNote;
        _drawingNote = null;
        return note;
    }

    /// <summary>The line about the last sample decision (started, or skipped as the same loop came back), once; null
    /// when there is none. The watchdog logs it, so the log and the F8 capture say when, which thread and why.</summary>
    public string? TakeSampleNote()
    {
        string? note = _sampleNote;
        _sampleNote = null;
        return note;
    }

    /// <summary>The STALL line when the longest busy loop among <paramref name="threads"/> (else the longest hot loop)
    /// has lasted past the next threshold at host time <paramref name="nowMs"/>, else null. A busy loop that waited (its
    /// count went down) or a hot loop that cooled down for one check starts over.</summary>
    public string? Check(IReadOnlyList<GuestThread> threads, long frames, long nowMs)
    {
        UpdateRates(threads, frames, nowMs);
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

        Rate? hotRate = null;
        busiest ??= Hottest(out hotRate);

        if (busiest == null)
        {
            if (_sampled)
            {
                Cpu.LoopReads.Stop(); // the loop ended before its sample did: the other threads get their backends back
                _sampled = false;
            }

            _thread?.LoopReadSample = null; // the loop ended: no hang cause names it any more
            _thread = null;

            return null;
        }

        bool hot = hotRate != null;
        if (!ReferenceEquals(busiest, _thread) || hot != _hot || (!hot && busiestCalls < _lastCalls))
        {
            if (_sampled)
            {
                Cpu.LoopReads.Stop();
            }

            _thread = busiest;
            _hot = hot;
            _sinceMs = hotRate?.HotSinceMs ?? nowMs;
            _reports = 0;
            busiest.LoopReadSample = null;
            busiest.LoopOwnReadPercent = -1;
            busiest.LoopReadOutside = null;
            _sampled = false;
        }

        if (!_sampled && nowMs - _sinceMs >= SampleAfterMs)
        {
            string why = hotRate != null
                ? string.Create(CultureInfo.InvariantCulture, $"a hot loop for {(nowMs - _sinceMs) / 1000} s ({hotRate.PerFrame} HLE calls per frame)")
                : string.Create(CultureInfo.InvariantCulture, $"a busy loop for {(nowMs - _sinceMs) / 1000} s ({busiestCalls} HLE calls with no wait)");
            if (ReferenceEquals(busiest, _lastSampled) && nowMs - _lastSampledMs < ResampleAfterMs)
            {
                // the same thread's loop again (a slow window ended it): not sampled again, its last words kept
                _sampled = true;
                if (_lastSample is { } last)
                {
                    busiest.LoopOwnReadPercent = last.OwnPercent;
                    busiest.LoopReadOutside = last.Outside;
                    busiest.LoopReadSample = last.Words;
                }

                _sampleNote = string.Create(CultureInfo.InvariantCulture,
                    $"loop sample: {WaitGraph.Named(busiest)} in {why}, pc=0x{busiest.Core.State->R[15]:X8}: not sampled again, sampled {(nowMs - _lastSampledMs) / 1000} s ago");
            }
            else
            {
                // what the loop polls: the words it reads most, for the STALL line and the F8 hang cause; only this
                // thread runs in the interpreter, the others keep their code
                GuestThread sampled = busiest;
                // a hot loop waits a frame at a time: its sample spans frames (HotSampleBlocks or SampleMs)
                int blocks = hot ? HotSampleBlocks : Cpu.LoopReads.SampleBlocks;
                _sampled = Cpu.LoopReads.Start(sampled.Core.State, sample =>
                {
                    _lastSample = sample;
                    sampled.LoopOwnReadPercent = sample.OwnPercent;
                    sampled.LoopReadOutside = sample.Outside;
                    sampled.LoopReadSample = sample.Words;
                }, blocks, sampled.StackAddr, sampled.StackSize);
                if (_sampled)
                {
                    _sampleStartMs = nowMs;
                    _lastSampled = sampled;
                    _lastSampledMs = nowMs;
                    _lastSample = null;
                    _sampleNote = string.Create(CultureInfo.InvariantCulture,
                        $"loop sample: {WaitGraph.Named(sampled)} in {why}, pc=0x{sampled.Core.State->R[15]:X8}: its reads counted for up to {blocks} blocks or {SampleMs / 1000} s, in the interpreter; the other threads keep their code");
                }
            }
        }
        else if (_sampled && busiest.LoopReadSample == null && nowMs - _sampleStartMs >= SampleMs)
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
        if (hotRate != null)
        {
            string average = hotRate.NormalWindows >= AverageWindows
                ? string.Create(CultureInfo.InvariantCulture, $"{hotRate.PerFrame / Math.Max(1, hotRate.AveragePerFrame)}x its average of {hotRate.AveragePerFrame}")
                : "no established average";
            return string.Create(CultureInfo.InvariantCulture,
                $"frames presented but the game does not advance: {WaitGraph.Named(busiest)} has been in a hot loop for {elapsed / 1000} s ({hotRate.PerFrame} HLE calls per frame, {average}, {hotRate.WaitsPerFrame} waits per frame, pc=0x{busiest.Core.State->R[15]:X8}, calling {busiest.DescribeLoopCalls()}{reads}) (frame {frames})");
        }

        return string.Create(CultureInfo.InvariantCulture,
            $"frames presented but the game does not advance: {WaitGraph.Named(busiest)} has been in a busy loop for {elapsed / 1000} s ({busiestCalls} HLE calls with no wait, pc=0x{busiest.Core.State->R[15]:X8}, calling {busiest.DescribeLoopCalls()}{reads}) (frame {frames})");
    }

    /// <summary>Ends each live thread's window at this check: its HLE calls and waits per frame presented since the last
    /// check, then whether that window is hot (it starts or continues the thread's hot loop) or normal (it joins the
    /// thread's average and ends any hot loop). A check with no new frame changes nothing (a frame stall is the other
    /// watchdog's).</summary>
    private void UpdateRates(IReadOnlyList<GuestThread> threads, long frames, long nowMs)
    {
        foreach (Rate rate in _rates.Values)
        {
            rate.Seen = false;
        }

        foreach (GuestThread thread in threads)
        {
            if (thread.Status is ThreadStatus.Dormant or ThreadStatus.Dead)
            {
                continue;
            }

            GuestThread.TimeSplit split = thread.TimeSplitSoFar;
            long calls = split.Calls.Count;
            long waits = split.Waits.Count + thread.WaitReleases;
            long draws = Volatile.Read(ref thread.GpuDraws);
            if (!_rates.TryGetValue(thread, out Rate? rate))
            {
                _rates[thread] = new Rate { Calls = calls, Waits = waits, Draws = draws, Frames = frames, AtMs = nowMs, Seen = true };
                continue;
            }

            rate.Seen = true;
            long newFrames = frames - rate.Frames;
            if (newFrames <= 0)
            {
                continue;
            }

            rate.PerFrame = (calls - rate.Calls) / newFrames;
            rate.WaitsPerFrame = (waits - rate.Waits) / newFrames;
            rate.DrawsPerFrame = (draws - rate.Draws) / newFrames;
            bool slow = newFrames * 1000 < MinFramesPerSecond * Math.Max(1, nowMs - rate.AtMs);
            bool quiet = rate.PerFrame < HotCallsPerFrame;
            // a thread whose calls are draws is rendering the frames that come: busy, not stuck
            bool drawing = rate.DrawsPerFrame > 0 && rate.DrawsPerFrame * CallsPerDraw >= rate.PerFrame;
            bool hot = !slow && !quiet && !drawing
                && (rate.NormalWindows < AverageWindows || rate.PerFrame >= HotFactor * Math.Max(1, rate.AveragePerFrame));
            bool busyDrawing = !slow && !quiet && drawing;
            if (busyDrawing && !rate.Drawing)
            {
                long framesPerSecond = newFrames * 1000 / Math.Max(1, nowMs - rate.AtMs);
                _drawingNote = string.Create(CultureInfo.InvariantCulture,
                    $"busy but presenting {framesPerSecond} frames/s: {WaitGraph.Named(thread)} makes {rate.PerFrame} HLE calls per frame, {rate.DrawsPerFrame} of them draws: no hot loop, no STALL");
            }

            rate.Drawing = busyDrawing;
            if (hot)
            {
                if (rate.HotSinceMs < 0)
                {
                    rate.HotSinceMs = rate.AtMs; // the loop began within this window: timed from the window's start
                }
            }
            else
            {
                rate.HotSinceMs = -1;
            }

            if (quiet && !slow)
            {
                rate.NormalWindows++;
                // the mean of the first quiet windows, then a moving average weighting the last AverageWindows or so
                int weight = Math.Min(rate.NormalWindows, AverageWindows);
                rate.AveragePerFrame += (rate.PerFrame - rate.AveragePerFrame) / weight;
            }

            rate.Calls = calls;
            rate.Waits = waits;
            rate.Draws = draws;
            rate.Frames = frames;
            rate.AtMs = nowMs;
        }

        List<GuestThread>? gone = null;
        foreach (KeyValuePair<GuestThread, Rate> entry in _rates)
        {
            if (!entry.Value.Seen)
            {
                gone ??= [];
                gone.Add(entry.Key);
            }
        }

        if (gone != null)
        {
            foreach (GuestThread thread in gone)
            {
                _rates.Remove(thread);
            }
        }
    }

    /// <summary>The thread whose hot loop began first (the longest one) and its rate; null when none is in one.</summary>
    private GuestThread? Hottest(out Rate? hottestRate)
    {
        GuestThread? hottest = null;
        hottestRate = null;
        foreach (KeyValuePair<GuestThread, Rate> entry in _rates)
        {
            Rate rate = entry.Value;
            if (rate.HotSinceMs >= 0 && (hottestRate == null || rate.HotSinceMs < hottestRate.HotSinceMs))
            {
                hottest = entry.Key;
                hottestRate = rate;
            }
        }

        return hottest;
    }
}
