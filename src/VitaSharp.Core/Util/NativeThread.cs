using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// Maps OS thread ids to the emulator's thread names so per-thread CPU time (Process.Threads) can be attributed:
/// the PERF report names the guest threads, GPU worker and JIT workers that actually burn CPU.
/// The ids match ProcessThread.Id on each platform: GetCurrentThreadId on Windows, the kernel tid (gettid) on
/// Linux/Android, the 64-bit thread id (pthread_threadid_np) on macOS. OS-level thread names come from
/// Thread.Name, which .NET forwards to SetThreadDescription / pthread_setname_np itself.
/// </summary>
public static class NativeThread
{
    public static readonly ConcurrentDictionary<int, string> Names = new();

    // SYS_gettid differs per architecture
    private static readonly long s_gettidSyscall = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => 186,
        Architecture.Arm64 => 178,
        Architecture.X86 or Architecture.Arm => 224,
        _ => -1,
    };

    public static int CurrentId()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return (int)GetCurrentThreadId();
            }

            if ((OperatingSystem.IsLinux() || OperatingSystem.IsAndroid()) && s_gettidSyscall >= 0)
            {
                return (int)syscall(s_gettidSyscall);
            }

            if (OperatingSystem.IsMacOS() && pthread_threadid_np(0, out ulong tid) == 0)
            {
                return (int)tid;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return Environment.CurrentManagedThreadId;
    }

    private static readonly ConcurrentDictionary<int, long> s_registrations = new();
    private static long s_registrationCount;

    /// <summary>Which registration thread id <paramref name="id"/> is at: another number once a new thread registers with
    /// an ended thread's id, even under the same name. 0: never registered.</summary>
    internal static long Registration(int id) => s_registrations.GetValueOrDefault(id);

    /// <summary>Registers the calling thread's name, without a role.</summary>
    public static void Register(string name)
    {
        int id = CurrentId();
        Roles.TryRemove(id, out _); // an ended thread's, whose id this one has now
        Names[id] = name;
        s_registrations[id] = Interlocked.Increment(ref s_registrationCount);
    }

    /// <summary>The calling thread ends: its name goes, unless another thread took the id meanwhile and named it. The OS
    /// reuses an ended thread's id (Windows at once), and a name left behind went to the next host thread with that id:
    /// the PERF thread lines charged its CPU to a thread that no longer existed.</summary>
    public static void Unregister(string name)
    {
        Names.TryRemove(new KeyValuePair<int, string>(CurrentId(), name));
    }

    /// <summary>What an emulator thread does, for host-side thread placement (the Android app pins the hot ones to the
    /// fast cores: docs/android/README.md, "CPU cores and ADPF").</summary>
    public enum Role
    {
        Other, Guest, Gpu, JitWorker,
        /// <summary>Work nothing waits for right now (texture transcoding): never on a phone's fast cores.</summary>
        Background,
        /// <summary>The thread that runs the frame-boundary young collections (Util/GcPacer.cs): a workstation GC runs
        /// on the thread that starts it, so on a phone it belongs on the fast cores even while it sleeps.</summary>
        Gc,
        /// <summary>The thread of the renderer's presents (VITASHARP_PRESENT_THREAD): always in PERF clusters, however
        /// little it runs; the system places it.</summary>
        Present,
    }

    /// <summary>OS thread id to role, for the threads registered with <see cref="Register(string, Role)"/>. An
    /// ended thread's entry stays until a thread with the same id registers: users check that the thread still
    /// exists.</summary>
    public static readonly ConcurrentDictionary<int, Role> Roles = new();

    /// <summary>Registers the calling thread's name and role.</summary>
    public static void Register(string name, Role role)
    {
        int id = CurrentId();
        Roles[id] = role; // before the name: who goes through the names finds this thread's role
        Names[id] = name;
        s_registrations[id] = Interlocked.Increment(ref s_registrationCount);
        try
        {
            Registered?.Invoke(id, role);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // the host's placement hook (Android: timer slack, core pinning) failing must not stop the thread from
            // starting, but it is said once instead of being swallowed
            Log.WarnOnce($"thread-registered-{role}", $"thread placement for {name} ({role}) failed: {e.GetType().Name} {e.Message}");
        }
    }

    /// <summary>Raised on the registering thread itself (Android: per-thread timer slack, immediate placement).</summary>
    public static Action<int, Role>? Registered;

    private static bool s_noCycleTime = !OperatingSystem.IsWindows();
    /// <summary>CPU cycles the calling thread has consumed (Windows QueryThreadCycleTime; 0 elsewhere): the host CPU
    /// cost of a region without the time the thread was blocked (profiling).</summary>
    public static ulong CycleTime()
    {
        if (s_noCycleTime)
        {
            return 0;
        }

        try
        {
            return QueryThreadCycleTime(-2, out ulong c) ? c : 0;
        } // -2: GetCurrentThread() pseudo-handle
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            s_noCycleTime = true;
            return 0;
        }
    }

    [DllImport("kernel32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("libc", SetLastError = true)] private static extern long syscall(long number);
    [DllImport("libc")] private static extern int pthread_threadid_np(nint thread, out ulong id);
}
