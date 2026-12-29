using VitaSharp.Core;

namespace VitaSharp.Mobile.Core.Performance;

/// <summary>
/// The threads' masks after the game goes on from a pause (the pause menu, or the app sent to the background by another
/// app in front). Android moves a background process's threads to the background cpuset and back to top-app when it
/// returns (libprocessgroup task profiles); on attach, the kernel's cpuset code sets every thread's allowed cores to the
/// cpuset's (cpuset_attach -> set_cpus_allowed_ptr), and kernels without the "user requested affinity"
/// (user_cpus_ptr, Linux 6.2) do not give back the mask sched_setaffinity asked for. <see cref="RecorderPlacement"/>
/// still believes the threads have their cores and would never call the system again; so on every resume it forgets
/// them (<see cref="RecorderPlacement.ForgetAll"/>) and the next placement step gives them all again.
/// </summary>
public sealed class PlacementAfterResume : IDisposable
{
    private readonly RecorderPlacement _placement;
    private int _disposed;

    private PlacementAfterResume(RecorderPlacement placement)
    {
        _placement = placement;
        EmulationPause.Changed += OnPauseChanged;
    }

    /// <summary>Starts watching the resumes when the planner places threads at all (a phone with one kind of core does
    /// not pin anything); null otherwise. The caller disposes it with the session.</summary>
    public static PlacementAfterResume? Watch(ThreadPlacementPlanner planner, RecorderPlacement placement)
    {
        ArgumentNullException.ThrowIfNull(planner);
        ArgumentNullException.ThrowIfNull(placement);
        if (!planner.CanPlace || !planner.GpuSubmitterOnFastCores)
        {
            return null;
        }

        return new PlacementAfterResume(placement);
    }

    private void OnPauseChanged(bool paused)
    {
        if (!paused)
        {
            _placement.ForgetAll();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            EmulationPause.Changed -= OnPauseChanged;
        }
    }
}
