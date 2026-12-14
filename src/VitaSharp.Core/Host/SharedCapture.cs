using VitaSharp.Core.Util;

namespace VitaSharp.Core.Host;

/// <summary>One running host capture device, owned by a <see cref="SharedCapture"/>.</summary>
public interface IHostCapture
{
    /// <summary>Latest frame of the device (grey/empty until it delivers one).</summary>
    CameraFrameBuffer Frames { get; }

    /// <summary>A guest started a camera again: a capture that failed to start and waits to retry does so now.</summary>
    void RetryNow();

    /// <summary>Stops the device and releases everything it holds (graph, threads, windows). Never throws.</summary>
    Task StopAsync();
}

/// <summary>
/// Keeps one host capture for both Vita cameras. Games switch sensors by stopping one camera and starting the other
/// (Tearaway does it on every pause and menu); each switch used to close the webcam and reopen it, which takes over a
/// second on DirectShow and briefly needs two graphs. Here a started Vita camera leases the running capture; when the
/// last lease ends the capture keeps running for a while so the next start reuses it, then stops. A capture
/// in another mode replaces the idle one only after the old one has fully stopped (devices cannot be opened twice).
/// </summary>
public sealed class SharedCapture : IDisposable
{
    private readonly object _gate = new();
    private readonly TimeSpan _linger;
    private readonly TimeProvider _time;
    private IHostCapture? _capture;
    private object? _mode;
    private int _leases;
    private long _generation;
    private Task _lastStop = Task.CompletedTask;
    private bool _disposed;

    /// <param name="linger">How long an unused capture keeps running.</param>
    /// <param name="time">The clock the linger is measured on (tests pass a manual one); the system clock by default.</param>
    public SharedCapture(TimeSpan linger, TimeProvider? time = null)
    {
        _linger = linger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Number of captures created so far (tests, logs).</summary>
    public int Created { get; private set; }

    /// <summary>
    /// A stream on the capture for <paramref name="mode"/> (compared with Equals): the running one when it has the same
    /// mode or is still used by another stream, else a new one from <paramref name="create"/>, which receives the stop
    /// of the previous capture and must not open the device before that task completes. Null after Dispose.
    /// </summary>
    public ICameraStream? Acquire(object mode, Func<Task, IHostCapture> create, out bool reused)
    {
        reused = false;
        ICameraStream lease;
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_capture != null && _leases == 0 && !Equals(_mode, mode))
            {
                StopLocked();
            }

            if (_capture != null)
            {
                reused = true;
                _capture.RetryNow();
            }
            else
            {
                _capture = create(_lastStop);
                _mode = mode;
                Created++;
            }
            _leases++;
            _generation++; // cancels a pending linger stop
            lease = new Lease(this, _capture);
        }
        return lease;
    }

    /// <summary>Starts stopping the current capture; the caller holds <see cref="_gate"/>.</summary>
    private void StopLocked()
    {
        IHostCapture hostCapture = _capture!;
        _capture = null;
        _mode = null;
        _leases = 0;
        _generation++;
        Task prev = _lastStop;
        // stops are chained: a device is never opened while an earlier capture of it is still closing
        _lastStop = Task.Run(async () =>
        {
            try
            {
                await prev;
            }
            catch { }
            try
            {
                await hostCapture.StopAsync();
            }
            catch (Exception e)
            {
                Log.Warn($"Camera: stopping the host capture failed: {e.Message}");
            }
        });
    }

    private void Release(IHostCapture hostCapture)
    {
        long gen;
        lock (_gate)
        {
            if (_capture != hostCapture || _leases == 0)
            {
                return; // already replaced or stopped
            }

            if (--_leases > 0)
            {
                return;
            }

            gen = ++_generation;
        }
        if (_linger <= TimeSpan.Zero)
        {
            StopIfIdle(hostCapture, gen);
            return;
        }
        _ = Task.Delay(_linger, _time).ContinueWith(_ => StopIfIdle(hostCapture, gen), TaskScheduler.Default);
    }

    private void StopIfIdle(IHostCapture hostCapture, long gen)
    {
        lock (_gate)
        {
            if (_capture == hostCapture && _leases == 0 && _generation == gen)
            {
                StopLocked();
            }
        }
    }

    /// <summary>Waits (bounded) until every capture stopped so far has released its device.</summary>
    public bool WaitStopped(TimeSpan timeout)
    {
        Task t;
        lock (_gate)
        {
            t = _lastStop;
        }

        try
        {
            return t.Wait(timeout);
        }
        catch
        {
            return true;
        }
    }

    /// <summary>Stops the capture now (even with live streams) and waits a bounded time for the device to close.</summary>
    public void Dispose()
    {
        IHostCapture? hostCapture;
        Task prev;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            hostCapture = _capture;
            prev = _lastStop;
            if (hostCapture != null)
            {
                _capture = null;
                _mode = null;
                _leases = 0;
                _generation++;
            }
        }
        // stopped on this thread instead of queued to the thread pool, so a busy pool cannot delay it past the wait
        try
        {
            prev.Wait(TimeSpan.FromSeconds(3));
        }
        catch { }
        if (hostCapture == null)
        {
            return;
        }

        try
        {
            hostCapture.StopAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception e)
        {
            Log.Warn($"Camera: stopping the host capture failed: {e.Message}");
        }
    }

    private sealed class Lease(SharedCapture owner, IHostCapture capture) : ICameraStream
    {
        private int _disposed;
        public CameraFrameBuffer Frames => capture.Frames;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(capture);
            }
        }
    }
}
