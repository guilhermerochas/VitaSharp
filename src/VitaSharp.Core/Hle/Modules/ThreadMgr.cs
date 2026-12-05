using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Mutex = VitaSharp.Core.Kernel.Mutex;
using Semaphore = VitaSharp.Core.Kernel.Semaphore;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>SceThreadmgr + the thread/synchronisation parts of SceLibKernel.</summary>
public sealed partial class ThreadMgr : HleModule
{
    const int SCE_KERNEL_THREAD_ID_SELF = 0;

    GuestThread Self => GuestThread.Current!;
    T? Obj<T>(int uid) where T : KernelObject => K.Objects.Get<T>(uid);

    // ------------------------------------------------------------------ threads

    /// <summary>
    /// SCE_KERNEL_DEFAULT_PRIORITY (0x10000100) means "the default user priority" and games pass it as
    /// "default + n" / "default - n"; taken literally it is the lowest priority there is, so the strict-priority
    /// scheduler would starve such threads (God of War's Bink video threads, auto-load threads).
    /// </summary>
    public static int ResolvePriority(int priority) => Kernel.Kernel.ResolvePriority(priority);

    [Hle]
    internal int sceKernelCreateThread(string name, uint entry, int initPriority, int stackSize, uint attr, int cpuAffinityMask, uint option)
    {
        if (entry == 0) return SceError.INVALID_ARGUMENT;
        int prio = ResolvePriority(initPriority);
        var t = K.CreateThread(name, entry, prio, (uint)Math.Max(stackSize, 0x1000), attr, cpuAffinityMask);
        return t.Uid;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    [Hle("ksceKernelStartThread")]
    internal int sceKernelStartThread(int thid, uint argSize, uint argp)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        // the caller goes on before the new thread runs (GuestThread.StartedBy)
        return t.Start(argSize, argp, GuestThread.Current);
    }

    [Hle(Cost = HleCost.SchedulerWait)] void sceKernelExitThread(int status) => throw new GuestThreadExitException(status, false);
    [Hle] void sceKernelExitDeleteThread(int status) => throw new GuestThreadExitException(status, true);

    [Hle]
    internal int sceKernelDeleteThread(int thid)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        if (t.Status != ThreadStatus.Dormant) return SceError.NOT_DORMANT;
        K.DeleteThread(t);
        return 0;
    }

    /// <summary>Returns 0 when the thread ended; its exit status goes to <paramref name="stat"/> only (FW 3.74
    /// SceKernelThreadMgr 0x81004BA8, for a thread already ended and for one that ends during the wait).</summary>
    [Hle("sceKernelWaitThreadEnd", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitThreadEndCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    [Hle("ksceKernelWaitThreadEnd")]
    internal int sceKernelWaitThreadEnd(int thid, Ptr<int> stat, Ptr<uint> timeout)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        if (t == Self) return SceError.ILLEGAL_THREAD_ID;
        int r;
        lock (t.WaitLock)
        {
            // static predicate and a cached description: a closure, its delegate and the string per call before
            r = Kernel.Wait.Until(t.WaitLock, t, static thread => thread.Status == ThreadStatus.Dormant, timeout, null, t.EndWaitDescription);
        }
        if (r == SceError.OK)
        {
            stat.TrySet(t.ExitStatus);
        }

        return r;
    }

    // ------------------------------------------------------------------ thread signals (libult parks/unparks workers with these)

    /// <summary>sceKernelWaitSignal(unk, delay, timeout): blocks until another thread sent this thread a signal, then consumes it.
    /// A pending signal is consumed at once without touching timeout; delay is ignored (as Vita3K).</summary>
    [Hle("sceKernelWaitSignal", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitSignalCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    [Hle("_sceKernelWaitSignal")]
    [Hle("_sceKernelWaitSignalCB", CallbackWait = true)]
    int sceKernelWaitSignal(uint unk, uint delay, Ptr<uint> timeout)
    {
        var t = Self;
        lock (t.SignalLock)
        {
            int r = Kernel.Wait.Until(t.SignalLock, t, static th => th.SignalPending, timeout, null, "signal");
            if (r == SceError.OK) t.SignalPending = false;
            return r;
        }
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelSendSignal(int thid)
    {
        if (thid == SCE_KERNEL_THREAD_ID_SELF) return SceError.ILLEGAL_THREAD_ID; // Vita3K
        var t = K.GetThread(thid);
        if (t == null) { Log.Warn($"sceKernelSendSignal(0x{thid:X}): unknown thread"); return SceError.UNKNOWN_THREAD_ID; }
        lock (t.SignalLock)
        {
            if (t.SignalPending) { Log.Debug($"sceKernelSendSignal({t.Name}): already sent"); return SceError.ALREADY_SENT; }
            t.SignalPending = true;
            Monitor.PulseAll(t.SignalLock);
        }
        return 0;
    }

    [Hle(Cost = HleCost.UserInline)] internal int sceKernelGetThreadId() => Self.Uid;

    [Hle]
    [Hle("ksceKernelGetThreadCurrentPriority")] // same NID exported under the kernel name by early firmware
    int sceKernelGetThreadCurrentPriority() => Self.Priority;

    [Hle(Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelChangeThreadPriority2", Cost = HleCost.SchedulerWait)]
    internal int sceKernelChangeThreadPriority(int thid, int priority)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        if (priority == 0) priority = t.InitPriority;
        t.Priority = ResolvePriority(priority);
        Scheduler.PriorityChanged(t); // threadmgr reschedules on the change: a runner now below a waiter gives way at once
        return 0;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    internal int sceKernelChangeThreadCpuAffinityMask(int thid, int mask)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        int old = t.Affinity;
        t.Affinity = mask;
        Scheduler.AffinityChanged(t); // a runner whose core left its mask moves at once
        return old;
    }

    [Hle("sceKernelGetThreadCpuAffinityMask")]
    [Hle("sceKernelGetThreadCpuAffinityMask2")]
    int sceKernelGetThreadCpuAffinityMask(int thid)
    {
        var t = K.GetThread(thid);
        return t == null ? SceError.UNKNOWN_THREAD_ID : t.Affinity;
    }

    // ------------------------------------------------------------------ VFP exception mask (kernel TLS word 4)

    const uint VfpExceptionBits = 0x0800009F; // IOC DZC OFC UFC IXC IDC QC

    ref int VfpExceptionWord(GuestThread t) => ref GuestMemory.Ref<int>(t.TlsBase + GuestThread.TlsVfpException * 4);

    /// <summary>mask = set | (mask &amp; ~clear). VitaSharp raises no VFP traps; the mask is only kept for the getter.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelChangeThreadVfpException(uint clear, uint set)
    {
        if (((clear | set) & ~VfpExceptionBits) != 0 || (clear & set) != 0) return SceError.INVALID_ARGUMENT;
        ref int w = ref VfpExceptionWord(Self);
        w = (int)(set | ((uint)w & ~clear));
        return 0;
    }

    [Hle] int sceKernelGetCurrentThreadVfpException() => VfpExceptionWord(Self);

    /// <summary>sceKernelGetProcessId (also ksceKernelGetProcessId, the same NID): the calling thread's process; a
    /// kernel thread's is the kernel (<see cref="KernelSpace.KernelPid"/>).</summary>
    [Hle]
    int sceKernelGetProcessId() => Self.KernelMode ? KernelSpace.KernelPid : Emu.Pid;

    /// <summary>Class of the threadmgr object behind a UID (thread 1 ... simple event 13; see KernelObject.UidClass).</summary>
    [Hle]
    internal int sceKernelGetThreadmgrUIDClass(int uid)
    {
        if (K.GetThread(uid) != null) return 1;
        var o = K.Objects.Get<KernelObject>(uid);
        return o == null || o.UidClass == 0 ? SceError.INVALID_UID : o.UidClass;
    }

    /// <summary>Only NOUSE_VFP (0x01000000) and USER (0x80000000) may change; nothing visible changes (Vita3K).</summary>
    [Hle]
    int sceKernelChangeCurrentThreadAttr(uint clearAttr, uint setAttr)
        => ((clearAttr | setAttr) & ~0x81000000u) != 0 ? SceError.ILLEGAL_ATTR : 0;

    /// <summary>Free bytes left on the calling thread's stack (sp - stack base), 0 if sp is outside it.</summary>
    [Hle]
    unsafe int sceKernelCheckThreadStack()
    {
        var t = Self;
        uint sp = t.Core.State->R[13];
        return sp >= t.StackAddr && sp <= t.StackAddr + t.StackSize ? (int)(sp - t.StackAddr) : 0;
    }

    /// <summary>SceKernelThreadRunStatus (0x34): size, then cpuInfo[4] {processId, threadId, priority}: the threads
    /// holding the three user cores; the fourth (system) core reports nothing.</summary>
    [Hle]
    int sceKernelGetThreadRunStatus(int thid, uint status)
    {
        if (K.GetThread(thid) == null) return SceError.UNKNOWN_THREAD_ID;
        Span<byte> full = stackalloc byte[0x34];
        full.Clear();
        KernelInfo.Put(full, 0, 0x34);
        int i = 0;
        foreach (var t in K.Threads)
        {
            if (i >= 3) break;
            if (!t.HasCore) continue;
            KernelInfo.Put(full, 4 + i * 12, Emu.Pid);
            KernelInfo.Put(full, 8 + i * 12, t.Uid);
            KernelInfo.Put(full, 12 + i * 12, t.Priority);
            i++;
        }
        return KernelInfo.Write(status, full);
    }

    /// <summary>SceKernelSystemInfo (0x48): size, activeCpuMask, cpuInfo[4] {idleClock u64, comesOutOfIdleCount,
    /// threadSwitchCount}. Three user cores active; no scheduler statistics are kept, so counters are 0.</summary>
    [Hle]
    int sceKernelGetSystemInfo(uint info)
    {
        Span<byte> full = stackalloc byte[0x48];
        full.Clear();
        KernelInfo.Put(full, 0, 0x48);
        KernelInfo.Put(full, 4, 0x7);
        return KernelInfo.Write(info, full);
    }


    /// <summary>sceKernelCreateThreadForUser opt (0x18): +0 size, +4 stack_size, +8 attr, +0xC cpu_affinity_mask,
    /// +0x10 opt_param, +0x14 caller_address.</summary>
    [Hle]
    int sceKernelCreateThreadForUser(uint namePtr, uint entry, int initPriority, uint opt)
    {
        if (namePtr == 0) return unchecked((int)0x80022005); // SCE_KERNEL_ERROR_INVALID_MEMORY_ACCESS
        if (entry == 0) return SceError.ILLEGAL_ADDR;
        if (opt == 0) return SceError.ILLEGAL_ADDR;
        int stackSize = (int)GuestMemory.R32(opt + 4);
        uint attr = GuestMemory.R32(opt + 8);
        int affinity = (int)GuestMemory.R32(opt + 0xC);
        if (stackSize <= 0) return SceError.ILLEGAL_STACK_SIZE;
        if ((affinity & ~0x70000) != 0) return SceError.ILLEGAL_CPU_AFFINITY_MASK;
        if ((attr & ~(0x2000u | 0x01000000u | 0x04000000u | 0x80000000u)) != 0) return SceError.ILLEGAL_ATTR;
        int prio = initPriority == 0 ? Self.Priority : ResolvePriority(initPriority);
        if (prio is < 64 or > 191) return SceError.ILLEGAL_PRIORITY;
        var t = K.CreateThread(GuestMemory.ReadCString(namePtr), entry, prio, (uint)Math.Max(stackSize, 0x1000), attr, affinity);
        return t.Uid;
    }

    /// <summary>The shortest delay threadmgr arms (FW 3.74, os0:kd/threadmgr.skprx, the delay common to every
    /// sceKernelDelayThread* export): a request of 1 to 199 us waits 200 us.</summary>
    internal const uint MinimumDelayUs = 200;

    /// <summary>The floor of the *200 exports (sceKernelDelayThread200, sceKernelDelayThreadCB200): threadmgr raises a
    /// request under 201 us to 201 us before the common delay.</summary>
    internal const uint Delay200FloorUs = 201;

    /// <summary>The delay threadmgr arms for a request of <paramref name="usec"/>: 0 stays 0 (its own case), 1 to 199
    /// become <see cref="MinimumDelayUs"/>.</summary>
    internal static uint ArmedDelayUs(uint usec)
    {
        if (usec != 0 && usec < MinimumDelayUs)
        {
            return MinimumDelayUs;
        }

        return usec;
    }

    [Hle("sceKernelDelayThread", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelDelayThreadCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    internal int sceKernelDelayThread(uint usec)
    {
        if (usec == 0 && !ZeroDelayYields && RefusesZeroDelay(Self))
        {
            Self.CountRefusedDelay();
            Thread.Yield(); // the host's other threads only: the thread keeps its emulated core, as on the console
            return SceError.INVALID_ARGUMENT;
        }

        Kernel.Wait.Sleep(ArmedDelayUs(usec));
        return 0;
    }

    /// <summary>The last SDK version whose programs may delay for 0 us.</summary>
    internal const uint LastSdkWithZeroDelay = 0x020FFFFF;

    /// <summary>VITASHARP_DELAY_ZERO=yield (A/B): a delay of 0 us succeeds for every program, as before 03/12/2026.</summary>
    internal static bool ZeroDelayYields { get; set; } = Environment.GetEnvironmentVariable(EnvVars.DelayZero) == "yield";

    /// <summary>
    /// threadmgr 3.74 (0x810047b0, the delay common to every sceKernelDelayThread* export): a delay of 0 us is
    /// INVALID_ARGUMENT, with no wait and no reschedule, for the kernel process and for a process built with an SDK
    /// newer than <see cref="LastSdkWithZeroDelay"/>. An older one, or one with no SDK version, is served. The *200
    /// exports raise the request first, so they never get here with 0.
    /// </summary>
    private static bool RefusesZeroDelay(GuestThread thread)
        => thread.KernelMode || ProcessSdkVersion(thread.Process.Linker.ProcessParam) > LastSdkWithZeroDelay;

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelDelayThread200(uint usec)
    {
        Kernel.Wait.Sleep(Math.Max(usec, Delay200FloorUs));
        return 0;
    }

    /// <summary>DelayThreadCB with the 201 us floor; runs the callbacks that arrive.</summary>
    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelDelayThreadCB200(uint usec)
    {
        Kernel.Wait.Sleep(Math.Max(usec, Delay200FloorUs));
        if (Self.PendingCallbacks > 0)
        {
            ProcessCallbacks(Self);
        }

        return 0;
    }

    // firmware 0.89x NIDs of sceKernelWaitThreadEnd(CB)
    [Hle(Cost = HleCost.SchedulerWait)] int sceKernelWaitThreadEnd_089(int thid, Ptr<int> stat, Ptr<uint> timeout) => sceKernelWaitThreadEndThroughEntry(thid, stat, timeout);
    [Hle(Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelWaitThreadEndCB_089(int thid, Ptr<int> stat, Ptr<uint> timeout) => sceKernelWaitThreadEndThroughEntry(thid, stat, timeout);

    static long _getThreadInfoCalls;

    [Hle]
    int sceKernelGetThreadInfo(int thid, uint info)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        if ((++_getThreadInfoCalls & 0x3FFFFF) == 0) // debug: games poll this to join threads; show what they wait for
            Log.Info($"sceKernelGetThreadInfo polled {_getThreadInfoCalls} times, now '{t.Name}' ({t.Status}, wait {t.WaitingOn}) from {Self.Name}");
        if (info == 0) return SceError.ILLEGAL_ADDR;
        uint size = GuestMemory.R32(info);
        // a size larger than SceKernelThreadInfo (0x80) is refused like the other Get*Info calls (Vita3K): a larger
        // one (Injustice's render thread) made the copy below throw and kill the thread, or overrun the guest struct
        if (size > 0x80) return SceError.NO_MEMORY;
        // SceKernelThreadInfo built on the stack (games poll this every frame to join threads)
        Span<byte> buf = stackalloc byte[0x80];
        buf.Clear();
        int o = 0;
        void U32(Span<byte> b, uint v) { System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(b[o..], v); o += 4; }
        U32(buf, size);
        U32(buf, (uint)Emu.Pid);                           // processId
        var nameField = buf.Slice(o, 32);
        int nameLen = Math.Min(31, System.Text.Encoding.UTF8.GetByteCount(t.Name));
        Span<byte> nameBytes = stackalloc byte[System.Text.Encoding.UTF8.GetMaxByteCount(31)];
        if (System.Text.Encoding.UTF8.GetByteCount(t.Name) <= nameBytes.Length) System.Text.Encoding.UTF8.GetBytes(t.Name, nameBytes);
        else System.Text.Encoding.UTF8.GetBytes(t.Name).AsSpan(0, nameLen).CopyTo(nameBytes);
        nameBytes[..nameLen].CopyTo(nameField);
        o += 32;
        U32(buf, t.Attr);
        U32(buf, (uint)t.Status);
        U32(buf, t.Entry);
        U32(buf, t.StackAddr);
        U32(buf, t.StackSize);
        U32(buf, (uint)t.InitPriority);
        U32(buf, (uint)t.Priority);
        U32(buf, (uint)t.Affinity);
        U32(buf, (uint)t.Affinity);
        U32(buf, 0); U32(buf, 0);                          // cpu ids
        U32(buf, 0); U32(buf, 0);                          // waitType / waitId
        U32(buf, (uint)t.ExitStatus);
        U32(buf, 0); U32(buf, 0);                          // runClocks
        buf[..(int)Math.Min(size, (uint)buf.Length)].CopyTo(GuestMemory.Span(info, (int)size));
        return 0;
    }

    [Hle]
    unsafe int sceKernelGetThreadStackFreeSize(int thid)
    {
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        if (t.Status == ThreadStatus.Dormant) return (int)t.StackSize;
        uint sp = t.Core.State->R[13]; // Vita3K: sp - stack base
        return sp > t.StackAddr && sp <= t.StackAddr + t.StackSize ? (int)(sp - t.StackAddr) : 0;
    }

    [Hle(Cost = HleCost.UserInline)]
    uint sceKernelGetTLSAddr(int key)
    {
        if (key < 0 || key >= 0x100) return 0;
        return Self.TlsBase + (uint)key * 4;
    }

    /// <summary>TLS slot address of another thread (0 = the calling thread); NULL for an unknown thread or key.</summary>
    [Hle(Cost = HleCost.UserLibrary)]
    uint sceKernelGetThreadTLSAddr(int thid, int key)
    {
        if (key < 0 || key >= 0x100) return 0;
        var t = K.GetThread(thid);
        return t == null ? 0 : t.TlsBase + (uint)key * 4;
    }

    [Hle] int sceKernelCheckWaitableStatus() => 0;
    [Hle] int sceKernelGetThreadExitStatus(int thid, Ptr<int> status) { var t = K.GetThread(thid); if (t == null) return SceError.UNKNOWN_THREAD_ID; if (t.Status != ThreadStatus.Dormant) return SceError.NOT_DORMANT; status.TrySet(t.ExitStatus); return 0; }

    [Hle]
    int sceKernelRegisterThreadEventHandler(string name, int thid, uint mask, uint handler, uint common)
    {
        // the handler is recorded but not called: VitaSharp emits no thread start/exit events (no installed game needs them)
        // thid 0 targets the calling thread, recorded by UID like the kernel does
        var o = new ThreadEventHandler { Name = name, ThreadMask = thid == SCE_KERNEL_THREAD_ID_SELF ? Self.Uid : thid, EventMask = mask, Handler = handler, Common = common };
        return K.Objects.Register(o);
    }

    /// <summary>
    /// SceKernelThreadEventInfo (0x40, layout from the FW 3.60 threadmgr): +0 size, +4 uid, +8 name[32], +0x28 attr,
    /// +0x2C event mask, +0x30 target thread (UID or the SCE_KERNEL_THREAD_ID_USER/... group value), +0x34 -1 for a
    /// specific target or 0 for a thread group (the kernel's internal process field, approximated), +0x38 handler,
    /// +0x3C common. The SceLibKernel wrapper passes <c>info->size</c> to the syscall in an 8-byte opt.
    /// </summary>
    [Hle]
    internal int sceKernelGetThreadEventInfo(int uid, uint info)
    {
        if (info != 0 && GuestMemory.R32(info) > 0x40) return SceError.NO_MEMORY;
        if (Obj<ThreadEventHandler>(uid) is not { } h) return SceError.UNKNOWN_THREAD_EVENT_ID;
        Span<byte> full = stackalloc byte[0x40];
        full.Clear();
        KernelInfo.Header(full, uid, h.Name, 0);
        KernelInfo.Put(full, 0x2C, h.EventMask);
        KernelInfo.Put(full, 0x30, h.ThreadMask);
        KernelInfo.Put(full, 0x34, h.ThreadMask == 0x10027 ? 0 : -1);
        KernelInfo.Put(full, 0x38, h.Handler);
        KernelInfo.Put(full, 0x3C, h.Common);
        return KernelInfo.Write(info, full);
    }

    /// <summary>Syscall form: the copy size comes from <c>opt->size</c> (8-byte opt) instead of <c>info->size</c>.</summary>
    [Hle]
    int _sceKernelGetThreadEventInfo(int uid, uint info, uint opt)
    {
        if (info != 0 && opt != 0 && GuestMemory.R32(opt) > 0x40) return SceError.NO_MEMORY;
        if (info != 0 && opt != 0) GuestMemory.W32(info, GuestMemory.R32(opt));
        return sceKernelGetThreadEventInfoThroughEntry(uid, info);
    }

    /// <summary>
    /// <c>int sceKernelCallWithChangeStack(void *stackBase, SceSize stackSize, int (*func)(void *), void *arg)</c>
    /// (FW 3.60 SceLibKernel): runs <c>func(arg)</c> with sp = stackBase + stackSize, the kernel TLS stack bounds
    /// (+8 top, +0xC bottom) switched to the new stack for the duration, and returns func's result. The firmware
    /// probes the first and last word of the stack (a bad stack faults); here an empty one is rejected instead.
    /// </summary>
    [Hle]
    int sceKernelCallWithChangeStack(uint stackBase, uint stackSize, uint func, uint arg)
    {
        if (stackBase == 0 || stackSize < 8 || func == 0) return SceError.ILLEGAL_ADDR;
        var self = Self;
        var tls = GuestMemory.Span<int>(self.TlsBase, (int)(GuestThread.KernelTlsSize / 4));
        int top = tls[GuestThread.TlsSpTop], bottom = tls[GuestThread.TlsSpBottom];
        uint newTop = stackBase + stackSize;
        tls[GuestThread.TlsSpTop] = (int)newTop;
        tls[GuestThread.TlsSpBottom] = (int)stackBase;
        try { return (int)self.CallGuestOnStack(func, newTop, arg, 0xDEADBEEF, 0xDEADBEEF, 0xDEADBEEF); }
        finally
        {
            tls = GuestMemory.Span<int>(self.TlsBase, (int)(GuestThread.KernelTlsSize / 4));
            tls[GuestThread.TlsSpTop] = top;
            tls[GuestThread.TlsSpBottom] = bottom;
        }
    }

    [Hle]
    int sceKernelUnregisterThreadEventHandler(int uid)
    {
        if (K.Objects.Get<ThreadEventHandler>(uid) == null) return SceError.UNKNOWN_THREAD_EVENT_ID;
        K.Objects.Remove(uid);
        return 0;
    }

    // ------------------------------------------------------------------ time

    // debug bisect: VITASHARP_TSCALE_PROC applies only to calls from thread VITASHARP_TSCALE_PROC_THREAD and/or from LR in
    // VITASHARP_TSCALE_PROC_LR (comma separated hex) when those are set
    static readonly string? ScaleThread = Environment.GetEnvironmentVariable(EnvVars.TscaleProcThread);
    static readonly HashSet<uint>? ScaleLr = Environment.GetEnvironmentVariable(EnvVars.TscaleProcLr) is { Length: > 0 } s ? s.Split(',').Select(x => Convert.ToUInt32(x, 16)).ToHashSet() : null;
    unsafe ulong ProcTime()
    {
        ulong t = K.ProcessTimeUs;
        if (ScaleThread == null && ScaleLr == null) return t;
        bool match = (ScaleThread == null || Self.Name == ScaleThread) && (ScaleLr == null || ScaleLr.Contains(Self.Core.State->R[14]));
        return match ? t : (ulong)(t / Util.TimeScale.Proc);
    }
    // the *Core forms are the SceProcessmgr syscalls behind the SceLibKernel wrappers
    [Hle(Cost = HleCost.UserLibrary)]
    [Hle("sceKernelGetProcessTimeLowCore", Cost = HleCost.UserLibrary)]
    uint sceKernelGetProcessTimeLow() => (uint)ProcTime();
    [Hle(Cost = HleCost.UserLibrary)]
    [Hle("sceKernelGetProcessTimeWideCore", Cost = HleCost.UserLibrary)]
    internal ulong sceKernelGetProcessTimeWide() => ProcTime();
    [Hle(Cost = HleCost.UserLibrary)] int sceKernelGetProcessTime(Ptr<ulong> clock) { clock.TrySet(ProcTime()); return 0; }
    /// <summary>Copies the 8-byte clock to user memory; a NULL pointer fails the copy (error code approximated).</summary>
    [Hle(Cost = HleCost.UserLibrary)]
    int sceKernelGetProcessTimeCore(Ptr<ulong> clock)
    {
        if (clock.IsNull) return SceError.ILLEGAL_ADDR;
        clock.Value = ProcTime();
        return 0;
    }
    [Hle(Cost = HleCost.UserLibrary)] ulong sceKernelGetSystemTimeWide() => K.ProcessTimeUs;
    [Hle(Cost = HleCost.UserLibrary)] int sceKernelGetSystemTime(Ptr<ulong> clock) { clock.TrySet(K.ProcessTimeUs); return 0; }

    // ------------------------------------------------------------------ semaphores

    /// <summary>The attribute bits threadmgr 3.74 accepts on a semaphore, cond or kernel mutex (0x2000 priority order,
    /// 0x80, 0x8000); anything else is ILLEGAL_ATTR. (Its create checks drop 0x8000 for some callers, chosen by a DACR
    /// bit; the wider mask is kept so no caller the console accepts is refused.)</summary>
    internal const uint SyncObjectAttrMask = 0xA080;

    /// <summary>A sync object's opt struct, when given, has its size first: threadmgr 3.74 refuses one larger than the
    /// struct it knows (4 bytes; 8 for a mutex) with ILLEGAL_SIZE.</summary>
    static bool OptTooLarge(uint opt, uint knownSize) => opt != 0 && GuestMemory.R32(opt) > knownSize;

    /// <summary>The firmware 1.6x export (SceLibKernel 0x297AA2AE, syscall 0xBD06F27C, threadmgr 3.74 0x810121f8):
    /// the attribute, then opt->size, then the counts; unlike the current export a maximum of 0 is accepted with an
    /// initial count of 0 (only a negative count or init &gt; max is ILLEGAL_COUNT).</summary>
    [Hle("sceKernelCreateSema_16XX")]
    internal int sceKernelCreateSema_16XX(string name, uint attr, int initVal, int maxVal, uint opt)
    {
        if ((attr & ~SyncObjectAttrMask) != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        if (OptTooLarge(opt, 4))
        {
            return SceError.ILLEGAL_SIZE;
        }

        if ((initVal | maxVal) < 0 || initVal > maxVal)
        {
            return SceError.ILLEGAL_COUNT;
        }

        return RegisterSema(name, attr, initVal, maxVal);
    }

    /// <summary>sceKernelCreateSema (SceLibKernel 0x1BD67366 → syscall 0x0D76458E; kernel export 0x30E93C31): threadmgr
    /// 3.74 checks the attribute (ILLEGAL_ATTR), then the counts (max &lt; 1, init &lt; 0 or init &gt; max:
    /// ILLEGAL_COUNT), then opt->size &gt; 4 (ILLEGAL_SIZE). The libpsm's "scePssSemaphore" (init 0, max 0) is refused
    /// with ILLEGAL_COUNT there too.</summary>
    [Hle]
    internal int sceKernelCreateSema(string name, uint attr, int initVal, int maxVal, uint opt)
    {
        if ((attr & ~SyncObjectAttrMask) != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        if (maxVal < 1 || initVal < 0 || initVal > maxVal)
        {
            return SceError.ILLEGAL_COUNT;
        }

        if (OptTooLarge(opt, 4))
        {
            return SceError.ILLEGAL_SIZE;
        }

        return RegisterSema(name, attr, initVal, maxVal);
    }

    int RegisterSema(string name, uint attr, int initVal, int maxVal)
    {
        var semaphore = new Semaphore { Name = name, Attr = attr, InitCount = initVal, Count = initVal, MaxCount = maxVal };
        return K.Objects.Register(semaphore);
    }

    [Hle]
    internal int sceKernelDeleteSema(int uid)
    {
        var s = Obj<Semaphore>(uid);
        if (s == null) return SceError.UNKNOWN_SEMA_ID;
        s.Delete();
        K.Objects.Delete(s);
        return 0;
    }

    [Hle] int sceKernelOpenSema(uint name) => KernelInfo.OpenByName<Semaphore>(K.Objects, name);
    [Hle] int sceKernelCloseSema(int uid) => KernelInfo.CloseHandle<Semaphore>(K.Objects, uid, SceError.UNKNOWN_SEMA_ID);
    [Hle(Cost = HleCost.ObjectWait)] internal int sceKernelSignalSema(int uid, int signal) => Obj<Semaphore>(uid)?.Signal(signal) ?? SceError.UNKNOWN_SEMA_ID;

    [Hle("sceKernelWaitSema", Cost = HleCost.ObjectWait)]
    [Hle("sceKernelWaitSemaCB", Cost = HleCost.ObjectWait, CallbackWait = true)]
    internal int sceKernelWaitSema(int uid, int need, Ptr<uint> timeout)
    {
        if (need <= 0)
        {
            return SceError.INVALID_ARGUMENT; // threadmgr checks it before the UID
        }

        return Obj<Semaphore>(uid)?.WaitSema(need, timeout) ?? SceError.UNKNOWN_SEMA_ID;
    }

    [Hle(Cost = HleCost.ObjectWait)]
    int sceKernelPollSema(int uid, int need)
    {
        if (need <= 0)
        {
            return SceError.INVALID_ARGUMENT; // threadmgr checks it before the UID
        }

        return Obj<Semaphore>(uid)?.Poll(need) ?? SceError.UNKNOWN_SEMA_ID;
    }

    [Hle] int sceKernelCancelSema(int uid, int setCount, Ptr<int> numWait) => Obj<Semaphore>(uid)?.Cancel(setCount, numWait) ?? SceError.UNKNOWN_SEMA_ID;

    [Hle]
    internal int sceKernelGetSemaInfo(int uid, uint info)
    {
        var s = Obj<Semaphore>(uid);
        if (s == null) return SceError.UNKNOWN_SEMA_ID;
        Span<byte> f = stackalloc byte[0x3C]; // SceKernelSemaInfo
        f.Clear();
        (int count, int waiters) = s.Info();
        KernelInfo.Header(f, uid, s.Name, s.Attr);
        KernelInfo.Put(f, 0x2C, s.InitCount);
        KernelInfo.Put(f, 0x30, count);
        KernelInfo.Put(f, 0x34, s.MaxCount);
        KernelInfo.Put(f, 0x38, waiters);
        return KernelInfo.Write(info, f);
    }

    // ------------------------------------------------------------------ event flags

    /// <summary>threadmgr 3.74 (SceThreadmgrForDriver 0x4336BAA4, behind the _sceKernelCreateEventFlag syscall): an
    /// attribute outside 0xB080 (0x1000 several waiters, 0x2000 priority order, 0x80, 0x8000) is ILLEGAL_ATTR, then
    /// opt->size &gt; 4 is ILLEGAL_SIZE.</summary>
    [Hle]
    internal int sceKernelCreateEventFlag(string name, uint attr, uint initPattern, uint opt)
    {
        if ((attr & ~0xB080u) != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        if (OptTooLarge(opt, 4))
        {
            return SceError.ILLEGAL_SIZE;
        }

        return K.Objects.Register(new EventFlag { Name = name, Attr = attr, InitPattern = initPattern, Pattern = initPattern });
    }

    [Hle]
    internal int sceKernelDeleteEventFlag(int uid)
    {
        var e = Obj<EventFlag>(uid);
        if (e == null) return SceError.UNKNOWN_EVF_ID;
        e.Delete();
        K.Objects.Delete(e);
        return 0;
    }

    [Hle] int sceKernelOpenEventFlag(uint name) => KernelInfo.OpenByName<EventFlag>(K.Objects, name);
    [Hle] int sceKernelCloseEventFlag(int uid) => KernelInfo.CloseHandle<EventFlag>(K.Objects, uid, SceError.UNKNOWN_EVF_ID);
    [Hle(Cost = HleCost.ObjectWait)] internal int sceKernelSetEventFlag(int uid, uint bits) { var e = Obj<EventFlag>(uid); if (e == null) return SceError.UNKNOWN_EVF_ID; e.Set(bits); return 0; }
    [Hle(Cost = HleCost.ObjectWait)] internal int sceKernelClearEventFlag(int uid, uint bits) { var e = Obj<EventFlag>(uid); if (e == null) return SceError.UNKNOWN_EVF_ID; e.Clear(bits); return 0; }

    [Hle("sceKernelWaitEventFlag", Cost = HleCost.ObjectWait)]
    [Hle("sceKernelWaitEventFlagCB", Cost = HleCost.ObjectWait, CallbackWait = true)]
    internal int sceKernelWaitEventFlag(int uid, uint bits, uint mode, Ptr<uint> outBits, Ptr<uint> timeout)
    {
        // the mode and the bits are checked before the UID (FW 3.74 threadmgr)
        int invalid = EventFlag.CheckWaitArguments(bits, mode);
        if (invalid != SceError.OK)
        {
            return invalid;
        }

        return Obj<EventFlag>(uid)?.WaitFlag(bits, mode, outBits, timeout) ?? SceError.UNKNOWN_EVF_ID;
    }

    [Hle(Cost = HleCost.ObjectWait)]
    int sceKernelPollEventFlag(int uid, uint bits, uint mode, Ptr<uint> outBits)
    {
        // the bits and the mode are checked before the UID (FW 3.74 threadmgr)
        int invalid = EventFlag.CheckPollArguments(bits, mode);
        if (invalid != SceError.OK)
        {
            return invalid;
        }

        return Obj<EventFlag>(uid)?.Poll(bits, mode, outBits) ?? SceError.UNKNOWN_EVF_ID;
    }
    [Hle] int sceKernelCancelEventFlag(int uid, uint pattern, Ptr<int> numWait) => Obj<EventFlag>(uid)?.Cancel(pattern, numWait) ?? SceError.UNKNOWN_EVF_ID;

    [Hle]
    internal int sceKernelGetEventFlagInfo(int uid, uint info)
    {
        var e = Obj<EventFlag>(uid);
        if (e == null) return SceError.UNKNOWN_EVF_ID;
        Span<byte> f = stackalloc byte[0x38]; // SceKernelEventFlagInfo
        f.Clear();
        lock (e)
        {
            KernelInfo.Header(f, uid, e.Name, e.Attr);
            KernelInfo.Put(f, 0x2C, e.InitPattern);
            KernelInfo.Put(f, 0x30, e.Pattern);
            KernelInfo.Put(f, 0x34, e.Waiters);
        }
        return KernelInfo.Write(info, f);
    }

    // ------------------------------------------------------------------ mutexes

    /// <summary>threadmgr 3.74 (SceThreadmgrForDriver 0xFBAA026E, behind the _sceKernelCreateMutex syscall), in order:
    /// an attribute outside 0xA086 (0x2 recursive, 0x4 ceiling, 0x2000, 0x80, 0x8000) is ILLEGAL_ATTR; opt->size &gt; 8
    /// ILLEGAL_SIZE; the ceiling attribute without opt INVALID_ARGUMENT; a negative initial count, or one above 1
    /// without the recursive attribute, ILLEGAL_COUNT.</summary>
    [Hle]
    [Hle("ksceKernelCreateMutex")]
    internal int sceKernelCreateMutex(string name, uint attr, int initCount, uint opt)
    {
        if ((attr & ~(SyncObjectAttrMask | 0x6u)) != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        if (OptTooLarge(opt, 8))
        {
            return SceError.ILLEGAL_SIZE;
        }

        if ((attr & 0x4) != 0 && opt == 0)
        {
            return SceError.INVALID_ARGUMENT;
        }

        if (initCount < 0 || (initCount > 1 && (attr & 0x2) == 0))
        {
            return SceError.ILLEGAL_COUNT;
        }

        var m = new Mutex { Name = name, Attr = attr, InitCount = initCount };
        int uid = K.Objects.Register(m);
        m.InitOwner(Self, initCount);
        return uid;
    }

    [Hle]
    [Hle("ksceKernelDeleteMutex")]
    int sceKernelDeleteMutex(int uid)
    {
        var m = Obj<Mutex>(uid);
        if (m == null)
        {
            return SceError.UNKNOWN_MUTEX_ID;
        }

        m.Delete();
        K.Objects.Delete(m);
        return 0;
    }

    [Hle]
    [Hle("sceKernelOpenMutex_089")]
    int sceKernelOpenMutex(uint name) => KernelInfo.OpenByName<Mutex>(K.Objects, name, static m => !m.IsLight);

    [Hle]
    [Hle("sceKernelCloseMutex_089")]
    int sceKernelCloseMutex(int uid) => KernelInfo.CloseHandle<Mutex>(K.Objects, uid, SceError.UNKNOWN_MUTEX_ID, static m => !m.IsLight);

    /// <summary>SceKernelMutexInfo (0x3C): +0x2C initCount, +0x30 currentCount, +0x34 currentOwnerId, +0x38 numWaitThreads.
    /// The pointer is checked before the UID (Vita3K).</summary>
    [Hle]
    internal int sceKernelGetMutexInfo(int uid, uint info)
    {
        if (info == 0) return SceError.INVALID_ARGUMENT;
        if (GuestMemory.R32(info) > 0x3C) return SceError.NO_MEMORY;
        var m = Obj<Mutex>(uid);
        if (m == null || m.IsLight) return SceError.UNKNOWN_MUTEX_ID;
        Span<byte> f = stackalloc byte[0x3C];
        f.Clear();
        (int count, int waiters, GuestThread? owner) = m.Info();
        KernelInfo.Header(f, uid, m.Name, m.Attr);
        KernelInfo.Put(f, 0x2C, m.InitCount);
        KernelInfo.Put(f, 0x30, count);
        KernelInfo.Put(f, 0x34, owner?.Uid ?? 0);
        KernelInfo.Put(f, 0x38, waiters);
        return KernelInfo.Write(info, f);
    }

    [Hle("sceKernelLockMutex")]
    [Hle("sceKernelLockMutexCB", CallbackWait = true)]
    [Hle("ksceKernelLockMutex")]
    // ksceKernelLockMutexCB (FW 3.74 NID 0xD06F2886, SceThreadmgrForDriver and the SceThreadmgr syscall that turns the
    // caller's uid into the kernel object and calls it): the CB lock
    [Hle("ksceKernelLockMutexCB_089", Nid = 0xD06F2886, CallbackWait = true)]
    int sceKernelLockMutex(int uid, int count, Ptr<uint> timeout) => Obj<Mutex>(uid)?.Lock(Self, count, timeout) ?? SceError.UNKNOWN_MUTEX_ID;

    [Hle]
    [Hle("ksceKernelTryLockMutex")]
    int sceKernelTryLockMutex(int uid, int count) => Obj<Mutex>(uid)?.TryLock(Self, count) ?? SceError.UNKNOWN_MUTEX_ID;

    [Hle]
    [Hle("ksceKernelUnlockMutex")]
    int sceKernelUnlockMutex(int uid, int count) => Obj<Mutex>(uid)?.Unlock(Self, count) ?? SceError.UNKNOWN_MUTEX_ID;


    /// <summary>psp2/kernel/threadmgr/mutex.h: int (SceUID mutexid, int newCount, int *numWaitThreads).</summary>
    [Hle]
    int sceKernelCancelMutex(int uid, int newCount, Ptr<int> numWait)
        => Obj<Mutex>(uid) is { IsLight: false } m ? m.Cancel(Self, newCount, numWait) : SceError.UNKNOWN_MUTEX_ID;

    // ------------------------------------------------------------------ lightweight mutexes (work area in guest memory)

    Mutex? LwMutexOf(uint work) => work == 0 ? null : Obj<Mutex>((int)GuestMemory.R32(work + 16));

    [Hle]
    internal int sceKernelCreateLwMutex(uint work, string name, uint attr, int initCount, uint opt)
    {
        if (work == 0) return SceError.INVALID_ARGUMENT;
        var m = new Mutex { Name = name, Attr = attr, InitCount = initCount, WorkArea = work, Threads = K.Objects };
        int uid = K.Objects.Register(m);
        GuestMemory.Span(work, 32).Clear();
        GuestMemory.W32(work + Mutex.LwAttrOffset, attr);
        GuestMemory.W32(work + Mutex.LwUidOffset, (uint)uid);
        m.InitOwner(Self, initCount);
        return 0;
    }

    [Hle]
    internal int sceKernelDeleteLwMutex(uint work)
    {
        var m = LwMutexOf(work);
        if (m == null) return SceError.UNKNOWN_LW_MUTEX_ID;
        m.Delete();
        K.Objects.Remove(m.Uid);
        return 0;
    }

    [Hle("sceKernelLockLwMutex", Cost = HleCost.UserCall)]
    [Hle("sceKernelLockLwMutexCB", Cost = HleCost.UserCall, CallbackWait = true)]
    [Hle("sceKernelLockLwMutex_0", Cost = HleCost.UserCall)] // older SDKs' NID of the same call (Vita3K: an alias)
    internal int sceKernelLockLwMutex(uint work, int count, Ptr<uint> timeout) => LwMutexOf(work)?.Lock(Self, count, timeout) ?? SceError.UNKNOWN_LW_MUTEX_ID;

    [Hle("sceKernelTryLockLwMutex", Cost = HleCost.UserCall)]
    [Hle("sceKernelTryLockLwMutex_16XX", Cost = HleCost.UserCall)] // the 1.6x SDKs' NID (Vita3K: an alias)
    internal int sceKernelTryLockLwMutex(uint work, int count) => LwMutexOf(work)?.TryLock(Self, count) ?? SceError.UNKNOWN_LW_MUTEX_ID;

    [Hle("sceKernelUnlockLwMutex", Cost = HleCost.UserCall)]
    [Hle("sceKernelUnlockLwMutex2", Cost = HleCost.UserCall)]
    [Hle("sceKernelUnlockLwMutex_0", Cost = HleCost.UserCall)]
    internal int sceKernelUnlockLwMutex(uint work, int count) => LwMutexOf(work)?.Unlock(Self, count) ?? SceError.LW_MUTEX_NOT_OWNED;

    [Hle]
    int sceKernelGetLwMutexInfo(uint work, uint info)
    {
        var m = LwMutexOf(work);
        if (m == null) return SceError.UNKNOWN_LW_MUTEX_ID;
        Span<byte> f = stackalloc byte[(int)LwMutexInfoSize];
        FillLwMutexInfo(m, f);
        return KernelInfo.Write(info, f);
    }

    /// <summary>SceKernelLwMutexInfo's size.</summary>
    internal const uint LwMutexInfoSize = 0x40;

    /// <summary>SceKernelLwMutexInfo (0x40): the header, +0x2C work area, +0x30 initial count, +0x34 lock count, +0x38
    /// owner thread, +0x3C waiting threads.</summary>
    internal static void FillLwMutexInfo(Mutex mutex, Span<byte> fields)
    {
        fields.Clear();
        lock (mutex)
        {
            KernelInfo.Header(fields, mutex.Uid, mutex.Name, mutex.Attr);
            KernelInfo.Put(fields, 0x2C, mutex.WorkArea);
            KernelInfo.Put(fields, 0x30, mutex.InitCount);
            KernelInfo.Put(fields, 0x34, mutex.LockCount);
            KernelInfo.Put(fields, 0x38, mutex.Owner?.Uid ?? 0);
            KernelInfo.Put(fields, 0x3C, mutex.Waiters);
        }
    }

    [Hle] int sceKernelGetLwMutexInfoById(int uid, uint info) => Obj<Mutex>(uid) is { } m ? sceKernelGetLwMutexInfoThroughEntry(m.WorkArea, info) : SceError.UNKNOWN_LW_MUTEX_ID;

    // ------------------------------------------------------------------ condition variables

    /// <summary>threadmgr 3.74 (SceThreadmgrForDriver 0xDB6CD34A, behind the _sceKernelCreateCond syscall): the
    /// attribute (outside 0xA080: ILLEGAL_ATTR), then opt->size &gt; 4 (ILLEGAL_SIZE), then the mutex.</summary>
    [Hle]
    internal int sceKernelCreateCond(string name, uint attr, int mutexId, uint opt)
    {
        if ((attr & ~SyncObjectAttrMask) != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        if (OptTooLarge(opt, 4))
        {
            return SceError.ILLEGAL_SIZE;
        }

        var m = Obj<Mutex>(mutexId);
        if (m == null) return SceError.UNKNOWN_MUTEX_ID;
        return K.Objects.Register(new CondVar { Name = name, Attr = attr, Mutex = m });
    }

    [Hle] int sceKernelDeleteCond(int uid) { var c = Obj<CondVar>(uid); if (c == null) return SceError.UNKNOWN_COND_ID; c.Delete(); K.Objects.Remove(uid); return 0; }

    [Hle("sceKernelWaitCond", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitCondCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelWaitCond(int uid, Ptr<uint> timeout) => Obj<CondVar>(uid)?.WaitCond(Self, timeout) ?? SceError.UNKNOWN_COND_ID;

    [Hle(Cost = HleCost.SchedulerWait)] int sceKernelSignalCond(int uid) { var c = Obj<CondVar>(uid); if (c == null) return SceError.UNKNOWN_COND_ID; c.Signal(); return 0; }
    [Hle(Cost = HleCost.SchedulerWait)] int sceKernelSignalCondAll(int uid) { var c = Obj<CondVar>(uid); if (c == null) return SceError.UNKNOWN_COND_ID; c.SignalAll(); return 0; }
    /// <summary>Wakes the given thread if it waits on the cond (threadmgr 3.74): 0 or the caller's own UID is
    /// ILLEGAL_THREAD_ID before the cond is looked up, an unknown thread UNKNOWN_THREAD_ID, a thread that does not wait
    /// on it ILLEGAL_THREAD_ID.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelSignalCondTo(int uid, int thid)
    {
        if (thid == 0 || thid == Self.Uid)
        {
            return SceError.ILLEGAL_THREAD_ID;
        }

        var c = Obj<CondVar>(uid);
        if (c == null || c.WorkArea != 0) return SceError.UNKNOWN_COND_ID;
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        return c.SignalTo(t) ? 0 : SceError.ILLEGAL_THREAD_ID;
    }

    [Hle] int sceKernelOpenCond(uint name) => KernelInfo.OpenByName<CondVar>(K.Objects, name, static c => c.WorkArea == 0);
    [Hle] int sceKernelCloseCond(int uid) => KernelInfo.CloseHandle<CondVar>(K.Objects, uid, SceError.UNKNOWN_COND_ID, static c => c.WorkArea == 0);

    /// <summary>SceKernelCondInfo (0x34): +0x2C mutexId, +0x30 numWaitThreads.</summary>
    [Hle]
    internal int sceKernelGetCondInfo(int uid, uint info)
    {
        var c = Obj<CondVar>(uid);
        if (c == null || c.WorkArea != 0) return SceError.UNKNOWN_COND_ID;
        Span<byte> f = stackalloc byte[0x34];
        f.Clear();
        lock (c)
        {
            KernelInfo.Header(f, uid, c.Name, c.Attr);
            KernelInfo.Put(f, 0x2C, c.Mutex.Uid);
            KernelInfo.Put(f, 0x30, c.Waiters);
        }
        return KernelInfo.Write(info, f);
    }

    /// <summary>SceKernelLwCondInfo (0x38): +0x2C work area, +0x30 lw mutex work area, +0x34 numWaitThreads.</summary>
    [Hle]
    int sceKernelGetLwCondInfoById(int uid, uint info)
    {
        var c = Obj<CondVar>(uid);
        if (c == null || c.WorkArea == 0) return SceError.UNKNOWN_LW_COND_ID;
        Span<byte> f = stackalloc byte[(int)LwCondInfoSize];
        FillLwCondInfo(c, f);
        return KernelInfo.Write(info, f);
    }

    /// <summary>SceKernelLwCondInfo's size.</summary>
    internal const uint LwCondInfoSize = 0x38;

    /// <summary>SceKernelLwCondInfo (0x38): the header, +0x2C work area, +0x30 lw mutex work area, +0x34 waiting
    /// threads.</summary>
    internal static void FillLwCondInfo(CondVar cond, Span<byte> fields)
    {
        fields.Clear();
        lock (cond)
        {
            KernelInfo.Header(fields, cond.Uid, cond.Name, cond.Attr);
            KernelInfo.Put(fields, 0x2C, cond.WorkArea);
            KernelInfo.Put(fields, 0x30, cond.Mutex.WorkArea);
            KernelInfo.Put(fields, 0x34, cond.Waiters);
        }
    }

    [Hle]
    int sceKernelGetLwCondInfo(uint work, uint info) => LwCondOf(work) is { } c ? sceKernelGetLwCondInfoByIdThroughEntry(c.Uid, info) : SceError.UNKNOWN_LW_COND_ID;

    CondVar? LwCondOf(uint work) => work == 0 ? null : Obj<CondVar>((int)GuestMemory.R32(work));

    [Hle]
    internal int sceKernelCreateLwCond(uint work, string name, uint attr, uint workMutex, uint opt)
    {
        var m = LwMutexOf(workMutex);
        if (m == null) return SceError.UNKNOWN_LW_MUTEX_ID;
        int uid = K.Objects.Register(new CondVar { Name = name, Attr = attr, Mutex = m, WorkArea = work });
        GuestMemory.W32(work, (uint)uid);
        GuestMemory.W32(work + 4, (uint)m.Uid);
        GuestMemory.W32(work + CondVar.LwQueuedOffset, 0); // no waiter queued: signals are guest code (HleGuestCode)
        GuestMemory.W32(work + CondVar.LwSelfOffset, work); // a copy of the work area signals through the kernel
        return 0;
    }

    [Hle] internal int sceKernelDeleteLwCond(uint work) { var c = LwCondOf(work); if (c == null) return SceError.UNKNOWN_LW_COND_ID; c.Delete(); K.Objects.Remove(c.Uid); return 0; }

    [Hle("sceKernelWaitLwCond", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitLwCondCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    internal int sceKernelWaitLwCond(uint work, Ptr<uint> timeout) => LwCondOf(work)?.WaitCond(Self, timeout) ?? SceError.UNKNOWN_LW_COND_ID;

    [Hle(Cost = HleCost.SchedulerWait)] internal int sceKernelSignalLwCond(uint work) { var c = LwCondOf(work); if (c == null) return SceError.UNKNOWN_LW_COND_ID; c.Signal(); return 0; }
    [Hle(Cost = HleCost.SchedulerWait)] internal int sceKernelSignalLwCondAll(uint work) { var c = LwCondOf(work); if (c == null) return SceError.UNKNOWN_LW_COND_ID; c.SignalAll(); return 0; }
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelSignalLwCondTo(uint work, int thid)
    {
        if (thid == 0 || thid == Self.Uid)
        {
            return SceError.ILLEGAL_THREAD_ID;
        }

        var c = LwCondOf(work);
        if (c == null) return SceError.UNKNOWN_LW_COND_ID;
        var t = K.GetThread(thid);
        if (t == null) return SceError.UNKNOWN_THREAD_ID;
        return c.SignalTo(t) ? 0 : SceError.ILLEGAL_THREAD_ID;
    }

    // ------------------------------------------------------------------ message pipes

    /// <summary>Every create route (sceKernelCreateMsgPipe / WithLR in SceLibKernel, the _sceKernelCreateMsgPipeWithLR
    /// syscall at 0x8102AC28 and ksceKernelCreateMsgPipe at 0x81016200) ends in one threadmgr 3.74 function
    /// (0x81015D10), which refuses a size that rounds to no 4 KB page before it allocates anything: 0x81015DA8-0x81015DB6
    /// compute (size + 0xFFF) &gt;&gt; 12 and branch to 0x81015E62, ILLEGAL_SIZE, when it is 0 (also when the
    /// addition wraps past 4 GB). A pipe always has a buffer.</summary>
    [Hle]
    int sceKernelCreateMsgPipe(string name, uint type, uint attr, uint bufSize, uint opt)
    {
        if ((uint)(bufSize + 0xFFFu) >> 12 == 0)
        {
            return SceError.ILLEGAL_SIZE;
        }

        return K.Objects.Register(new MsgPipe { Name = name, Attr = attr, BufferSize = MsgPipeCapacity(bufSize), CreatorThreadUid = Self.Uid });
    }

    /// <summary>threadmgr backs a message pipe with a memory block of the size rounded up to whole 4 KB pages and uses
    /// all of it as the buffer (its capacity field is the rounded size).</summary>
    internal static int MsgPipeCapacity(uint bufSize) => (int)Math.Min((bufSize + 0xFFFul) & ~0xFFFul, int.MaxValue & ~0xFFF);

    /// <summary>Same arguments as sceKernelCreateMsgPipe; the "LR" (caller address kept for debugging) is not used.</summary>
    [Hle] int sceKernelCreateMsgPipeWithLR(string name, uint type, uint attr, uint bufSize, uint opt) => sceKernelCreateMsgPipe(name, type, attr, bufSize, opt);

    /// <summary>libipmi (libshellsvc) calls it with the pipe's name ("SceShellSvcServerMP", "SceDbUtilDcnServerMP"...) and
    /// keeps the result as the server's process id (it passes it to sceAppMgrIsPidShellAndCrashed and compares it with a
    /// later call): by name the result is the creating process. A UID argument keeps the old answer (the creating thread).</summary>
    [Hle]
    int sceKernelGetMsgPipeCreatorId(uint arg)
    {
        if (Obj<MsgPipe>((int)arg) is { } byUid) return byUid.CreatorThreadUid;
        if (arg < 0x10000) return SceError.UNKNOWN_MSG_PIPE_ID;
        string name = GuestMemory.ReadCString(arg, 32);
        var pipe = K.Objects.All<MsgPipe>().FirstOrDefault(x => x.Name == name && !x.IsDeleted);
        return pipe?.OwnerPid ?? SceError.UNKNOWN_MSG_PIPE_ID;
    }
    [Hle]
    int sceKernelOpenMsgPipe(uint name)
    {
        // a system program connecting to the shell's trophy server (Trophy Collection) first gets the titles only
        // VitaSharp's store knows installed there (games started without the shell)
        if (!_trophyClient && Emu.IsSystemProgram && !Emu.IsShell && name != 0
            && GuestMemory.ReadCString(name, 32) == VitaSharp.Core.Hle.Np.TrophyServerBridge.ServerPipe)
        {
            _trophyClient = true;
            new VitaSharp.Core.Hle.Np.TrophyServerBridge(Emu).InstallStoredTitles();
        }
        return KernelInfo.OpenByName<MsgPipe>(K.Objects, name, p => !p.IsDeleted);
    }

    bool _trophyClient;
    [Hle] int sceKernelCloseMsgPipe(int uid) => KernelInfo.CloseHandle<MsgPipe>(K.Objects, uid, SceError.UNKNOWN_MSG_PIPE_ID);

    /// <summary>SceKernelMppInfo (0x3C): +0x2C bufSize, +0x30 freeSize, +0x34 numSendWaitThreads, +0x38 numReceiveWaitThreads.</summary>
    [Hle]
    internal int sceKernelGetMsgPipeInfo(int uid, uint info)
    {
        var p = Obj<MsgPipe>(uid);
        if (p == null) return SceError.UNKNOWN_MSG_PIPE_ID;
        Span<byte> f = stackalloc byte[0x3C];
        f.Clear();
        lock (p)
        {
            KernelInfo.Header(f, uid, p.Name, p.Attr);
            KernelInfo.Put(f, 0x2C, p.BufferSize);
            KernelInfo.Put(f, 0x30, p.FreeSize);
            KernelInfo.Put(f, 0x34, p.SendWaiters);
            KernelInfo.Put(f, 0x38, p.RecvWaiters);
        }
        return KernelInfo.Write(info, f);
    }

    /// <summary>Reads a MsgPipeVector array ({void *base; SceSize size;} x count): NULL array → ILLEGAL_ADDR, count 0
    /// → ILLEGAL_COUNT (threadmgr's first checks; the entries are checked by the pipe, after the mode).</summary>
    static int ReadVector(uint vec, uint count, out MsgPipe.Segments segs)
    {
        segs = default;
        if (vec == 0)
        {
            return SceError.ILLEGAL_ADDR;
        }

        if (count == 0)
        {
            return SceError.ILLEGAL_COUNT;
        }

        var addrs = new uint[count];
        var sizes = new int[count];
        for (uint i = 0; i < count; i++)
        {
            addrs[i] = GuestMemory.R32(vec + i * 8);
            sizes[i] = (int)GuestMemory.R32(vec + i * 8 + 4);
        }
        segs = new MsgPipe.Segments(addrs, sizes);
        return 0;
    }

    /// <summary>A vector send or receive. An error before any byte moves writes no count (threadmgr); a wait that
    /// ends in an error reports what it moved.</summary>
    int MsgPipeVector(int uid, uint vec, uint count, uint mode, Ptr<uint> result, Ptr<uint> timeout, bool send, bool poll)
    {
        MsgPipe? pipe = Obj<MsgPipe>(uid);
        if (pipe == null)
        {
            return SceError.UNKNOWN_MSG_PIPE_ID;
        }

        int error = ReadVector(vec, count, out MsgPipe.Segments segments);
        if (error != 0)
        {
            return error;
        }

        if (!poll && (mode & MsgPipe.DontWait) != 0)
        {
            return TransferLater(pipe, send, segments, mode, result);
        }

        return send ? pipe.Send(segments, mode, result, timeout, poll) : pipe.Receive(segments, mode, result, timeout, poll);
    }

    /// <summary>How many DONT_WAIT transfers one process may have queued (threadmgr counts them per process).</summary>
    internal const int MaxLaterTransfers = 0x100;

    /// <summary>The kernel's error when a process has <see cref="MaxLaterTransfers"/> queued.</summary>
    internal const int ErrorLaterTransfersFull = unchecked((int)0x80028225);

    /// <summary>The DONT_WAIT transfers of this process still queued.</summary>
    [SnapshotMissing] // states of builds before it: no transfer was left for later
    int _laterTransfers;

    /// <summary>
    /// A blocking send/receive with DONT_WAIT (FW 3.74 threadmgr 0x81015004 / 0x8101533C): a mode with other bits
    /// is refused (ILLEGAL_MODE), then the transfer is queued for the kernel's "SceKernelMsgPipeAsync" threads and the
    /// call returns success at once (<see cref="MsgPipe.TransferLater"/>); a process with 0x100 queued gets
    /// 0x80028225. The kernel writes the byte count back only for a program built with an SDK older than 2.00.
    /// </summary>
    int TransferLater(MsgPipe pipe, bool send, MsgPipe.Segments buffers, uint mode, Ptr<uint> result)
    {
        if ((mode & ~MsgPipe.ValidModes) != 0)
        {
            return SceError.ILLEGAL_MODE;
        }

        if (Interlocked.Increment(ref _laterTransfers) > MaxLaterTransfers)
        {
            Interlocked.Decrement(ref _laterTransfers);
            return ErrorLaterTransfersFull;
        }

        Ptr<uint> written = MainModuleSdkVersion() < 0x02000000 ? result : default;
        pipe.TransferLater(send, buffers, mode & ~MsgPipe.DontWait, written, () => Interlocked.Decrement(ref _laterTransfers));
        return SceError.OK;
    }

    /// <summary>The SDK version the main module was built with (SceProcessParam +0xC), 0 when unknown.</summary>
    uint MainModuleSdkVersion() => ProcessSdkVersion(Emu.Linker.ProcessParam);

    /// <summary>The SDK version in a process's SceProcessParam (+0xC), 0 without one.</summary>
    private static uint ProcessSdkVersion(uint processParam)
    {
        if (processParam == 0 || GuestMemory.R32(processParam + 4) != 0x32505350)
        {
            return 0;
        }

        return GuestMemory.R32(processParam + 0xC);
    }

    [Hle("sceKernelSendMsgPipeVector", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelSendMsgPipeVectorCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelSendMsgPipeVector(int uid, uint vec, uint count, uint mode, Ptr<uint> result, Ptr<uint> timeout)
        => MsgPipeVector(uid, vec, count, mode, result, timeout, true, false);

    [Hle] int sceKernelTrySendMsgPipeVector(int uid, uint vec, uint count, uint mode, Ptr<uint> result)
        => MsgPipeVector(uid, vec, count, mode, result, default, true, true);

    [Hle("sceKernelReceiveMsgPipeVector", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelReceiveMsgPipeVectorCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelReceiveMsgPipeVector(int uid, uint vec, uint count, uint mode, Ptr<uint> result, Ptr<uint> timeout)
        => MsgPipeVector(uid, vec, count, mode, result, timeout, false, false);

    [Hle] int sceKernelTryReceiveMsgPipeVector(int uid, uint vec, uint count, uint mode, Ptr<uint> result)
        => MsgPipeVector(uid, vec, count, mode, result, default, false, true);

    /// <summary>Handles other processes opened stay valid until closed; their operations fail with MPP_DELETED.</summary>
    [Hle]
    int sceKernelDeleteMsgPipe(int uid)
    {
        var p = Obj<MsgPipe>(uid);
        if (p == null || p.IsDeleted) return SceError.UNKNOWN_MSG_PIPE_ID;
        K.Objects.Delete(p);
        return 0;
    }

    [Hle("sceKernelSendMsgPipe", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelSendMsgPipeCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelSendMsgPipe(int uid, uint buf, uint size, uint mode, Ptr<uint> result, Ptr<uint> timeout)
    {
        if ((mode & MsgPipe.DontWait) != 0 && Obj<MsgPipe>(uid) is { } pipe)
        {
            return TransferLater(pipe, true, MsgPipe.Segments.One(buf, (int)size), mode, result);
        }

        return Obj<MsgPipe>(uid)?.Send(buf, (int)size, mode, result, timeout, false) ?? SceError.UNKNOWN_MSG_PIPE_ID;
    }

    [Hle] int sceKernelTrySendMsgPipe(int uid, uint buf, uint size, uint mode, Ptr<uint> result)
        => Obj<MsgPipe>(uid)?.Send(buf, (int)size, mode, result, default, true) ?? SceError.UNKNOWN_MSG_PIPE_ID;

    [Hle("sceKernelReceiveMsgPipe", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelReceiveMsgPipeCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelReceiveMsgPipe(int uid, uint buf, uint size, uint mode, Ptr<uint> result, Ptr<uint> timeout)
    {
        if ((mode & MsgPipe.DontWait) != 0 && Obj<MsgPipe>(uid) is { } pipe)
        {
            return TransferLater(pipe, false, MsgPipe.Segments.One(buf, (int)size), mode, result);
        }

        return Obj<MsgPipe>(uid)?.Receive(buf, (int)size, mode, result, timeout, false) ?? SceError.UNKNOWN_MSG_PIPE_ID;
    }

    [Hle] int sceKernelTryReceiveMsgPipe(int uid, uint buf, uint size, uint mode, Ptr<uint> result)
        => Obj<MsgPipe>(uid)?.Receive(buf, (int)size, mode, result, default, true) ?? SceError.UNKNOWN_MSG_PIPE_ID;

    [Hle] int sceKernelCancelMsgPipe(int uid, Ptr<int> numSend, Ptr<int> numRecv) => Obj<MsgPipe>(uid)?.Cancel(numSend, numRecv) ?? SceError.UNKNOWN_MSG_PIPE_ID;

    // ------------------------------------------------------------------ rw locks

    [Hle] int sceKernelCreateRWLock(string name, uint attr, uint opt) => K.Objects.Register(new RwLock { Name = name, Attr = attr });
    [Hle] int sceKernelDeleteRWLock(int uid) { var l = Obj<RwLock>(uid); if (l == null) return SceError.UNKNOWN_RW_LOCK_ID; l.Delete(); K.Objects.Remove(uid); return 0; }

    [Hle("sceKernelLockReadRWLock")]
    [Hle("sceKernelLockReadRWLockCB", CallbackWait = true)]
    int sceKernelLockReadRWLock(int uid, Ptr<uint> timeout) => Obj<RwLock>(uid)?.LockRead(Self, timeout) ?? SceError.UNKNOWN_RW_LOCK_ID;

    [Hle("sceKernelLockWriteRWLock")]
    [Hle("sceKernelLockWriteRWLockCB", CallbackWait = true)]
    int sceKernelLockWriteRWLock(int uid, Ptr<uint> timeout) => Obj<RwLock>(uid)?.LockWrite(Self, timeout) ?? SceError.UNKNOWN_RW_LOCK_ID;

    [Hle] int sceKernelTryLockReadRWLock(int uid) => Obj<RwLock>(uid)?.TryLockRead(Self) ?? SceError.UNKNOWN_RW_LOCK_ID;
    [Hle] int sceKernelTryLockWriteRWLock(int uid) => Obj<RwLock>(uid)?.TryLockWrite(Self) ?? SceError.UNKNOWN_RW_LOCK_ID;
    [Hle] int sceKernelUnlockReadRWLock(int uid) => Obj<RwLock>(uid)?.UnlockRead() ?? SceError.UNKNOWN_RW_LOCK_ID;
    [Hle] int sceKernelUnlockWriteRWLock(int uid) => Obj<RwLock>(uid)?.UnlockWrite(Self) ?? SceError.UNKNOWN_RW_LOCK_ID;

    [Hle]
    internal int sceKernelGetRWLockInfo(int uid, uint info)
    {
        var l = Obj<RwLock>(uid);
        if (l == null) return SceError.UNKNOWN_RW_LOCK_ID;
        Span<byte> f = stackalloc byte[0x3C]; // SceKernelRWLockInfo
        f.Clear();
        (int count, GuestThread? writer, int readWaiters, int writeWaiters) = l.Info();
        KernelInfo.Header(f, uid, l.Name, l.Attr);
        KernelInfo.Put(f, 0x2C, count);
        KernelInfo.Put(f, 0x30, writer?.Uid ?? 0);
        KernelInfo.Put(f, 0x34, readWaiters);
        KernelInfo.Put(f, 0x38, writeWaiters);
        return KernelInfo.Write(info, f);
    }

    [Hle] int sceKernelOpenRWLock(uint name) => KernelInfo.OpenByName<RwLock>(K.Objects, name);
    [Hle] int sceKernelCloseRWLock(int uid) => KernelInfo.CloseHandle<RwLock>(K.Objects, uid, SceError.UNKNOWN_RW_LOCK_ID);

    /// <summary>Wakes all readers and writers with WAIT_CANCEL; flag 1 (CANCEL_WITH_WRITE_LOCK) leaves the caller owning
    /// the lock for writing, a flag above 1 is INVALID_FLAGS (threadmgr 3.74, 0x81025a50).</summary>
    [Hle]
    int sceKernelCancelRWLock(int uid, Ptr<uint> numRead, Ptr<uint> numWrite, int flag)
        => Obj<RwLock>(uid)?.Cancel(Self, numRead, numWrite, (uint)flag) ?? SceError.UNKNOWN_RW_LOCK_ID;

    // ------------------------------------------------------------------ callbacks

    /// <summary>sceKernelCreateCallback (threadmgr 3.74, 0x8100c4bc): attributes other than 0 are ILLEGAL_ATTR; the
    /// callback belongs to the calling thread, at the end of its list.</summary>
    [Hle]
    internal int sceKernelCreateCallback(string name, uint attr, uint func, uint arg)
    {
        if (attr != 0)
        {
            return SceError.ILLEGAL_ATTR;
        }

        Callback callback = new() { Name = name, Attr = attr, Function = func, Arg = arg, Owner = Self };
        int uid = K.Objects.Register(callback);
        Self.AddCallback(callback);
        return uid;
    }

    /// <summary>sceKernelDeleteCallback (threadmgr 3.74, 0x8100c700): any thread may delete it; a second delete is
    /// UNKNOWN_CALLBACK_ID. Its notifications stop being pending; a run of it in progress ends first, and the UID is
    /// freed when it does.</summary>
    [Hle]
    internal int sceKernelDeleteCallback(int uid)
    {
        Callback? callback = Obj<Callback>(uid);
        if (callback == null)
        {
            return SceError.UNKNOWN_CALLBACK_ID;
        }

        bool free;
        lock (callback)
        {
            if (callback.Deleted)
            {
                return SceError.UNKNOWN_CALLBACK_ID;
            }

            callback.Deleted = true;
            free = callback.Running == 0;
        }
        if (free)
        {
            FreeCallback(callback);
        }

        return 0;
    }

    /// <summary>Takes a deleted callback out of the kernel: its UID, its place in the owner's list, and the
    /// notifications it still had from the owner's pending count.</summary>
    private void FreeCallback(Callback callback)
    {
        int left;
        lock (callback)
        {
            left = callback.NotifyCount;
            callback.NotifyCount = 0;
        }
        DropPending(callback.Owner, left);
        K.Objects.Remove(callback.Uid);
        callback.Owner.RemoveCallback(callback);
    }

    /// <summary>Takes <paramref name="count"/> notifications off the thread's pending count (never below 0).</summary>
    private static void DropPending(GuestThread? thread, int count)
    {
        if (thread == null || count <= 0)
        {
            return;
        }

        int pending;
        while ((pending = Volatile.Read(ref thread.PendingCallbacks)) > 0
            && Interlocked.CompareExchange(ref thread.PendingCallbacks, Math.Max(0, pending - count), pending) != pending)
        {
        }
    }

    [Hle]
    int sceKernelNotifyCallback(int uid, int arg)
    {
        Callback? callback = Obj<Callback>(uid);
        if (callback == null)
        {
            return SceError.UNKNOWN_CALLBACK_ID;
        }

        callback.Notify(arg);
        return 0;
    }

    [Hle]
    int sceKernelCheckCallback() => ProcessCallbacks(Self);

    [Hle]
    int sceKernelGetCallbackCount(int uid) => Obj<Callback>(uid)?.NotifyCount ?? SceError.UNKNOWN_CALLBACK_ID;

    /// <summary>
    /// SceKernelCallbackInfo, as threadmgr 3.74 fills it (0x8100baac, 0x44 bytes): +0x28 attr, +0x2C threadId,
    /// +0x30 callbackFunc, +0x34 notifyId, +0x38 notifyCount, +0x3C notifyArg, +0x40 pCommon. The SDK header (0x3C,
    /// "needs confirmation") lacks attr and notifyId; a caller passing size 0x3C gets the first 0x3C bytes.
    /// </summary>
    [Hle]
    internal int sceKernelGetCallbackInfo(int uid, uint info)
    {
        Callback? callback = Obj<Callback>(uid);
        if (callback == null)
        {
            return SceError.UNKNOWN_CALLBACK_ID;
        }

        Span<byte> fields = stackalloc byte[0x44];
        fields.Clear();
        lock (callback)
        {
            KernelInfo.Header(fields, uid, callback.Name, callback.Attr);
            KernelInfo.Put(fields, 0x2C, callback.Owner?.Uid ?? 0);
            KernelInfo.Put(fields, 0x30, callback.Function);
            KernelInfo.Put(fields, 0x34, callback.NotifyId);
            KernelInfo.Put(fields, 0x38, callback.NotifyCount);
            KernelInfo.Put(fields, 0x3C, callback.NotifyArg);
            KernelInfo.Put(fields, 0x40, callback.Arg);
        }
        return KernelInfo.Write(info, fields);
    }

    /// <summary>sceKernelCancelCallback (threadmgr 3.74, 0x8100ca98): clears the count, the argument and the notifier;
    /// its notifications stop being pending without the callback running.</summary>
    [Hle]
    int sceKernelCancelCallback(int uid)
    {
        Callback? callback = Obj<Callback>(uid);
        if (callback == null)
        {
            return SceError.UNKNOWN_CALLBACK_ID;
        }

        int dropped;
        lock (callback)
        {
            dropped = callback.NotifyCount;
            callback.NotifyCount = 0;
            callback.NotifyArg = 0;
            callback.NotifyId = 0;
        }
        DropPending(callback.Owner, dropped);
        return 0;
    }

    public override void Initialize() => K.CallbackProcessor = ProcessCallbacks;

    /// <summary>Callback runs held because the thread was already running a callback (see <see cref="GuestThread.CallbackDepth"/>).</summary>
    public static long NestedCallbacksHeld;

    /// <summary>
    /// Runs the thread's notified callbacks; returns how many runs there were. As threadmgr 3.74 does it (0x8100c110):
    /// the callbacks in the thread's creation order, each one again as long as it was notified again while it ran,
    /// with r0 = notifier ID, r1 = notifications since its last run, r2 = the last argument, r3 = its common argument;
    /// a non-zero result (or _sceKernelExitCallback's) deletes it, and a delete during its run frees it after the run.
    /// A deleted callback does not run. Unlike the firmware, callbacks do not nest (see
    /// <see cref="GuestThread.CallbackDepth"/>).
    /// </summary>
    public int ProcessCallbacks(GuestThread t)
    {
        if (t.CallbackDepth > 0)
        {
            // no nesting: they stay pending until the running callback returns
            if (Interlocked.Increment(ref NestedCallbacksHeld) == 1)
            {
                Log.Info($"Callbacks of '{t.Name}' notified while one of its callbacks runs: held until it returns (callbacks do not nest)");
            }

            return 0;
        }
        int ran = 0;
        t.CallbackDepth++;
        try
        {
            int previousUid = int.MinValue;
            while (t.NextCallback(previousUid) is { } callback)
            {
                previousUid = callback.Uid;
                while (RunOnce(t, callback))
                {
                    ran++;
                }
            }
        }
        finally
        {
            t.CallbackDepth--;
        }
        return ran;
    }

    /// <summary>One run of a callback with notifications. False when it has none (or is deleted): nothing ran.</summary>
    private bool RunOnce(GuestThread t, Callback callback)
    {
        int count;
        int arg;
        int notifier;
        lock (callback)
        {
            if (callback.Deleted || callback.NotifyCount <= 0)
            {
                return false;
            }

            count = callback.NotifyCount;
            arg = callback.NotifyArg;
            notifier = callback.NotifyId;
            callback.NotifyCount = 0;
            callback.NotifyArg = 0;
            callback.NotifyId = 0;
            callback.Running++;
        }
        DropPending(t, count);
        uint result;
        try
        {
            result = t.CallGuest(callback.Function, (uint)notifier, (uint)count, (uint)arg, callback.Arg);
        }
        catch (CallbackExitException exit)
        {
            // _sceKernelExitCallback: the callback ended early with this value
            result = exit.Result;
        }
        finally
        {
            lock (callback)
            {
                callback.Running--;
            }
        }
        bool free;
        lock (callback)
        {
            if (result != 0)
            {
                callback.Deleted = true;
            }

            free = callback.Deleted && callback.Running == 0;
        }
        if (free)
        {
            FreeCallback(callback);
        }

        return true;
    }

    // ------------------------------------------------------------------ timers

    TimerObject? Timer(int uid) => Obj<TimerObject>(uid);

    [Hle]
    int sceKernelCreateTimer(string name, uint attr, uint opt) => K.Objects.Register(new TimerObject { Name = name, Attr = attr, Clock = () => K.ProcessTimeUs });

    [Hle]
    int sceKernelDeleteTimer(int uid)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        t.Delete();
        K.Objects.Remove(uid);
        return 0;
    }

    /// <summary>0 when it started the timer, 1 when it was already running.</summary>
    [Hle] int sceKernelStartTimer(int uid) => Timer(uid)?.Start() ?? SceError.UNKNOWN_TIMER_ID;

    /// <summary>1 when it stopped a running timer, 0 when it was already stopped.</summary>
    [Hle] int sceKernelStopTimer(int uid) => Timer(uid)?.Stop() ?? SceError.UNKNOWN_TIMER_ID;

    /// <summary>Count in microseconds; an unknown timer gives all ones (an error code could pass for a time).</summary>
    [Hle] ulong sceKernelGetTimerTimeWide(int uid) => Timer(uid)?.Count() ?? ulong.MaxValue;

    [Hle]
    int sceKernelGetTimerTime(int uid, Ptr<ulong> time)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        if (time.IsNull) return SceError.ILLEGAL_ADDR;
        time.Value = t.Count();
        return 0;
    }

    [Hle] ulong sceKernelSetTimerTimeWide(int uid, ulong time) => Timer(uid)?.SetTime(time) ?? ulong.MaxValue;

    /// <summary>In/out: writes the new count and returns the old one through the same pointer.</summary>
    [Hle]
    int sceKernelSetTimerTime(int uid, Ptr<ulong> time)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        if (time.IsNull) return SceError.ILLEGAL_ADDR;
        time.Value = t.SetTime(time.Value);
        return 0;
    }

    /// <summary>Process time the count runs from (0 if the timer never started).</summary>
    [Hle] ulong sceKernelGetTimerBaseWide(int uid) => Timer(uid) is { } t ? (t.Started || t.StoppedCount != 0 ? t.Base : 0) : ulong.MaxValue;

    [Hle]
    int sceKernelGetTimerBase(int uid, Ptr<ulong> baseTime)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        if (baseTime.IsNull) return SceError.ILLEGAL_ADDR;
        baseTime.Value = sceKernelGetTimerBaseWideThroughEntry(uid);
        return 0;
    }

    /// <summary>type 0 = SET_EVENT, 1 = PULSE_EVENT; when running the next event is now + interval.</summary>
    [Hle]
    int sceKernelSetTimerEvent(int uid, int type, Ptr<ulong> interval, int repeat)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        if (type is not (0 or 1)) return SceError.ILLEGAL_TYPE;
        if (interval.IsNull) return SceError.ILLEGAL_ADDR;
        return t.SetEvent(type, interval.Value, repeat != 0);
    }

    [Hle] int sceKernelCancelTimer(int uid, Ptr<uint> numWait) => Timer(uid)?.Cancel(numWait) ?? SceError.UNKNOWN_TIMER_ID;

    /// <summary>Time until the armed event; EVENT_NOT_SET (0x80028242, a confirmar) when none is armed.</summary>
    [Hle]
    int sceKernelGetTimerEventRemainingTime(int uid, Ptr<ulong> remaining)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        if (remaining.IsNull) return SceError.ILLEGAL_ADDR;
        t.Update(); // an event that came due fired (and the next one is scheduled)
        lock (t)
        {
            if (t.NextEvent == ulong.MaxValue) return unchecked((int)0x80028242);
            // the timer's own clock (the process clock), the one its events are scheduled on
            ulong now = t.Clock();
            remaining.Value = t.NextEvent > now ? t.NextEvent - now : 0;
        }
        return 0;
    }

    /// <summary>SceKernelTimerInfo (0x60): +0x2C active, +0x30 base_time (count when stopped), +0x38 current_time,
    /// +0x40 schedule (next event in timer time, 0 = none), +0x48 interval, +0x50 type, +0x54 repeat,
    /// +0x58 num_wait_threads.</summary>
    [Hle]
    internal int sceKernelGetTimerInfo(int uid, uint info)
    {
        var t = Timer(uid);
        if (t == null) return SceError.UNKNOWN_TIMER_ID;
        Span<byte> f = stackalloc byte[0x60];
        f.Clear();
        t.Update();
        lock (t)
        {
            KernelInfo.Header(f, uid, t.Name, t.Attr);
            KernelInfo.Put(f, 0x2C, t.Started ? 1 : 0);
            KernelInfo.Put64(f, 0x30, t.Started ? t.Base : t.StoppedCount);
            KernelInfo.Put64(f, 0x38, t.Count());
            KernelInfo.Put64(f, 0x40, t.NextEvent == ulong.MaxValue ? 0 : t.NextEvent - t.Base);
            KernelInfo.Put64(f, 0x48, t.Interval);
            KernelInfo.Put(f, 0x50, t.Pulse ? 1 : 0);
            KernelInfo.Put(f, 0x54, t.Repeat ? 1 : 0);
            KernelInfo.Put(f, 0x58, t.NumWaiters);
        }
        return KernelInfo.Write(info, f);
    }

    [Hle] int sceKernelOpenTimer(uint name) => KernelInfo.OpenByName<TimerObject>(K.Objects, name);
    [Hle] int sceKernelCloseTimer(int uid) => KernelInfo.CloseHandle<TimerObject>(K.Objects, uid, SceError.UNKNOWN_TIMER_ID);

    // ------------------------------------------------------------------ simple events (sceKernelWaitEvent & co also accept timers)

    SimpleEvent? Event(int uid) => Obj<SimpleEvent>(uid);

    [Hle]
    int sceKernelCreateSimpleEvent(uint namePtr, uint attr, uint initPattern, uint opt)
    {
        if (namePtr == 0) return SceError.ILLEGAL_ADDR;
        string name = GuestMemory.ReadCString(namePtr, 256);
        if ((attr & EventBits.AttrOpenable) != 0 && System.Text.Encoding.UTF8.GetByteCount(name) > 31) return SceError.UID_NAME_TOO_LONG;
        if ((attr & ~(EventBits.AttrAutoReset | EventBits.AttrThPrio | EventBits.AttrOpenable | EventBits.AttrNotifyCbWakeupOnly)) != 0) return SceError.ILLEGAL_ATTR;
        if ((initPattern & ~EventBits.UserMask) != 0) return SceError.ILLEGAL_PATTERN;
        return K.Objects.Register(new SimpleEvent { Name = name, Attr = attr, Pattern = initPattern | EventBits.Create });
    }

    [Hle]
    int sceKernelDeleteSimpleEvent(int uid)
    {
        var e = Event(uid);
        if (e == null) return SceError.UNKNOWN_EVENT_ID;
        e.Delete();
        K.Objects.Delete(e);
        return 0;
    }

    [Hle] int sceKernelOpenSimpleEvent(uint name) => KernelInfo.OpenByName<SimpleEvent>(K.Objects, name, static e => (e.Attr & EventBits.AttrOpenable) != 0);
    [Hle] int sceKernelCloseSimpleEvent(int uid) => KernelInfo.CloseHandle<SimpleEvent>(K.Objects, uid, SceError.UNKNOWN_EVENT_ID);

    [Hle(Cost = HleCost.SchedulerWait)] int sceKernelSetEvent(int uid, uint setPattern, ulong userData) => Event(uid)?.SetOrPulse(setPattern, userData, false) ?? SceError.UNKNOWN_EVENT_ID;
    [Hle(Cost = HleCost.SchedulerWait)] int sceKernelPulseEvent(int uid, uint setPattern, ulong userData) => Event(uid)?.SetOrPulse(setPattern, userData, true) ?? SceError.UNKNOWN_EVENT_ID;

    /// <summary>sceKernelSetEventWithNotifyCallback / PulseEventWithNotifyCallback(uid, pattern, userData, notifyArg):
    /// the set (pulse) of sceKernelSetEvent, then the callbacks registered to the event are notified with notifyArg and
    /// the event's UID as notifier ID (threadmgr 3.74, <see cref="EventObject.SetOrPulseWithNotify"/>; libkernel packs
    /// userData and notifyArg into a 16-byte block for the _sce* syscall).</summary>
    [Hle] int sceKernelSetEventWithNotifyCallback(int uid, uint setPattern, ulong userData, int notifyArg) => NotifyEvent(uid)?.SetOrPulseWithNotify(setPattern, userData, notifyArg, pulse: false) ?? SceError.UNKNOWN_EVENT_ID;
    [Hle] int sceKernelPulseEventWithNotifyCallback(int uid, uint setPattern, ulong userData, int notifyArg) => NotifyEvent(uid)?.SetOrPulseWithNotify(setPattern, userData, notifyArg, pulse: true) ?? SceError.UNKNOWN_EVENT_ID;

    /// <summary>The object a sceKernelSet/PulseEventWithNotifyCallback names: any object of the event class (threadmgr
    /// 3.74's 0xB7DF3EDF looks it up in SceUIDEventClass: simple events, message pipes, timers, asynchronous I/O
    /// operations); anything else is UNKNOWN_EVENT_ID.</summary>
    EventObject? NotifyEvent(int uid) => K.Objects.Get<KernelObject>(uid) as EventObject;

    /// <summary>(uid, setPattern, param {u64 userData, int notifyArg}): threadmgr 3.74 copies the 16-byte block in
    /// (0x118F646E / 0x3E49D3F1; an unreadable block does nothing).</summary>
    [Hle]
    int _sceKernelSetEventWithNotifyCallback(int uid, uint setPattern, uint param) =>
        param == 0 ? SceError.ILLEGAL_ADDR : sceKernelSetEventWithNotifyCallbackThroughEntry(uid, setPattern, GuestMemory.Read<ulong>(param), (int)GuestMemory.R32(param + 8));

    [Hle]
    int _sceKernelPulseEventWithNotifyCallback(int uid, uint setPattern, uint param) =>
        param == 0 ? SceError.ILLEGAL_ADDR : sceKernelPulseEventWithNotifyCallbackThroughEntry(uid, setPattern, GuestMemory.Read<ulong>(param), (int)GuestMemory.R32(param + 8));

    /// <summary>
    /// sceKernelRegisterCallbackToEvent(SceUID event, SceUID callback), as threadmgr 3.74 does it (the syscall
    /// 0x76FB37E9, then 0x8100cfcc): the callback is looked up first (not a live callback: <see cref="UnknownCallbackForEvent"/>),
    /// then the event in the event class (SceUIDEventClass: simple events, message pipes, timers, asynchronous I/O
    /// operations, <see cref="EventObject"/>); another threadmgr object is UNKNOWN_EVENT_ID. The callback joins the
    /// event's list (by callback UID) with the event's UID as the notifier ID its runs get; the event's sets notify it.
    /// A UID that is no object at all keeps the old answer, OK with nothing registered: the system's kernel event
    /// objects (the RTC alarm event the shell registers its "cron" callback to) are not emulated objects, and nothing
    /// would notify them.
    /// </summary>
    [Hle]
    int sceKernelRegisterCallbackToEvent(int eventUid, int callbackUid)
    {
        if (Obj<Callback>(callbackUid) is not { Deleted: false } callback)
        {
            return UnknownCallbackForEvent(callbackUid);
        }

        if (EventOf(eventUid, out int error) is not { } e)
        {
            return error;
        }

        return e.RegisterCallback(callback, eventUid);
    }

    /// <summary>The event-class object with this UID; null with <paramref name="error"/> UNKNOWN_EVENT_ID for another
    /// object, OK for a UID that is no object (see <see cref="sceKernelRegisterCallbackToEvent"/>).</summary>
    EventObject? EventOf(int eventUid, out int error)
    {
        KernelObject? o = K.Objects.Get<KernelObject>(eventUid);
        error = o == null ? SceError.OK : SceError.UNKNOWN_EVENT_ID;
        return o as EventObject;
    }

    /// <summary>sceKernelUnregisterCallbackFromEvent(SceUID event, SceUID callback) (0x18462B11, then 0x8100d108): the
    /// first registration of the callback leaves the event's list; none is CALLBACK_NOT_REGISTERED.</summary>
    [Hle]
    int sceKernelUnregisterCallbackFromEvent(int eventUid, int callbackUid)
    {
        if (EventOf(eventUid, out int error) is not { } e)
        {
            return error;
        }

        if (Obj<Callback>(callbackUid) == null)
        {
            return UnknownCallbackForEvent(callbackUid);
        }

        return e.UnregisterCallback(callbackUid);
    }

    /// <summary>The syscalls' answer for a callback UID that is not a live callback: one the process has no handle for
    /// fails the handle conversion (0xC00280A1, as the syscall returns it), another object UNKNOWN_CALLBACK_ID.</summary>
    int UnknownCallbackForEvent(int callbackUid)
        => K.Objects.Get<KernelObject>(callbackUid) == null ? unchecked((int)0xC00280A1) : SceError.UNKNOWN_CALLBACK_ID;

    /// <summary>sceKernelUnregisterCallbackFromEventAll(SceUID event) (0x888A7361, then 0x8100d1d0): every callback
    /// leaves the event's list.</summary>
    [Hle]
    int sceKernelUnregisterCallbackFromEventAll(int eventUid)
    {
        if (EventOf(eventUid, out int error) is not { } e)
        {
            return error;
        }

        return e.UnregisterAllCallbacks();
    }

    /// <summary>Keeps only the given bits; on a timer it clears the event state.</summary>
    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelClearEvent(int uid, uint keepPattern)
    {
        if (Event(uid) is { } e) return e.Clear(keepPattern);
        if (Timer(uid) is { } t) return t.Clear(keepPattern);
        if (Obj<MsgPipe>(uid) is { } p)
        {
            return p.ClearEvent(keepPattern);
        }

        if (Obj<IoAsyncOp>(uid) is { } op)
        {
            return op.ClearEvent(keepPattern);
        }

        return SceError.UNKNOWN_EVENT_ID;
    }

    [Hle("sceKernelWaitEvent", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitEventCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelWaitEvent(int uid, uint waitPattern, Ptr<uint> resultPattern, Ptr<ulong> userData, Ptr<uint> timeout)
    {
        if (Event(uid) is { } e) return e.Wait(Self, waitPattern, resultPattern, userData, timeout);
        if (Timer(uid) is { } t) return t.Wait(Self, waitPattern, resultPattern, userData, timeout);
        if (Obj<MsgPipe>(uid) is { } p)
        {
            return p.WaitCoreEvent(Self, waitPattern, resultPattern, userData, timeout);
        }

        if (Obj<IoAsyncOp>(uid) is { } op)
        {
            return op.WaitCoreEvent(Self, waitPattern, resultPattern, userData, timeout);
        }

        return SceError.UNKNOWN_EVENT_ID;
    }

    [Hle(Cost = HleCost.SchedulerWait)]
    int sceKernelPollEvent(int uid, uint waitPattern, Ptr<uint> resultPattern, Ptr<ulong> userData)
    {
        if (Event(uid) is { } e) return e.Poll(waitPattern, resultPattern, userData);
        if (Timer(uid) is { } t) return t.Poll(waitPattern, resultPattern, userData);
        if (Obj<MsgPipe>(uid) is { } p)
        {
            return p.PollCoreEvent(waitPattern, resultPattern, userData);
        }

        if (Obj<IoAsyncOp>(uid) is { } op)
        {
            return op.PollCoreEvent(waitPattern, resultPattern, userData);
        }

        return SceError.UNKNOWN_EVENT_ID;
    }

    /// <summary>
    /// sceKernelWaitMultipleEvents(CB)(SceKernelWaitEvent events[count] {uid, waitPattern}, count, mode,
    /// SceKernelResultEvent results[count] {uid, result, resultPattern, reserved, u64 userData}, timeout*), as the 3.74
    /// threadmgr does it (the syscalls 0x8102c950 / 0x8102cc4c and the wait 0x8101ed4c): events NULL is ILLEGAL_ADDR,
    /// more than 64 ILLEGAL_SIZE, mode bits past OR (1) / AND (2) ILLEGAL_MODE (without bit 0 the wait is AND). One wait
    /// in every event at once (<see cref="MultiEventWait"/>): a first pass, in the array's order, takes each event whose
    /// pattern already matches (an auto-reset event is cleared then, even in AND mode while others still wait) and puts
    /// the waiter in the queue of the others (in OR mode only while nothing matched); the sets that reach it there take
    /// their event inside the set, in the order they come. Each taken event appends a result in the order it fired; an
    /// unknown uid appends {uid, UNKNOWN_EVENT_ID, 0x10} and counts as done; a cancel or delete appends its error. OR
    /// returns once anything is in, AND once every event is; the return value is the number of results written (0
    /// without a results array), WAIT_TIMEOUT when the time runs out first (the results so far stay). A timer queues
    /// the call as a simple event does (its fire, in guest time, takes it there). Message pipes and asynchronous I/O
    /// operations go through the event core of their class (<see cref="EventObject"/>): their sticky bits match at
    /// once, else the call is queued there and the pipe's send / receive (the operation's end) hands it the bits, user
    /// data { result, bytes } of a pipe, inside that call: an IN another receiver drains right after is still seen. A
    /// deleted pipe ends its event with WAIT_DELETE (or DELETE when the pattern asks for it).
    /// </summary>
    [Hle("sceKernelWaitMultipleEvents", Cost = HleCost.SchedulerWait)]
    [Hle("sceKernelWaitMultipleEventsCB", Cost = HleCost.SchedulerWait, CallbackWait = true)]
    int sceKernelWaitMultipleEvents(uint events, uint count, uint mode, uint results, Ptr<uint> timeout)
    {
        if (events == 0)
        {
            return SceError.ILLEGAL_ADDR;
        }

        if (count > 64)
        {
            return SceError.ILLEGAL_SIZE;
        }

        if ((mode & ~3u) != 0)
        {
            return SceError.ILLEGAL_MODE;
        }

        GuestThread? self = GuestThread.Current;
        var multi = new MultiEventWait((int)count, (mode & 1) != 0, self);
        var queued = new List<SimpleEvent>();
        var queuedTimers = new List<TimerObject>();
        var queuedCores = new List<EventObject>();
        int code = SceError.OK;
        long start = GuestClock.Ticks; // one deadline for the whole call, across the passes a CB wait makes
        long? limitUs = timeout.IsNull ? null : timeout.Value;
        try
        {
            while (true)
            {
                // threadmgr 3.74 (0x8101ed4c): a CB wait runs the notified callbacks before each pass over the events
                if (Wait.CallbacksPending(self))
                {
                    self!.CallbackProcessor!(self);
                }

                multi.BeginPass();
                AttachMultiEvents(events, count, multi, self, queued, queuedTimers, queuedCores);
                code = SleepMultiEvents(multi, self, start, limitUs);
                if (code != SceError.NOTIFY_CALLBACK)
                {
                    break;
                }

                // the notification ended the sleep: the call leaves every queue (0x8101d7a4), so a set meanwhile goes
                // to the waiters behind, and after the callbacks it joins the queues of the events still open anew
                DetachMultiEvents(multi, queued, queuedTimers, queuedCores);
            }
            if (limitUs.HasValue)
            {
                timeout.TrySet(code == SceError.WAIT_TIMEOUT ? 0 : (uint)Math.Max(0, limitUs.Value - MultiElapsedUs(start)));
            }
        }
        finally
        {
            DetachMultiEvents(multi, queued, queuedTimers, queuedCores);
        }
        int written = 0;
        if (results != 0)
        {
            foreach (MultiEventWait.Result result in multi.Results)
            {
                uint entry = results + (uint)written * 0x18;
                GuestMemory.W32(entry, (uint)result.Uid);
                GuestMemory.W32(entry + 4, (uint)result.Code);
                GuestMemory.W32(entry + 8, result.Pattern);
                GuestMemory.W32(entry + 12, 0);
                new Ptr<ulong>(entry + 16).Value = result.UserData;
                written++;
            }
        }

        return code != SceError.OK ? code : written;
    }

    /// <summary>
    /// One pass of a sceKernelWaitMultipleEvents call over its events (0x8101ed4c), in the array's order, skipping the
    /// ones that already have a result (a pass after the callbacks): a matching event is taken, an unknown uid is done
    /// with UNKNOWN_EVENT_ID, the others queue the call at the end of their queue.
    /// </summary>
    void AttachMultiEvents(uint events, uint count, MultiEventWait multi, GuestThread? self, List<SimpleEvent> queued, List<TimerObject> queuedTimers, List<EventObject> queuedCores)
    {
        for (int i = 0; i < count; i++)
        {
            if (multi.IsDone(i))
            {
                continue;
            }

            int uid = (int)GuestMemory.R32(events + (uint)i * 8);
            uint pattern = GuestMemory.R32(events + (uint)i * 8 + 4);
            switch (K.Objects.Get<KernelObject>(uid))
            {
                case SimpleEvent simple:
                    if (simple.AttachMulti(multi, i, pattern, self?.Priority ?? 0))
                    {
                        queued.Add(simple);
                    }

                    break;
                case TimerObject timer:
                    // the timer's fire takes the call inside it, in the timer's queue, as a simple event's set does
                    if (timer.AttachMulti(multi, i, pattern, self?.Priority ?? 0))
                    {
                        queuedTimers.Add(timer);
                    }

                    break;
                case EventObject core when core is MsgPipe or IoAsyncOp:
                    // the event core every event-class object has: taken at once when it matches, else queued there,
                    // the object's set taking the call inside it
                    if (core.AttachCoreMulti(multi, i, pattern))
                    {
                        queuedCores.Add(core);
                    }

                    break;
                default:
                    multi.Record(i, uid, SceError.UNKNOWN_EVENT_ID, EventBits.Error, 0);
                    break;
            }
        }
    }

    /// <summary>
    /// The sleep of a sceKernelWaitMultipleEvents call after a pass: OK once the call is complete, WAIT_TIMEOUT when
    /// the call's deadline passes first, NOTIFY_CALLBACK when a callback notification ends it in the CB form (also one
    /// that came during the pass: the thread then does not sleep), or a wait error.
    /// </summary>
    static int SleepMultiEvents(MultiEventWait multi, GuestThread? self, long start, long? limitUs)
    {
        while (true)
        {
            int seen = multi.Changes;
            if (multi.Complete)
            {
                return SceError.OK;
            }

            if (multi.Interrupted || Wait.CallbacksPending(self))
            {
                lock (multi)
                {
                    multi.InterruptForCallbacks(self!);
                }

                return SceError.NOTIFY_CALLBACK;
            }

            long? sliceUs = limitUs.HasValue ? limitUs.Value - MultiElapsedUs(start) : null;
            if (sliceUs <= 0)
            {
                return SceError.WAIT_TIMEOUT;
            }

            int waited;
            lock (multi)
            {
                waited = Wait.Until(multi, () => multi.ChangedSince(seen) || Wait.CallbacksPending(self), sliceUs, null, "multiple events");
            }
            if (waited != SceError.OK && waited != SceError.WAIT_TIMEOUT)
            {
                return waited;
            }
        }
    }

    /// <summary>The call leaves the queue of every event it joined (0x8101d7a4).</summary>
    static void DetachMultiEvents(MultiEventWait multi, List<SimpleEvent> queued, List<TimerObject> queuedTimers, List<EventObject> queuedCores)
    {
        foreach (SimpleEvent simple in queued)
        {
            simple.DetachMulti(multi);
        }
        foreach (TimerObject timer in queuedTimers)
        {
            timer.DetachMulti(multi);
        }
        foreach (EventObject core in queuedCores)
        {
            core.DetachCoreMulti(multi);
        }
        queued.Clear();
        queuedTimers.Clear();
        queuedCores.Clear();
    }

    /// <summary>Guest microseconds since <paramref name="start"/>, as the waits' timeouts count them.</summary>
    static long MultiElapsedUs(long start) => (long)((GuestClock.Ticks - start) * 1_000_000 / System.Diagnostics.Stopwatch.Frequency * TimeScale.Wait);

    [Hle]
    int sceKernelCancelEvent(int uid, Ptr<uint> numWait)
    {
        if (Event(uid) is { } e) return e.Cancel(numWait);
        if (Timer(uid) is { } t) return t.Cancel(numWait);
        return SceError.UNKNOWN_EVENT_ID;
    }

    [Hle]
    int sceKernelGetEventPattern(int uid, Ptr<uint> pattern)
    {
        var e = Event(uid);
        if (e == null) return SceError.UNKNOWN_EVENT_ID;
        if (pattern.IsNull) return SceError.ILLEGAL_ADDR;
        lock (e) pattern.Value = e.Pattern;
        return 0;
    }
}
