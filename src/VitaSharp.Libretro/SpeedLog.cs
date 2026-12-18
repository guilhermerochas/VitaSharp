using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Util;

namespace VitaSharp.Libretro;

/// <summary>
/// One line in the log every ten seconds of a game: how fast it ran, and where a frame's time went (the GPU, the GPU thread,
/// the game's waits, the frontend). The emulator's own performance report comes every minute. A player's log then tells why a
/// game is slow in their frontend.
/// </summary>
internal sealed class SpeedLog(Emulator emulator)
{
    /// <summary>Calls of retro_run in a line.</summary>
    internal const int Calls = 600;

    /// <summary>A report comes with every this many lines.</summary>
    private const int LinesPerReport = 6;

    private readonly PerfWindow _window = new();
    private Totals _before;
    private FrontendTime _frontend;
    private long _previousEnd;
    private int _lines;
    private Task _report = Task.CompletedTask;

    /// <summary>The emulator's counters (Stopwatch ticks).</summary>
    internal readonly record struct Totals(long Timestamp, long Frames, long GuestWaits, long DisplayHolds, long GpuThreadIdle, long GpuThreadFences, long Uploads,
        GpuWorkerMeter.Snapshot Worker = default)
    {
        public static Totals Now() => new(Stopwatch.GetTimestamp(), Display.FramesPresented, FrameLedger.Total(FrameLedger.Cat.GuestGpuWait),
            GpuQueue.DisplayHoldTicks, FrameLedger.Total(FrameLedger.Cat.GpuIdle), FrameLedger.Total(FrameLedger.Cat.FenceWait),
            FrameLedger.Total(FrameLedger.Cat.TextureUpload), GpuWorkerMeter.Snapshot.Now());
    }

    /// <summary>The frontend's thread (Stopwatch ticks): in retro_run, in the frontend's own sound and picture functions, and
    /// between two calls.</summary>
    internal record struct FrontendTime(int Calls, long Game, long Sound, long Picture, long Between, long LongestBetween);

    /// <summary>A call of retro_run is over: the timestamps of its start, and after the game's, the sound's and the picture's part.</summary>
    public void Add(long start, long game, long sound, long picture, RetroPad pad, PictureQueue pictures, PictureWait? waits = null)
    {
        long between = _previousEnd != 0 ? start - _previousEnd : 0;
        _previousEnd = picture;
        _frontend.Calls++;
        _frontend.Game += game - start;
        _frontend.Sound += sound - game;
        _frontend.Picture += picture - sound;
        _frontend.Between += between;
        _frontend.LongestBetween = Math.Max(_frontend.LongestBetween, between);
        if (_frontend.Calls < Calls)
        {
            return;
        }

        var now = Totals.Now();
        double buttonMs = pad.TakeDelay(), pictureMs = pictures.TakeDelay();
        (int Arrived, int Late) waitCounts = waits?.Take() ?? default;
        if (_before.Timestamp != 0)
        {
            Log.Info(Format(_before, now, _frontend, buttonMs, pictureMs, waitCounts));
        }

        // off the frontend's thread: the first reading of the GPU's clocks loads the driver's library
        if (_report.IsCompleted)
        {
            bool isReport = ++_lines % LinesPerReport == 0;
            _report = Task.Run(() => Report(now.Frames, isReport));
        }

        _before = now;
        _frontend = default;
    }

    /// <summary>The game ends: a report still being written needs its emulator.</summary>
    public void Finish()
    {
        _report.Wait();
    }

    private void Report(long frame, bool isWhole)
    {
        try
        {
            if (_window.Line(frame) is { } window)
            {
                Log.Info(window);
            }

            if (isWhole)
            {
                foreach (string line in SessionReport.PeriodicLines(emulator))
                {
                    Log.Info(line);
                }
            }
        }
        catch (Exception failure)
        {
            Log.Warn($"libretro: no performance report: {failure.Message}");
        }
    }

    /// <summary>The line of the time between two readings of the counters.</summary>
    internal static string Format(in Totals before, in Totals now, in FrontendTime frontend, double buttonMs, double pictureMs, (int Arrived, int Late) waits = default)
    {
        double ms = 1000.0 / Stopwatch.Frequency;
        double period = (now.Timestamp - before.Timestamp) * ms;
        long frames = Math.Max(1, now.Frames - before.Frames);
        long idle = now.GpuThreadIdle - before.GpuThreadIdle, held = now.DisplayHolds - before.DisplayHolds, fences = now.GpuThreadFences - before.GpuThreadFences;
        double worked = Math.Max(0, period - (idle + held + fences) * ms);
        GpuWorkerMeter.Snapshot worker = now.Worker.Since(before.Worker);
        // the worker's time by kind of command and its own CPU: wall time with little CPU is a blocking call or a
        // preempted thread, CPU in one kind of command is that command's work
        string workerSplit = worker.IsEmpty
            ? ""
            : string.Create(CultureInfo.InvariantCulture, $"{worker.Describe(frames)}, outside commands {Math.Max(0, worked - worker.Ticks * ms) / frames:F1} ms; ");
        return string.Create(CultureInfo.InvariantCulture,
            $"libretro: speed: {(now.Frames - before.Frames) * 1000 / period:F1} frames/s of the game; per frame: GPU thread worked {worked / frames:F1} ms (textures {(now.Uploads - before.Uploads) * ms / frames:F1}), waited {held * ms / frames:F1} for the display and {fences * ms / frames:F1} for the GPU, game waited {(now.GuestWaits - before.GuestWaits) * ms / frames:F1} for GPU and display; {workerSplit}"
            + $"a button reaches the game in {buttonMs:F1} ms, a picture waits {pictureMs:F1} ms for the frontend (retro_run waited for {waits.Arrived} in time, {waits.Late} late); retro_run {frontend.Calls * 1000 / period:F1}/s, each: game {frontend.Game * ms / frontend.Calls:F1} ms, sound {frontend.Sound * ms / frontend.Calls:F1}, picture {frontend.Picture * ms / frontend.Calls:F1}, frontend {frontend.Between * ms / frontend.Calls:F1} (longest {frontend.LongestBetween * ms:F0})");
    }
}

/// <summary>The mean time from one event to the next one that answers it.</summary>
internal struct DelayMeter
{
    private long _since;
    private long _ticks;
    private int _count;

    /// <summary>It starts now, unless an earlier one has no answer yet.</summary>
    public void Start()
    {
        if (_since == 0)
        {
            _since = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>The answer to the last <see cref="Start"/>.</summary>
    public void End()
    {
        if (_since != 0)
        {
            _ticks += Stopwatch.GetTimestamp() - _since;
            _count++;
            _since = 0;
        }
    }

    /// <summary>The mean so far in milliseconds (0: none), and counts anew.</summary>
    public double Take()
    {
        double mean = _count > 0 ? _ticks * 1000.0 / Stopwatch.Frequency / _count : 0;
        (_ticks, _count) = (0, 0);
        return mean;
    }
}
