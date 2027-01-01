using System.Collections.Concurrent;
using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Gpu;

/// <summary>
/// Who runs the backend's prefetch (<see cref="IGpuBackend.Prefetch"/>: the Vulkan renderer predicts the shaders and the
/// pipeline of a submitted draw and hands their compilation to its shader workers). It used to run on the submitting
/// (game) thread for every command, before the command was queued: on FIFA 13's render thread (Android, 11/12) that is
/// ~560 draws a frame of hint keys, dictionary lookups and a pipeline signature, part of the ~4.8 ms "body of the draws".
/// Almost all of them repeat a combination of programs, texture formats and state asked before and start nothing. On
/// the phone (<see cref="GpuWorkerDefaults.PrefetchOnWorker"/>) the game's thread prefetches only the first draw of each combination
/// (<see cref="PrefetchRequests"/>), right at its submission: its compilation starts even while the GPU thread is held in
/// a present or a shader wait. The repeated draws go to a second queue and the GPU worker prefetches them: in its waits (a
/// display release hold, a scene gate, a sync object), where it sits idle ~6.5 ms a frame on the phone, and at the latest
/// when it takes each command, before running it. The prefetch only starts compilation early and never changes what is
/// drawn. A BeginScene is prefetched on both sides: each predicts the render target of its own draws from it. Every
/// other command is prefetched once, and each side keeps the submission order.
/// </summary>
public sealed partial class GpuQueue
{
    private volatile bool _prefetchOnWorker = GpuWorkerDefaults.PrefetchOnWorker(GpuWorkerDefaults.Phone);

    /// <summary>The GPU worker runs the prefetch of the submitted commands (tests switch it).</summary>
    internal bool PrefetchOnWorker
    {
        get => _prefetchOnWorker;
        set => _prefetchOnWorker = value;
    }

    /// <summary>What every queue starts with (<see cref="SkipSettledPrefetches"/>): on on the phone only.</summary>
    internal static readonly bool s_skipSettledKey = PhoneDefaults.Phone;

    private volatile bool _skipSettledPrefetches = s_skipSettledKey;

    /// <summary>Worker mode: the repeats of a combination that is settled (<see cref="PrefetchRequests.Settle"/>) are not
    /// handed to the worker (tests switch it).</summary>
    internal bool SkipSettledPrefetches
    {
        get => _skipSettledPrefetches;
        set => _skipSettledPrefetches = value;
    }

    private static long s_settledSkips;

    /// <summary>Repeated draws not prefetched again so far.</summary>
    internal static long SettledSkips => Interlocked.Read(ref s_settledSkips);

    /// <summary>Commands left for the worker to prefetch, in submission order (worker mode).</summary>
    private readonly ConcurrentQueue<PendingPrefetch> _prefetchPending = new();

    /// <summary>A command for the worker to prefetch and, of a draw, its mark (0: none).</summary>
    private readonly record struct PendingPrefetch(GpuCommand Command, ulong Key);

    /// <summary>One in this many prefetches on a game thread is timed (the count is exact; the time is scaled).</summary>
    private const int GuestPrefetchSample = 8;

    /// <summary>The draws already asked of the current backend; a new backend starts with an empty one
    /// (<see cref="InstallBackend"/>).</summary>
    private volatile PrefetchRequests _prefetchRequests = new();

    /// <summary>The submitted draws' scene (<see cref="PrefetchRequests.SceneKey"/>); submitting thread(s): a stale value
    /// only mispredicts, as the renderer's.</summary>
    private ulong _prefetchSceneKey;

    /// <summary>The calling thread is the GPU worker (a backend keeps apart what it predicts for each side).</summary>
    public bool OnWorkerThread => Thread.CurrentThread == _worker;

    private static long s_prefetchSubmissions;
    private static long s_guestPrefetches, s_guestPrefetchTicks, s_workerPrefetches, s_workerPrefetchTicks;
    private static volatile bool s_prefetchWorkerMode;

    /// <summary>Submit: the prefetch of <paramref name="cmd"/>, on this thread or handed to the worker.</summary>
    private void PrefetchSubmitted(GpuCommand cmd)
    {
        bool onWorker = _prefetchOnWorker;
        s_prefetchWorkerMode = onWorker;
        PrefetchRequests requests = _prefetchRequests; // before the backend: a swap in between loses a mark, no request
        if (Backend is not { } backend)
        {
            return;
        }

        // the sample covers the whole step, with the marks and the hand-over to the worker
        long t0 = Interlocked.Increment(ref s_prefetchSubmissions) % GuestPrefetchSample == 0 ? Stopwatch.GetTimestamp() : 0;
        if (!onWorker)
        {
            PrefetchHere(backend, cmd);
        }
        else if (cmd is DrawCommand draw && PrefetchRequests.TryKey(draw, _prefetchSceneKey, out ulong key))
        {
            switch (requests.Ask(key))
            {
                case PrefetchRequests.Answer.New:
                    PrefetchHere(backend, cmd);
                    break;
                case PrefetchRequests.Answer.Settled when _skipSettledPrefetches:
                    Interlocked.Increment(ref s_settledSkips);
                    break;
                default:
                    _prefetchPending.Enqueue(new PendingPrefetch(cmd, key));
                    GcRefWrites.NoteStore(GcRefWrites.Site.Prefetch);
                    break;
            }
        }
        else
        {
            if (cmd is BeginSceneCommand scene)
            {
                _prefetchSceneKey = PrefetchRequests.SceneKey(scene);
                PrefetchHere(backend, cmd);
            }

            // before the command is queued: the worker drains this queue when it takes the command
            _prefetchPending.Enqueue(new PendingPrefetch(cmd, 0));
            GcRefWrites.NoteStore(GcRefWrites.Site.Prefetch);
        }

        if (t0 != 0)
        {
            Interlocked.Add(ref s_guestPrefetchTicks, (Stopwatch.GetTimestamp() - t0) * GuestPrefetchSample);
        }
    }

    private static void PrefetchHere(IGpuBackend backend, GpuCommand cmd)
    {
        Interlocked.Increment(ref s_guestPrefetches);
        try
        {
            backend.Prefetch(cmd);
        }
        catch (Exception e)
        {
            Log.WarnOnce("gpu-prefetch", $"GPU backend prefetch failed: {e}");
        }
    }

    /// <summary>Worker: prefetches every command handed over so far, oldest first. Called between commands (before the
    /// command it took runs) and in its waits.</summary>
    private void RunPendingPrefetches()
    {
        if (_prefetchPending.IsEmpty || Thread.CurrentThread != _worker)
        {
            return;
        }

        long t0 = Stopwatch.GetTimestamp();
        long count = 0;
        lock (_backendLock)
        {
            IGpuBackend? backend = Backend;
            PrefetchRequests requests = _prefetchRequests; // the backend's own (InstallBackend holds the lock for both)
            while (_prefetchPending.TryDequeue(out PendingPrefetch pending))
            {
                if (backend == null)
                {
                    continue; // detached: nothing to prepare for
                }

                count++;
                try
                {
                    // nothing pending before it: this prefetch saw every module published; nothing after it: it started
                    // nothing. Only then is there nothing left for the draw's repeats to pull forward
                    bool idle = _skipSettledPrefetches && pending.Key != 0 && !backend.PrefetchPending;
                    backend.Prefetch(pending.Command);
                    if (idle && !backend.PrefetchPending)
                    {
                        requests.Settle(pending.Key);
                    }
                }
                catch (Exception e)
                {
                    Log.WarnOnce("gpu-prefetch", $"GPU backend prefetch failed: {e}");
                }
            }
        }

        Interlocked.Add(ref s_workerPrefetches, count);
        Interlocked.Add(ref s_workerPrefetchTicks, Stopwatch.GetTimestamp() - t0);
    }

    /// <summary>The PERF prefetch line (log and F8 report): calls and time per frame on the game's threads and on the GPU
    /// worker.</summary>
    internal static string PrefetchText(long frames)
    {
        double perFrame = 1.0 / Math.Max(frames, 1);
        double toMs = 1000.0 / Stopwatch.Frequency * perFrame;
        string mode = s_prefetchWorkerMode ? "repeated draws on the GPU worker" : "every command on the game's threads";
        return $"PERF prefetch (shaders and pipelines of submitted commands): on the game's threads {Interlocked.Read(ref s_guestPrefetchTicks) * toMs:F3} ms/frame " +
            $"({Interlocked.Read(ref s_guestPrefetches) * perFrame:F0} calls/frame, timed 1 in {GuestPrefetchSample}), on the GPU worker {Interlocked.Read(ref s_workerPrefetchTicks) * toMs:F3} ms/frame " +
            $"({Interlocked.Read(ref s_workerPrefetches) * perFrame:F0} calls/frame) ({mode}); repeats skipped {SettledSkips * perFrame:F0}/frame (settled repeats skipped: {(s_skipSettledKey ? "on" : "off")})";
    }
}
