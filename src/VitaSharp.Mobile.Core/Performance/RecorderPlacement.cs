using System.Diagnostics;
using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>
/// Gives the planner's masks to the host's threads: once a second the whole plan (<see cref="Apply"/>), and between two
/// steps the thread that records the GXM scenes as soon as it changes (<see cref="RecorderChanged"/>,
/// <c>VITASHARP_ANDROID_GXM_THREAD=big</c>). The system call is the caller's, so the order of the two is tested without
/// a phone.
/// <list type="bullet">
/// <item>A plan is worked out outside the lock and may name a recorder that is not the recorder any more: what counts is
/// <see cref="GpuSubmitterThread.Current"/> when the masks are given.</item>
/// <item>A thread that stops recording keeps the fast cores for <see cref="KeepMilliseconds"/>: a job system hands the
/// scenes from thread to thread many times a frame, and each hand-over would cost two system calls, the second of which
/// the next scene undoes. A thread moves at most twice in that time, however often it records (with at most
/// <see cref="MaxFormer"/> of them).</item>
/// <item>Then it goes where the plan has it as any other guest thread, which under
/// <see cref="PlacementPolicy.System"/> is every core for a busy one, not the slow cores.</item>
/// </list>
/// </summary>
/// <param name="planner">The planner of the plans given to <see cref="Apply"/>.</param>
/// <param name="setAffinity">sched_setaffinity(thread id, cores); false when the system refused or the thread ended.</param>
public sealed class RecorderPlacement(ThreadPlacementPlanner planner, Func<int, ulong, bool> setAffinity)
{
    /// <summary>How long a former recorder keeps the fast cores: three frames at 30 fps.</summary>
    internal const int KeepMilliseconds = 100;

    /// <summary>Former recorders kept at once; with more, the one that recorded the longest ago leaves.</summary>
    internal const int MaxFormer = 8;

    private struct FormerRecorder
    {
        public int Tid;
        public long Since;
    }

    /// <summary>The cores each thread has from here; also the lock of every change of them.</summary>
    private readonly Dictionary<int, ulong> _applied = new();
    private readonly FormerRecorder[] _former = new FormerRecorder[MaxFormer];
    private int _formerCount;
    private PlacementPlan _plan = PlacementPlan.None;

    /// <summary>After <see cref="ForgetAll"/>: the step that gives the masks again has not run yet.</summary>
    private bool _refreshPending;

    /// <summary>Threads given their cores since the last <see cref="ForgetAll"/>.</summary>
    private int _refreshThreads;

    private int _refreshes;
    private int _lastRefreshThreads;
    private bool _refreshUnreported;

    /// <summary>The cores given to a thread, or <paramref name="otherwise"/> when it has none from here.</summary>
    public ulong AppliedMask(int tid, ulong otherwise)
    {
        lock (_applied)
        {
            return _applied.GetValueOrDefault(tid, otherwise);
        }
    }

    /// <summary>The thread ended, or its id belongs to a new one.</summary>
    public void Forget(int tid)
    {
        lock (_applied)
        {
            _applied.Remove(tid);
            RemoveFormer(tid);
        }
    }

    /// <summary>The system may have undone every mask: the next step gives them all again.</summary>
    public void ForgetAll()
    {
        lock (_applied)
        {
            _applied.Clear();
            _refreshPending = true;
            _refreshThreads = 0;
        }
    }

    /// <summary>Steps that gave the masks again after <see cref="ForgetAll"/> (the log and the capture's "CPU
    /// placement").</summary>
    public int Refreshes
    {
        get
        {
            lock (_applied)
            {
                return _refreshes;
            }
        }
    }

    /// <summary>The threads the last of those steps gave their cores to.</summary>
    public int LastRefreshThreads
    {
        get
        {
            lock (_applied)
            {
                return _lastRefreshThreads;
            }
        }
    }

    /// <summary>True once after a step gave the masks again (for one log line): how many threads.</summary>
    public bool TakeRefresh(out int threads)
    {
        lock (_applied)
        {
            threads = _lastRefreshThreads;
            bool unreported = _refreshUnreported;
            _refreshUnreported = false;
            return unreported;
        }
    }

    /// <summary>One placement step.</summary>
    /// <param name="plan">The planner's last plan.</param>
    /// <param name="now">The host clock (a Stopwatch timestamp).</param>
    public void Apply(PlacementPlan plan, long now)
    {
        lock (_applied)
        {
            _plan = plan;
            int recorder = planner.GpuSubmitterOnFastCores ? GpuSubmitterThread.Current : 0;
            for (int i = _formerCount - 1; i >= 0; i--)
            {
                if (_former[i].Tid == recorder || IsOver(_former[i], now))
                {
                    RemoveFormerAt(i); // placed below
                }
            }

            foreach ((int tid, Placement placement) in plan.Placements)
            {
                if (tid != recorder && FormerIndex(tid) < 0)
                {
                    Place(tid, planner.MaskOf(tid == plan.RecorderTid ? plan.RecorderOtherwise : placement));
                }
            }

            // a recorder that is neither in the plan nor placed here ended (a loaded save state: no scene yet)
            if (recorder != 0 && (plan.Placements.ContainsKey(recorder) || _applied.ContainsKey(recorder)))
            {
                Place(recorder, planner.MaskOf(planner.GpuSubmitterPlacement(recorder)));
                if (plan.RecorderTid != 0 && plan.RecorderTid != recorder)
                {
                    GpuSubmitterThread.NoteLatePlan();
                }
            }

            if (_refreshPending)
            {
                _refreshPending = false;
                _refreshes++;
                _lastRefreshThreads = _refreshThreads;
                _refreshUnreported = true;
            }
        }
    }

    /// <summary>On the guest thread that began a scene after another thread did. No allocation.</summary>
    /// <param name="tid">The new recorder.</param>
    /// <param name="previous">The one before (0: none).</param>
    /// <param name="now">The host clock (a Stopwatch timestamp).</param>
    public void RecorderChanged(int tid, int previous, long now)
    {
        lock (_applied)
        {
            int recorder = GpuSubmitterThread.Current;
            // one without cores from here ended or was refused: nothing to take back
            if (previous != 0 && previous != recorder && _applied.ContainsKey(previous))
            {
                AddFormer(previous, now);
            }

            if (tid == recorder)
            {
                RemoveFormer(tid);
                if (!PlaceForScene(tid, planner.MaskOf(planner.GpuSubmitterPlacement(tid))))
                {
                    GpuSubmitterThread.MoveRefused();
                }
            }

            for (int i = _formerCount - 1; i >= 0; i--)
            {
                if (IsOver(_former[i], now))
                {
                    int former = _former[i].Tid;
                    RemoveFormerAt(i);
                    PlaceForScene(former, MaskOfFormer(former));
                }
            }
        }
    }

    private static bool IsOver(FormerRecorder former, long now)
    {
        return now - former.Since >= KeepMilliseconds * Stopwatch.Frequency / 1000;
    }

    /// <summary>Where the last plan has a thread that does not record any more.</summary>
    private ulong MaskOfFormer(int tid)
    {
        if (tid == _plan.RecorderTid)
        {
            return planner.MaskOf(_plan.RecorderOtherwise);
        }

        if (_plan.Placements.TryGetValue(tid, out Placement placement))
        {
            return planner.MaskOf(placement);
        }

        // it began after the last step
        return planner.MaskOf(planner.SpareFastCoresForGuests ? Placement.All : Placement.NotBig);
    }

    /// <summary>Gives a thread its cores unless it has them. False when the system refused.</summary>
    private bool Place(int tid, ulong mask)
    {
        if (mask == 0 || HasCores(tid, mask))
        {
            return true;
        }

        if (!setAffinity(tid, mask))
        {
            return false;
        }

        _applied[tid] = mask;
        if (_refreshPending)
        {
            _refreshThreads++;
        }

        return true;
    }

    /// <summary><see cref="Place"/> on the game's thread: what the call costs goes to the "PERF scene recorder" line.</summary>
    private bool PlaceForScene(int tid, ulong mask)
    {
        if (mask == 0 || HasCores(tid, mask))
        {
            return true;
        }

        long start = Stopwatch.GetTimestamp();
        bool placed = Place(tid, mask);
        GpuSubmitterThread.NoteMove(Stopwatch.GetTimestamp() - start);
        return placed;
    }

    private bool HasCores(int tid, ulong mask)
    {
        return _applied.TryGetValue(tid, out ulong had) && had == mask;
    }

    private void AddFormer(int tid, long now)
    {
        RemoveFormer(tid);
        if (_formerCount == MaxFormer)
        {
            int oldest = 0;
            for (int i = 1; i < _formerCount; i++)
            {
                if (_former[i].Since < _former[oldest].Since)
                {
                    oldest = i;
                }
            }

            int leaving = _former[oldest].Tid;
            RemoveFormerAt(oldest);
            PlaceForScene(leaving, MaskOfFormer(leaving));
        }

        _former[_formerCount].Tid = tid;
        _former[_formerCount].Since = now;
        _formerCount++;
    }

    private void RemoveFormer(int tid)
    {
        int index = FormerIndex(tid);
        if (index >= 0)
        {
            RemoveFormerAt(index);
        }
    }

    private void RemoveFormerAt(int index)
    {
        _formerCount--;
        _former[index] = _former[_formerCount];
    }

    private int FormerIndex(int tid)
    {
        for (int i = 0; i < _formerCount; i++)
        {
            if (_former[i].Tid == tid)
            {
                return i;
            }
        }

        return -1;
    }
}
