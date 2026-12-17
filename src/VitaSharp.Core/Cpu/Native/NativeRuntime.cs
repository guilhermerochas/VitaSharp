using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// Process-wide runtime of the native backend: the code arena with its entry trampoline, the callout bridge into the
/// interpreter handlers, and block linking.
/// <para>
/// Linking: every static exit of a block owns an 8-byte slot in plain data memory. The exit jumps through the slot when
/// it is non-zero (and the pacing window and interrupt flag allow it), otherwise it returns to the dispatcher, which
/// fills the slot once the target block has native code. Slots are data, so linking and unlinking (invalidation) never
/// write to code pages: no W^X flips and no races with threads executing the code.
/// </para>
/// </summary>
public sealed unsafe partial class NativeRuntime
{
    private static NativeRuntime? s_instance;
    private static readonly object s_initLock = new();

    /// <summary>Whether <see cref="Instance"/> exists already (diagnostics that must not create it).</summary>
    public static bool IsCreated => Volatile.Read(ref s_instance) != null;

    public static NativeRuntime Instance
    {
        get
        {
            if (s_instance != null)
            {
                return s_instance;
            }

            lock (s_initLock)
            {
                return s_instance ??= new NativeRuntime();
            }
        }
    }

    public readonly ExecutableMemory Code = new();
    private readonly delegate* unmanaged<CpuState*, nint, void> _enter;
    /// <summary>Runtime entry points for x64 code (x64 hosts only).</summary>
    public readonly X64Emitter.Runtime Stubs;
    /// <summary>Runtime entry points for ARM64 code (ARM64 hosts only).</summary>
    public readonly Arm64Emitter.Runtime Arm64Stubs;

    private NativeRuntime()
    {
        if (GuestMemory.Base == null)
        {
            throw new InvalidOperationException("native backend needs the guest address space");
        }
        // generated code addresses CpuState fields by their marshalled offsets: they must be the managed layout
        CpuState* probe = CpuState.Allocate();
        bool layoutOk = StateLayout.Of(nameof(CpuState.N)) == (int)((byte*)&probe->N - (byte*)probe)
                        && StateLayout.Of(nameof(CpuState.CycleAcc)) == (int)((byte*)&probe->CycleAcc - (byte*)probe)
                        && StateLayout.Of(nameof(CpuState.LinkBreak)) == (int)((byte*)&probe->LinkBreak - (byte*)probe);
        CpuState.Free(probe);
        if (!layoutOk)
        {
            throw new InvalidOperationException("CpuState layout mismatch");
        }

        InitDispatch();
        // a crash in the generated code names its offset and guest block (Linux, Android, macOS: Util/NativeCrashRecord.cs;
        // Windows: Util/NativeCrashLog.cs, from the same table)
        Util.NativeCrashRecord.SetCodeArena((ulong)Code.ExecBase, ExecutableMemory.ReserveSize);
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            int epi = 0;
            bool pinned = (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PinnedCounters) != 0;
            TwoWay = (Arm64Emitter.Opts & (Arm64Emitter.A64Opt.AssocDispatch | Arm64Emitter.A64Opt.PackedDispatch))
                == (Arm64Emitter.A64Opt.AssocDispatch | Arm64Emitter.A64Opt.PackedDispatch);
            bool noCounts = pinned && (Arm64Emitter.Opts & Arm64Emitter.A64Opt.NoBlockCounts) != 0
                && Environment.GetEnvironmentVariable(Util.EnvVars.NativeCounters) != "1";
            bool staticRegs = pinned && Arm64Emitter.StaticRegs;
            bool nativeFlags = pinned && Arm64Emitter.NativeFlags;
            int trampSize = 0;
            byte* entry64 = Code.Place(_ =>
            {
                byte[] t = Arm64Emitter.EmitTrampoline(out epi, pinned, blockCounts: !noCounts, staticRegs: staticRegs, nativeFlags: nativeFlags);
                trampSize = t.Length;
                return t;
            });
            if (NativeCodeMap.Enabled)
            {
                NativeCodeMap.Add((nint)entry64, trampSize, 0, false, "trampoline");
            }

            _enter = (delegate* unmanaged<CpuState*, nint, void>)entry64;
            ulong epilogue = (ulong)(entry64 + epi);
            if (!NoLink)
            {
                ResumeEntry = (nint)Code.Place(_ => Arm64Emitter.EmitDispatchEntry(epilogue, TwoWay ? (ulong)Code.ExecBase : 0, staticRegs, nativeFlags));
            }

            if (s_skipGcTransition)
            {
                _enterFast = (delegate* unmanaged[SuppressGCTransition]<CpuState*, nint, void>)entry64;
                Util.Log.Info("Native backend: entered without the GC transition (Mono)");
            }
            Arm64Stubs = new Arm64Emitter.Runtime
            {
                Epilogue = (ulong)(entry64 + epi),
                CodeBase = (ulong)Code.ExecBase,
                TwoWayDispatch = TwoWay,
                Callout = (ulong)(delegate* unmanaged<CpuState*, int, uint, uint, int>)&Callout,
                DispatchTable = (ulong)Dispatch,
                PinnedCounters = pinned,
                NoBlockCounts = noCounts,
                PatchLinks = pinned && (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PatchLinks) != 0,
                StaticRegs = staticRegs,
                NativeFlags = nativeFlags,
            };
            PatchLinks = Arm64Stubs.PatchLinks;
            return;
        }
        if (OperatingSystem.IsWindows())
        {
            // native pre-filter: only faults with RIP inside the arena reach the managed reporter (managed code faulting
            // on lazily committed guest pages runs in cooperative mode and must never re-enter the runtime here)
            byte* filter = Code.Place(rip => X64Emitter.EmitFaultFilter(rip, (ulong)Code.ExecBase, (ulong)Code.ExecBase + ExecutableMemory.ReserveSize, (ulong)(delegate* unmanaged<void*, int>)&OnFault));
            AddVectoredExceptionHandler(1, filter);
        }
        int epilogueOffset = 0;
        X64Prologue? prologue = null;
        int trampolineSize = 0;
        byte* tramp = Code.Place(rip =>
        {
            byte[] code = X64Emitter.EmitTrampoline(rip, out epilogueOffset, out prologue);
            trampolineSize = code.Length;
            return code;
        });
        _enter = (delegate* unmanaged<CpuState*, nint, void>)tramp;
        if (NativeCodeMap.Enabled)
        {
            NativeCodeMap.Add((nint)tramp, trampolineSize, 0, false, "trampoline");
        }

        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(Util.EnvVars.NativeUnwind) != "0")
        {
            // profilers and debuggers walk from generated code to the trampoline's caller (X64Unwind)
            Span<byte> unwindInfo = stackalloc byte[64];
            int unwindLength = X64Unwind.WriteUnwindInfo(prologue!, unwindInfo);
            Code.RegisterX64Unwind(tramp, unwindInfo[..unwindLength]);
        }

        Stubs = new X64Emitter.Runtime
        {
            Epilogue = (ulong)(tramp + epilogueOffset),
            Callout = (ulong)(delegate* unmanaged<CpuState*, int, uint, uint, int>)&Callout,
            DispatchTable = (ulong)Dispatch,
        };
    }

    /// <summary>Runs native code from <paramref name="entry"/> until a block returns to the dispatcher. The code addresses
    /// guest memory and looks indirect exits up through the state (<see cref="CpuState.MemBase"/>,
    /// <see cref="CpuState.DispatchTable"/>: its process's); a state bound to neither uses the calling thread's address
    /// space and the runtime's own table (tests).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Run(CpuState* s, nint entry)
    {
        if (s->DispatchTable == 0)
        {
            s->DispatchTable = (nint)Dispatch;
        }

        if (s->MemBase == null)
        {
            s->MemBase = GuestMemory.Base;
        }

        if (_enterFast != null)
        {
            _enterFast(s, entry);
        }
        else
        {
            _enter(s, entry);
        }
    }

    /// <summary>
    /// Mono (the Android app): enter native code without the GC transition. Every HLE call leaves native code and
    /// enters it again, and Mono's transition (thread-state CAS, TLS lookups, LMF) was several percent of a phone core
    /// in HLE-heavy games. Mono's hybrid suspend stops a thread running in managed mode with a signal, so the GC does not
    /// wait for guest code, and an [UnmanagedCallersOnly] callout from that mode is a no-op transition there. CoreCLR
    /// (the desktop) keeps the transition: its reverse P/Invoke from cooperative mode is a fatal error.
    /// <see cref="EnvVars.NativeGcTransition"/>=on keeps it on Mono too.
    /// </summary>
    /// <summary>ARM64: linked static exits are patched into direct branches (<see cref="Arm64Emitter.Runtime.PatchLinks"/>).</summary>
    public readonly bool PatchLinks;

    /// <summary>
    /// The ARM64 runtime's code modes for the PERF cycles line (log and F8 capture), so an A/B reads which side it is
    /// and whether its block and instruction counts were kept: "" on other hosts or before the runtime exists.
    /// </summary>
    public static string Arm64ModeText() =>
        IsCreated && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FormatArm64Mode(Instance.Arm64Stubs)
            : "";

    /// <summary>The text of <see cref="Arm64ModeText"/> for <paramref name="stubs"/>.</summary>
    public static string FormatArm64Mode(Arm64Emitter.Runtime stubs) =>
        $"ARM64 code: block counts {(stubs.PinnedCounters && stubs.NoBlockCounts ? "off (blocks and instructions above count only interpreted blocks; VITASHARP_NATIVE_COUNTERS=1 counts native ones)" : "on")}, " +
        $"static registers {(stubs.StaticRegs ? "on" : "off")}, " +
        $"native flags {(stubs.NativeFlags ? "on" : "off")}, " +
        $"page marks grouped with host-fault data aborts {(Arm64Emitter.GroupFaultMarks ? "on" : "off")}, " +
        $"64-bit VFP accesses {(Backends.NativeArm64Compiler.WideVfp ? "on" : "off")}";

    /// <summary>
    /// Rewrites the patch site of a two-word link slot (target, site): a direct B to <paramref name="target"/> (a BL at
    /// a call site, <see cref="Arm64Emitter.SiteCall"/>), or the unlinked B to the slot path when it is 0. B and BL
    /// replaced by B or BL are among the instructions the architecture allows to be modified while other cores execute
    /// them; a target out of B range keeps the slot path. The site's kind is in the low bits of the slot's second word.
    /// </summary>
    private void PatchSite(nint slot, nint target)
    {
        nint site = ((nint*)slot)[1];
        if (site == 0)
        {
            return;
        }

        int kind = (int)(site & Arm64Emitter.SiteKindMask);
        site &= ~(nint)Arm64Emitter.SiteKindMask;
        uint word = Arm64Emitter.SiteWord(site, kind, target);
        if (word != 0)
        {
            Code.PatchWord((byte*)site, word);
        }
    }

    /// <summary>ARM64: native code that continues at the state's pc through the dispatch table
    /// (<see cref="Arm64Emitter.EmitDispatchEntry"/>); 0 elsewhere.</summary>
    public readonly nint ResumeEntry;

    private static readonly bool s_skipGcTransition = HostRuntime.IsMono
        && Environment.GetEnvironmentVariable(EnvVars.NativeGcTransition) is not ("on" or "1");
    private readonly delegate* unmanaged[SuppressGCTransition]<CpuState*, nint, void> _enterFast;

    // ------------------------------------------------------------------ callouts

    /// <summary>Address of the callout bridge (tests that run generated code under an emulator call it themselves).</summary>
    public static nint CalloutAddress => (nint)(delegate* unmanaged<CpuState*, int, uint, uint, int>)&Callout;

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static ExceptionDispatchInfo? t_fault;

    /// <summary>Executed callouts per guest op (diagnostics: what to translate inline next).</summary>
    public static readonly long[] CalloutHits = new long[(int)Op.Count];

    private static readonly long[] s_windowHits = new long[(int)Op.Count];
    private static long s_windowFrames = -1;

    /// <summary>The "PERF callouts" line of the periodic report (log and F8 capture): the interpreter callouts native
    /// code ran per frame since the previous call, by op (a VMSR that changed nothing still costing a callout shows up
    /// here as Vfp_Vmsr).</summary>
    public static string CalloutWindowLine(long frames)
    {
        Span<long> delta = stackalloc long[(int)Op.Count];
        for (int i = 0; i < delta.Length; i++)
        {
            long now = Volatile.Read(ref CalloutHits[i]);
            delta[i] = now - s_windowHits[i];
            s_windowHits[i] = now;
        }

        long span = s_windowFrames < 0 ? frames : frames - s_windowFrames;
        s_windowFrames = frames;
        return FormatCalloutsPerFrame(delta, span);
    }

    /// <summary>The text of <see cref="CalloutWindowLine"/>: the 8 busiest ops per frame and the total.</summary>
    public static string FormatCalloutsPerFrame(ReadOnlySpan<long> perOp, long frames)
    {
        double perFrame = Math.Max(1, frames);
        long total = 0;
        var top = new List<(long Count, int Op)>();
        for (int i = 0; i < perOp.Length; i++)
        {
            if (perOp[i] > 0)
            {
                total += perOp[i];
                top.Add((perOp[i], i));
            }
        }

        top.Sort((a, b) => b.Count.CompareTo(a.Count));
        var text = new System.Text.StringBuilder();
        text.Append(System.Globalization.CultureInfo.InvariantCulture, $"PERF callouts: {total / perFrame:F1}/frame over {frames} frames since the last report");
        for (int k = 0; k < top.Count && k < 8; k++)
        {
            text.Append(k == 0 ? ": " : ", ");
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $"{(Op)top[k].Op} {top[k].Count / perFrame:F1}");
        }

        text.Append($"; VMSR inline {(ArmFrontend.InlineVmsr ? "on" : "off")}");
        return text.ToString();
    }

    /// <summary>
    /// Runs one interpreter handler for generated code. Returns nonzero when the block must stop because the handler
    /// threw (rethrown on the managed side by <see cref="ThrowPendingFault"/>). An exit the handler raises (SVC, UDF,
    /// yield) does not stop the block: like the interpreter, the rest of the block runs, and the block's exits return
    /// to the dispatcher instead of chaining while Exit is set.
    /// </summary>
    [UnmanagedCallersOnly]
    private static int Callout(CpuState* s, int op, uint ins, uint pc)
    {
        try
        {
            if (op == (int)ArmFrontend.HleCalloutOp)
            {
                return HleCall(s);
            }

            CalloutHits[op]++; // racy on purpose: statistics only
            if (PhaseProfile.Enabled)
            {
                CpuCore.CurrentCore?.Phases.CalloutRan(); // the thread's own count (its phase profile)
            }
            CalloutClasses.Hits[op * CalloutClasses.Sub + CalloutClasses.Of(op, ins)]++;
            HandlerTable.Pointers[op](s, ins, pc);
            return 0; // an exit the handler raised (UDF, SVC...) is seen by the block exits, exactly like the interpreter
        }
        catch (GuestDataAbortException)
        {
            // the instruction took a data abort (the state was stored before the callout): the block stops there
            DataAborts.RaiseAt(s, pc);
            return 1;
        }
        catch (Exception e)
        {
            t_fault = ExceptionDispatchInfo.Capture(e);
            s->CalloutFault = 1;
            return 1;
        }
    }

    /// <summary>Executed HLE callouts (statistics).</summary>
    public static long HleCallouts;

    /// <summary>
    /// An SVC from native code (<see cref="ArmFrontend.HleCallouts"/>): the thread's HLE dispatch runs here and the block goes
    /// on at the pc it set. What the dispatcher must handle (the return trap, callback waits, no handler) is left to it
    /// by raising the SVC exit, which the block's indirect exit sees. A throwing call is caught by the caller.
    /// </summary>
    internal static int HleCall(CpuState* s)
    {
        HleCallouts++;
        CpuCore? core = CpuCore.CurrentCore;
        if (core?.SvcHandler is not { } h)
        {
            s->Exit = ExitReason.Svc;
            return 0;
        }

        bool handled;
        if (core.TimingNative)
        {
            // a timed native entry (profiling): its HLE time, blocking waits included, is reported apart
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            handled = h.TryHandleSvcNative(s);
            core.CalloutHleTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        }
        else
        {
            handled = h.TryHandleSvcNative(s);
        }

        if (!handled)
        {
            s->Exit = ExitReason.Svc;
        }

        return 0;
    }

    public static void ThrowPendingFault(CpuState* s)
    {
        s->CalloutFault = 0;
        ExceptionDispatchInfo? exceptionDispatchInfo = t_fault;
        t_fault = null;
        exceptionDispatchInfo?.Throw();
    }

    // ------------------------------------------------------------------ indirect-exit dispatch table

    /// <summary>
    /// Direct-mapped table of native entry points for indirect exits (BX LR, POP {PC}, computed jumps): entry
    /// (pc >> 1) &amp; mask holds {key = pc | thumb, code}. Generated code compares the key and jumps to the code, so
    /// returns stay in native code without a trip through the dispatcher. Publishing writes key-invalid, code, key; readers
    /// check key, read code, check key again (x64 keeps loads in order), so a slot being republished is never misread.
    /// </summary>
    public const int DispatchBits = 18;
    /// <summary>The runtime's own table: threads not bound to a process (tests). Every process has its own
    /// (<see cref="BlockCache.DispatchTable"/>): two processes can have different code at the same address.</summary>
    public readonly DispatchEntry* Dispatch = (DispatchEntry*)AllocateDispatchTable();
    public const uint NoKey = 0xFFFFFFFF; // never a valid key: block addresses are even

    /// <summary>One table entry. <see cref="Off"/> is the code's offset in the arena: {Key, Off} is one aligned 64-bit word,
    /// so ARM64 code reads both with a single plain load (A64Opt.PackedDispatch) instead of the key/code/key protocol.</summary>
    public struct DispatchEntry
    {
        public uint Key, Off; public nint Code;
    }

    /// <summary>The packed {key, arena offset} word of an entry for <paramref name="code"/>.</summary>
    public ulong PackedEntry(uint key, nint code) => (ulong)(uint)((byte*)code - Code.ExecBase) << 32 | key;

    /// <summary>A new, empty indirect-exit table.</summary>
    public static nint AllocateDispatchTable()
    {
        var t = (DispatchEntry*)NativeMemory.AlignedAlloc((nuint)(sizeof(DispatchEntry) << DispatchBits), 64);
        for (int i = 0; i < 1 << DispatchBits; i++)
        {
            t[i].Key = NoKey;
            t[i].Off = 0;
            t[i].Code = 0;
        }
        return (nint)t;
    }

    public static void FreeDispatchTable(nint table) => NativeMemory.AlignedFree((void*)table);

    private void InitDispatch()
    {
    }

    private static uint KeyOf(Block b) => b.Start | (b.Thumb ? 1u : 0u);
    /// <summary>The block's entry, or with <see cref="TwoWay"/> the first entry of its two-entry set.</summary>
    private DispatchEntry* EntryOf(Block b) =>
        (b.Owner != null ? (DispatchEntry*)b.Owner.DispatchTable : Dispatch) + ((b.Start >> 1) & ((1u << DispatchBits) - 1) & (TwoWay ? ~1u : ~0u));

    /// <summary>ARM64 (<see cref="Arm64Emitter.A64Opt.AssocDispatch"/>): the table is two-way set associative (entries
    /// 2k and 2k + 1 form a set; the most recently published block is in the first), so two hot targets whose addresses
    /// map to the same entry stop evicting each other on every jump (each miss is a round trip through the dispatcher).</summary>
    public bool TwoWay { get; private set; }

    private void Write(DispatchEntry* e, uint key, nint code)
    {
        Volatile.Write(ref *(ulong*)e, NoKey);
        Volatile.Write(ref e->Code, code);
        Volatile.Write(ref *(ulong*)e, key == NoKey ? NoKey : PackedEntry(key, code)); // key and offset in one store
    }

    /// <summary>Test point: called in <see cref="Publish"/> between its first check and the write to the table.</summary>
    internal Action<Block>? Publishing { get; set; }

    /// <summary>Blocks whose guest code was rewritten while another thread made their native code reachable (log and F8
    /// report): without the block's lock in <see cref="Publish"/> and <see cref="Unlink"/>, the old code stayed reachable.</summary>
    internal static long s_rewrittenWhilePublished;

    /// <summary>Makes a native block reachable from indirect exits. Under the block's lock, as <see cref="Link"/>: an
    /// invalidation (<see cref="Unlink"/>) or a tier-up (<see cref="Retire(Block)"/>) comes whole before, and nothing is
    /// published, or whole after, and takes the entry back.</summary>
    public void Publish(Block b)
    {
        if (b.NativeEntry == 0 || b.Invalidated || NoLink)
        {
            return;
        }

        Publishing?.Invoke(b);
        DispatchEntry* e = EntryOf(b);
        uint key = KeyOf(b);
        lock (b)
        {
            nint entry = b.NativeEntry;
            if (b.Invalidated || entry == 0)
            {
                Interlocked.Increment(ref s_rewrittenWhilePublished);
                return;
            }

            lock (_dispatchLock)
            {
                if (TwoWay && e[1].Key == key)
                {
                    Write(e + 1, key, entry);
                    return;
                }

                if (TwoWay && e->Key != key && e->Key != NoKey)
                {
                    Write(e + 1, e->Key, e->Code); // the previous one moves to the second way
                }

                Write(e, key, entry);
            }
        }
    }


    /// <summary>
    /// An indirect exit missed the table and the dispatcher found <paramref name="b"/>: if another block took its entry
    /// (the table is direct-mapped by address), it gets it back, so a target that lost a collision does not take the slow
    /// path on every jump to it from then on.
    /// </summary>
    public void Republish(Block b)
    {
        DispatchEntry* e = EntryOf(b);
        if (Volatile.Read(ref e->Key) != KeyOf(b) && (!TwoWay || Volatile.Read(ref e[1].Key) != KeyOf(b)))
        {
            Publish(b);
        }
    }

    private readonly object _dispatchLock = new();

    // ------------------------------------------------------------------ link slots

    private const int SlotChunk = 8192;
    private nint* _slotChunk;
    private int _slotUsed = SlotChunk;
    private readonly object _slotLock = new();

    /// <summary>Zeroed link slots for the static exits of one block (never freed: slots are tiny).</summary>
    public nint* AllocateSlots(int count)
    {
        if (count == 0)
        {
            return null;
        }

        lock (_slotLock)
        {
            if (_slotUsed + count > SlotChunk)
            {
                _slotChunk = (nint*)NativeMemory.AllocZeroed((nuint)(SlotChunk * sizeof(nint)));
                _slotUsed = 0;
            }
            nint* p = _slotChunk + _slotUsed;
            _slotUsed += count;
            return p;
        }
    }

    public static long Links, Unlinks;

    /// <summary>Points an exit slot at the target block's code (called by the dispatcher after a static exit).</summary>
    /// <summary>Debug bisection: VITASHARP_NATIVE_NOLINK=1 disables exit linking and the indirect-exit table.</summary>
    public static readonly bool NoLink = Environment.GetEnvironmentVariable(EnvVars.NativeNolink) == "1";

    public static void Link(nint slot, Block target)
    {
        lock (target)
        {
            if (target.NativeEntry == 0 || target.Invalidated || NoLink)
            {
                return;
            }

            target.AddLink(slot);
            Volatile.Write(ref *(nint*)slot, target.NativeEntry);
            if (s_instance is { PatchLinks: true } rt)
            {
                rt.PatchSite(slot, target.NativeEntry);
            }
        }
        Interlocked.Increment(ref Links);
    }

    /// <summary>Marks the block and clears every slot and table entry that jumps into it (its code is stale: the guest
    /// rewrote it). The native entry is read after the mark, under the lock: a thread that installs the code meanwhile
    /// either finds the mark or is found here. Returns whether the block had native code.</summary>
    public static bool Unlink(Block b)
    {
        lock (b)
        {
            b.Invalidated = true;
            nint entry = b.NativeEntry;
            if (entry == 0)
            {
                return false;
            }

            DetachNative(b, entry);
            return true;
        }
    }

    /// <summary>
    /// Tier-up: another backend now runs the block. Its native code stays mapped (a thread may still be inside it)
    /// but nothing jumps into it any more and the dispatcher stops choosing it.
    /// </summary>
    public static void Retire(Block b)
    {
        lock (b)
        {
            nint entry = b.NativeEntry;
            if (entry == 0)
            {
                return;
            }

            b.NativeEntry = 0;
            DetachNative(b, entry);
        }
        Interlocked.Increment(ref TieredUp);
    }

    public static long TieredUp;

    private static void DetachNative(Block b, nint entry)
    {
        if (s_instance != null)
        {
            DispatchEntry* e = s_instance.EntryOf(b);
            lock (s_instance._dispatchLock)
            {
                for (int w = 0; w < (s_instance.TwoWay ? 2 : 1); w++)
                {
                    if (e[w].Key == KeyOf(b) && e[w].Code == entry)
                    {
                        Volatile.Write(ref e[w].Key, NoKey);
                    }
                }
            }
        }
        if (b._linkedFrom == null)
        {
            return;
        }

        nint[] links = b._linkedFrom;
        int count = b._linkedCount;
        for (int i = 0; i < count; i++)
        {
            nint slot = links[i];
            if (*(nint*)slot == entry)
            {
                Volatile.Write(ref *(nint*)slot, 0);
                if (s_instance is { PatchLinks: true } rt)
                {
                    rt.PatchSite(slot, 0);
                }
            }
        }

        Interlocked.Add(ref Unlinks, count);
        b._linkedFrom = null;
        b._linkedCount = 0;
    }

    // ------------------------------------------------------------------ crash diagnostics

    private readonly Dictionary<nint, (int Size, Block Block)> _blocks = new();

    /// <summary>Remembers which guest block owns a code range (crash reports).</summary>
    public void Register(nint entry, int size, Block b)
    {
        lock (_blocks)
        {
            _blocks[entry] = (size, b);
            // with the hash of the guest bytes the block was decoded from: a crash in its code says whether they changed
            Util.NativeCrashRecord.RegisterBlock((ulong)entry - (ulong)Code.ExecBase, size, b.Start, b.Thumb, b.GuestCode);
        }
    }

    /// <summary>
    /// Gives back the code of a block that was never published and never will be (a block translated ahead that the
    /// precompilation evicted, <see cref="Jit.EvictAhead"/>): no exit links to it and the dispatcher never chose it, so
    /// no thread can be inside it. Its arena range is reused by later placements (<see cref="ExecutableMemory.Free"/>).
    /// Its link slots stay allocated (a few words, never linked: its exits never ran).
    /// </summary>
    public void Release(nint entry, int size)
    {
        lock (_blocks)
        {
            _blocks.Remove(entry);
            Util.NativeCrashRecord.ReleaseBlock((ulong)entry - (ulong)Code.ExecBase, size);
        }

        Code.Free((byte*)entry, size);
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint AddVectoredExceptionHandler(uint first, void* handler);

    private static int s_reported;

    /// <summary>
    /// Access violations inside generated code that the lazy-commit handler will not fix (address outside guest
    /// memory): log the instruction, the registers and the guest block, then let the process fail as before.
    /// </summary>
    [UnmanagedCallersOnly]
    private static int OnFault(void* pointers)
    {
        byte* rec = *(byte**)pointers;
        byte* ctx = ((byte**)pointers)[1];
        if (*(uint*)rec != 0xC0000005 || s_instance == null)
        {
            return 0;
        }

        ulong rip = *(ulong*)(ctx + 0xF8);
        ExecutableMemory code = s_instance.Code;
        if (rip < (ulong)code.ExecBase || rip >= (ulong)code.ExecBase + ExecutableMemory.ReserveSize)
        {
            return 0;
        }

        ulong addr = *(ulong*)(rec + 0x28);
        if (GuestMemory.Instance?.SpaceOfHost(addr) != null)
        {
            return 0; // guest page (any address space): the lazy-commit handler commits it
        }

        ulong gb = (ulong)GuestMemory.Base;
        if (Interlocked.Exchange(ref s_reported, 1) != 0)
        {
            return 0;
        }

        try
        {
            string[] names = ["rax", "rcx", "rdx", "rbx", "rsp", "rbp", "rsi", "rdi", "r8", "r9", "r10", "r11", "r12", "r13", "r14", "r15"];
            string regs = string.Join(" ", names.Select((n, i) => $"{n}={*(ulong*)(ctx + 0x78 + 8 * i):X}"));
            string where = "?";
            lock (s_instance._blocks)
            {
                foreach ((nint e, (int size, Block? b)) in s_instance._blocks)
                {
                    if (rip >= (ulong)e && rip < (ulong)e + (ulong)size)
                    {
                        IrBlock ir = new ArmFrontend().Translate(b);
                        IrPasses.DeadCode(ir);
                        where = $"{b} at +0x{rip - (ulong)e:X}\n  {string.Join(" ", b.Insts.Select(i => $"{i.Address:X8}:{i.Raw:X8}:{i.Op}"))}\nIR:\n{ir}\nx64:\n{X64Disassembler.Disassemble(e, size)}";
                        break;
                    }
                }
            }

            string msg = $"NATIVE FAULT: access violation at rip={rip:X} (arena +0x{rip - (ulong)code.ExecBase:X}) address={addr:X} (guest base {gb:X})\n  {regs}\n  {where}";
            Console.Error.WriteLine(msg);
            Console.Error.Flush();
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "vitasharp-native-fault.txt"), msg + "\n");
        }
        catch { }
        return 0;
    }
}
