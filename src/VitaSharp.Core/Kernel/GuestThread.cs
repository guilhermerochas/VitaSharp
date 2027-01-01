using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>Values match SceThreadStatus (psp2common/kernel/threadmgr.h): written as-is by sceKernelGetThreadInfo.</summary>
public enum ThreadStatus
{
    Running = 1, Ready = 2, Standby = 4, Waiting = 8, Dormant = 0x10, Dead = 0x20, Suspended = 0x100
}

/// <summary>Thrown by HLE code to unwind a guest thread (sceKernelExitThread & co).</summary>
public sealed class GuestThreadExitException(int status, bool delete) : Exception
{
    public int Status { get; } = status;
    public bool Delete { get; } = delete;
}

/// <summary>
/// Thrown by _sceKernelExitCallback to end the running callback with <see cref="Result"/>: the kernel returns to the
/// point where it entered the callback, past whatever guest frames the callback still has, as if the callback function
/// had returned that value.
/// </summary>
public sealed class CallbackExitException(uint result) : Exception
{
    public uint Result { get; } = result;
}

/// <summary>Thrown when the guest executes an undefined instruction or crashes.</summary>
public sealed class GuestFaultException(string message) : Exception(message);

/// <summary>A guest thread backed by a dedicated host thread (true parallelism across host cores).</summary>
public sealed unsafe partial class GuestThread : KernelObject, IDisposable, Cpu.CpuCore.ISvcHandler
{
    public const uint KernelTlsSize = 0x800;
    public const int TlsThreadId = 1, TlsSpTop = 2, TlsSpBottom = 3, TlsVfpException = 4, TlsReserved6 = 6,
        TlsStackCheckGuard = 7, TlsCurrentPriority = 8, TlsAffinity = 9;

    private readonly Emulator _emu;
    /// <summary>The process the thread belongs to.</summary>
    public Emulator Process => _emu;
    public int Pid => _emu?.Pid ?? 0; // 0: a thread object made without a process (unit tests)
    public CpuCore Core { get; }
    public HleContext Hle { get; }
    public uint Entry { get; }
    public int InitPriority { get; }
    public int Priority { get; set; }
    public uint Attr { get; }

    /// <summary>The thread runs while its process is suspended: the process's core dump handler, which SceCoredump runs
    /// during the dump (processmgr creates it with the attribute bit 23).</summary>
    internal bool RunsWhileSuspended { get; set; }

    public int Affinity { get; set; }
    /// <summary>The thread currently holds one of the emulated CPU cores (see <see cref="Scheduler"/>).</summary>
    public bool HasCore;

    /// <summary>The emulated core the thread holds or was handed (0-based within its pool), -1 without one; written under
    /// the scheduler's lock (see <see cref="Scheduler"/>).</summary>
    public int CoreIndex = -1;

    /// <summary>The emulated core the thread last ran on, -1 before it ever ran: threadmgr prefers it when it places the
    /// thread again (TCB 0xC8).</summary>
    public int LastCore = -1;

    /// <summary>Wakes this thread when a freed emulated core goes to it (<see cref="Scheduler"/>: only the chosen
    /// thread is woken).</summary>
    public readonly SemaphoreSlim CoreWake = new(0, 1);

    /// <summary>Times this thread was woken while in line for a core (tests: a hand-over wakes only the chosen one).</summary>
    public long CoreWakes;

    /// <summary>Host time (Stopwatch ticks) the thread spent ready but without an emulated core (in line in
    /// <see cref="Scheduler"/>), and how many times it had to wait; GAPTRACE, PERF cycles and F8 show them.</summary>
    public long CoreWaitTicks, CoreWaitCount;

    /// <summary>Of <see cref="CoreWaitTicks"/>, the time every emulated core was taken (or a thread ahead in line got
    /// the free one): the rest is host latency, from a free core being handed to the thread to the host running it.</summary>
    public long CoreBusyWaitTicks;

    /// <summary>When the scheduler last handed a free core to this thread (Stopwatch timestamp; 0: not since its wait
    /// began).</summary>
    public long CoreHandedAt;

    /// <summary>When the signal that ended its wait came (<see cref="KernelObject.SignalHostTicks"/>; 0: something else
    /// made it ready), until it has a core again (Scheduler.WaitSplit.cs).</summary>
    [SnapshotIgnore]
    public long ReadySince;

    /// <summary>A freed emulated core was handed to this thread while it waited in line (see <see cref="Scheduler"/>):
    /// it is the thread's own, and the thread takes it when the host runs it.</summary>
    public bool CoreGranted;

    /// <summary>When the thread got in line for a core (Stopwatch timestamp; 0: not in line), and whether it got the one
    /// it holds as a starved thread (Scheduler.StarvedPick.cs).</summary>
    [SnapshotMissing(0L)] // states of builds before 13/12/2026: not starved
    public long InLineSince;
    [SnapshotMissing(false)]
    public bool StarvedTurn;

    /// <summary>The thread that took this one's core, while it waits for another (0: none; Scheduler.CoreLoss.cs).</summary>
    [SnapshotMissing(0)]
    public int CoreLostTo;

    /// <summary>The guest cycles it had run on that core (the same report).</summary>
    [SnapshotIgnore]
    public long CoreLostAfterCycles;

    /// <summary>How many cores the thread got as a starved one (the F8 report's thread line).</summary>
    [SnapshotMissing(0)]
    public int StarvedTurns;

    /// <summary>When the thread got its core (Stopwatch timestamp) and its <see cref="OwnCycles"/> then, and since when
    /// another's hold keeps it in line (0: none does; Scheduler.MinHold.cs). A restored thread takes a core anew.</summary>
    [SnapshotIgnore]
    public long TurnSince, TurnStartCycles, HeldBackSince;

    /// <summary>The longest wait for an emulated core so far: host microseconds, and who held the cores when it ended
    /// (names, uids, priorities); shown in the thread description of the F8 report.</summary>
    public long LongestCoreWaitMicroseconds;

    /// <summary>Who held the cores when the longest wait for a core ended, formatted when read (the F8 report): the
    /// scheduler records them into <see cref="_coreWaitHolders"/> on the waiting thread, which must not allocate there
    /// (a string built per new longest wait was 5.7 KB on a blocking sceKernelLockMutex under host load).</summary>
    public string LongestCoreWaitHolders
    {
        get
        {
            lock (_coreWaitHolders)
            {
                var text = new System.Text.StringBuilder();
                for (int i = 0; i < _coreWaitHolderCount; i++)
                {
                    if (i > 0)
                    {
                        text.Append(", ");
                    }

                    CoreWaitHolder holder = _coreWaitHolders[i];
                    text.Append($"'{holder.Name}' 0x{holder.Uid:X} prio {holder.Priority}");
                    if (holder.Core >= 0)
                    {
                        text.Append($" cpu={holder.Core} {DescribeHolderActivity(holder)}");
                    }
                }
                if (_coreWaitHoldersLeftOut > 0)
                {
                    text.Append($" and {_coreWaitHoldersLeftOut} more");
                }

                return text.ToString();
            }
        }
    }

    /// <summary>A thread that held a core when the longest wait for a core ended.</summary>
    private struct CoreWaitHolder
    {
        public string Name;
        public int Uid;
        public int Priority;
        /// <summary>The core it held (-1: recorded from the holder list, core unknown).</summary>
        public int Core;
        /// <summary>The HLE function it was inside (-1: guest code).</summary>
        public int HleIndex;
        public bool BlockedInHost;
        public bool Pacing;
        /// <summary>A preemption was asked of it and not yet taken (<see cref="Cpu.CpuCore.InterruptRequested"/>).</summary>
        public bool PreemptPending;
    }

    private string DescribeHolderActivity(CoreWaitHolder holder)
    {
        string where = holder.HleIndex >= 0 ? $"in {_emu.Hle.GetFunction((uint)holder.HleIndex).Name}" : "in guest code";
        string host = holder.BlockedInHost ? " (blocked in the host)" : "";
        string pacing = holder.Pacing ? " (pacing)" : "";
        string preempt = holder.PreemptPending ? " (preemption asked, not taken)" : "";
        return where + host + pacing + preempt;
    }

    /// <summary>The holders of the cores this thread may run on, seen while it waited in line (the safety poll of a
    /// long wait): <see cref="RecordCoreWaitHolders"/> keeps them for a new longest wait instead of the holders left at
    /// its end (by then the core that kept it waiting has just been handed to it).</summary>
    private readonly CoreWaitHolder[] _inLineHolders = new CoreWaitHolder[8];
    private int _inLineHolderCount = -1;

    /// <summary>Notes who runs on the cores of this thread's mask while it waits in line for one: the core, the
    /// priority, guest code or the HLE call, blocked in the host, pacing, a preemption asked and not taken (F8
    /// core-waits). The caller holds the scheduler pool's lock; no allocation.</summary>
    internal void NoteInLineHolders(GuestThread?[] owners, int cores, int allowed)
    {
        lock (_coreWaitHolders)
        {
            int count = 0;
            for (int core = 0; core < cores && count < _inLineHolders.Length; core++)
            {
                if (((allowed >> core) & 1) == 0 || owners[core] is not { } owner)
                {
                    continue;
                }

                _inLineHolders[count++] = owner.HolderRecord(core);
            }

            _inLineHolderCount = count;
        }
    }

    private CoreWaitHolder HolderRecord(int core)
    {
        return new CoreWaitHolder
        {
            Name = Name,
            Uid = Uid,
            Priority = Priority,
            Core = core,
            HleIndex = (_hleSeq & 1) == 1 ? (int)Core.State->SvcImm : -1,
            BlockedInHost = BlockedInHost,
            Pacing = Core.InThrottle,
            PreemptPending = Core.InterruptRequested,
        };
    }

    /// <summary>The holders of <see cref="LongestCoreWaitHolders"/>: room for more cores than the Vita gives a process,
    /// the rest only counted (<c>--cores</c> may set any number).</summary>
    private readonly CoreWaitHolder[] _coreWaitHolders = new CoreWaitHolder[8];
    private int _coreWaitHolderCount, _coreWaitHoldersLeftOut;

    /// <summary>Records the threads holding the cores at the end of a new longest wait for a core, without allocating
    /// (the caller holds the scheduler pool's lock, so <paramref name="holders"/> does not change meanwhile).</summary>
    internal void RecordCoreWaitHolders(List<GuestThread> holders)
    {
        lock (_coreWaitHolders)
        {
            if (_inLineHolderCount >= 0)
            {
                Array.Copy(_inLineHolders, _coreWaitHolders, _inLineHolderCount);
                _coreWaitHolderCount = _inLineHolderCount;
                _coreWaitHoldersLeftOut = 0;
                return;
            }

            int count = 0;
            int leftOut = 0;
            foreach (GuestThread holder in holders)
            {
                if (holder == this)
                {
                    continue; // a core handed to this thread puts it among the holders before the wait is noted
                }

                if (count == _coreWaitHolders.Length)
                {
                    leftOut++;
                    continue;
                }

                _coreWaitHolders[count++] = new CoreWaitHolder { Name = holder.Name, Uid = holder.Uid, Priority = holder.Priority, Core = -1, HleIndex = -1 };
            }

            _coreWaitHolderCount = count;
            _coreWaitHoldersLeftOut = leftOut;
        }
    }
    /// <summary>Times the thread has given its emulated core away (blocked, yielded, exited); see
    /// <see cref="WaitForWaker"/>.</summary>
    internal int CoreReleases => Volatile.Read(ref _coreReleases);

    private int _coreReleases;

    /// <summary>The scheduler took the thread's emulated core back.</summary>
    internal void CountCoreRelease()
    {
        Interlocked.Increment(ref _coreReleases);
    }

    /// <summary>Times the thread gave its core away to wait (blocked on a kernel object or in the host, exited, paused),
    /// not counting the times a higher-priority thread or the end of a slice took it (<see cref="Scheduler.Yield"/>): a
    /// thread preempted while it polls is still in its busy loop (<see cref="CallsSinceLastBlock"/>).</summary>
    internal int WaitReleases => Volatile.Read(ref _waitReleases);

    private int _waitReleases;

    /// <summary>The thread gave its core away to wait (<see cref="Scheduler.Release"/>).</summary>
    internal void CountWaitRelease()
    {
        Interlocked.Increment(ref _waitReleases);
    }

    /// <summary>Times a higher-priority thread took the thread's emulated core while it ran (threadmgr's preempt count;
    /// F8 " preempted=N").</summary>
    internal int Preemptions => Volatile.Read(ref _preemptions);

    private int _preemptions;

    /// <summary>A higher-priority thread took the thread's core (<see cref="Scheduler.Yield"/>).</summary>
    internal void CountPreemption()
    {
        Interlocked.Increment(ref _preemptions);
    }

    /// <summary>The thread's sceKernelDelayThread(0) calls threadmgr refused (F8 " refused-delays=N"): a high count is a
    /// loop that polls without waiting.</summary>
    internal int RefusedDelays => Volatile.Read(ref _refusedDelays);

    private int _refusedDelays;

    internal void CountRefusedDelay()
    {
        Interlocked.Increment(ref _refusedDelays);
    }

    /// <summary>The thread runs on the system software's core, not the application cores (see <see cref="Scheduler"/>).</summary>
    public bool OnSystemCore { get; }
    /// <summary>Blocked inside host-side HLE work (audio device, GPU queue, display queue): not waiting for a core.</summary>
    public volatile bool BlockedInHost;
    /// <summary>
    /// A kernel thread (created by kernel code with ksceKernelCreateThread, or running a kernel module's
    /// module_start): it works for the kernel process (<see cref="KernelSpace.KernelPid"/>), so what it allocates is
    /// the kernel's and ksceKernelGetProcessId reports the kernel. Set before the thread starts.
    /// </summary>
    public bool KernelMode { get; set; }
    public uint StackAddr { get; }
    public uint StackSize { get; }
    public uint TlsBase { get; }
    public uint UserTls => TlsBase + KernelTlsSize;
    public ThreadStatus Status { get; internal set; } = ThreadStatus.Dormant;
    public int ExitStatus { get; private set; }
    public int WakeupCount;
    public readonly object WaitLock = new();

    /// <summary>This thread as the timed waits of the others see it: made ready and not run yet (<see cref="WorkClock"/>).</summary>
    internal WorkClock.Mark WorkMark { get; } = new();
    private string? _endWaitName, _endWaitDescription;

    /// <summary>"thread end NAME": what a thread waiting for this one's end (sceKernelWaitThreadEnd) waits on, built once
    /// per name: the interpolated string was an allocation on every call.</summary>
    internal string EndWaitDescription
    {
        get
        {
            string name = Name;
            string? description = _endWaitDescription;
            if (description == null || !ReferenceEquals(_endWaitName, name))
            {
                description = $"thread end {name}";
                _endWaitDescription = description;
                _endWaitName = name;
            }

            return description;
        }
    }

    /// <summary>Thread signal (sceKernelSendSignal / sceKernelWaitSignal): one pending flag guarded by SignalLock.</summary>
    public bool SignalPending;
    public readonly object SignalLock = new();
    public long CpuTimeTicks;
    public string WaitingOn = "";
    /// <summary>F8 (threads_*.txt, the stall report): what host code running on or blocking this thread is doing, when
    /// set by it (SceMp4's "avPlayer FileStreaming" thread: the movie and the bytes read of its size). Read only when a
    /// thread is described.</summary>
    public Func<string>? HostActivity;
    /// <summary>When set, the thread runs this host code instead of guest code at Entry (it may still CallGuest).</summary>
    public Action<GuestThread>? HostBody { get; set; }

    // callback support for *CB waits
    public int PendingCallbacks;
    public bool CallbackWait;
    /// <summary>Callbacks of this thread running now (ThreadMgr.ProcessCallbacks). Callbacks do not nest: a *CB wait made
    /// inside a callback leaves the notified ones pending until the callback returns (like PPSSPP's per-thread nesting
    /// check). Nested, a callback that waits across a vblank (Jak 1's, with the fixed 30 fps hold) ran itself again at
    /// every vblank, one level deeper each time, until the host stack overflowed.</summary>
    public int CallbackDepth;
    /// <summary>A callback-processing wait (*CB) outside a callback: notified callbacks run inside it.</summary>
    public bool CanRunCallbacks => CallbackWait && CallbackDepth == 0;
    public volatile object? CurrentWaitSync;
    /// <summary>The current wait's limit in microseconds (-1: none, only a signal ends it), or the length of the current
    /// delay (sceKernelDelayThread: the thread stays Running): the hang report (<see cref="HangCause"/>) tells a wait or
    /// delay that ends by itself from one that needs another thread, and a delaying thread from a busy one.</summary>
    public long WaitLimitUs = -1;
    /// <summary>The thread's process's callback runner (<see cref="Kernel.CallbackProcessor"/>); null for a thread made
    /// without a process.</summary>
    public Func<GuestThread, int>? CallbackProcessor => _emu?.Kernel?.CallbackProcessor;

    /// <summary>The thread's callbacks in creation order (threadmgr keeps them in a list on the thread and runs them in
    /// that order). UIDs only grow, so the order is the UIDs' order, also after a save state.</summary>
    private readonly List<Callback> _callbacks = new();

    internal void AddCallback(Callback callback)
    {
        lock (_callbacks)
        {
            int index = _callbacks.Count;
            while (index > 0 && _callbacks[index - 1].Uid > callback.Uid)
            {
                index--;
            }

            _callbacks.Insert(index, callback);
        }
    }

    internal void RemoveCallback(Callback callback)
    {
        lock (_callbacks)
        {
            _callbacks.Remove(callback);
        }
    }

    /// <summary>The first callback of the thread created after the one with <paramref name="previousUid"/> (the walk
    /// goes on correctly when a callback creates or deletes callbacks).</summary>
    internal Callback? NextCallback(int previousUid)
    {
        lock (_callbacks)
        {
            foreach (Callback callback in _callbacks)
            {
                if (callback.Uid > previousUid)
                {
                    return callback;
                }
            }

            return null;
        }
    }

    private Thread? _host;
    private readonly ManualResetEventSlim _finished = new(true);
    private int _callDepth;

    /// <summary>The guest calls (<see cref="CallGuestOnStack"/>) this thread is inside, outermost first, for the
    /// thread list of the F8 capture and the stall report (<see cref="DescribeGuestCalls"/>): which HLE function (or
    /// host body) called which guest address, and the guest return address of that HLE call. A thread stuck in a
    /// game callback (Metal Gear Solid 3's movie reader looping inside sceMp4OpenFile) showed only "inside a guest
    /// callback" before. Fixed size: no allocation per call; deeper frames are counted, not kept.</summary>
    private readonly GuestCallFrame[] _guestCalls = new GuestCallFrame[GuestCallFramesKept];
    private const int GuestCallFramesKept = 8;

    /// <summary>One <see cref="_guestCalls"/> entry: the HLE function index (SVC immediate) or -1 for host code, the
    /// guest address called, and lr at the call.</summary>
    private struct GuestCallFrame
    {
        public int HleIndex;
        public uint Target;
        public uint CallerLr;
    }

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static GuestThread? t_current;
    public static GuestThread? Current => t_current;

    /// <summary>The OS thread id of the host thread running this guest thread (0 until it starts): host-side placement
    /// (<see cref="Util.GpuSubmitterThread"/>).</summary>
    public int HostTid { get; private set; }

    /// <summary>Wake-up latency of this thread's waits, in guest time (the F8 thread list).</summary>
    public WakeLatencyStats WakeLatency { get; } = new();

    /// <summary>Set by an HLE function that loaded a whole new register context (e.g. a fiber switch): the dispatcher
    /// then resumes at the loaded PC instead of returning to LR.</summary>
    public bool ContextReplaced;

    public GuestThread(Emulator emu, string name, uint entry, int priority, uint stackSize, uint attr, int affinity)
    {
        _emu = emu;
        Name = name;
        Entry = entry;
        InitPriority = Priority = priority;
        Attr = attr;
        Affinity = affinity;
        OnSystemCore = emu.RunsOnSystemCore;
        Core = new CpuCore(emu.Code, emu.Space.Base, inLagLedger: false); // in the ledger while its host thread runs
        Core.Phases.ThreadName = Name;
        StartHleSamples();
        Hle = new HleContext { Cpu = Core.State, Thread = this, Emu = emu };

        StackSize = GuestMemory.AlignUp(Math.Max(stackSize, 0x4000u), 0x1000);
        using ProcessScope.Scope scope = ProcessScope.Enter(emu); // the stack and TLS belong to the thread's process
        // a thread of the kernel process has its stack and TLS in kernel memory, as the Vita's kernel threads do: the
        // kernel process maps no user memory of its own (and a save state holds only the first process's space)
        MemoryRegion region = emu.IsKernelProcess ? MemoryRegion.Kernel : MemoryRegion.User;
        StackAddr = emu.Memory.Alloc(StackSize, $"stack:{name}", region);
        GuestMemory.Fill(StackAddr, 0xCC, StackSize);

        uint tlsSize = KernelTlsSize + emu.Kernel.TlsAreaSize;
        TlsBase = emu.Memory.Alloc(Math.Max(tlsSize, 0x1000u), $"tls:{name}", region);
    }

    /// <summary>
    /// Sets up the TLS block when the thread is created (needs the UID). It is not cleared again by Start: creators
    /// may fill another thread's slots between create and start through sceKernelGetThreadTLSAddr (newlib's
    /// per-thread reent / pthread data in vitasdk's pthread-embedded).
    /// </summary>
    internal void InitTls()
    {
        Span<int> tls = GuestMemory.Span<int>(TlsBase, (int)(KernelTlsSize / 4));
        tls.Clear();
        tls[TlsThreadId] = Uid;
        tls[TlsSpTop] = (int)(StackAddr + StackSize);
        tls[TlsSpBottom] = (int)StackAddr;
        tls[TlsReserved6] = unchecked((int)0xFEFA7314);
        tls[TlsStackCheckGuard] = unchecked((int)0xC325C2A7);
        tls[TlsCurrentPriority] = Priority;
        tls[TlsAffinity] = Affinity;
        Kernel k = _emu.Kernel;
        if (k.TlsInit != 0 && k.TlsInitSize > 0)
        {
            GuestMemory.Copy(UserTls, k.TlsInit, k.TlsInitSize);
        }
    }

    /// <summary>Value of r2-r12 when a thread starts (Vita3K's initial_context uses the same marker).</summary>
    public const uint InitialRegisterFill = 0xDEADBEEF;

    public int Start(uint argSize, uint argp) => Start(argSize, argp, null);

    /// <summary>Starts the thread; <paramref name="starter"/> is the guest thread whose sceKernelStartThread call starts
    /// it (null: started by the host side), which the new thread may not run ahead of at first (<see cref="StartedBy"/>).</summary>
    public int Start(uint argSize, uint argp, GuestThread? starter)
    {
        lock (WaitLock)
        {
            if (Status != ThreadStatus.Dormant)
            {
                return SceError.NOT_DORMANT;
            }

            // a process being ended runs no new thread: on the Vita the kill ends every thread of the process, and one
            // started after it would run on memory the end gives back (checked under WaitLock: RequestStop sets the
            // stop under it too, so a stop that comes while this start runs is not undone by the reset below)
            if (_emu.EndingThreads)
            {
                return SceError.ERROR;
            }

            CpuState* s = Core.State;
            new Span<byte>(s, sizeof(CpuState)).Clear();
            s->Fpscr = 0x0300_0000;
            // r2-r12 are not zero at thread entry: like Vita3K (initial_context) fill them with a marker, so code
            // that reads a callee-saved register before writing it does not see a convenient 0. Silverio Vendetta's
            // 'umdReadAhead' threads compare an uninitialised r9 with the file index (0 for the first archive) and
            // skipped the open, reading fd -1 forever.
            for (int r = 2; r <= 12; r++)
            {
                s->R[r] = InitialRegisterFill;
            }

            Span<int> tls = GuestMemory.Span<int>(TlsBase, (int)(KernelTlsSize / 4));
            tls[TlsCurrentPriority] = Priority;
            tls[TlsAffinity] = Affinity;
            s->TpidrUro = UserTls;
            s->TpidrUrw = 0;
            s->R[13] = StackAddr + StackSize;
            s->R[14] = _emu.Kernel.ThreadExitTrap;
            s->R[0] = argSize;
            if (argp != 0 && argSize > 0)
            {
                uint size = (argSize + 7) & ~7u;
                s->R[13] -= size;
                GuestMemory.Copy(s->R[13], argp, argSize);
                s->R[1] = s->R[13];
            }
            else
            {
                s->R[1] = 0;
            }

            s->R[15] = Entry & ~1u;
            s->Thumb = Entry & 1;
            Status = ThreadStatus.Running;
            _finished.Reset();
            Core.StopRequested = false;
            StartedBy(starter);
            _host = new Thread(HostMain, 256 * 1024) { Name = $"Guest:{Name}", IsBackground = true };
            _host.Start();
            return SceError.OK;
        }
    }

    private void HostMain()
    {
        t_current = this;
        s_live[this] = 0;
        WorkClock.Register(WorkMark);
        // the HLE calls of this thread (and the tasks they start) work in its process's address space
        // (left at the end: a kernel plugin's start thread must not count as working there for the rest of the session)
        using Memory.AddressSpace.FlowScope homeSpace = Memory.AddressSpace.Enter(_emu.Space);
        // a kernel thread's objects and memory are the kernel's (0: the thread's own process, as before)
        using ProcessScope.PidScope kernelScope = ProcessScope.Enter(KernelMode ? KernelSpace.KernelPid : 0);
        string hostName = Name;
        Util.NativeThread.Register(hostName, Util.NativeThread.Role.Guest);
        HostTid = Util.NativeThread.CurrentId();
        CpuState.SetThread(Core.State, Name, (uint)HostTid);
        Util.HostThreads.Apply(Util.HostThreads.Role.Guest);
        int status = 0;
        bool delete = false;
        Core.ShouldYield = () => Scheduler.ShouldYield(this);
        Core.SvcHandler = this;
        Core.EnterLagLedger(); // left when the host thread ends: the process-wide table must not keep an ended thread
        try
        {
            Scheduler.Acquire(this);
            if (HostBody != null)
            {
                HostBody(this);
            }
            else
            {
                // a thread a guest call started does not run its first instruction before its starter has gone on past
                // the start (GuestThread.Waker.cs, StartedBy)
                WaitForWaker();
                status = (int)RunUntilTrap();
            }
        }
        catch (GuestThreadExitException e)
        {
            status = e.Status;
            delete = e.Delete;
        }
        catch (Exception e)
        {
            Log.Error($"Thread '{Name}' (0x{Uid:X}) crashed: {e}");
            DumpState();
            _emu.ReportFatal(this, e);
        }
        finally
        {
            FreeExceptionStacks();
            VitaSharp.Core.Gpu.UniformArena.EndLease(); // a scene left open (the thread ended or a save state was loaded mid-scene)
            // sceKernelExitDeleteThread: the stack and TLS go back before anyone waiting for the end wakes, so what a
            // woken waiter allocates next never depends on how fast this host thread gets through the rest of the end
            // (a phone writing the log line below: a kernel module then loaded 0x8000 higher one boot in five, and the
            // save states of the other boots were refused). The Vita's threadmgr (FW 3.74) puts the thread on a
            // deferred delete list and wakes the waiters, in no fixed order with the free; freeing first is one order
            // the console allows, and the one a save state can count on. Without delete nothing changes: the stack
            // stays until sceKernelDeleteThread.
            bool stackFreed = delete && _emu.Kernel.DeleteEndedThread(this);
            Scheduler.Release(this);
            lock (WaitLock)
            {
                ExitStatus = status;
                Status = ThreadStatus.Dormant;
                Monitor.PulseAll(WaitLock);
            }

            EndWokeWaiters?.Invoke(this);
            s_live.TryRemove(this, out _);
            WorkClock.Unregister(WorkMark);
            Core.LeaveLagLedger();
            // the host thread's name goes with it (before WaitForExit returns): the OS gives its id to the next thread
            Util.NativeThread.Unregister(hostName);
            if (FinishingScene)
            {
                _emu.OpenSceneThread = null;
            }

            // the counterpart of the "Created thread" line: the order of a thread's end against what other threads do
            // (a state another thread overwrites after the end) shows in the log and the session capture, before
            // WaitForExit returns; with how far it got (a thread that ends after a few instructions read something not
            // set yet: its last pc/lr locate the test in its code) and who started it (the F8 log; Rayman Legends'
            // audio thread, 05/12/2026)
            string deleted = "";
            if (delete)
            {
                deleted = stackFreed ? " (deleted, stack freed before the waiters woke)" : " (deleted)";
            }

            Log.Info($"Thread '{Name}' uid=0x{Uid:X} exited with status 0x{status:X}{deleted} f{VitaSharp.Core.Hle.Modules.Display.FramesPresented}{ExitDetail()}");
            _finished.Set();
            _emu.Kernel.OnThreadExit(this);
            t_current = null;
        }
    }

    /// <summary>Runs guest code until the return trap fires at the current call depth. Returns R0.</summary>
    private uint RunUntilTrap()
    {
        CpuState* s = Core.State;
        uint trap = _emu.Kernel.ThreadExitTrap;
        int depth = _callDepth;
        while (true)
        {
            if (SuspendCount > 0 || ProcessSuspended || PausedHere || SaveHeld)
            {
                ParkWhileSuspended();
            }

            _inGuest = true;
            ExitReason exit;
            try
            {
                exit = Core.Run();
            }
            finally
            {
                _inGuest = false;
            }
            switch (exit)
            {
                case ExitReason.Svc:
                    if (s->SvcImm == Kernel.TrapSvc)
                    {
                        if (_callDepth == depth)
                        {
                            if (depth == 0 && s->R[13] < StackAddr + StackSize - 0x200)
                            {
                                Log.Warn($"Thread '{Name}' reached the exit trap with a deep stack (sp=0x{s->R[13]:X8}): probable jump to a bad address");
                                DumpState();
                            }
                            return s->R[0];
                        }
                        throw new GuestFaultException("Unbalanced guest call return");
                    }
#if VITASHARP_DEVELOPER
                    if (Util.Developer.DevTrace.On)
                    {
                    DispatchHleTraced(s);
                    break;
                    }
#endif
                    DispatchHle(s);
                    break;
                case ExitReason.Yield:
                    Scheduler.Yield(this);
                    break;
                case ExitReason.Handled: // an HLE call ran inside Core.Run; the loop parks the thread if it must
                case ExitReason.FpMode: // VFP vector mode switch (normally consumed inside Core.Run)
                    break;
                case ExitReason.Halt:
                    throw new GuestThreadExitException(0, false);
                case ExitReason.Breakpoint:
                    if (TryDeliverToRuntime(s, VitaSharp.Core.Hle.Modules.VmThreads.KindDebug, 0, out _))
                    {
                        break;
                    }

                    throw new GuestFaultException($"BKPT #{s->SvcImm} at 0x{s->SvcPc:X8}");
                case ExitReason.DataAbort:
                    TakeDataAbort(s);
                    break;
                case ExitReason.Undefined:
                {
                    if (ReachedDefaultExceptionHandler(s, out string unhandled, out uint unhandledKind))
                    {
                        if (TakeUnhandledException(s, unhandledKind))
                        {
                            break;
                        }

                        throw new GuestFaultException(unhandled);
                    }

                    if (s->SvcPc >= GuestMemory.KernelStart && s->SvcPc < GuestMemory.KernelEnd && _emu.FirmwareKernel.HandleTrap(this, s, s->SvcPc))
                    {
                        // a call into a firmware module's code VitaSharp does not run: it returned to the caller
                        break;
                    }

                    if (!GuestMemory.IsMapped(s->SvcPc))
                    {
                        string prefetch = $"Prefetch abort: jump to unmapped address 0x{s->SvcPc:X8} (lr=0x{s->R[14]:X8}){UnlinkedImportCalled(s)}";
                        if (TryDeliverException(s, ExceptionPrefetchAbort, s->SvcPc, prefetch))
                        {
                            break;
                        }

                        if (TryDeliverToRuntime(s, VitaSharp.Core.Hle.Modules.VmThreads.KindPrefetchAbort, s->SvcPc, out _))
                        {
                            break;
                        }

                        throw new GuestFaultException(prefetch);
                    }

                    string undefined = $"Undefined instruction 0x{InstructionWord(s->SvcPc, s->Thumb != 0):X8} at 0x{s->SvcPc:X8} ({(s->Thumb != 0 ? "Thumb" : "ARM")})";
                    if (TryDeliverException(s, ExceptionUndefined, s->SvcPc, undefined))
                    {
                        break;
                    }

                    throw new GuestFaultException(undefined);
                }
                default:
                    throw new GuestFaultException($"Unexpected CPU exit {exit}");
            }
            s->Exit = ExitReason.None;
        }
    }

    private bool TraceHleCall(HleFunction hleFunction, CpuState* s)
    {
        if (_emu.TraceHleThreads is { } names)
        {
            bool match = false;
            foreach (string n in names)
            {
                if (Name.Contains(n, StringComparison.Ordinal))
                {
                    match = true;
                    break;
                }
            }

            if (!match)
            {
                return false;
            }
        }
        // --trace-hle-only narrows --trace-hle instead of being overridden by it
        bool trace = _emu.TraceHle && _emu.TraceHleOnly == null;
        if (!trace && _emu.TraceHleOnly is { } only)
        {
            foreach (string p in only)
            {
                if (hleFunction.Name.StartsWith(p, StringComparison.Ordinal))
                {
                    trace = true;
                    break;
                }
            }
        }

        if (!trace && _emu.TraceHleFrames is { } win)
        {
            long fr = VitaSharp.Core.Hle.Modules.Display.FramesPresented;
            if (fr >= win.From && fr < win.To)
            {
                trace = true;
                foreach (string p in _emu.TraceHleExclude)
                {
                    if (hleFunction.Name.StartsWith(p, StringComparison.Ordinal))
                    {
                        trace = false;
                        break;
                    }
                }
            }
        }
        if (trace)
        {
            Log.Info($"HLE f{VitaSharp.Core.Hle.Modules.Display.FramesPresented} {hleFunction.Name}({s->R[0]:X}, {s->R[1]:X}, {s->R[2]:X}, {s->R[3]:X}) lr={s->R[14]:X8} t={Util.GuestClock.Microseconds}{TraceStrings(s)}");
        }

        return trace;
    }

    /// <summary>Profiling (--profile-hle): per HLE function index (<see cref="CpuState.SvcImm"/>) three counters:
    /// calls, host wall ticks inside the implementation (blocking included) and host CPU cycles the thread used there.
    /// Written only by this thread; the sampler reads it racily at the end.</summary>
    public long[] HleProfile = [];
    /// <summary>Profiling (--profile): the HLE function the thread is inside (null in guest code); the sampler names
    /// host waits with it.</summary>
    public volatile HleFunction? CurrentHle;

    private void InvokeTimed(HleFunction hleFunction, uint index)
    {
        bool wallOnly = HleFunction.ProfileWallOnly;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        ulong c0 = wallOnly ? 0 : Util.NativeThread.CycleTime();
        try
        {
            hleFunction.Invoke!(Hle);
        }
        finally
        {
            long cyc = wallOnly ? 0 : (long)(Util.NativeThread.CycleTime() - c0);
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            long[] p = HleProfile;
            int i = (int)index * 3;
            if (i + 3 > p.Length)
            {
                Array.Resize(ref p, Math.Max(i + 3, p.Length * 2));
                HleProfile = p;
            }
            p[i]++;
            p[i + 1] += ticks;
            p[i + 2] += cyc;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private void Invoke(HleFunction hleFunction, uint index)
    {
        if (!HleFunction.Track)
        {
            hleFunction.Invoke!(Hle);
            return;
        }
        InvokeTracked(hleFunction, index);
    }

    private void InvokeTracked(HleFunction hleFunction, uint index)
    {
        // no try/finally: a throwing HLE call (thread exit) leaves a stale name, which the next call replaces
        HleFunction? outer = CurrentHle;
        CurrentHle = hleFunction;
        if (HleFunction.Profile)
        {
            InvokeTimed(hleFunction, index);
        }
        else
        {
            hleFunction.Invoke!(Hle);
        }

        CurrentHle = outer;
    }

    /// <summary>
    /// An HLE call inside <see cref="CpuCore.Run"/> (<see cref="CpuCore.ISvcHandler"/>): the same dispatch as
    /// <see cref="RunUntilTrap"/>'s, without leaving and re-entering the block loop. The return trap and anything that
    /// needs the outer loop (suspension, pause) still go through it.
    /// </summary>
    bool CpuCore.ISvcHandler.TryHandleSvc(CpuState* s)
    {
        if (s->SvcImm == Kernel.TrapSvc)
        {
            return false;
        }

        _inGuest = false; // a blocking HLE call is not guest code (SuspendForVm waits for guest code only)
#if VITASHARP_DEVELOPER
        if (Util.Developer.DevTrace.On) DispatchHleTraced(s); else
#endif
        DispatchHle(s);
        _inGuest = true;
        if (SuspendCount > 0 || ProcessSuspended || PausedHere || SaveHeld)
        {
            s->Exit = ExitReason.Handled;
        }

        return true;
    }

    bool CpuCore.ISvcHandler.TryHandleSvcNative(CpuState* s)
    {
        if (s->SvcImm == Kernel.TrapSvc || _emu.Hle.GetFunction(s->SvcImm).IsCallbackWait)
        {
            return false;
        }

        return ((CpuCore.ISvcHandler)this).TryHandleSvc(s);
    }

#if VITASHARP_DEVELOPER
    /// <summary>Developer trace (VITASHARP_TRACE=1): a marker around one HLE call in VITASHARP_TRACE_HLE.</summary>
    private void DispatchHleTraced(CpuState* s)
    {
        bool traced = Util.Developer.DevTrace.BeginHle(_emu.Hle.GetFunction(s->SvcImm).Name);
        try
        {
            DispatchHle(s);
        }
        finally
        {
            if (traced)
            {
                Util.Developer.DevTrace.End();
            }
        }
    }
#endif

    /// <summary>The thread's allocated bytes when its last HLE call returned (Util.AllocLedger: guest code between
    /// calls).</summary>
    private long _allocAtHleReturn = -1;

    /// <summary>The default <see cref="HleDiagnosticPeriod"/>.</summary>
    internal const int DefaultHleDiagnosticPeriod = 64;

    /// <summary>One HLE call in about this many reads the host clock and the runtime's counters for the diagnostics
    /// (1: every call, <see cref="Util.EnvVars.HleSplit"/>=full).</summary>
    internal static int HleDiagnosticPeriod { get; set; } = ReadHleDiagnosticPeriod();

    /// <summary>The next HLE call of the thread is a diagnostic sample (<see cref="HleDiagnosticPeriod"/>).</summary>
    private bool _hleSampleNext;

    /// <summary>HLE calls left until the next sample.</summary>
    private int _hleSampleCountdown;

    /// <summary>The thread's xorshift state for the distance between samples (diagnostics only: the guest never sees
    /// it).</summary>
    private uint _hleSampleRandom;

    /// <summary>The last thread's place in the sequence its first sample is drawn from; a test sets it.</summary>
    internal static uint s_hleSampleSeed;

    /// <summary>Draws the new thread's first sample among its first <see cref="HleDiagnosticPeriod"/> calls, another one in
    /// each thread: a sample stands for that many calls, so a thread that only lives for a few must mostly have
    /// none.</summary>
    private void StartHleSamples()
    {
        uint random = (Interlocked.Increment(ref s_hleSampleSeed) * 0x9E3779B9) ^ 0x5BD1E995;
        random ^= random >> 15;
        random *= 0x85EBCA6B;
        random ^= random >> 13;
        _hleSampleRandom = random | 1; // xorshift never leaves zero
        _hleSampleCountdown = (int)((random >> 1) % (uint)Math.Max(1, HleDiagnosticPeriod));
        _hleSampleNext = _hleSampleCountdown == 0;
    }

    private static int ReadHleDiagnosticPeriod()
    {
        string? value = Environment.GetEnvironmentVariable(Util.EnvVars.HleSplit);
        if (string.Equals(value, "full", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int period) && period >= 1)
        {
            return period;
        }

        return DefaultHleDiagnosticPeriod;
    }

    /// <summary>At an HLE call's return: whether the next call is a diagnostic sample. With a period above 1 the
    /// distance to it is drawn between half and one and a half periods, so a frame loop that makes the same calls in
    /// the same order does not sample the same function every time.</summary>
    private bool DrawNextHleSample(int period)
    {
        if (period <= 1)
        {
            return true;
        }

        _hleSampleCountdown--;
        if (_hleSampleCountdown > 0)
        {
            return false;
        }

        uint random = _hleSampleRandom;
        random ^= random << 13;
        random ^= random >> 17;
        random ^= random << 5;
        _hleSampleRandom = random;
        _hleSampleCountdown = (period / 2) + (int)(random % (uint)period);
        return true;
    }

    /// <summary>What records this thread's HLE calls while it runs a traced plugin hook call (the kernel calls the hook
    /// makes: file opens, NpDrm queries...), null otherwise; only this thread sets and reads it.</summary>
    internal IHleCallRecorder? HleCallRecorder { get; set; }
    private static readonly System.Runtime.CompilerServices.StrongBox<long> s_guestCodeAlloc = Util.AllocLedger.Site("guest code (CPU backend)");

    /// <summary>The part of the running call's cost (<see cref="HleCost.ObjectWait"/>) still to be charged: it is charged
    /// when the call goes through the scheduler (<see cref="ChargeSchedulerWork"/>), and dropped when it returns without
    /// doing so.</summary>
    private long _deferredSchedulerCycles;

    /// <summary>
    /// The cycles an HLE call charges on entry: its class's, but for a call on a semaphore or event flag
    /// (<see cref="HleCost.ObjectWait"/>) a kernel entry, and the rest only if it goes through the scheduler: it blocks
    /// the thread or makes another one ready (<see cref="ChargeSchedulerWork"/>). Charged a full scheduler pass each, the
    /// PSM runtime's Mono, which takes and gives a semaphore around its runtime calls (~210,000 uncontended pairs to its
    /// first frame), paced 15 s of its 22 s boot on them.
    /// </summary>
    private long ChargeAtEntry(HleFunction hleFunction)
    {
        long cost = hleFunction.Cost;
        long entry = HleCosts.Cycles(HleCost.KernelEntry);
        if (hleFunction.CostClass == HleCost.ObjectWait && s_deferSchedulerCost)
        {
            _deferredSchedulerCycles = cost - entry;
            return entry;
        }

        _deferredSchedulerCycles = 0;
        return cost;
    }

    /// <summary>VITASHARP_SCHEDULER_COST=always (A/B): a call on a semaphore or event flag pays the whole class whether it
    /// went through the scheduler or not (the model before the PSM boot measurement).</summary>
    private static readonly bool s_deferSchedulerCost = Environment.GetEnvironmentVariable(Util.EnvVars.SchedulerCost) != "always";

    /// <summary>
    /// The current HLE call goes through the scheduler: it blocks this thread (<see cref="Scheduler.Release"/>, a
    /// yield) or wakes a waiter (<see cref="KernelObject"/>'s wake-up). Charges the rest of its scheduler cost now,
    /// once, before the thread's emulated position is settled for the block. Called on the thread itself only.
    /// </summary>
    internal void ChargeSchedulerWork()
    {
        long cycles = _deferredSchedulerCycles;
        if (cycles > 0)
        {
            _deferredSchedulerCycles = 0;
            Core.ChargeInstructions(cycles);
        }
    }

    /// <summary>
    /// One HLE call. What the guest and the scheduler see (the cycles charged, the HLE sequence, the waker's hold, the
    /// busy-loop ledger, the counts) is done on every call. The diagnostics' reads of the host clock and of the
    /// runtime's counters (time split, the HLE gaps' JIT/GC share, the allocation ledger) are done on a diagnostic
    /// sample only: about one call in <see cref="HleDiagnosticPeriod"/> (its time split starts at the return before
    /// it), plus the time split of every wait; every call with VITASHARP_HLE_SPLIT=full or while GAPTRACE runs. Those
    /// reads cost ~1.4 µs per call on the phone (3.3 ms a frame on FIFA 13's render thread). As Dolphin, Vita3K and
    /// yuzu, which time a system call only with a profiler on.
    /// </summary>
    private void DispatchHle(CpuState* s)
    {
        int period = s_gapTraceFirst != 0 ? 1 : HleDiagnosticPeriod;
        bool full = period <= 1;
        bool sample = full || _hleSampleNext;
        HleFunction hleFunction = _emu.Hle.GetFunction(s->SvcImm);
        bool waits = hleFunction.CostClass is HleCost.SchedulerWait or HleCost.ObjectWait or HleCost.ServiceCall;
        long alloc0 = 0;
        if (sample)
        {
            alloc0 = GC.GetAllocatedBytesForCurrentThread();
            if (_allocAtHleReturn >= 0)
            {
                Util.AllocLedger.Add(s_guestCodeAlloc, (alloc0 - _allocAtHleReturn) * period);
            }
        }

        NoteHleEntry(Environment.TickCount64, sample, full);
        SplitAtHleEntry(sample, waits);
        WaitForWaker();
        Volatile.Write(ref _hleEntryCycles, OwnCycles);
        _hleSeq++; // odd while inside an HLE call (save states: a thread that returns meanwhile is seen)
        if (s_gapTraceFirst != 0)
        {
            GapTraceEntry(hleFunction.Name);
        }

        NoteHleCallForLoop(hleFunction, s->R[0], s->R[14]);
        hleFunction.CallCount++;
        long charged0 = Core.ChargedCycles;
        long outerDeferred = _deferredSchedulerCycles; // the wait this call runs in a callback of
        Core.ChargeInstructions(ChargeAtEntry(hleFunction));
        // tracing checks live in a separate method: a lambda capturing f here would allocate a closure on every HLE call
        bool trace = (_emu.TraceHle || _emu.TraceHleOnly != null || _emu.TraceHleFrames != null) && TraceHleCall(hleFunction, s);
        if (_emu.BacktraceHle != null && hleFunction.Name == _emu.BacktraceHle)
        {
            Log.Info($"BT {hleFunction.Name}({s->R[0]:X}) lr={s->R[14]:X8} {Backtrace(s)}");
        }
        // arguments kept for the recent-calls ring, always on: a thread that crashes before any recording still shows
        // its last calls in the crash log and the capture's thread list (a few stores per call); debug mode and a
        // session capture also use them for the HLE error log
        bool dbg = DebugMode.Enabled;
        uint a0 = s->R[0];
        uint a1 = s->R[1];
        uint a2 = s->R[2];
        uint a3 = s->R[3];
        uint lr = s->R[14];
        RecordHle(hleFunction, a0, a1, a2, a3, lr);
        // a session capture's call trace (hle_calls.tsv): one static read when no recording runs
        int traceSlot = -1;
        Capture.HleCallTrace.ThreadBuffer? traceBuffer = null;
        if (Capture.HleCallTrace.Active)
        {
            traceSlot = Capture.HleCallTrace.Enter(this, ref _callTrace, hleFunction, s->R[0], s->R[1], s->R[2], s->R[3], s->R[14]);
            traceBuffer = _callTrace;
        }

        // a traced plugin hook call on this thread records the calls it makes (one field read when none runs)
        IHleCallRecorder? recorder = HleCallRecorder;
        int recordToken = -1;
        if (recorder != null)
        {
            recordToken = recorder.Enter(hleFunction, s->R[0], s->R[1], s->R[2], s->R[3]);
        }

        if (hleFunction.Invoke != null)
        {
            if (hleFunction.IsCallbackWait)
            {
                bool prev = CallbackWait;
                CallbackWait = true;
                try
                {
                    if (PendingCallbacks > 0)
                    {
                        CallbackProcessor?.Invoke(this);
                    }

                    InvokeGuarded(hleFunction, s);
                    // threadmgr 3.74 (the CB waits, e.g. 0x8100f0e4): callbacks notified after the wait was satisfied,
                    // before the thread ran again, run before the call returns
                    if (Volatile.Read(ref PendingCallbacks) > 0 && CallbackDepth == 0)
                    {
                        CallbackProcessor?.Invoke(this);
                    }
                }
                finally
                {
                    CallbackWait = prev;
                }
            }
            else
            {
                InvokeGuarded(hleFunction, s);
            }

            if (hleFunction.CostClass == HleCost.ServiceCall)
            {
                Wait.ServiceCall(); // the caller waits for the server's reply in the kernel (Hle.HleCost.ServiceCall)
            }

            _deferredSchedulerCycles = outerDeferred; // what this call left uncharged is dropped: it was a kernel entry
            hleFunction.ChargedCycles += Core.ChargedCycles - charged0;
            if (sample)
            {
                hleFunction.AllocatedBytes += (GC.GetAllocatedBytesForCurrentThread() - alloc0) * period;
            }

            CompleteHleRecord(hleFunction, s->R[0]);
            if (dbg)
            {
                DebugHleReturn(hleFunction, s->R[0], a0, a1, a2, a3, lr);
            }
            else if (DebugMode.CollectHleErrors && !hleFunction.ReturnsValue && s->R[0] is >= 0x80000000 and < 0x81000000)
            {
                DebugMode.HleError(Name, hleFunction.Name, s->R[0], a0, a1, a2, a3, lr);
            }

            if (trace)
            {
                Log.Info($"  -> {hleFunction.Name} = 0x{s->R[0]:X} t={Util.GuestClock.Microseconds}");
            }

            if (traceSlot >= 0)
            {
                Capture.HleCallTrace.Returned(traceBuffer!, traceSlot, s->R[0]);
            }

            if (recordToken >= 0)
            {
                recorder!.Returned(recordToken, s->R[0]);
            }

            if (ContextReplaced)
            {
                ContextReplaced = false;
                _hleSeq++;
                bool nextSampleReplaced = DrawNextHleSample(period);
                _hleSampleNext = nextSampleReplaced;
                SplitAtHleReturn(hleFunction, sample || waits || nextSampleReplaced);
                if (s_gapTraceFirst != 0)
                {
                    GapTraceReturn(hleFunction);
                }

                NoteHleReturn(Environment.TickCount64, sample, full);
                _allocAtHleReturn = nextSampleReplaced ? GC.GetAllocatedBytesForCurrentThread() : -1;
                return;
            }
        }
        else
        {
            if (!hleFunction.WarnedUnimplemented)
            {
                hleFunction.WarnedUnimplemented = true;
                Log.WarnOnce($"nid{hleFunction.Nid}", $"Unimplemented HLE function {hleFunction.Library}::{hleFunction.Name} (NID 0x{hleFunction.Nid:X8}) called from 0x{s->R[14]:X8}");
            }
            if (dbg || DebugMode.CollectHleErrors)
            {
                DebugMode.HleUnimplemented(Name, hleFunction.Library, hleFunction.Name, hleFunction.Nid, lr);
            }

            s->R[0] = 0;
            if (traceSlot >= 0)
            {
                Capture.HleCallTrace.Returned(traceBuffer!, traceSlot, 0);
            }

            if (recordToken >= 0)
            {
                recorder!.Returned(recordToken, 0);
            }
        }
        // The stub's next instruction is "bx lr": return directly.
        Arm.BxWritePc(s, s->R[14]);
        _hleSeq++;
        // when the next call is a sample, the guest code stretch before it is timed from this return
        bool nextSample = DrawNextHleSample(period);
        _hleSampleNext = nextSample;
        SplitAtHleReturn(hleFunction, sample || waits || nextSample);
        if (s_gapTraceFirst != 0)
        {
            GapTraceReturn(hleFunction);
        }

        NoteHleReturn(Environment.TickCount64, sample, full);
        HleReturned?.Invoke(this, hleFunction);
        _allocAtHleReturn = nextSample ? GC.GetAllocatedBytesForCurrentThread() : -1;
    }

    /// <summary>
    /// Runs the HLE function; a bug in it (a .NET exception of the kinds a wrong guest argument or an unexpected
    /// sequence of calls raises) must not take the guest thread, and with it the process, down: it is logged with its
    /// stack once per function and the call fails with SCE_KERNEL_ERROR_ERROR, as a firmware function refusing the
    /// arguments would. Guest exits, faults and the other exceptions keep their meaning.
    /// </summary>
    private void InvokeGuarded(HleFunction hleFunction, CpuState* s)
    {
        try
        {
            Invoke(hleFunction, s->SvcImm);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException
                                      or NullReferenceException or ArithmeticException or FormatException)
        {
            if (!hleFunction.ExceptionLogged)
            {
                Log.Error($"HLE function {hleFunction.Library}::{hleFunction.Name} failed on thread '{Name}' (lr 0x{s->R[14]:X8}), returning an error to the guest: {e}");
            }

            hleFunction.ExceptionLogged = true;
            s->R[0] = unchecked((uint)SceError.ERROR);
        }
    }

    /// <summary>Calls a guest function on this (current) thread and returns R0. Re-entrant.</summary>
    public uint CallGuest(uint addr, params ReadOnlySpan<uint> args) => CallGuestOnStack(addr, 0, args);

    /// <summary>r1 when the last <see cref="CallGuestOnStack"/> returned (the high word of a 64-bit result).</summary>
    public uint LastCallR1 { get; private set; }

    /// <summary>The instruction at <paramref name="pc"/> as memory holds it (a 32-bit Thumb one with its first halfword
    /// in the high bits), for the fault message the log and the F8 capture carry. The CPU state does not always have
    /// it: the VFP handlers leave the word of an earlier exit there, and the decoder rewrites Thumb NEON into ARM form.</summary>
    private static uint InstructionWord(uint pc, bool thumb)
    {
        if (!thumb)
        {
            return GuestMemory.R32(pc);
        }

        ushort first = GuestMemory.Read<ushort>(pc);
        return Decoder.IsThumb32(first) && GuestMemory.IsMapped(pc + 2) ? ((uint)first << 16) | GuestMemory.Read<ushort>(pc + 2) : first;
    }

    /// <summary>For a jump to 0: the import a call through an unlinked stub (sub r12, pc, #8; mov pc, #0, so r12 = the
    /// stub) was meant to reach, for the fault message the log and the F8 capture carry; empty otherwise.</summary>
    private string UnlinkedImportCalled(CpuState* s)
    {
        uint stub = s->R[12];
        if (s->SvcPc != 0 || !GuestMemory.IsMapped(stub) || GuestMemory.R32(stub) != Loader.Linker.UnlinkedStubWord0
            || !_emu.Linker.TryGetBinding(stub, out uint nid, out string library))
        {
            return "";
        }

        return $": a call of the unlinked import stub 0x{stub:X8} (NID 0x{nid:X8}, library {library}), which no loaded module exports";
    }

    /// <summary>Like <see cref="CallGuest"/>, with sp set to <paramref name="stackTop"/> (0 = just below the current sp).</summary>
    public uint CallGuestOnStack(uint addr, uint stackTop, params ReadOnlySpan<uint> args)
    {
        CpuState* s = Core.State;
        CpuState saved = *s;
        try
        {
            uint sp = stackTop != 0 ? stackTop & ~7u : (s->R[13] - 64) & ~7u;
            if (stackTop != 0 && args.Length > 4)
            {
                sp = (sp - (uint)(args.Length - 4) * 4) & ~7u; // stack arguments below the given top
            }

            for (int i = 0; i < args.Length; i++)
            {
                if (i < 4)
                {
                    s->R[i] = args[i];
                }
                else
                {
                    GuestMemory.W32(sp + (uint)(i - 4) * 4, args[i]);
                }
            }
            s->R[13] = sp;
            s->R[14] = _emu.Kernel.ThreadExitTrap;
            s->R[15] = addr & ~1u;
            s->Thumb = addr & 1;
            if (_callDepth < GuestCallFramesKept)
            {
                ref GuestCallFrame frame = ref _guestCalls[_callDepth];
                frame.HleIndex = (_hleSeq & 1) == 1 ? (int)saved.SvcImm : -1;
                frame.Target = addr;
                frame.CallerLr = saved.R[14];
            }

            _callDepth++;
            s->Exit = ExitReason.None;
            return RunUntilTrap();
        }
        finally
        {
            _callDepth--;
            uint r0 = s->R[0];
            LastCallR1 = s->R[1];
            *s = saved;
            s->Exit = ExitReason.None;
        }
    }

    public bool WaitForExit(int timeoutMs) => _finished.Wait(timeoutMs);

    // ---- VM suspension (sceKernelSuspendThreadForVM / ForMono)
    public volatile int SuspendCount;
    private volatile bool _inGuest;
    internal bool InGuestCode => _inGuest;
    private readonly object _suspendLock = new();

    public void SuspendForVm()
    {
        lock (_suspendLock)
        {
            SuspendCount++;
        }

        Core.InterruptRequested = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (_inGuest && Status == ThreadStatus.Running && sw.ElapsedMilliseconds < 1000)
        {
            Thread.SpinWait(64);
        }
    }

    public bool ResumeForVm()
    {
        lock (_suspendLock)
        {
            if (SuspendCount == 0)
            {
                return false;
            }

            SuspendCount--;
            Monitor.PulseAll(_suspendLock);
            return true;
        }
    }

    /// <summary>The thread's process is suspended (an application sent to the background by the shell), and the thread
    /// may stop here: not while its process has a GPU scene open, which the other processes would wait for.</summary>
    private bool ProcessSuspended => _emu.Suspended && !RunsWhileSuspended && !_emu.Gpu.HasOpenScene(_emu.Pid);

    /// <summary>The emulation is paused (<see cref="EmulationPause"/>) and the thread may stop here: every thread but the
    /// one that has a GPU scene open, which goes on until it ends the scene so the GPU completes the frame.</summary>
    private bool PausedHere => EmulationPause.IsPaused && !FinishingScene;

    /// <summary>The thread submitted a BeginScene whose EndScene is still to come (<see cref="Emulator.OpenSceneThread"/>).</summary>
    public bool FinishingScene => ReferenceEquals(_emu.OpenSceneThread, this);

    private void ParkWhileSuspended()
    {
        using Scheduler.Blocked blocked = Scheduler.Block();
        lock (_suspendLock)
        {
            _parkedDepth = _callDepth; // save states: parked at a block boundary at this call depth
            try
            {
                while ((SuspendCount > 0 || ProcessSuspended || PausedHere || SaveHeld) && !Core.StopRequested)
                {
                    Monitor.Wait(_suspendLock, 50);
                }
            }
            finally
            {
                _parkedDepth = -1;
            }
        }
    }

    /// <summary>Wakes the thread if it is parked by a process suspension (the process resumed).</summary>
    public void WakeFromSuspend()
    {
        lock (_suspendLock)
        {
            Monitor.PulseAll(_suspendLock);
        }
    }

    /// <summary>Guest threads whose host thread is running, in every process (<see cref="EmulationPause"/>).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<GuestThread, byte> s_live = new();

    /// <summary>Guest threads whose host thread is running now.</summary>
    internal static int LiveCount => s_live.Count;

    /// <summary>The emulation was paused: every running guest thread leaves its guest code at the next block boundary
    /// and parks (threads blocked in HLE park when they return to guest code).</summary>
    internal static void InterruptAll()
    {
        foreach (GuestThread t in s_live.Keys)
        {
            t.Core.InterruptRequested = true;
        }
    }

    /// <summary>The emulation resumed: parked threads go on at once instead of at their next 50 ms check.</summary>
    internal static void WakeAll()
    {
        foreach (GuestThread t in s_live.Keys)
        {
            t.WakeFromSuspend();
        }
    }

    /// <summary>--trace-hle: the arguments that point at a printable C string (paths, object names), quoted.</summary>
    private static string TraceStrings(CpuState* s)
    {
        System.Text.StringBuilder? sb = null;
        for (int r = 0; r < 4; r++)
        {
            uint p = s->R[r];
            if (p < 0x10000 || !GuestMemory.IsMapped(p) || !GuestMemory.IsMapped(p + 63))
            {
                continue;
            }

            int n = 0;
            while (n < 64 && GuestMemory.Read<byte>(p + (uint)n) is >= 0x20 and < 0x7F)
            {
                n++;
            }

            if (n < 3 || (n < 64 && GuestMemory.Read<byte>(p + (uint)n) != 0))
            {
                continue;
            }

            (sb ??= new()).Append($" a{r}=\"{GuestMemory.ReadCString(p)}\"");
        }
        return sb?.ToString() ?? "";
    }

    /// <summary>Heuristic backtrace: stack words that point just after a BL/BLX in loaded code.</summary>
    /// <summary>Frames shown by Backtrace (--bt-depth).</summary>
    public static int BacktraceDepth = 10;

    public string Backtrace(CpuState* s)
    {
        var sb = new System.Text.StringBuilder();
        int found = 0;
        for (uint a = s->R[13]; a < StackAddr + StackSize && a < s->R[13] + (uint)(0x400 * BacktraceDepth / 5) && found < BacktraceDepth; a += 4)
        {
            uint v = GuestMemory.R32(a);
            if ((v & 1) == 0 || v < 0x81000000 || v >= 0x90000000)
            {
                continue;
            }

            uint ret = v & ~1u;
            uint hw1 = GuestMemory.Read<ushort>(ret - 4), hw2 = GuestMemory.Read<ushort>(ret - 2);
            bool bl = (hw1 & 0xF800) == 0xF000 && (hw2 & 0xD000) is 0xD000 or 0xC000;
            bool blxReg = (hw2 & 0xFF87) == 0x4780;
            if (!bl && !blxReg)
            {
                continue;
            }

            sb.Append($" {ret:X8}");
            found++;
        }
        return sb.ToString();
    }

    // ---- the last HLE calls of this thread (crash log, capture thread list, watchdog / hang reports); the results are
    //      filled in as calls return
    private const int HleRingSize = 16;
    private struct HleRecord
    {
        public HleFunction F; public uint A0, A1, A2, A3, Lr, Ret; public bool Returned; public long Frame;
    }
    private HleRecord[]? _hleRing;

    /// <summary>This thread's calls of the session capture's recording (<see cref="Capture.HleCallTrace"/>).</summary>
    private Capture.HleCallTrace.ThreadBuffer? _callTrace;
    private int _hleRingPos;

    private void RecordHle(HleFunction hleFunction, uint a0, uint a1, uint a2, uint a3, uint lr)
    {
        HleRecord[] ring = _hleRing ??= new HleRecord[HleRingSize];
        ring[_hleRingPos++ % HleRingSize] = new HleRecord { F = hleFunction, A0 = a0, A1 = a1, A2 = a2, A3 = a3, Lr = lr, Frame = VitaSharp.Core.Hle.Modules.Display.FramesPresented };
    }

    private void CompleteHleRecord(HleFunction hleFunction, uint ret)
    {
        // the call may have re-entered guest code (callbacks): only complete the record if it is still the newest one
        if (_hleRing is { } ring && _hleRingPos > 0 && ring[(_hleRingPos - 1) % HleRingSize].F == hleFunction)
        {
            ref HleRecord r = ref ring[(_hleRingPos - 1) % HleRingSize];
            r.Ret = ret;
            r.Returned = true;
        }
    }

    private void DebugHleReturn(HleFunction hleFunction, uint ret, uint a0, uint a1, uint a2, uint a3, uint lr)
    {
        if (!hleFunction.ReturnsValue && ret is >= 0x80000000 and < 0x81000000)
        {
            DebugMode.HleError(Name, hleFunction.Name, ret, a0, a1, a2, a3, lr);
        }
    }

    /// <summary>This thread's last HLE calls, oldest first, recorded in every mode (a call without a result has not
    /// returned: the thread is inside it, e.g. blocked in a wait, or it crashed there).</summary>
    public IEnumerable<string> RecentHleCalls(int max = HleRingSize)
    {
        if (_hleRing is not { } ring)
        {
            yield break;
        }

        int n = Math.Min(Math.Min(_hleRingPos, HleRingSize), max);
        for (int i = _hleRingPos - n; i < _hleRingPos; i++)
        {
            HleRecord r = ring[i % HleRingSize];
            if (r.F == null)
            {
                continue;
            }

            yield return $"f{r.Frame} {r.F.Name}(0x{r.A0:X}, 0x{r.A1:X}, 0x{r.A2:X}, 0x{r.A3:X}) lr=0x{r.Lr:X8} " + (r.Returned ? $"= 0x{r.Ret:X}" : "(not returned)");
        }
    }

    public string Describe()
    {
        CpuState* s = Core.State;
        string bt = Status == ThreadStatus.Dormant ? "" : " bt:" + Backtrace(s);
        string hle = (_hleSeq & 1) == 1 ? $" in {InWhat()}" : "";
        string host = BlockedInHost ? " (blocked in the host)" : "";
        string coreWait = CoreWaitCount > 0
            ? $" core-waits={CoreWaitCount} ({CoreWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms, {CoreBusyWaitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms of them with every core taken, longest {LongestCoreWaitMicroseconds / 1000.0:F2} ms behind [{LongestCoreWaitHolders}])"
            : "";
        // where the thread stands with the emulated cores now: running on one (or handed one), or in line for one
        string core = HasCore || CoreGranted ? " core=held" : Scheduler.IsWaitingForCore(this) ? " core=in-line" : "";
        // which emulated core it holds, or the one it last ran on (threadmgr places it there again when it can)
        int coreIndex = CoreIndex;
        int lastCore = LastCore;
        string cpu = coreIndex >= 0 ? $" cpu={coreIndex}" : lastCore >= 0 ? $" last-cpu={lastCore}" : "";
        // its place in the ready queue (1 = the next one dispatched): priority first, then arrival within the priority
        int place = Scheduler.PlaceInLine(this);
        string line = place > 0 ? $" line={place}" : "";
        long inLineSince = InLineSince;
        if (place > 0 && inLineSince != 0)
        {
            line += $" for {(Util.GuestClock.HostNow() - inLineSince) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms";
        }

        if (StarvedTurns > 0)
        {
            line += $" starved-turns={StarvedTurns}" + (StarvedTurn ? " (now)" : "");
        }

        int preemptions = Preemptions;
        string preempted = preemptions > 0 ? $" preempted={preemptions}" : "";
        int refusedDelays = RefusedDelays;
        string refused = refusedDelays > 0 ? $" refused-delays={refusedDelays}" : "";
        return $"'{Name}' uid=0x{Uid:X} prio={Priority} affinity=0x{Affinity:X} {Status}{core}{cpu}{line}{preempted}{refused}{hle}{host} wait=[{WaitingOn}] pc=0x{s->R[15]:X8} lr=0x{s->R[14]:X8} sp=0x{s->R[13]:X8}{DescribeHleGaps()}{DescribeTimeSplit()}{DescribeCallbacks()}{DescribeGuestCalls()}{DescribeHostActivity()}{coreWait}{bt}";
    }

    /// <summary>The host activity of the thread (<see cref="HostActivity"/>): " activity=[...]"; empty without one.</summary>
    internal string DescribeHostActivity()
    {
        Func<string>? activity = HostActivity;
        return activity == null ? "" : $" activity=[{activity()}]";
    }

    /// <summary>
    /// The guest calls the thread is inside, outermost first (F8 threads_*.txt, the stall report, the save state's "not
    /// at a safe point" reason): " guest-calls=[sceMp4OpenFile (lr 0x81685B6D) -> 0x81685A45]"; empty at depth 0.
    /// </summary>
    internal string DescribeGuestCalls()
    {
        int depth = _callDepth;
        if (depth <= 0)
        {
            return "";
        }

        var text = new System.Text.StringBuilder(" guest-calls=[");
        int kept = Math.Min(depth, GuestCallFramesKept);
        for (int i = 0; i < kept; i++)
        {
            GuestCallFrame frame = _guestCalls[i];
            if (i > 0)
            {
                text.Append(", ");
            }

            string from = frame.HleIndex >= 0 ? _emu.Hle.GetFunction((uint)frame.HleIndex).Name : "host code";
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{from} (lr 0x{frame.CallerLr:X8}) -> 0x{frame.Target:X8}");
        }

        if (depth > kept)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $", {depth - kept} deeper");
        }

        return text.Append(']').ToString();
    }

    /// <summary>The thread's callback state for the thread list (F8 threads_*.txt): notified callbacks not run yet and,
    /// inside a running callback, that they are held until it returns (callbacks do not nest).</summary>
    private string DescribeCallbacks()
    {
        int pending = Volatile.Read(ref PendingCallbacks);
        if (CallbackDepth > 0)
        {
            return $" in-callback pending-callbacks={pending} (held until the callback returns: callbacks do not nest)";
        }

        return pending > 0 ? $" pending-callbacks={pending}" : "";
    }

    public void RequestStop()
    {
        Core.StopRequested = true;
        lock (WaitLock)
        {
            // again under WaitLock: a Start running now resets the flag under it, and must not undo this stop
            Core.StopRequested = true;
            Monitor.PulseAll(WaitLock);
        }
    }

    public void DumpState()
    {
        CpuState* s = Core.State;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Thread '{Name}' state:");
        for (int i = 0; i < 16; i++)
        {
            sb.Append($" R{i}={s->R[i]:X8}{(i % 4 == 3 ? "\n" : "")}");
        }

        sb.AppendLine($" CPSR={s->Cpsr:X8} FPSCR={s->Fpscr:X8} T={s->Thumb}");
        sb.AppendLine($" pc {_emu.Kernel.Symbolize(s->R[15])}, lr {_emu.Kernel.Symbolize(s->R[14])}");
        sb.Append(" backtrace:");
        foreach (string a in Backtrace(s).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            sb.Append(' ').Append(_emu.Kernel.Symbolize(Convert.ToUInt32(a, 16)));
        }

        sb.AppendLine();
        foreach (string call in RecentHleCalls())
        {
            sb.AppendLine(" hle " + call);
        }

        Log.Error(sb.ToString());
    }

    public void Dispose()
    {
        Core.Dispose();
    }
}
