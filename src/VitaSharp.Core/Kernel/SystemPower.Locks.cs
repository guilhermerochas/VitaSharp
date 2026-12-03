using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// The power locks (ScePower 3.74, study only: the main thread at 0x81001C4C waits for the event that says no lock is
/// held before any standby): they hold the standby, never the display. A standby asked for meanwhile happens once the
/// last lock is released; a process that ends releases its own. Here the player may turn the display on while it waits,
/// which the console does not let him: the standby is then dropped instead of catching him in the middle of something.
/// </summary>
public sealed partial class SystemPower
{
    private readonly Dictionary<Emulator, int> _locks = [];
    private bool _standbyWaits;

    /// <summary>The power locks <paramref name="process"/> holds now.</summary>
    internal void SetLocks(Emulator process, int count)
    {
        lock (_lock)
        {
            if (count == 0)
            {
                _locks.Remove(process);
            }
            else
            {
                _locks[process] = count;
            }
        }
    }

    /// <summary>A state load: what was asked for before it no longer counts.</summary>
    internal void CancelWaitingStandby()
    {
        lock (_lock)
        {
            _standbyWaits = false;
        }
    }

    /// <summary>With a lock held, notes the standby for later (the caller holds the lock).</summary>
    private bool WaitsForLocks()
    {
        if (_locks.Count == 0)
        {
            _standbyWaits = false;
            return false;
        }

        if (!_standbyWaits)
        {
            Log.Info($"[power] standby waits for the power locks of {LockHolders()}");
        }

        _standbyWaits = true;
        return true;
    }

    /// <summary>The standby that waited, once no lock is held. On the button thread: the last release may come from a
    /// process that is ending.</summary>
    private void ResumeWaitingStandby()
    {
        bool now;
        lock (_lock)
        {
            now = _standbyWaits && _locks.Count == 0;
        }

        if (now)
        {
            Suspend();
        }
    }

    private string LockHolders() => string.Join(", ", _locks.Select(held => $"{held.Key.Describe()} x{held.Value}"));

    private string LockLine()
    {
        lock (_lock)
        {
            return _locks.Count == 0 ? "" : $"; standby {(_standbyWaits ? "waits for" : "held by")} the power locks of {LockHolders()}";
        }
    }
}
