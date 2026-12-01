using VitaSharp.Core.Cpu;
using VitaSharp.Core.Hle;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Save states (docs/notes/save-states.md): a guest thread is saved only at a safe point, where its whole state is
/// guest state:
/// <list type="bullet">
/// <item>parked at a block boundary at call depth 0 (the emulation is paused);</item>
/// <item>blocked inside an HLE wait at call depth 0: saved as "about to issue the call" (PC = the SVC, registers as at
/// the call), and the wait is issued again on load with its timeout restarted;</item>
/// <item>dormant (created and not started, or ended).</item>
/// </list>
/// A thread inside a guest callback (nested <see cref="CallGuest"/> frames) or busy in host code is not at a safe
/// point: the save resumes the emulation for a moment and retries.
/// </summary>
public sealed unsafe partial class GuestThread
{
    /// <summary>Call depth at which the thread is parked at a block boundary; -1 while it is not parked.</summary>
    private volatile int _parkedDepth = -1;

    /// <summary>The thread is parked at a safe point (a suspended process, a paused emulation, a save state): it runs
    /// no guest code until it is let go. Tests wait for it instead of sleeping for a while.</summary>
    internal bool IsParked => _parkedDepth >= 0;
    /// <summary>Incremented on entering and on leaving an HLE call: odd while inside one.</summary>
    private volatile int _hleSeq;
    /// <summary>The mutex lock count a condition wait released (given back to the thread when its wait is reissued).</summary>
    internal int _condWaitCount;
    /// <summary>Set on a restored thread whose condition wait is reissued: the lock count it released before the save
    /// (the reissued wait takes it back after the signal without releasing the mutex again, which another thread may
    /// own by now).</summary>
    internal int _condReissueCount;
    /// <summary>A restored thread that was blocked in a wait when the state was saved (it issues that wait again).</summary>
    internal bool _reissuesWait;

    /// <summary>A restored thread's reissued wait is queued on its object again (or the wait already returned, or the
    /// thread ended): signals sent from now on reach it, as they did in the saved session.</summary>
    internal bool WaitReissued => !IsLive || _hleSeq >= 2 || (_hleSeq == 1 && (Status == ThreadStatus.Waiting || BlockedInHost));

    private volatile bool _saveHold;

    /// <summary>A save state is being taken: the thread parks at its next block boundary at call depth 0 while the
    /// emulation (and the guest clock) still runs, so threads inside guest callbacks and module service threads
    /// (the GXM display queue waits for vblanks in its callback) get to a safe point. Not the thread that has a GPU
    /// scene open: it runs on until the scene ends.</summary>
    private bool SaveHeld => _saveHold && _callDepth == 0 && !FinishingScene;

    /// <summary>
    /// A service thread (<see cref="GuestThread.HostBody"/>) whose body never waits on its own between pieces of work
    /// (the compat core's runner runs the PSP core in slices): it calls <see cref="ParkAtSafePoint"/> between them, a
    /// save or load holds it like a guest thread (<see cref="HoldForSave"/>), it is at a safe point only while parked
    /// there, and it stops while the emulation is paused.
    /// </summary>
    public bool ParksAtSafePoints { get; set; }

    /// <summary>The body of a <see cref="ParksAtSafePoints"/> thread should park now (the emulation is paused, or a
    /// save or load holds it): a wait of its own ends early to reach <see cref="ParkAtSafePoint"/>.</summary>
    public bool ShouldParkAtSafePoint => _saveHold || PausedHere;

    /// <summary>A <see cref="ParksAtSafePoints"/> thread's safe point, between two pieces of its work: it parks here
    /// while the emulation is paused or a save or load holds it (or until it is asked to stop).</summary>
    public void ParkAtSafePoint()
    {
        if (!ShouldParkAtSafePoint)
        {
            return;
        }

        using Scheduler.Blocked blocked = Scheduler.Block();
        lock (_suspendLock)
        {
            _parkedDepth = _callDepth;
            try
            {
                while (ShouldParkAtSafePoint && !Core.StopRequested)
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

    internal void HoldForSave(bool hold)
    {
        lock (_suspendLock)
        {
            _saveHold = hold;
            Monitor.PulseAll(_suspendLock);
        }
        if (hold)
        {
            Core.InterruptRequested = true;
        }
    }

    /// <summary>The host thread is running (started and not ended).</summary>
    public bool IsLive => !_finished.IsSet;

    internal int HleSequence => _hleSeq;

    /// <summary>How this thread is saved.</summary>
    internal enum SafeKind
    {
        Dormant, Parked, Reissue, HostBody
    }

    /// <summary>Null when the thread is at a safe point (<paramref name="kind"/> says which), else why not.</summary>
    internal string? SafePointProblem(out SafeKind kind)
    {
        kind = SafeKind.Dormant;
        if (!IsLive)
        {
            return null;
        }

        if (HostBody != null)
        {
            kind = SafeKind.HostBody;
            if (ParksAtSafePoints)
            {
                return IsParked ? null : $"thread '{Name}' (host) is not parked at its safe point yet";
            }

            return BlockedInHost && _callDepth == 0 ? null : $"thread '{Name}' (host) is busy (depth {_callDepth}, parked {_parkedDepth}, {Status}, in {InWhat()}){DescribeGuestCalls()}";
        }
        int parked = _parkedDepth;
        if (parked == 0)
        {
            kind = SafeKind.Parked;
            return null;
        }
        if (parked > 0 || _callDepth > 0)
        {
            return $"thread '{Name}' is inside a guest callback{DescribeGuestCalls()}";
        }

        if ((_hleSeq & 1) == 1 && (Status == ThreadStatus.Waiting || BlockedInHost))
        {
            HleFunction hleFunction = _emu.Hle.GetFunction(Core.State->SvcImm);
            // a condition wait that was signalled and now waits for its mutex: reissuing it would wait for a new signal
            if (CurrentWaitSync is Mutex && hleFunction.Name.Contains("Cond", StringComparison.Ordinal))
            {
                return $"thread '{Name}' is taking back a mutex in {hleFunction.Name}";
            }

            kind = SafeKind.Reissue;
            return null;
        }
        if ((_hleSeq & 1) == 1)
        {
            return $"thread '{Name}' is busy in {_emu.Hle.GetFunction(Core.State->SvcImm).Name}";
        }

        return $"thread '{Name}' is running guest code";
    }

    private string InWhat() => (_hleSeq & 1) == 1 ? _emu.Hle.GetFunction(Core.State->SvcImm).Name : "guest code";

    /// <summary>The status and, inside an HLE call, its name ("Running in sceKernelLoadStartModule"), for wait graphs.</summary>
    internal string ShortState() => (_hleSeq & 1) == 1 ? $"{Status} in {InWhat()}" : Status.ToString();

    internal void WriteSnapshot(SnapshotWriter w, SafeKind kind)
    {
        w.Write(Uid);
        w.Write(Name);
        w.Write(Entry);
        w.Write(InitPriority);
        w.Write(Priority);
        w.Write(Attr);
        w.Write(Affinity);
        w.Write(StackAddr);
        w.Write(StackSize);
        w.Write(TlsBase);
        w.Write((int)kind);
        w.Write(ExitStatus);
        w.Write(WakeupCount);
        w.Write(SignalPending);
        w.Write(PendingCallbacks);
        w.Write(SuspendCount);
        w.Write(OpenCount);
        w.Write(OwnerPid);
        // a reissued condition wait takes back the lock count it released (CondReissueCount)
        CondVar? cond = kind == SafeKind.Reissue ? CurrentWaitSync as CondVar : null;
        w.Write(cond?.Mutex.Uid ?? 0);
        w.Write(cond != null ? _condWaitCount : 0);
        WriteCpu(w, Core.State, kind == SafeKind.Reissue);
        // appended after the registers, read only when present: a state of a build before it has none (its threads were
        // all user threads), and a build before it ignores the rest of the record
        w.Write(KernelMode);
        // appended after it the same way: the privileged state of a thread in a kernel exception handler (the mode,
        // the banked registers, the fault registers) and its exception stacks (SceExcpmgr, GuestThread.Exceptions)
        WriteExceptionState(w, Core.State);
    }

    internal static void WriteCpu(SnapshotWriter w, CpuState* s, bool reissue)
    {
        for (int i = 0; i < 15; i++)
        {
            w.Write(s->R[i]);
        }

        w.Write(reissue ? s->SvcPc : s->R[15]);
        w.Write(s->N);
        w.Write(s->Z);
        w.Write(s->C);
        w.Write(s->V);
        w.Write(s->Q);
        w.Write(s->GE);
        w.Write(s->Thumb);
        w.Write(s->ITState);
        w.Write(s->Fpscr);
        w.Write(s->TpidrUro);
        w.Write(s->TpidrUrw);
        w.Write(s->ExclusiveAddr);
        w.Write(s->ExclusiveValue);
        w.Write(s->ExclusiveValid);
        w.Write(s->ExclusiveGen);
        for (int i = 0; i < 32; i++)
        {
            w.Write(s->D[i]);
        }
    }

    internal static void ReadCpu(SnapshotReader r, CpuState* s)
    {
        for (int i = 0; i < 16; i++)
        {
            s->R[i] = r.ReadUInt32();
        }

        s->N = r.ReadUInt32();
        s->Z = r.ReadUInt32();
        s->C = r.ReadUInt32();
        s->V = r.ReadUInt32();
        s->Q = r.ReadUInt32();
        s->GE = r.ReadUInt32();
        s->Thumb = r.ReadUInt32();
        s->ITState = r.ReadUInt32();
        s->Fpscr = r.ReadUInt32();
        s->TpidrUro = r.ReadUInt32();
        s->TpidrUrw = r.ReadUInt32();
        s->ExclusiveAddr = r.ReadUInt32();
        s->ExclusiveValue = r.ReadUInt64();
        r.ReadUInt32(); // valid: a reservation does not survive the load (a spurious STREX failure is architecturally allowed)
        s->ExclusiveValid = 0;
        s->ExclusiveGen = r.ReadUInt32();
        for (int i = 0; i < 32; i++)
        {
            s->D[i] = r.ReadUInt64();
        }

        s->Exit = ExitReason.None;
    }

    /// <summary>A thread recreated from a save state (its stack and TLS are restored guest memory).</summary>
    private GuestThread(Emulator emu, SnapshotReader r, out SafeKind kind, out int condMutex, out int condCount)
    {
        _emu = emu;
        Uid = r.ReadInt32();
        Name = r.ReadStringNotNull();
        Entry = r.ReadUInt32();
        InitPriority = r.ReadInt32();
        Priority = r.ReadInt32();
        Attr = r.ReadUInt32();
        Affinity = r.ReadInt32();
        StackAddr = r.ReadUInt32();
        StackSize = r.ReadUInt32();
        TlsBase = r.ReadUInt32();
        kind = (SafeKind)r.ReadInt32();
        ExitStatus = r.ReadInt32();
        WakeupCount = r.ReadInt32();
        SignalPending = r.ReadBool();
        PendingCallbacks = r.ReadInt32();
        SuspendCount = r.ReadInt32();
        OpenCount = r.ReadInt32();
        OwnerPid = r.ReadInt32();
        condMutex = r.ReadInt32();
        condCount = r.ReadInt32();
        OnSystemCore = emu.RunsOnSystemCore;
        Core = new CpuCore(emu.Code, emu.Space.Base, inLagLedger: false); // in the ledger while its host thread runs
        Core.Phases.ThreadName = Name;
        Hle = new HleContext { Cpu = Core.State, Thread = this, Emu = emu };
        ReadCpu(r, Core.State);
        KernelMode = !r.AtEnd && r.ReadBool();
        if (!r.AtEnd)
        {
            ReadExceptionState(r, Core.State);
        }

        Status = kind is SafeKind.Dormant ? ThreadStatus.Dormant : ThreadStatus.Ready;
        _reissuesWait = kind == SafeKind.Reissue;
    }

    internal static GuestThread ReadSnapshot(Emulator emu, SnapshotReader r, out SafeKind kind, out int condMutex, out int condCount)
        => new(emu, r, out kind, out condMutex, out condCount);

    /// <summary>Starts the host thread of a restored live thread: it runs on from the restored registers (parking first
    /// while the emulation is paused).</summary>
    internal void StartRestored()
    {
        if (_emu != null && ExceptionManager(ExceptionDataAbort, out _) is { } manager && manager.ExceptionHandlers(ExceptionDataAbort).Count > 0)
        {
            ArmDataAborts(_emu); // the restored system has a data abort handler
        }

        if (HostBody != null)
        {
            // a service thread its owner took back from the state (IServiceThreadOwner): its body is the emulator's
            // code, which starts again from the top (it keeps nothing in the guest registers)
            lock (WaitLock)
            {
                Status = ThreadStatus.Dormant;
            }

            Start(0, 0);
            return;
        }

        lock (WaitLock)
        {
            Status = ThreadStatus.Running;
            _finished.Reset();
            Core.StopRequested = false;
            _host = new Thread(HostMain, 256 * 1024) { Name = $"Guest:{Name}", IsBackground = true };
            _host.Start();
        }
    }

    /// <summary>A host-body thread kept across a load takes the UID it had in the saved session.</summary>
    internal void Rekey(int uid) => Uid = uid;
}
