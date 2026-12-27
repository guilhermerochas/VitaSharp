using System.Diagnostics;
using System.Globalization;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// PERF worker draw body in every build (the user's APK included): one draw in <see cref="Sample"/> that the GPU worker
/// executes is timed step by step with the renderer's phase marks (<see cref="VulkanRenderer.ProfPhase"/>), the others
/// only count (a prime, so a frame's repeating pattern of draws does not always hit the same ones; the same rule as the
/// game threads' PERF draw body, Core/Gpu/DrawStageStats). The line covers the frames since the previous report.
/// VITASHARP_WORKER_DRAW_BODY=0 times none and prints no line. Used by the GPU worker only; the report reads it from
/// another thread (a word or two of a window may be torn: a diagnostic). Allocates nothing per draw.
/// </summary>
internal sealed class WorkerDrawSampler
{
    internal const int Sample = 17;

    private readonly long[] _phaseTicks = new long[(int)VulkanRenderer.ProfPhase.Count];
    private readonly long[] _lastPhaseTicks = new long[(int)VulkanRenderer.ProfPhase.Count];
    private readonly long[] _windowTicks = new long[(int)VulkanRenderer.ProfPhase.Count];
    private int _countdown = Sample;
    private long _draws, _timedDraws, _drawTicks, _clockReads;
    private long _lastDraws, _lastTimedDraws, _lastDrawTicks, _lastClockReads, _lastFrames;
    private long _mark;
    private readonly object _windowLock = new();

    internal WorkerDrawSampler(bool enabled)
    {
        Enabled = enabled;
    }

    /// <summary>Off: no draw is timed and the report has no line. Not readonly: tests switch it.</summary>
    internal bool Enabled { get; set; }

    /// <summary>On by default; VITASHARP_WORKER_DRAW_BODY=0 turns it off.</summary>
    internal static bool EnabledByEnvironment() => Environment.GetEnvironmentVariable(EnvVars.WorkerDrawBody) != "0";

    /// <summary>The start of a draw on the worker (no clock read): true when it is one of the timed ones, which the caller
    /// then starts with <see cref="Restart"/> and ends with <see cref="EndDraw"/>.</summary>
    internal bool BeginDraw()
    {
        if (!Enabled)
        {
            return false;
        }

        _draws++;
        if (--_countdown != 0)
        {
            return false;
        }

        _countdown = Sample;
        return true;
    }

    /// <summary>A clock read that starts the next mark: the timed draw's start, then its phase marks' start
    /// (VulkanRenderer.ProfStart; the time between the two is the draw's "other").</summary>
    internal void Restart(long now)
    {
        _mark = now;
        _clockReads++;
    }

    /// <summary>The time since the previous mark was <paramref name="phase"/>.</summary>
    internal void Mark(VulkanRenderer.ProfPhase phase, long now)
    {
        _phaseTicks[(int)phase] += now - _mark;
        _mark = now;
        _clockReads++;
    }

    /// <summary>The end of a timed draw: <paramref name="drawTicks"/> is its whole time on the worker (fence waits left out).</summary>
    internal void EndDraw(long drawTicks)
    {
        _timedDraws++;
        _drawTicks += drawTicks;
        _clockReads++;
    }

    /// <summary>The report's line for the frames since the previous call (<paramref name="frames"/>: presented so far), null
    /// when off.</summary>
    internal string? Line(long frames, long ticksPerSecond)
    {
        if (!Enabled)
        {
            return null;
        }

        lock (_windowLock)
        {
            for (int i = 0; i < _phaseTicks.Length; i++)
            {
                long now = _phaseTicks[i];
                _windowTicks[i] = now - _lastPhaseTicks[i];
                _lastPhaseTicks[i] = now;
            }

            long draws = _draws, timed = _timedDraws, drawTicks = _drawTicks, reads = _clockReads;
            string line = Format(_windowTicks, draws - _lastDraws, timed - _lastTimedDraws, drawTicks - _lastDrawTicks, reads - _lastClockReads, frames - _lastFrames, ticksPerSecond);
            _lastDraws = draws;
            _lastTimedDraws = timed;
            _lastDrawTicks = drawTicks;
            _lastClockReads = reads;
            _lastFrames = frames;
            return line;
        }
    }

    /// <summary>A window's line: the steps per timed draw (the shared division of the developer line), the draws per frame,
    /// the worker's draw time per frame they make, and the clock reads a timed draw took (the measure's own cost). Pure.</summary>
    internal static string Format(ReadOnlySpan<long> phaseTicks, long draws, long timedDraws, long drawTicks, long clockReads, long frames, long ticksPerSecond)
    {
        double perFrame = draws / (double)Math.Max(frames, 1);
        string window = string.Create(CultureInfo.InvariantCulture, $"GPU worker, last {frames} frames, timed 1 in {Sample}, {perFrame:F0} draws/frame");
        if (timedDraws <= 0)
        {
            return $"PERF worker draw body ({window}): none timed";
        }

        double usPerDraw = drawTicks * 1e6 / ticksPerSecond / timedDraws;
        string body = VulkanRenderer.DrawBodySteps(phaseTicks, timedDraws, drawTicks, ticksPerSecond);
        return string.Create(CultureInfo.InvariantCulture,
            $"PERF worker draw body ({window}, us per draw): {body}; = {usPerDraw * perFrame / 1000:F3} ms/frame; {clockReads / (double)timedDraws:F1} clock reads per timed draw");
    }
}
