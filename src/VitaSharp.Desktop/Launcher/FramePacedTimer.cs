using Avalonia.Threading;

namespace VitaSharp.Desktop.Launcher;

/// <summary>
/// A UI poll (controller state, live previews) that ticks at most once per <c>interval</c> and never before the work its
/// previous tick caused (the layout and render passes its invalidations queued) has run. A plain
/// <see cref="DispatcherTimer"/> re-arms as soon as its tick returns: when the frame that tick invalidated takes longer
/// than the interval to draw (a loaded machine, software rendering), the timer is due again by the time the frame is
/// done, so the dispatcher queue never empties. On a window that only starves input; on the headless platform
/// (<c>ui-render</c>, the launcher tests) <see cref="Dispatcher.RunJobs()"/> never returns. Here each tick stops the
/// timer and re-arms it from a <see cref="DispatcherPriority.Background"/> job, which runs only after every
/// higher-priority job (layout, render, input) the tick queued.
/// </summary>
sealed class FramePacedTimer
{
    readonly DispatcherTimer _timer;
    readonly Action _tick;
    bool _enabled;
    bool _rearmQueued;

    /// <summary>A stopped timer; <see cref="Start"/> begins the polling.</summary>
    public FramePacedTimer(TimeSpan interval, DispatcherPriority priority, Action tick)
    {
        _tick = tick;
        _timer = new DispatcherTimer(priority) { Interval = interval };
        _timer.Tick += (_, _) => OnTick();
    }

    /// <summary>Whether the poll is on.</summary>
    public bool IsEnabled => _enabled;

    public void Start()
    {
        _enabled = true;
        if (!_rearmQueued)
        {
            _timer.Start();
        }
    }

    public void Stop()
    {
        _enabled = false;
        _timer.Stop();
    }

    void OnTick()
    {
        _timer.Stop();
        try
        {
            _tick();
        }
        finally
        {
            if (_enabled && !_rearmQueued)
            {
                _rearmQueued = true;
                Dispatcher.UIThread.Post(Rearm, DispatcherPriority.Background);
            }
        }
    }

    void Rearm()
    {
        _rearmQueued = false;
        if (_enabled)
        {
            _timer.Start();
        }
    }
}
