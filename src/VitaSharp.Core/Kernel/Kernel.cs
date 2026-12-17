using System.Collections.Concurrent;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>Kernel state: object table, threads, loaded modules and process-wide parameters.</summary>
public sealed class Kernel
{
    public const uint TrapSvc = 0xFFFFFF;

    private readonly Emulator _emu;
    /// <summary>The system-wide object table (one UID space and namespace for every process).</summary>
    public ObjectTable Objects => _emu.Vita?.Objects ?? (_standalone ??= new ObjectTable());
    /// <summary>A kernel built without a system (unit tests construct emulators field by field) keeps its own table.</summary>
    private ObjectTable? _standalone;
    public ConcurrentDictionary<int, LoadedModule> Modules { get; } = new();

    /// <summary>Runs a thread's notified callbacks (<see cref="Hle.Modules.ThreadMgr.ProcessCallbacks"/> of this
    /// process's threadmgr): each process's own, never a process-wide one. A static slot held the last emulator's
    /// threadmgr, which kept every ended session alive and ran the callbacks of a new session through the old one.</summary>
    public Func<GuestThread, int>? CallbackProcessor { get; set; }

    public uint ThreadExitTrap { get; private set; }
    public uint TlsInit { get; set; }
    public uint TlsInitSize { get; set; }
    public uint TlsAreaSize { get; set; }
    public uint ProcessParam { get; set; }
    public GuestThread? MainThread { get; set; }
    public readonly DateTime BootTime = DateTime.UtcNow;

    public Kernel(Emulator emu) => _emu = emu;

    public void Initialize()
    {
        ThreadExitTrap = _emu.Memory.Alloc(0x1000, "kernel:trap", MemoryRegion.Kernel);
        GuestMemory.W32(ThreadExitTrap, 0xEF000000 | TrapSvc); // svc #TrapSvc
        GuestMemory.W32(ThreadExitTrap + 4, 0xEAFFFFFD);        // b . (never reached)
    }

    /// <summary>Microseconds since boot (process time base used by sceKernelGetProcessTime etc.).</summary>
    public ulong ProcessTimeUs => (ulong)(Util.GuestClock.ToMicroseconds(Util.GuestClock.Observed(GuestThread.Current?.Core.EmulatedPosition() ?? 0)) * Util.TimeScale.Proc);

    /// <summary>SCE_KERNEL_DEFAULT_PRIORITY (0x10000100) +/- n means the default user priority (160) +/- n; taken literally it would
    /// be the lowest priority of all and the strict-priority scheduler would starve the thread.</summary>
    public static int ResolvePriority(int priority)
    {
        const int Sentinel = 0x10000100, DefaultUser = 160;
        return (priority & 0x10000000) != 0 ? Math.Clamp(DefaultUser + (priority - Sentinel), 64, 191) : priority;
    }

    public GuestThread CreateThread(string name, uint entry, int priority, uint stackSize, uint attr, int affinity)
    {
        priority = ResolvePriority(priority);
        var t = new GuestThread(_emu, name, entry, priority, stackSize, attr, affinity);
        Objects.Register(t);
        t.InitTls();
        Log.Info($"Created thread '{name}' uid=0x{t.Uid:X} entry=0x{entry:X8} prio={priority} affinity=0x{affinity:X} stack=0x{stackSize:X} f{Hle.Modules.Display.FramesPresented}");
        return t;
    }

    public void OnThreadExit(GuestThread t) => Log.Debug($"Thread '{t.Name}' (0x{t.Uid:X}) exited with 0x{t.ExitStatus:X}");

    /// <summary>Deletes a thread and gives back its stack and TLS, as the Vita's kernel does when it deletes a thread
    /// (sceKernelDeleteThread, sceKernelExitDeleteThread, the module manager's module_start thread): the memory went
    /// with the thread object. Before, only the kernel's own threads gave it back, and a game that makes and deletes
    /// threads all the time ran out of user memory ("stack:job"). A thread already deleted is left as it is: its
    /// addresses may belong to a newer block by now.</summary>
    public void DeleteThread(GuestThread t)
    {
        if (!Objects.Remove(t.Uid))
        {
            return;
        }

        Emulator process = t.Process;
        using ProcessScope.Scope scope = ProcessScope.Enter(process); // the blocks are in the thread's process's space
        process.Memory.Free(t.StackAddr);
        process.Memory.Free(t.TlsBase);
    }

    /// <summary>
    /// <see cref="DeleteThread"/> for a thread ending with sceKernelExitDeleteThread, on its own host thread before the
    /// threads waiting for its end wake (<see cref="GuestThread"/>'s end): the stack and TLS go back first and the
    /// object after, so a thread that finds the thread gone (UNKNOWN_THREAD_ID) finds its memory back too. Nobody else
    /// deletes it meanwhile: it is not dormant yet, and sceKernelDeleteThread refuses a thread that is not. False when
    /// the thread was already deleted (its addresses may be a newer block's).
    /// </summary>
    internal bool DeleteEndedThread(GuestThread t)
    {
        if (!ReferenceEquals(Objects.Get<GuestThread>(t.Uid), t))
        {
            return false;
        }

        Emulator process = t.Process;
        using (ProcessScope.Enter(process))
        {
            process.Memory.Free(t.StackAddr);
            process.Memory.Free(t.TlsBase);
        }

        return Objects.Remove(t.Uid);
    }

    /// <summary>"Module+0xOFFSET" (offset from the module's first segment) for a code address, for crash reports.</summary>
    public string Symbolize(uint addr)
    {
        uint a = addr & ~1u;
        foreach (LoadedModule loadedModule in Modules.Values)
        {
            foreach ((int idx, SegmentInfo segmentInfo) in loadedModule.Segments)
            {
                if (a >= segmentInfo.Address && a - segmentInfo.Address < segmentInfo.Size)
                {
                    return $"{a:X8}({loadedModule.DisplayName}+{(idx == 0 ? "" : $"s{idx}:")}{a - segmentInfo.Address:X})";
                }
            }
        }

        return $"{a:X8}";
    }

    public GuestThread? GetThread(int uid) => uid == 0 ? GuestThread.Current : Objects.Get<GuestThread>(uid);

    /// <summary>This process's threads.</summary>
    public IEnumerable<GuestThread> Threads => Objects.All<GuestThread>().Where(t => t.Process == _emu);

    public void StopAllThreads()
    {
        foreach (GuestThread t in Threads)
        {
            t.RequestStop();
        }
    }

    /// <summary>Waits for every guest thread to leave its host thread (after StopAllThreads).</summary>
    public bool WaitAllThreadsExit(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        foreach (GuestThread? t in Threads.ToList())
        {
            if (t == GuestThread.Current)
            {
                continue;
            }

            if (!t.WaitForExit((int)Math.Max(1, deadline - Environment.TickCount64)))
            {
                return false;
            }
        }
        return true;
    }
}
