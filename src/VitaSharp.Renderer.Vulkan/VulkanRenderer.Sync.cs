using Silk.NET.Vulkan;
using System.Diagnostics;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// GPU→CPU synchronisation: when submitted frames are retired (their fence waited on and their results published
/// into guest memory), and the PERF sync counters that show how long the GPU worker was blocked doing so.
/// <para>
/// Results (render-target writebacks, visibility results, deferred notifications) are published as soon as the GPU
/// finished the frame: <see cref="PollRetire"/> checks the fences without waiting at scene starts and presents, and
/// <see cref="Idle"/> waits for them only while no other work is queued. Every sync point the guest can wait on is a
/// deferred signal (<see cref="DeferSignal"/>), so it still fires only after all earlier results are in memory.
/// </para>
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    private GpuQueue? _queue;

    public void Attach(GpuQueue queue) => _queue = queue;

    /// <summary>Why a frame is retired (fence wait + publication of its results).</summary>
    private enum RetireCause
    {
        Slot, Idle, Present, Finish, Older, Dispose, Poll, Memory
    }

    private const int RetireCauses = 8;
    private readonly long[] _retireCount = new long[RetireCauses];
    private readonly long[] _retireBlocked = new long[RetireCauses];   // retirements whose fence had not signalled yet
    private readonly long[] _retireWaitTicks = new long[RetireCauses];
    private long _idleWaitTicks, _idleYields;
    private long _wbCount, _wbBytes, _wbTicks;
    /// <summary>Bytes copied into upload rings (geometry, uniforms, textures).</summary>
    private long _uploadBytes, _statOverflowBytes, _statOverflowChunks;
    /// <summary>Work counters (PERF sync line): deterministic for a replayed GPU dump, so a change that cuts per-draw
    /// work shows here before it is timed on a phone.</summary>
    private long _statDraws, _statPipelineBinds, _statSets, _statDescWrites, _workFrames;

    private static readonly bool s_traceSync = Environment.GetEnvironmentVariable(EnvVars.TraceSync) == "1";
    private (RetireCause Cause, double Ms)? _longWait;

    /// <summary>Waits for the frame's fence, counting the time spent blocked.</summary>
    private void WaitFrameFence(Frame f, RetireCause cause)
    {
        int c = (int)cause;
        _retireCount[c]++;
        if (_vk.GetFenceStatus(_dev, f.Fence) == Result.Success)
        {
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        if (_vk.WaitForFences(_dev, 1, in f.Fence, true, ulong.MaxValue) == Result.ErrorDeviceLost)
        {
            _deviceLost = true;
            ReportDeviceLost("vkWaitForFences");
        }
        FrameLedger.AddSince(FrameLedger.Cat.FenceWait, t0);
        _retireBlocked[c]++;
        long dt = Stopwatch.GetTimestamp() - t0;
        _retireWaitTicks[c] += dt;
        if (s_traceSync && Ms(dt) >= 20)
        {
            _longWait = (cause, Ms(dt));
        }

        if (s_syncCallers)
        {
            NoteBlockedCaller(cause, dt);
        }
    }

    /// <summary>VITASHARP_SYNC_CALLERS=1: every blocking fence wait is attributed to its callers (3 frames of the stack),
    /// summed in the PERF sync line: which code makes the GPU worker wait for the GPU.</summary>
    private static readonly bool s_syncCallers = Environment.GetEnvironmentVariable(EnvVars.SyncCallers) == "1";
    private readonly Dictionary<string, (long Count, long Ticks)> _blockedCallers = new();

    private void NoteBlockedCaller(RetireCause cause, long ticks)
    {
        IEnumerable<string> names = new StackTrace(2, false).GetFrames().Select(f => DiagnosticMethodInfo.Create(f)?.Name ?? "?")
            .Where(n => n is not ("RetireFrame" or "WaitFrameFence")).Take(3);
        string key = $"{cause}:{string.Join("<", names)}";
        (long n, long t) = _blockedCallers.GetValueOrDefault(key);
        _blockedCallers[key] = (n + 1, t + ticks);
    }

    private string BlockedCallersReport() => !s_syncCallers || _blockedCallers.Count == 0 ? "" :
        "; blocked by " + string.Join(", ", _blockedCallers.OrderByDescending(kv => kv.Value.Ticks).Take(8)
            .Select(kv => $"{kv.Key} {kv.Value.Count}x {Ms(kv.Value.Ticks):F0} ms"));

    /// <summary>The oldest submitted frame that has not been retired (frames retire in submission order).</summary>
    private Frame? OldestInFlight()
    {
        Frame? oldest = null;
        foreach (Frame f in _frames)
        {
            if (f.Submitted && !f.Retired && (oldest == null || f.SubmitSeq < oldest.SubmitSeq))
            {
                oldest = f;
            }
        }

        return oldest;
    }

    private bool InFlightResults()
    {
        foreach (Frame f in _frames)
        {
            if (f.Submitted && !f.Retired && (HasPendingResults(f) || f.Picture is { Pending: true }))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Publishes the results of every frame the GPU has already finished, oldest first, without waiting.</summary>
    private void PollRetire()
    {
        while (OldestInFlight() is { } f && _vk.GetFenceStatus(_dev, f.Fence) == Result.Success)
        {
            RetireFrame(f, RetireCause.Poll);
        }
    }

    /// <summary>
    /// The queue ran empty: submit what is recorded when the guest may be waiting for it, then publish finished
    /// frames. While results are still on the GPU the worker waits for them in 1 ms slices and returns as soon as new
    /// work is queued, so that work is recorded and reaches the GPU instead of queueing behind the fence (the guest
    /// keeps producing the next frame while the GPU renders this one).
    /// </summary>
    public void Idle()
    {
        if (DroppedAfterDeviceLost())
        {
            return;
        }

        RunOverdueDeferredPresents(); // VulkanRenderer.DeferredPresent.cs
        if (VitaSharp.Core.EmulationPause.IsPaused)
        {
            PresentWhilePaused();
        }
        else if (_splashPixels != null || _splashRt != null)
        {
            PresentBootSplash(); // VulkanRenderer.BootSplash.cs
        }
        else
        {
            ShowWhileIdle(); // the display's scanout of a CPU framebuffer, overlay changes (VulkanRenderer.Scanout.cs)
        }
        // keep latency low when the guest stops producing work (loading screens etc.)
        bool resultsRecorded = F.Recording && HasPendingResults(F);
        if (F.Recording && (!_inScene || resultsRecorded) && (_drawsSinceSubmit > 0 || resultsRecorded))
        {
            if (s_traceVis)
            {
                Log.Info($"[vis] idle submit inScene={_inScene} rt=0x{_renderTarget?.Address ?? 0:X8} present={_presentCount} draws={_drawSerial}");
            }

            SubmitFrame(false, 0);
            _drawsSinceSubmit = 0;
        }
        PollRetire();
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            while (InFlightResults())
            {
                if (_queue is { Pending: > 0 })
                {
                    _idleYields++;
                    return;
                }
                Frame f = OldestInFlight()!;
                Result r = _vk.WaitForFences(_dev, 1, in f.Fence, true, 1_000_000);
                if (r == Result.Success)
                {
                    RetireFrame(f, RetireCause.Idle);
                }
                else if (r == Result.ErrorDeviceLost)
                {
                    _deviceLost = true;
                    ReportDeviceLost("vkWaitForFences (idle)");
                    return;
                }
                else if (Ms(Stopwatch.GetTimestamp() - t0) > 50)
                {
                    return; // the queue loop calls again (and can stop)
                }
            }
        }
        finally
        {
            _idleWaitTicks += Stopwatch.GetTimestamp() - t0;
        }
    }

    /// <summary>
    /// A frame was just submitted with a present: publish what has finished. A flipped frame's results must be in
    /// memory by the next flip at the latest (games read luminance and picking buffers a frame later without
    /// waiting); sync points after the flip are deferred signals and wait for them anyway.
    /// </summary>
    private void RetireFlippedFrame()
    {
        PollRetire();
        if (_flipSeq is long seq)
        {
            while (OldestInFlight() is { } f && f.SubmitSeq <= seq)
            {
                RetireFrame(f, RetireCause.Present);
            }
        }

        Frame just = _frames[(_frameIndex + s_framesInFlight - 1) % s_framesInFlight];
        _flipSeq = just.Submitted && !just.Retired && HasPendingResults(just) ? just.SubmitSeq : null;
    }

    private long? _flipSeq;

    private string SyncReport()
    {
        double frames = Math.Max(1, _presentCount);
        var sb = new System.Text.StringBuilder("PERF sync: blocking fence waits (blocked/retired, ms)");
        long total = 0;
        for (int i = 0; i < RetireCauses; i++)
        {
            total += _retireWaitTicks[i];
            if (_retireCount[i] == 0)
            {
                continue;
            }

            sb.Append($" {(RetireCause)i} {_retireBlocked[i]}/{_retireCount[i]} {Ms(_retireWaitTicks[i]):F0};");
        }
        sb.Append($" total {Ms(total) / frames:F3} ms/frame; idle (queue empty) {Ms(_idleWaitTicks) / frames:F3} ms/frame, {_idleYields} yields to new work;");
        sb.Append($" {_submitSeq / frames:F2} submits/frame; writebacks {_wbCount / frames:F2}/frame ({_wbBytes / frames / 1024:F0} KB/frame, {Ms(_wbTicks) / frames:F3} ms/frame, program stores {_storeWbBytes / frames / 1024:F0} KB/frame); uploads {_uploadBytes / frames / 1024:F0} KB/frame; uniform blocks bound in the heap {_statUniformInHeap / frames:F0}/frame, copied {_statUniformCopied / frames:F0}/frame");
        double wf = Math.Max(1, _workFrames); // presents of this renderer (a replay starts at the recorded present number)
        sb.Append($"; work per frame ({_workFrames} frames): {_statDraws / wf:F0} draws, {_statPipelineBinds / wf:F0} pipeline binds, {_statSetBinds / wf:F0} descriptor binds, {_statVertexBinds / wf:F0} vertex and {_statIndexBinds / wf:F0} index buffer binds, {_statPushes / wf:F0} push constants, {_statSets / wf:F0} descriptor sets, {_statDescWrites / wf:F0} descriptor writes, {_uploadBytes / wf / 1024:F0} KB uploaded ({_statOverflowBytes / wf / 1024:F0} KB/frame past the ring, {_statOverflowChunks} overflow buffers, {_statOverflowChunks / wf:F2}/frame, ring {s_ringSize >> 20} MB); held-scene geometry {_statSnapshotUploadBytes / wf / 1024:F0} KB/frame uploaded, {_statSnapshotReusedBytes / wf / 1024:F0} KB/frame bound from a range uploaded earlier in the frame (snapshot slots {(s_snapshotSlots ? "on" : "off")});one-sample fetch draws {_statSingleFetchDraws + _statFetchPassMerged} ({_statFetchPassMerged} in an open fetch pass), pixel-interlock draws {_statInterlockDraws} ({_statMsInterlockDraws} multisampled, sample interlock)");
        sb.Append($"; uniform blocks {_statUniformBytes / wf / 1024:F0} KB/frame, guest memory into the CDRAM mirror {_statMirrorCopyBytes / wf / 1024:F0} KB/frame");
        sb.Append($"; indices rewritten for a zero vertex offset in {_statIndexRewrites} draws");
        sb.Append(RangeCacheReport());
        sb.Append(TexSetReuseReport());
        sb.Append(TextureSetsWrittenReport(_statTexSetsWritten, wf, _texSetPersist));
        sb.Append(KeptTexSetReport());
        sb.Append(BlockedCallersReport());
        sb.Append(PresentCallReport());
        sb.Append(RetireWatchReport());
        return sb.ToString();
    }
}
