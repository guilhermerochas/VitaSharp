using VitaSharp.Core.Util;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>
/// Gives the planner's masks to the host's threads: once a second the whole plan (<see cref="Apply"/>), and between two
/// steps the thread that records the GXM scenes as soon as it changes (<see cref="RecorderChanged"/>,
/// <c>VITASHARP_ANDROID_GXM_THREAD=big</c>). The system call is the caller's, so the order of the two is tested without
/// a phone.
/// </summary>
/// <param name="planner">The planner of the plans given to <see cref="Apply"/>.</param>
/// <param name="setAffinity">sched_setaffinity(thread id, cores); false when the system refused or the thread ended.</param>
public sealed class RecorderPlacement(ThreadPlacementPlanner planner, Func<int, ulong, bool> setAffinity)
{
    /// <summary>The cores each thread has from here; also the lock of every change of them.</summary>
    private readonly Dictionary<int, ulong> _applied = new();
    private int _mainTid;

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
        }
    }

    /// <summary>The system may have undone every mask: the next step gives them all again.</summary>
    public void ForgetAll()
    {
        lock (_applied)
        {
            _applied.Clear();
        }
    }

    /// <summary>One placement step.</summary>
    /// <param name="plan">The planner's last plan.</param>
    /// <param name="now">The host clock (a Stopwatch timestamp).</param>
    public void Apply(PlacementPlan plan, long now)
    {
        lock (_applied)
        {
            _mainTid = plan.MainTid;
            foreach ((int tid, Placement placement) in plan.Placements)
            {
                ulong mask = planner.MaskOf(placement);
                if (mask == 0 || (_applied.TryGetValue(tid, out ulong had) && had == mask))
                {
                    continue;
                }

                if (setAffinity(tid, mask))
                {
                    _applied[tid] = mask;
                }
            }
        }
    }

    /// <summary>On the guest thread that began a scene after another thread did.</summary>
    /// <param name="tid">The new recorder.</param>
    /// <param name="previous">The one before (0: none).</param>
    /// <param name="now">The host clock (a Stopwatch timestamp).</param>
    public void RecorderChanged(int tid, int previous, long now)
    {
        ulong fast = planner.MaskOf(planner.GpuSubmitterPlacement(tid));
        ulong other = planner.MaskOf(planner.SpareFastCoresForGuests ? Placement.All : Placement.NotBig);
        lock (_applied)
        {
            if (setAffinity(tid, fast))
            {
                _applied[tid] = fast;
            }
            else
            {
                GpuSubmitterThread.MoveRefused();
            }

            if (previous != 0 && previous != _mainTid && setAffinity(previous, other))
            {
                _applied[previous] = other;
            }
        }
    }
}
