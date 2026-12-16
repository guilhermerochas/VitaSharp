using VitaSharp.Core.Util;

namespace VitaSharp.Core.Memory;

/// <summary>
/// Which host threads work in another address space than the first process's ("away"). While none does,
/// <see cref="GuestMemory.Base"/> is the first space's for everyone and costs one plain read; a thread-static lookup is
/// four calls on Android (the runtime's emulated TLS), and <see cref="GuestMemory.Base"/> is read by every HLE access.
/// Before, the lookup was paid from the moment a second space existed, and the kernel process has one in every game,
/// with no thread of its own left after the boot.
/// <para>
/// No thread ever reads another's memory through this: a thread leaving the first space takes the shared answer away
/// before its own base changes, and gives it back after its base is the first space's again, so what a thread reads
/// follows its own program order; the threads that stayed get the same address from either path. A thread that ends
/// without coming back only leaves the lookup on.
/// </para>
/// </summary>
internal static unsafe class ThreadSpaces
{
    /// <summary>On only with <see cref="EnvVars.ThreadSpaces"/>=1: without it, a lookup per access from the second address
    /// space on.</summary>
    private static bool s_enabled = IdleSavings.AskedFor(Environment.GetEnvironmentVariable(EnvVars.ThreadSpaces));

    /// <summary>Whether the lookup is skipped while no thread is away (the "PERF measure keys" line; tests switch it).</summary>
    public static bool Enabled
    {
        get => s_enabled;
        set
        {
            lock (s_lock)
            {
                s_enabled = value;
                GuestMemory.s_everyThreadsBase = value && s_away == 0 ? s_primary : null; // null is right whatever the spaces
            }
        }
    }

    private static readonly object s_lock = new();
    private static byte* s_primary;
    private static int s_away;
    private static long s_departures;

    /// <summary>The guest memory the counts belong to: a thread counted in one that is gone is not taken from the next.</summary>
    private static int s_memory;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static int t_awayIn; // the guest memory this thread is counted away in, 0: it is not

    /// <summary>A guest memory starts: every thread works in its first space.</summary>
    public static void Begin(byte* primary) => Restart(primary);

    /// <summary>The guest memory is gone.</summary>
    public static void End() => Restart(null);

    private static void Restart(byte* primary)
    {
        lock (s_lock)
        {
            s_memory++;
            s_away = 0;
            s_departures = 0;
            s_primary = primary;
            GuestMemory.s_everyThreadsBase = primary;
        }
    }

    /// <summary>A second space exists (only matters with the switch off).</summary>
    public static void SpaceCreated()
    {
        if (s_enabled)
        {
            return;
        }

        lock (s_lock)
        {
            GuestMemory.s_everyThreadsBase = null;
        }
    }

    /// <summary>The calling thread works in the space at <paramref name="threadBase"/> from now on (null: the first one).</summary>
    public static void Set(byte* threadBase)
    {
        if (threadBase != null && threadBase != s_primary)
        {
            Leave();
            GuestMemory.t_base = threadBase;
        }
        else
        {
            GuestMemory.t_base = threadBase;
            Return();
        }
    }

    private static void Leave()
    {
        if (t_awayIn == s_memory)
        {
            return; // from one other space to another
        }

        lock (s_lock)
        {
            t_awayIn = s_memory;
            s_away++;
            s_departures++;
            GuestMemory.s_everyThreadsBase = null;
        }
    }

    private static void Return()
    {
        int memory = t_awayIn;
        if (memory == 0)
        {
            return;
        }

        t_awayIn = 0;
        lock (s_lock)
        {
            if (memory == s_memory && --s_away == 0 && s_enabled)
            {
                GuestMemory.s_everyThreadsBase = s_primary;
            }
        }
    }

    /// <summary>The "PERF address spaces" line (periodic log, F8): whether guest memory is read without a lookup now, and
    /// how many threads keep it from being so.</summary>
    public static string Line()
    {
        lock (s_lock)
        {
            string read = GuestMemory.s_everyThreadsBase != null ? "one read" : "a thread lookup";
            int spaces = GuestMemory.Instance?.Spaces.Length ?? 0;
            return $"PERF address spaces: {spaces}, threads working in another than the first {s_away} (gone there {s_departures} times); "
                + $"the base of a guest access costs {read} ({EnvVars.ThreadSpaces} {(s_enabled ? "on" : "off")})";
        }
    }
}
