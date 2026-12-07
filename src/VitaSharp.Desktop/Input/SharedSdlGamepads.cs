using VitaSharp.Core.Util;

namespace VitaSharp.Desktop.Input;

/// <summary>
/// The one <see cref="SdlGamepads"/> of the launcher process, shared by every view that reads controllers (the home
/// screen's navigation, the Controls page). SDL's joystick subsystem is global to the process: two backends meant two
/// "SDL input" threads calling SDL_JoystickUpdate / SDL_NumJoysticks on the same device list, and on macOS (where the
/// device detection runs on the run loop of the thread that initialised it) that freed a device twice and aborted the
/// launcher (CI run 47671128202). Windows, Linux and macOS use this same code.
/// <para>The backend is created by the first <see cref="Acquire"/> and closed by the <see cref="Release"/> that brings the
/// use count back to zero; the next <see cref="Acquire"/> opens a new one. The game process keeps its own backend
/// (<see cref="HostInput"/>): it is a different process.</para>
/// </summary>
public static class SharedSdlGamepads
{
    static readonly object s_lock = new();
    static SdlGamepads? s_pads;
    static int s_users;

    /// <summary>Views holding the shared backend right now.</summary>
    public static int Users
    {
        get
        {
            lock (s_lock)
            {
                return s_users;
            }
        }
    }

    /// <summary>The shared backend, opened on first use; every call needs one <see cref="Release"/>.</summary>
    /// <param name="dataRoot">Data folder searched for gamecontrollerdb.txt when the backend is opened.</param>
    public static SdlGamepads Acquire(string? dataRoot)
    {
        lock (s_lock)
        {
            if (s_pads == null || s_pads.IsDisposed)
            {
                s_pads = new SdlGamepads(dataRoot);
                s_users = 0;
            }
            s_users++;
            Log.Info($"Input: SDL controller backend in use by {s_users} launcher view(s), {SdlGamepads.LiveInstances} SDL input thread(s) alive");
            return s_pads;
        }
    }

    /// <summary>Gives back one use of <paramref name="pads"/>; the last one closes the backend.</summary>
    public static void Release(SdlGamepads pads)
    {
        lock (s_lock)
        {
            if (!ReferenceEquals(pads, s_pads) || s_users == 0)
            {
                return;
            }

            s_users--;
            if (s_users == 0)
            {
                s_pads = null;
                pads.Dispose();
            }
        }
    }
}
