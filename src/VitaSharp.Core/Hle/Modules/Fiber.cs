using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// SceFiber: user-mode cooperative fibers. A fiber is a saved register context that a thread switches into with
/// sceFiberRun and out of with sceFiberSwitch / sceFiberReturnToThread. The guest SceFiber object (128 bytes,
/// 8-aligned) is libfiber's (Fiber.Object.cs); the contexts live host-side, keyed by the object's address.
/// </summary>
public sealed unsafe partial class Fiber : HleModule
{
    /// <summary>libfiber switches contexts in user mode (SceFiber); only its *Impl entry points are syscalls.</summary>
    public override HleCost DefaultCost => HleCost.UserLibrary;

    const int OK = 0;
    const int ERR_NULL = unchecked((int)0x80590001), ERR_ALIGNMENT = unchecked((int)0x80590002), ERR_RANGE = unchecked((int)0x80590003),
        ERR_INVALID = unchecked((int)0x80590004), ERR_PERMISSION = unchecked((int)0x80590005), ERR_STATE = unchecked((int)0x80590006);
    const uint ContextMinimumSize = 512;

    enum Status { Init, Suspended, Running }

    sealed class FiberObj
    {
        public uint Address, Entry, ArgOnInitialize, ContextAddr, ContextSize, ArgOnRunPtr;
        public string Name = "";
        public Status Status;
        public CpuState Context;
        /// <summary>A switch out found the context area's first word overwritten (reported once).</summary>
        public bool StackOverflowed;
    }

    sealed class ThreadFibers
    {
        public FiberObj? Current;
        public CpuState ThreadContext;
        public uint ArgOnReturnPtr;
    }

    readonly Dictionary<uint, FiberObj> _fibers = new();
    /// <summary>Finalized fiber objects, reused by the next initialize (guarded by the _fibers lock).</summary>
    readonly Stack<FiberObj> _freeFibers = new();
    /// <summary>Fiber names already decoded (keyed by the UTF-8 bytes hash, verified on hit): no string per initialize.</summary>
    readonly Dictionary<ulong, string> _names = new();

    string FiberName(uint addr)
    {
        // same result as GuestMemory.ReadCString(addr, 31)
        int n = 0;
        while (n < 31 && GuestMemory.Read<byte>(addr + (uint)n) != 0) n++;
        var raw = GuestMemory.Span(addr, n);
        ulong h = System.IO.Hashing.XxHash3.HashToUInt64(raw);
        lock (_names)
        {
            if (_names.TryGetValue(h, out var s) && Matches(s, raw)) return s;
            s = GuestMemory.ReadCString(addr, 31);
            if (_names.Count < 4096) _names[h] = s;
            return s;
        }

        static bool Matches(string s, ReadOnlySpan<byte> raw)
        {
            Span<char> chars = stackalloc char[64];
            int c = System.Text.Encoding.UTF8.GetChars(raw, chars);
            return chars[..c].SequenceEqual(s);
        }
    }
    readonly Dictionary<GuestThread, ThreadFibers> _threads = new();

    ThreadFibers Self(GuestThread t)
    {
        if (!_threads.TryGetValue(t, out var tf)) _threads[t] = tf = new ThreadFibers();
        return tf;
    }

    /// <summary>Snapshot of the calling context that resumes after the HLE call with R0 = <paramref name="r0"/>.</summary>
    static CpuState ResumeContext(CpuState* s, uint r0)
    {
        CpuState c = *s;
        c.R[0] = r0;
        c.R[15] = s->R[14] & ~1u;
        c.Thumb = s->R[14] & 1;
        c.ITState = 0;
        c.Exit = ExitReason.None;
        return c;
    }

    /// <summary>Loads <paramref name="ctx"/> into the CPU; the HLE dispatcher then resumes there instead of returning to LR.</summary>
    /// <summary>Where the host bookkeeping of <see cref="CpuState"/> starts (native backend counters, MemBase, the dispatch table).</summary>
    static readonly int HostPart = (int)System.Runtime.InteropServices.Marshal.OffsetOf<CpuState>(nameof(CpuState.CycleAcc));

    static int Load(GuestThread t, CpuState* s, in CpuState ctx)
    {
        uint tls = s->TpidrUro, tlsRw = s->TpidrUrw;
        // only the guest registers change: the host part stays the running thread's. A context restored from a save state
        // has none (MemBase null): Ninja Gaiden Sigma 2 Plus's main thread runs fibers and its first guest memory access after
        // a load crashed (AccessViolation in T16.LdStSp)
        int hostBytes = sizeof(CpuState) - HostPart;
        var host = stackalloc byte[hostBytes];
        new Span<byte>((byte*)s + HostPart, hostBytes).CopyTo(new Span<byte>(host, hostBytes));
        *s = ctx;
        new Span<byte>(host, hostBytes).CopyTo(new Span<byte>((byte*)s + HostPart, hostBytes));
        s->TpidrUro = tls; s->TpidrUrw = tlsRw; // thread-local registers belong to the thread, not the fiber
        s->ExclusiveValid = 0;
        t.ContextReplaced = true;
        return (int)ctx.R[0];
    }

    /// <summary>
    /// Puts a fiber in its running context, starting it at its entry point if it never ran. A fiber without its own
    /// context area keeps no state between runs: every run or switch into it starts it again at its entry, on the
    /// stack of the thread that ran the fibers (<paramref name="threadSp"/>). libult's per-worker scheduler fiber
    /// relies on this (the ULT threads switch back to it to be rescheduled; resuming it asserts).
    /// </summary>
    void Prepare(FiberObj f, CpuState* s, uint argOnRunTo, uint threadSp)
    {
        if (f.ContextAddr == 0) f.Status = Status.Init;
        if (f.Status == Status.Init)
        {
            CpuState c = *s;
            c.R[0] = f.ArgOnInitialize;
            c.R[1] = argOnRunTo;
            c.R[13] = f.ContextAddr != 0 ? (f.ContextAddr + f.ContextSize - 1) & ~7u : threadSp & ~7u; // the firmware's top: last byte, 8-aligned
            c.R[14] = EntryReturnStub();
            c.R[15] = f.Entry & ~1u;
            c.Thumb = f.Entry & 1;
            c.ITState = 0;
            c.Exit = ExitReason.None;
            f.Context = c;
        }
        else
        {
            if (f.ArgOnRunPtr != 0) GuestMemory.W32(f.ArgOnRunPtr, argOnRunTo);
            f.Context.R[0] = OK;
        }
        f.Status = Status.Running;
    }

    const string EntryReturnName = "SceFiber:entryReturned";
    /// <summary>The guest stub of <see cref="EntryReturned"/> in this session (not saved: a restored fiber context that
    /// returns into the stub of the saved session reaches the same host function, which every session registers).</summary>
    uint _entryReturn;

    public override void Initialize() => Emu.Hle.RegisterHostFunction(EntryReturnName, c => c.Return(EntryReturned(c.Thread, c.Cpu)));

    /// <summary>Where a fiber's entry function returns to (its LR at the start): host code that ends the fiber's run.</summary>
    uint EntryReturnStub()
    {
        if (_entryReturn != 0) return _entryReturn;
        var fns = Emu.Hle.Functions;
        int svc = -1;
        for (int i = fns.Count - 1; i > 0 && svc < 0; i--)
            if (fns[i].Nid == 0 && fns[i].Library == "host" && fns[i].Name == EntryReturnName) svc = i;
        // a save state of a session before this function existed drops it from the table: register it again
        if (svc < 0) svc = (int)Emu.Hle.RegisterHostFunction(EntryReturnName, c => c.Return(EntryReturned(c.Thread, c.Cpu)));
        uint stub = Emu.Memory.Alloc(0x10, "fiber:entry-return");
        Loader.Linker.WriteHleStub(stub, (uint)svc, 0);
        Emu.Code.Invalidate(stub, 0x10);
        return _entryReturn = stub;
    }

    /// <summary>
    /// A fiber's entry function returned (libfiber 3.74: the entry is called with the return into the library): the
    /// thread resumes after the sceFiberRun that started the fibers, which returns ERR_STATE with *argOnReturn = the
    /// fiber that returned. The fiber is idle again and starts over at its entry when it runs next.
    /// </summary>
    int EntryReturned(GuestThread t, CpuState* s)
    {
        lock (_fibers)
        {
            var tf = Self(t);
            var cur = tf.Current;
            if (cur == null) return ERR_PERMISSION;
            cur.Status = Status.Init;
            tf.Current = null;
            if (tf.ArgOnReturnPtr != 0) GuestMemory.W32(tf.ArgOnReturnPtr, cur.Address);
            var ctx = tf.ThreadContext;
            ctx.R[0] = unchecked((uint)ERR_STATE);
            return Load(t, s, ctx);
        }
    }

    /// <summary>libfiber 3.74's checks and work (0x81000236). <paramref name="flags"/> (the object's +0x40): 1 leaves the fiber
    /// out of the process's table of objects, 2 turns its performance markers off (there are none here), 0x10 is the size
    /// check; the others do nothing.</summary>
    int Initialize(uint fiber, uint name, uint entry, uint argOnInitialize, uint addrContext, uint sizeContext, uint option, uint flags)
    {
        if (fiber == 0 || entry == 0 || name == 0) return ERR_NULL;
        if ((fiber & 7) != 0 || (addrContext & 7) != 0 || (option & 7) != 0)
        {
            return ERR_ALIGNMENT;
        }

        if (sizeContext != 0 && sizeContext < ContextMinimumSize) return ERR_RANGE;
        if ((addrContext == 0) != (sizeContext == 0) || (sizeContext & 7) != 0) return ERR_INVALID;
        if (option != 0 && GuestMemory.R32(option) != OptionMagic)
        {
            return ERR_INVALID;
        }

        FiberObj f;
        lock (_fibers) f = _freeFibers.Count > 0 ? _freeFibers.Pop() : new FiberObj(); // job systems create fibers continuously
        f.Address = fiber; f.Entry = entry; f.ArgOnInitialize = argOnInitialize; f.ContextAddr = addrContext; f.ContextSize = sizeContext;
        f.ArgOnRunPtr = 0; f.Context = default;
        f.Name = FiberName(name);
        f.Status = Status.Init;
        f.StackOverflowed = false;
        CreateObject(f, flags);
        if (addrContext != 0)
        {
            FillContext(f);
        }

        lock (_fibers) _fibers[fiber] = f;
        return OK;
    }

    [Hle("_sceFiberInitializeImpl", Cost = HleCost.KernelEntry)]
    int _sceFiberInitializeImpl(uint fiber, uint name, uint entry, uint argOnInitialize, uint addrContext, uint sizeContext, uint option,
        uint version) => Initialize(fiber, name, entry, argOnInitialize, addrContext, sizeContext, option, 0);

    [Hle("_sceFiberInitializeWithInternalOptionImpl", Cost = HleCost.KernelEntry)]
    int _sceFiberInitializeWithInternalOptionImpl(uint fiber, uint name, uint entry, uint argOnInitialize, uint addrContext, uint sizeContext,
        uint option, uint flags, uint version) =>
        Initialize(fiber, name, entry, argOnInitialize, addrContext, sizeContext, option, flags);

    /// <summary>The first word of an option sceFiberOptParamInitialize made.</summary>
    const uint OptionMagic = 0xBB40E64D;

    [Hle]
    int sceFiberOptParamInitialize(uint param)
    {
        if (param == 0)
        {
            return ERR_NULL;
        }

        if ((param & 7) != 0)
        {
            return ERR_ALIGNMENT;
        }

        GuestMemory.Fill(param, 0, 128);
        GuestMemory.W32(param, OptionMagic);
        return OK;
    }

    [Hle]
    int sceFiberFinalize(uint fiber)
    {
        if (fiber == 0) return ERR_NULL;
        lock (_fibers)
        {
            if (!_fibers.TryGetValue(fiber, out var f)) return ERR_INVALID;
            if (f.Status == Status.Running) return ERR_STATE;
            _fibers.Remove(fiber);
            DeleteObject(fiber);
            if (_freeFibers.Count < 256) _freeFibers.Push(f);
        }
        return OK;
    }

    [Hle]
    int sceFiberRun(uint fiber, uint argOnRunTo, uint argOnReturn)
    {
        var t = GuestThread.Current!;
        var s = t.Core.State;
        lock (_fibers)
        {
            if (fiber == 0) return ERR_NULL;
            if (!_fibers.TryGetValue(fiber, out var f)) return ERR_INVALID;
            if (f.Status == Status.Running) return ERR_STATE;
            var tf = Self(t);
            if (tf.Current != null) return ERR_PERMISSION;
            tf.ThreadContext = ResumeContext(s, OK);
            tf.ArgOnReturnPtr = argOnReturn;
            Prepare(f, s, argOnRunTo, s->R[13]);
            tf.Current = f;
            return Load(t, s, f.Context);
        }
    }

    [Hle]
    int sceFiberSwitch(uint fiber, uint argOnRunTo, uint argOnRun)
    {
        var t = GuestThread.Current!;
        var s = t.Core.State;
        lock (_fibers)
        {
            if (fiber == 0) return ERR_NULL;
            if (!_fibers.TryGetValue(fiber, out var f)) return ERR_INVALID;
            var tf = Self(t);
            var cur = tf.Current;
            if (cur == null) return ERR_PERMISSION;
            if (f.Status == Status.Running) return ERR_STATE;
            CheckStack(cur);
            cur.Context = ResumeContext(s, OK);
            cur.ArgOnRunPtr = argOnRun;
            cur.Status = Status.Suspended;
            Prepare(f, s, argOnRunTo, tf.ThreadContext.R[13]);
            tf.Current = f;
            return Load(t, s, f.Context);
        }
    }

    [Hle]
    int sceFiberReturnToThread(uint argOnReturnTo, uint argOnRun)
    {
        var t = GuestThread.Current!;
        var s = t.Core.State;
        lock (_fibers)
        {
            var tf = Self(t);
            var cur = tf.Current;
            if (cur == null) return ERR_PERMISSION;
            CheckStack(cur);
            cur.Context = ResumeContext(s, OK);
            cur.ArgOnRunPtr = argOnRun;
            cur.Status = Status.Suspended;
            tf.Current = null;
            if (tf.ArgOnReturnPtr != 0) GuestMemory.W32(tf.ArgOnReturnPtr, argOnReturnTo);
            return Load(t, s, tf.ThreadContext);
        }
    }

    /// <summary>The fiber the thread runs: NULL outside one, which is no error (libfiber 3.74, 0x81000f24).</summary>
    [Hle]
    int sceFiberGetSelf(Ptr<uint> fiber)
    {
        if (fiber.Address == 0) return ERR_NULL;
        lock (_fibers)
        {
            fiber.Value = Self(GuestThread.Current!).Current?.Address ?? 0;
        }

        return OK;
    }

    [Hle]
    int sceFiberGetInfo(uint fiber, uint info)
    {
        if (fiber == 0 || info == 0) return ERR_NULL;
        if (((fiber | info) & 7) != 0)
        {
            return ERR_ALIGNMENT;
        }

        lock (_fibers)
        {
            if (!_fibers.TryGetValue(fiber, out var f)) return ERR_INVALID;
            // entry, argOnInitialize, addrContext, sizeContext, name[32], sizeContextMargin: the rest is left alone
            GuestMemory.W32(info, f.Entry);
            GuestMemory.W32(info + 4, f.ArgOnInitialize);
            GuestMemory.W32(info + 8, f.ContextAddr);
            GuestMemory.W32(info + 12, f.ContextSize);
            GuestMemory.Fill(info + 16, 0, 32);
            GuestMemory.WriteCString(info + 16, f.Name, 32);
            GuestMemory.W32(info + 48, MeasureMargin(f));
        }
        return OK;
    }

    /// <summary>
    /// What the fiber never used of its context area, as libfiber 3.74 counts it (0x810010aa): -1 for a fiber made without
    /// the size check or without an area; else the bytes after the first 8 that still have the fill, 8 at a time, and 0 when
    /// the area's first word was overwritten.
    /// </summary>
    static uint MeasureMargin(FiberObj f)
    {
        if (f.ContextAddr == 0 || !HasObject(f.Address) || (GuestMemory.R32(f.Address + 0x40) & FlagSizeCheck) == 0)
        {
            return uint.MaxValue;
        }

        if (GuestMemory.R32(f.ContextAddr) != ContextFill)
        {
            return 0;
        }

        ReadOnlySpan<byte> unused = GuestMemory.Span(f.ContextAddr, (int)f.ContextSize)[8..];
        int used = unused.IndexOfAnyExcept(ContextFillByte);
        return (uint)(used < 0 ? unused.Length : used & ~7);
    }

    /// <summary>A fiber's new context area: all of it has the fill with the size check, else only its first word (libfiber
    /// looks at it on every switch out, to find a stack that overflowed).</summary>
    static void FillContext(FiberObj f)
    {
        if ((GuestMemory.R32(f.Address + 0x40) & FlagSizeCheck) != 0)
        {
            GuestMemory.Fill(f.ContextAddr, ContextFillByte, f.ContextSize);
        }
        else
        {
            GuestMemory.W32(f.ContextAddr, ContextFill);
        }
    }

    /// <summary>
    /// libfiber 3.74 looks at the first word of the context area at every switch out, always, and ends the program when it
    /// changed ("fiber's context area is corrupted"). Here it is only reported: the fibers of a save state made before the
    /// area was filled have any value there.
    /// </summary>
    static void CheckStack(FiberObj fiber)
    {
        if (fiber.ContextAddr == 0 || fiber.StackOverflowed)
        {
            return;
        }

        uint first = GuestMemory.R32(fiber.ContextAddr);
        if (first != ContextFill)
        {
            fiber.StackOverflowed = true;
            Log.Warn($"SceFiber: the stack of '{fiber.Name}' (0x{fiber.ContextAddr:X8}, {fiber.ContextSize} bytes) overflowed: its first word is 0x{first:X8} (a console ends the program here; normal after loading an old save state)");
        }
    }

    const byte ContextFillByte = 0xEE;
    const uint ContextFill = 0xEEEEEEEE;

    /// <summary>The fibers made from now on have the size check.</summary>
    bool _sizeCheck;

    [Hle]
    int sceFiberStartContextSizeCheck(uint flags)
    {
        if (flags != 0)
        {
            return ERR_INVALID;
        }

        if (_sizeCheck)
        {
            return ERR_STATE;
        }

        _sizeCheck = true;
        return OK;
    }

    [Hle]
    int sceFiberStopContextSizeCheck()
    {
        if (!_sizeCheck)
        {
            return ERR_STATE;
        }

        _sizeCheck = false;
        return OK;
    }

    [Hle]
    int sceFiberRenameSelf(uint name)
    {
        if (name == 0) return ERR_NULL;
        lock (_fibers)
        {
            var cur = Self(GuestThread.Current!).Current;
            if (cur == null) return ERR_PERMISSION;
            cur.Name = GuestMemory.ReadCString(name, 31);
            WriteObjectName(cur.Address, cur.Name);
            WriteChecksum(cur.Address);
        }
        return OK;
    }

    [Hle] int sceFiberPushUserMarkerWithHud(uint color, uint name) => OK;
    [Hle] int sceFiberPopUserMarkerWithHud() => OK;

    /// <summary>
    /// The argument and state checks of _sceFiberAttachContextAndRun/AndSwitch, in the firmware's order (libfiber 3.74):
    /// fiber NULL, fiber or context address not 8-aligned, the caller in the wrong mode (Run: already in a fiber; Switch: not
    /// in one), then the context area: 0/0 attaches nothing (a plain run/switch); otherwise a size under 512 is a range error
    /// and a NULL address, a size not a multiple of 8 or a fiber that already has a context area is invalid. Then the fiber
    /// must not be running. Any idle fiber without a context area takes one, not only a never-run one: a fiber without a
    /// context keeps no state, so it starts again at its entry, now on the attached stack.
    /// </summary>
    int AttachContext(uint fiber, uint addrContext, uint sizeContext, bool inFiber, bool forSwitch)
    {
        if (fiber == 0) return ERR_NULL;
        if ((fiber & 7) != 0 || (addrContext & 7) != 0) return ERR_ALIGNMENT;
        if (inFiber != forSwitch) return ERR_PERMISSION;
        bool attach = addrContext != 0 || sizeContext != 0;
        if (attach && sizeContext != 0 && sizeContext < ContextMinimumSize) return ERR_RANGE;
        if (!_fibers.TryGetValue(fiber, out var f)) return ERR_INVALID;
        if (attach && (addrContext == 0 || sizeContext == 0 || (sizeContext & 7) != 0 || f.ContextAddr != 0)) return ERR_INVALID;
        if (f.Status == Status.Running) return ERR_STATE;
        if (!attach) return OK;
        f.ContextAddr = addrContext;
        f.ContextSize = sizeContext;
        f.Status = Status.Init;
        f.StackOverflowed = false;
        FillContext(f);
        return OK;
    }

    [Hle("_sceFiberAttachContextAndRun", Cost = HleCost.KernelEntry)]
    int _sceFiberAttachContextAndRun(uint fiber, uint addrContext, uint sizeContext, uint argOnRunTo, uint argOnReturn)
    {
        lock (_fibers)
        {
            int r = AttachContext(fiber, addrContext, sizeContext, Self(GuestThread.Current!).Current != null, forSwitch: false);
            if (r != OK) return r;
        }
        return sceFiberRunThroughEntry(fiber, argOnRunTo, argOnReturn);
    }

    [Hle("_sceFiberAttachContextAndSwitch", Cost = HleCost.KernelEntry)]
    int _sceFiberAttachContextAndSwitch(uint fiber, uint addrContext, uint sizeContext, uint argOnRunTo, uint argOnRun)
    {
        lock (_fibers)
        {
            int r = AttachContext(fiber, addrContext, sizeContext, Self(GuestThread.Current!).Current != null, forSwitch: true);
            if (r != OK) return r;
        }
        return sceFiberSwitchThroughEntry(fiber, argOnRunTo, argOnRun);
    }
}
