namespace VitaSharp.Mobile.Core.Storage;

/// <summary>
/// The game process's side of "one game per process": which game screen owns the process, and whether it is leaving.
/// A screen that Android creates here while another one's game lives or is being saved is refused: it starts no emulator
/// (the process has one guest memory and one GPU driver) and does not end the process; its game is asked for again in a
/// new one. Used from the main thread only.
/// </summary>
public sealed class GameProcessLife
{
    private object? _owner;

    /// <summary>The owner left: this process only saves and ends.</summary>
    public bool Leaving { get; private set; }

    /// <summary>A game screen was created. False: refused.</summary>
    public bool Enter(object screen)
    {
        if (Leaving || (_owner != null && _owner != screen))
        {
            return false;
        }

        _owner = screen;
        return true;
    }

    /// <summary>Whether <paramref name="screen"/> may start a session now: it owns the process and has not left.</summary>
    public bool Runs(object screen) => _owner == screen && !Leaving;

    /// <summary>The screen leaves the game. True the first time (the marker is written then), false for a refused one.</summary>
    public bool Leave(object screen)
    {
        if (!Runs(screen))
        {
            return false;
        }

        Leaving = true;
        return true;
    }

    /// <summary>The screen was destroyed. True: the process ends with it. False for a refused screen and for one Android
    /// will create again (the process stays and takes it).</summary>
    public bool Destroyed(object screen)
    {
        if (_owner != screen)
        {
            return false;
        }

        if (!Leaving)
        {
            _owner = null;
        }

        return Leaving;
    }
}
