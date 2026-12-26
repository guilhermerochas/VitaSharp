using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Runs code from the ARM64 backend on an x64 host: Unicorn (QEMU's AArch64 model) executes the generated code
/// against the process's real memory. The guest address space (with the dirty-page table below it) and the code arena
/// are mapped into the emulator at their host addresses with uc_mem_map_ptr; any other host page the code touches
/// (the CpuState, link slots, the exclusive-monitor generation table, literal-pool targets) is mapped on demand by an
/// unmapped-access hook after VirtualQuery confirms it is committed. Callouts go to a stub address whose code hook
/// calls the real callout bridge (<see cref="NativeRuntime.CalloutAddress"/>), so interpreter handlers run natively
/// on the same state. The trampoline, epilogue, linking and dispatch-table code are the backend's own.
/// </summary>
public sealed unsafe partial class Arm64Sandbox : IArm64Runner
{
    private const int UC_ARCH_ARM64 = 2, UC_MODE_ARM = 0, UC_PROT_ALL = 7, UC_PROT_READ = 1, UC_PROT_EXEC = 4;
    private const int UC_HOOK_INTR = 1, UC_HOOK_CODE = 4, UC_HOOK_MEM_UNMAPPED = 112, UC_HOOK_MEM_PROT = 128 | 256, UC_MEM_WRITE_PROT = 22, UC_PROT_NONE = 0;
    private const int RegX0 = 199, RegX30 = 2, RegSp = 4, RegPc = 260;
    public const ulong CalloutStub = 0x1000, ReturnStub = 0x2000;
    /// <summary>A RET whose code hook calls <see cref="FakeFunction"/> with x0-x3 and puts its result in x0.</summary>
    public const ulong FakeStub = 0x1800;
    public Func<ulong, ulong, ulong, ulong, ulong>? FakeFunction;
    /// <summary>An <c>svc #0</c> in the code (a signal handler's mprotect, rt_sigaction): called with x8 (the system
    /// call number) and x0-x2, its result goes in x0; null: x0 = -38 (ENOSYS).</summary>
    public Func<ulong, ulong, ulong, ulong, ulong>? Syscall;
    private const ulong Page = 0x1000;

    private nint _unicorn;
    private readonly HashSet<ulong> _pages = new();
    private readonly byte* _stack;
    private const int StackSize = 256 << 10;
    private readonly ulong _tramp;
    public Arm64Emitter.Runtime Stubs { get; }
    /// <summary>The sandbox's own indirect-exit table (the process table holds x64 entries).</summary>
    public readonly NativeRuntime.DispatchEntry* Dispatch;
    public long Callouts => _hits;
    private long _hits;
    /// <summary>The callout with this number (counted from 0 by <see cref="Callouts"/>) does not run its handler and
    /// returns 1, as one that took a data abort does: the block stops there; -1 = none.</summary>
    public long FailCalloutAt = -1;
    private string? _fault;

    [SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic] private static Arm64Sandbox? t_current;

    /// <summary>The guest address space and the 64 KB after it.</summary>
    private const ulong GuestSize = 0x1_0001_0000;

    /// <summary>The parts of the guest address space whose pages the tests protect (<see cref="ProtectGuestPage"/>): the test
    /// data with the pages after it, and the data abort tests' unmapped pages. Each is a region of its own in the emulator,
    /// in ascending order: protecting a page cuts it out of its region, and Unicorn then flushes every page of that region,
    /// which takes 0.7 s when it is the whole 4 GB.</summary>
    private static readonly uint[] s_protectedWindows = [0x0020_0000, 0xFFD0_0000];
    public const uint ProtectedWindowSize = 0x0010_0000;

    public static string? SkipReason =>
        UnicornAvailability.SkipReason ?? (OperatingSystem.IsWindows() ? null : "the ARM64 sandbox maps host memory with VirtualQuery checks (Windows only)");

    public Arm64Sandbox() : this(false, false) { }

    /// <summary>A sandbox whose code hook counts every instruction executed in the code arena (slow).</summary>
    public Arm64Sandbox(bool countInstructions) : this(countInstructions, false) { }

    /// <param name="countInstructions">Count every instruction executed in the code arena (slow).</param>
    /// <param name="noBlockCounts">The device's budget-only trampoline (<see cref="Arm64Emitter.Runtime.NoBlockCounts"/>).</param>
    public Arm64Sandbox(bool countInstructions, bool noBlockCounts)
    {
        Check(uc_open(UC_ARCH_ARM64, UC_MODE_ARM, out _unicorn), "uc_open");
        // stub page: callout stub (RET after the hook ran the bridge) and the return address of the trampoline
        Check(uc_mem_map(_unicorn, CalloutStub, 0x2000, UC_PROT_ALL), "map stubs");
        uint ret = 0xD65F03C0, brk = 0xD4200000;
        Check(uc_mem_write(_unicorn, CalloutStub, &ret, 4), "write stub");
        Check(uc_mem_write(_unicorn, ReturnStub, &brk, 4), "write stub");
        Check(uc_mem_write(_unicorn, FakeStub, &ret, 4), "write stub");
        // guest address space incl. the dirty-page and page mapping tables right below it
        ulong guest = (ulong)GuestMemory.Base, from = guest - GuestMemory.MappedTableOffset;
        foreach (uint window in s_protectedWindows)
        {
            MapRange(from, guest + window - from, UC_PROT_ALL);
            MapRange(guest + window, ProtectedWindowSize, UC_PROT_ALL);
            from = guest + window + ProtectedWindowSize;
        }

        MapRange(from, guest + GuestSize - from, UC_PROT_ALL);
        ExecutableMemory code = NativeRuntime.Instance.Code;
        MapRange((ulong)code.ExecBase, ExecutableMemory.ReserveSize, UC_PROT_READ | UC_PROT_EXEC);
        _stack = (byte*)NativeMemory.AlignedAlloc(StackSize, 4096);
        MapRange((ulong)_stack, StackSize, UC_PROT_ALL);
        Dispatch = (NativeRuntime.DispatchEntry*)NativeMemory.AlignedAlloc((nuint)(sizeof(NativeRuntime.DispatchEntry) << NativeRuntime.DispatchBits), 4096);
        for (int i = 0; i < 1 << NativeRuntime.DispatchBits; i++)
        {
            Dispatch[i].Key = NativeRuntime.NoKey;
            Dispatch[i].Code = 0;
        }
        MapRange((ulong)Dispatch, (ulong)(sizeof(NativeRuntime.DispatchEntry) << NativeRuntime.DispatchBits), UC_PROT_ALL);
        int epi = 0;
        bool pinned = (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PinnedCounters) != 0;
        noBlockCounts &= pinned;
        bool staticRegs = pinned && Arm64Emitter.StaticRegs, nativeFlags = pinned && Arm64Emitter.NativeFlags;
        _tramp = (ulong)code.Place(_ => Arm64Emitter.EmitTrampoline(out epi, pinned, blockCounts: !noBlockCounts, staticRegs: staticRegs, nativeFlags: nativeFlags));
        Stubs = new Arm64Emitter.Runtime
        {
            Epilogue = _tramp + (ulong)epi,
            Callout = CalloutStub,
            DispatchTable = (ulong)Dispatch,
            CodeBase = (ulong)code.ExecBase,
            PinnedCounters = pinned,
            TwoWayDispatch = (Arm64Emitter.Opts & (Arm64Emitter.A64Opt.AssocDispatch | Arm64Emitter.A64Opt.PackedDispatch)) == (Arm64Emitter.A64Opt.AssocDispatch | Arm64Emitter.A64Opt.PackedDispatch),
            NoBlockCounts = noBlockCounts,
            // the device's exit layout (patch sites; tests link through the slots, so the sites stay unlinked)
            PatchLinks = pinned && (Arm64Emitter.Opts & Arm64Emitter.A64Opt.PatchLinks) != 0,
            StaticRegs = staticRegs,
            NativeFlags = nativeFlags,
        };
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_CODE, (void*)(delegate* unmanaged<nint, ulong, uint, void*, void>)&OnCallout, null, CalloutStub, CalloutStub), "hook callout");
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_CODE, (void*)(delegate* unmanaged<nint, ulong, uint, void*, void>)&OnFake, null, FakeStub, FakeStub), "hook fake");
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_INTR, (void*)(delegate* unmanaged<nint, uint, void*, void>)&OnInterrupt, null, 1, 0), "hook svc");
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_MEM_UNMAPPED, (void*)(delegate* unmanaged<nint, int, ulong, int, long, void*, int>)&OnUnmapped, null, 1, 0), "hook unmapped");
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_MEM_PROT, (void*)(delegate* unmanaged<nint, int, ulong, int, long, void*, int>)&OnProtected, null, 1, 0), "hook protected");
        if (countInstructions)
        {
            HookCount();
            // loads and stores of the guest registers R0-R14 in the state of the run (Arm64Emitter.StaticRegs)
            Check(uc_hook_add(_unicorn, out _, UC_HOOK_MEM_READ | UC_HOOK_MEM_WRITE, (void*)(delegate* unmanaged<nint, int, ulong, int, long, void*, void>)&OnStateAccess, null, 1, 0), "hook state");
        }
    }

    private const int UC_HOOK_MEM_READ = 1024, UC_HOOK_MEM_WRITE = 2048, UC_MEM_WRITE = 17;

    /// <summary>Accesses to the run's <see cref="CpuState.R"/>[0..14] made while <see cref="Counting"/> (sandboxes
    /// created with instruction counting only).</summary>
    public long GuestRegisterAccesses;
    /// <summary>The stores among <see cref="GuestRegisterAccesses"/>.</summary>
    public long GuestRegisterStores;
    private ulong _state;

    [UnmanagedCallersOnly]
    private static void OnStateAccess(nint uc, int type, ulong address, int size, long value, void* user)
    {
        if (t_current is { Counting: true } sb && address + (ulong)size > sb._state && address < sb._state + 15 * 4)
        {
            sb.GuestRegisterAccesses++;
            if (type == UC_MEM_WRITE)
            {
                sb.GuestRegisterStores++;
            }
        }
    }

    private void MapRange(ulong addr, ulong size, int perms)
    {
        ulong lo = addr & ~(Page - 1), hi = (addr + size + Page - 1) & ~(Page - 1);
        Check(uc_mem_map_ptr(_unicorn, lo, (nuint)(hi - lo), (uint)perms, (void*)lo), $"map {lo:X}");
        for (ulong p = lo; p < hi && hi - lo <= 64 * Page; p += Page)
        {
            _pages.Add(p); // small ranges: remember the pages
        }

        _big.Add((lo, hi));
    }

    private readonly List<(ulong Lo, ulong Hi)> _big = new();

    private bool Mapped(ulong page)
    {
        if (_pages.Contains(page))
        {
            return true;
        }

        foreach ((ulong lo, ulong hi) in _big)
        {
            if (page >= lo && page < hi)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Makes the indirect-exit table point <paramref name="pc"/>/<paramref name="thumb"/> at <paramref name="entry"/>.</summary>
    public void Publish(uint pc, bool thumb, nint entry)
    {
        NativeRuntime.DispatchEntry* e = Dispatch + ((pc >> 1) & ((1u << NativeRuntime.DispatchBits) - 1));
        e->Key = NativeRuntime.NoKey;
        e->Code = entry;
        *(ulong*)e = NativeRuntime.Instance.PackedEntry(pc | (thumb ? 1u : 0u), entry);
    }

    /// <summary>Runs generated code from <paramref name="entry"/> through the trampoline until it returns.</summary>
    public void Run(CpuState* s, nint entry)
    {
        t_current = this;
        _fault = null;
        _state = (ulong)s;
        // the trampoline loads the guest base and generated code the indirect-exit table from the state
        s->DispatchTable = (nint)Dispatch;
        if (s->MemBase == null)
        {
            s->MemBase = GuestMemory.Base;
        }

        ulong x0 = (ulong)s, x1 = (ulong)entry, lr = ReturnStub, sp = (ulong)(_stack + StackSize - 64);
        uc_reg_write(_unicorn, RegX0, &x0);
        uc_reg_write(_unicorn, RegX0 + 1, &x1);
        uc_reg_write(_unicorn, RegX30, &lr);
        uc_reg_write(_unicorn, RegSp, &sp);
        _steps = 0;
        if (_trackPc)
        {
            // after a load faulted, the translated code finds the protected page in Unicorn's TLB and reads the host page
            Check(uc_ctl(_unicorn, UC_CTL_FLUSH_TLB), "flush TLB");
        }

        int err = uc_emu_start(_unicorn, _tramp, ReturnStub, 0, 0);
        while (err != 0 && TakeProtectedAccess() is not 0 and ulong exit)
        {
            // the emulated SIGSEGV handler sent the faulting access to its data abort exit
            err = uc_emu_start(_unicorn, exit, ReturnStub, 0, 0);
        }

        t_current = null;
        if (err != 0 || _fault != null)
        {
            ulong pc;
            uc_reg_read(_unicorn, RegPc, &pc);
            throw new InvalidOperationException($"ARM64 sandbox: {(_fault ?? Marshal.PtrToStringAnsi(uc_strerror(err)))} at pc={pc:X} (arena +0x{pc - (ulong)NativeRuntime.Instance.Code.ExecBase:X})");
        }
    }

    /// <summary>Calls an AAPCS64 function at <paramref name="fn"/> with three arguments (no trampoline).</summary>
    public void Call(ulong fn, ulong arg0, ulong arg1, ulong arg2)
    {
        uc_reg_write(_unicorn, RegX0 + 2, &arg2);
        Call(fn, arg0, arg1);
    }

    /// <summary>Calls an AAPCS64 function at <paramref name="fn"/> with two arguments (no trampoline).</summary>
    public void Call(ulong fn, ulong arg0, ulong arg1)
    {
        t_current = this;
        _fault = null;
        ulong lr = ReturnStub, sp = (ulong)(_stack + StackSize - 64);
        uc_reg_write(_unicorn, RegX0, &arg0);
        uc_reg_write(_unicorn, RegX0 + 1, &arg1);
        uc_reg_write(_unicorn, RegX30, &lr);
        uc_reg_write(_unicorn, RegSp, &sp);
        int err = uc_emu_start(_unicorn, fn, ReturnStub, 0, 0);
        t_current = null;
        if (err != 0 || _fault != null)
        {
            throw new InvalidOperationException($"ARM64 sandbox: {(_fault ?? Marshal.PtrToStringAnsi(uc_strerror(err)))} at pc={Pc:X}");
        }
    }

    /// <summary>Host instructions executed in the code arena (blocks, trampoline, epilogue) while <see cref="Counting"/>
    /// (sandboxes created with instruction counting only: Unicorn does not re-instrument code it already translated).</summary>
    public long Executed;
    public bool Counting;
    /// <summary>With instruction counting: called before every host instruction of the arena while <see cref="Counting"/>.</summary>
    public Action<long>? BeforeInstruction;

    private void HookCount()
    {
        ulong lo = (ulong)NativeRuntime.Instance.Code.ExecBase;
        Check(uc_hook_add(_unicorn, out _, UC_HOOK_CODE, (void*)(delegate* unmanaged<nint, ulong, uint, void*, void>)&OnCount, null, lo, lo + ExecutableMemory.ReserveSize - 1), "hook count");
    }

    [UnmanagedCallersOnly]
    private static void OnCount(nint uc, ulong address, uint size, void* user)
    {
        if (t_current is { Counting: true } sb)
        {
            sb.BeforeInstruction?.Invoke(sb.Executed);
            sb.Executed++;
        }
    }

    public ulong Pc
    {
        get
        {
            ulong pc;
            uc_reg_read(_unicorn, RegPc, &pc);
            return pc;
        }
    }
    public ulong X0
    {
        get
        {
            ulong v;
            uc_reg_read(_unicorn, RegX0, &v);
            return v;
        }
    }

    [UnmanagedCallersOnly]
    private static void OnFake(nint uc, ulong address, uint size, void* user)
    {
        ulong x0, x1, x2, x3;
        uc_reg_read(uc, RegX0, &x0);
        uc_reg_read(uc, RegX0 + 1, &x1);
        uc_reg_read(uc, RegX0 + 2, &x2);
        uc_reg_read(uc, RegX0 + 3, &x3);
        ulong r = t_current?.FakeFunction?.Invoke(x0, x1, x2, x3) ?? 0;
        uc_reg_write(uc, RegX0, &r);
    }

    [UnmanagedCallersOnly]
    private static void OnInterrupt(nint uc, uint number, void* user)
    {
        ulong x0, x1, x2, x8;
        uc_reg_read(uc, RegX0, &x0);
        uc_reg_read(uc, RegX0 + 1, &x1);
        uc_reg_read(uc, RegX0 + 2, &x2);
        uc_reg_read(uc, RegX0 + 8, &x8);
        ulong r = t_current?.Syscall?.Invoke(x8, x0, x1, x2) ?? unchecked((ulong)-38L);
        uc_reg_write(uc, RegX0, &r);
    }

    [UnmanagedCallersOnly]
    private static void OnCallout(nint uc, ulong address, uint size, void* user)
    {
        ulong x0, x1, x2, x3;
        uc_reg_read(uc, RegX0, &x0);
        uc_reg_read(uc, RegX0 + 1, &x1);
        uc_reg_read(uc, RegX0 + 2, &x2);
        uc_reg_read(uc, RegX0 + 3, &x3);
        var bridge = (delegate* unmanaged<CpuState*, int, uint, uint, int>)NativeRuntime.CalloutAddress;
        ulong r = t_current != null && t_current._hits == t_current.FailCalloutAt ? 1 : (uint)bridge((CpuState*)x0, (int)x1, (uint)x2, (uint)x3);
        uc_reg_write(uc, RegX0, &r);
        ClobberCallerSaved(uc);
        if (t_current != null)
        {
            t_current._hits++;
        }
    }

    private const int RegQ0 = 104, RegNzcv = 3;

    /// <summary>
    /// What a real AAPCS64 callee may do: the handler ran on the host, so without this the emulated caller-saved
    /// registers would survive the call and code that wrongly keeps values in them (x1-x17, v0-v7, v16-v31, the upper
    /// halves of v8-v15) would pass here and fail on hardware.
    /// </summary>
    private static void ClobberCallerSaved(nint uc)
    {
        for (int n = 1; n <= 17; n++)
        {
            ulong junk = 0xDEAD_0000_0000_0000UL | (uint)n << 8;
            uc_reg_write(uc, RegX0 + n, &junk);
        }

        ulong flags = 0;
        uc_reg_read(uc, RegNzcv, &flags);
        flags ^= 0xF000_0000; // NZCV does not survive a call either: every flag changes
        uc_reg_write(uc, RegNzcv, &flags);
        ulong* q = stackalloc ulong[2];
        for (int n = 0; n < 32; n++)
        {
            if (n is >= 8 and < 16)
            {
                uc_reg_read(uc, RegQ0 + n, q);
                q[1] = 0x7FC0_DEAD_7FC0_DEADUL; // only d8-d15 are callee-saved
            }
            else
            {
                q[0] = 0x7FC0_BEEF_0000_0000UL | (uint)n;
                q[1] = 0x7FC0_DEAD_7FC0_DEADUL;
            }
            uc_reg_write(uc, RegQ0 + n, q);
        }
    }

    /// <summary>
    /// Makes the guest page holding <paramref name="guestAddress"/> inaccessible to the emulated code (what the device's
    /// mprotect does for host fault data aborts): an access to it runs the emulated SIGSEGV handler (<see cref="OnProtected"/>).
    /// </summary>
    public void ProtectGuestPage(uint guestAddress)
    {
        ulong page = ((ulong)GuestMemory.Base + guestAddress) & ~(Page - 1);
        Check(uc_mem_protect(_unicorn, page, (nuint)Page, UC_PROT_NONE), $"protect {page:X}");
        if (!_trackPc)
        {
            // the pc of a memory hook is the translation block's: the code hook keeps the instruction's
            _trackPc = true;
            ulong lo = (ulong)NativeRuntime.Instance.Code.ExecBase;
            Check(uc_hook_add(_unicorn, out _, UC_HOOK_CODE, (void*)(delegate* unmanaged<nint, ulong, uint, void*, void>)&OnTrack, null, lo, lo + ExecutableMemory.ReserveSize - 1), "hook pc");
        }
    }

    /// <summary>The emulator's regions of the guest address space (guest addresses, the end not included), in ascending
    /// order.</summary>
    public List<(ulong Start, ulong End)> GuestRegions()
    {
        MemoryRegion* found;
        uint count;
        Check(uc_mem_regions(_unicorn, &found, &count), "regions");
        var regions = new List<(ulong Start, ulong End)>();
        ulong guest = (ulong)GuestMemory.Base;
        for (uint i = 0; i < count; i++)
        {
            if (found[i].Last >= guest && found[i].First < guest + GuestSize)
            {
                regions.Add((Math.Max(found[i].First, guest) - guest, found[i].Last + 1 - guest));
            }
        }

        Check(uc_free(found), "free regions");
        regions.Sort();
        return regions;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryRegion
    {
        public ulong First, Last;
        public uint Permissions;
    }

    private bool _trackPc;
    private ulong _lastPc;

    /// <summary>Host instructions a run may take with protected pages (single blocks): one that does not end fails.</summary>
    private const int MaxSteps = 100_000;
    private int _steps;

    /// <summary>UC_CTL_WRITE(UC_CTL_TLB_FLUSH, 0).</summary>
    private const uint UC_CTL_FLUSH_TLB = 11 | 1u << 30;

    [UnmanagedCallersOnly]
    private static void OnTrack(nint uc, ulong address, uint size, void* user)
    {
        if (t_current is { } sb)
        {
            sb._lastPc = address;
            if (++sb._steps > MaxSteps)
            {
                sb._fault = $"still running after {MaxSteps} instructions";
                uc_emu_stop(uc);
            }
        }
    }

    /// <summary>
    /// The device's SIGSEGV handler for host fault data aborts (<see cref="HostFaultSignals"/>), in C#: a faulting pc in a
    /// registered fault site on an unmapped guest page stores the fault in the state (x19) and resumes at the site's exit.
    /// </summary>
    [UnmanagedCallersOnly]
    private static int OnProtected(nint uc, int type, ulong address, int size, long value, void* user)
    {
        // the pc read inside a memory hook is the translation block's, not the access's: the access is classified once
        // the emulation stopped at it (Run)
        if (t_current is { } sb)
        {
            sb._protectedAccess = (address, type == UC_MEM_WRITE_PROT);
        }

        return 0;
    }

    private (ulong Address, bool Write)? _protectedAccess;

    /// <summary>The address of the load or store at <paramref name="pc"/> in the backend's two forms, [Xn, Wm, uxtw] and
    /// [Xn, #offset]; all ones for any other instruction.</summary>
    private ulong AccessStart(ulong pc)
    {
        uint word = *(uint*)pc;
        int baseRegister = (int)(word >> 5) & 31, indexRegister = (int)(word >> 16) & 31;
        if (baseRegister > 28)
        {
            return ulong.MaxValue;
        }

        ulong start;
        uc_reg_read(_unicorn, RegX0 + baseRegister, &start);
        if ((word & 0x3B20FC00) == 0x38204800 && indexRegister <= 28)
        {
            ulong index;
            uc_reg_read(_unicorn, RegX0 + indexRegister, &index);
            return start + (uint)index;
        }

        if ((word & 0x3B000000) == 0x39000000)
        {
            int scale = (word & 0x04800000) == 0x04800000 ? 4 : (int)(word >> 30);
            return start + ((ulong)((word >> 10) & 0xFFF) << scale);
        }

        return ulong.MaxValue;
    }

    /// <summary>The emulated signal handler on the access <see cref="OnProtected"/> stopped at: the exit to resume at.</summary>
    private ulong TakeProtectedAccess()
    {
        if (_protectedAccess is not { } access)
        {
            return 0;
        }

        _protectedAccess = null;
        ulong pc = _lastPc, x19;
        uc_reg_read(_unicorn, RegX0 + 19, &x19);
        var s = (CpuState*)x19;
        ulong address = access.Address, page = address & ~0xFFFUL;
        if (access.Write && address != page && AccessStart(pc) is var start && start < page && start + 16 > address)
        {
            address = page; // Unicorn stores a doubleword that crosses a page from its last byte; a core reports the first faulting one
        }

        ulong exit = HostFaultAborts.Classify(pc, s->MemBase, address, access.Write, out uint faultAddress, out uint status);
        if (exit == 0)
        {
            _fault = $"access to a protected page {access.Address:X} at pc {pc:X} outside a fault site ({HostFaultAborts.SitesNear(pc)})";
            return 0;
        }

        s->AbortAddr = faultAddress;
        s->AbortStatus = status;
        return exit;
    }
    [UnmanagedCallersOnly]
    private static int OnUnmapped(nint uc, int type, ulong address, int size, long value, void* user)
    {
        Arm64Sandbox? sb = t_current;
        if (sb == null)
        {
            return 0;
        }

        ulong page = address & ~(Page - 1);
        ulong last = (address + (ulong)Math.Max(size, 1) - 1) & ~(Page - 1);
        for (ulong p = page; p <= last; p += Page)
        {
            if (sb.Mapped(p))
            {
                continue;
            }

            if (!Committed(p))
            {
                sb._fault = $"access to unmapped host address {address:X}";
                return 0;
            }
            if (uc_mem_map_ptr(uc, p, (nuint)Page, UC_PROT_ALL, (void*)p) != 0)
            {
                sb._fault = $"map of {p:X} failed";
                return 0;
            }
            sb._pages.Add(p);
        }
        return 1;
    }

    private static bool Committed(ulong page)
    {
        MEMORY_BASIC_INFORMATION mbi;
        if (VirtualQuery((void*)page, &mbi, (nuint)sizeof(MEMORY_BASIC_INFORMATION)) == 0)
        {
            return false;
        }

        return mbi.State == 0x1000 && (mbi.Protect & 0x01) == 0 && (mbi.Protect & 0x100) == 0; // MEM_COMMIT, not NOACCESS/GUARD
    }

    private static void Check(int err, string what)
    {
        if (err != 0)
        {
            throw new InvalidOperationException($"Unicorn {what}: {Marshal.PtrToStringAnsi(uc_strerror(err))}");
        }
    }

    public void Dispose()
    {
        if (_unicorn != 0)
        {
            uc_close(_unicorn);
            _unicorn = 0;
        }
        NativeMemory.AlignedFree(_stack);
        NativeMemory.AlignedFree(Dispatch);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State, Protect, Type;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(void* addr, MEMORY_BASIC_INFORMATION* info, nuint length);

    [LibraryImport("unicorn")] private static partial int uc_open(int arch, int mode, out nint uc);
    [LibraryImport("unicorn")] private static partial int uc_close(nint uc);
    [LibraryImport("unicorn")] private static partial int uc_mem_map(nint uc, ulong address, nuint size, uint perms);
    [LibraryImport("unicorn")] private static partial int uc_mem_map_ptr(nint uc, ulong address, nuint size, uint perms, void* ptr);
    [LibraryImport("unicorn")] private static partial int uc_mem_protect(nint uc, ulong address, nuint size, uint perms);
    [LibraryImport("unicorn")] private static partial int uc_mem_regions(nint uc, MemoryRegion** regions, uint* count);
    [LibraryImport("unicorn")] private static partial int uc_free(void* memory);
    [LibraryImport("unicorn")] private static partial int uc_mem_write(nint uc, ulong address, void* bytes, nuint size);
    [LibraryImport("unicorn")] private static partial int uc_reg_write(nint uc, int regid, void* value);
    [LibraryImport("unicorn")] private static partial int uc_reg_read(nint uc, int regid, void* value);
    [LibraryImport("unicorn")] private static partial int uc_emu_start(nint uc, ulong begin, ulong until, ulong timeout, nuint count);
    [LibraryImport("unicorn")] private static partial int uc_emu_stop(nint uc);
    [LibraryImport("unicorn")] private static partial int uc_ctl(nint uc, uint control);
    [LibraryImport("unicorn")] private static partial nint uc_strerror(int err);
    // uc_hook_add is variadic after "end"; the fixed arguments are passed like a normal call on x64
    [LibraryImport("unicorn")] private static partial int uc_hook_add(nint uc, out nint hh, int type, void* callback, void* userData, ulong begin, ulong end);
}

/// <summary>[Fact] for the ARM64 backend: runs natively on ARM64 hosts, in the sandbox elsewhere (skipped without Unicorn).</summary>
public sealed class Arm64SandboxFactAttribute : FactAttribute
{
    public Arm64SandboxFactAttribute()
    {
        if (Arm64Runner.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}

/// <summary>[Theory] for the ARM64 backend: runs natively on ARM64 hosts, in the sandbox elsewhere (skipped without Unicorn).</summary>
public sealed class Arm64SandboxTheoryAttribute : TheoryAttribute
{
    public Arm64SandboxTheoryAttribute()
    {
        if (Arm64Runner.SkipReason is { } r)
        {
            Skip = r;
        }
    }
}
