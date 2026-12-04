using Iced.Intel;
using System.Runtime.InteropServices;
using static Iced.Intel.AssemblerRegisters;

namespace VitaSharp.Core.Util;

/// <summary>
/// Windows x64: native heap corruption (0xC0000374, raised by ntdll where it detects the corruption) ends the process
/// without any managed handler running, so it vanished with nothing in the log and only an Application Error event
/// (25/11/2026: headless runs from a state "died in silence", the Intel driver's thread-exit callback freeing a bad
/// block). This installs a vectored exception handler written in machine code (it sees every exception of the
/// process, the native code's lazily committed pages included, and runs on any thread, also one being torn down with
/// the loader lock held, so it must not enter the runtime): for 0xC0000374 and 0xC0000005, the first of each, it
/// records the code, address and thread, wakes the reporter thread and waits (at most <see cref="ReportWaitMs"/>) for
/// it to write a FATAL line to the log and flush it; then the default handling goes on (Windows Error Reporting, the
/// exception's exit code).
/// Access violations: the handler is called after the runtime's and the guest memory's handlers, which resume the
/// faults they own (a null reference in managed code, a lazily committed guest page), so what reaches it is a fault in
/// native code (25/11/2026: the renderer disposed under the GPU worker, 0xC0000005 in vkResetCommandPool, and the run
/// ended after "Run finished" with only the runtime's "Fatal error" on the error output). Native code that catches its
/// own access violations would also be reported once; the line says so.
/// A pc in the JIT's code arena (x64 backend) adds where it is: its offset in the arena, the guest block whose code
/// holds it (the block table of <see cref="NativeCrashRecord"/>), the guest R15/Thumb of the state in rbx and rsp/rbp.
/// Not covered: a fast fail (0xC0000409) runs no handler at all. Linux and macOS: not installed (the runtime owns the
/// fault signals there). A log without the "Process exit" line and a non-zero exit code tell those cases.
/// </summary>
public static unsafe partial class NativeCrashLog
{
    /// <summary>How long a crashing thread waits for the reporter thread's log line.</summary>
    public const int ReportWaitMs = 5000;

    private const uint HeapCorruption = 0xC0000374;
    private const uint AccessViolation = 0xC0000005;

    // the page: one slot per reported code (0: heap corruption, 1: access violation), each [0] claimed (int),
    // [4] exception code (uint), [8] address (ulong), [16] thread id (uint), [24] its "crashed" event handle and
    // [32] its "reported" event handle (ulong), [40] the CONTEXT pointer (ulong: the crashing thread's registers, valid
    // while it waits for the reporter); the handler's code follows at CodeOffset
    private const int SlotSize = 48;
    private const int SlotCount = 2;
    private const int CodeOffset = 128;

    private static byte* s_page;
    private static AutoResetEvent[]? s_crashed;
    private static ManualResetEvent[]? s_reported;
    private static Thread? s_reporter;

    /// <summary>The handler is installed (false off Windows x64, or when its page could not be made).</summary>
    public static bool Installed { get; private set; }

    /// <summary>Installs the handler and the reporter thread once per process (later calls do nothing).</summary>
    public static bool Install()
    {
        if (Installed)
        {
            return true;
        }

        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return false;
        }

        try
        {
            nint kernel32 = NativeLibrary.Load("kernel32.dll");
            s_crashed = [new AutoResetEvent(false), new AutoResetEvent(false)];
            s_reported = [new ManualResetEvent(false), new ManualResetEvent(false)];
            var handles = new HandlerCalls(
                (ulong)NativeLibrary.GetExport(kernel32, "SetEvent"),
                (ulong)NativeLibrary.GetExport(kernel32, "WaitForSingleObject"),
                (ulong)NativeLibrary.GetExport(kernel32, "GetCurrentThreadId"));
            byte* page = (byte*)VirtualAlloc(null, 4096, MemCommit | MemReserve, PageReadWrite);
            if (page == null)
            {
                return false;
            }

            for (int slot = 0; slot < SlotCount; slot++)
            {
                *(ulong*)(page + slot * SlotSize + 24) = (ulong)s_crashed[slot].SafeWaitHandle.DangerousGetHandle();
                *(ulong*)(page + slot * SlotSize + 32) = (ulong)s_reported[slot].SafeWaitHandle.DangerousGetHandle();
            }

            ulong entry = (ulong)(page + CodeOffset);
            byte[] code = EmitHandler(entry, (ulong)page, handles);
            code.CopyTo(new Span<byte>((void*)entry, code.Length));
            // the data words stay writable for the handler; the page is executable too (one page for both)
            if (!VirtualProtect(page, 4096, PageExecuteReadWrite, out _))
            {
                return false;
            }

            s_page = page;
            WarmUp();
            s_reporter = new Thread(ReportLoop)
            {
                IsBackground = true,
                Name = "native crash reporter",
            };
            s_reporter.Start();
            // 0: called after the handlers already there (the runtime's, the lazily committed memory's)
            Installed = AddVectoredExceptionHandler(0, (void*)entry) != 0;
            return Installed;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warn($"native crash log not installed: {e.Message}");
            return false;
        }
    }

    private readonly record struct HandlerCalls(ulong SetEvent, ulong WaitForSingleObject, ulong GetCurrentThreadId);

    /// <summary>
    /// The handler (rcx = EXCEPTION_POINTERS*): for 0xC0000374 and 0xC0000005, claims the code's slot once, stores
    /// code, address and thread id in it, signals the reporter and waits for it; always returns
    /// EXCEPTION_CONTINUE_SEARCH (0).
    /// </summary>
    private static byte[] EmitHandler(ulong rip, ulong page, HandlerCalls calls)
    {
        var a = new Assembler(64);
        Label report = a.CreateLabel();
        Label done = a.CreateLabel();
        // rbx = EXCEPTION_POINTERS*, rsi = the slot (both kept across the calls); two pushes and 40 bytes keep rsp
        // 16-byte aligned with 32 bytes of shadow space for the calls
        a.push(rbx);
        a.push(rsi);
        a.sub(rsp, 40);
        a.mov(rbx, rcx);
        a.mov(rax, __qword_ptr[rcx]);
        a.mov(eax, __dword_ptr[rax]);
        a.mov(rsi, page);
        a.cmp(eax, unchecked((int)HeapCorruption));
        a.je(report);
        a.mov(rsi, page + SlotSize);
        a.cmp(eax, unchecked((int)AccessViolation));
        a.jne(done);
        a.Label(ref report);
        // claim: only the first one of each code is reported
        a.mov(r8d, 1);
        a.xchg(__dword_ptr[rsi], r8d);
        a.test(r8d, r8d);
        a.jnz(done);
        a.mov(rax, __qword_ptr[rbx]);
        a.mov(edx, __dword_ptr[rax]);
        a.mov(__dword_ptr[rsi + 4], edx);
        a.mov(rdx, __qword_ptr[rax + 16]);
        a.mov(__qword_ptr[rsi + 8], rdx);
        // EXCEPTION_POINTERS.ContextRecord
        a.mov(rdx, __qword_ptr[rbx + 8]);
        a.mov(__qword_ptr[rsi + 40], rdx);
        a.mov(rax, calls.GetCurrentThreadId);
        a.call(rax);
        a.mov(__dword_ptr[rsi + 16], eax);
        a.mov(rcx, __qword_ptr[rsi + 24]);
        a.mov(rax, calls.SetEvent);
        a.call(rax);
        a.mov(rcx, __qword_ptr[rsi + 32]);
        a.mov(edx, ReportWaitMs);
        a.mov(rax, calls.WaitForSingleObject);
        a.call(rax);
        a.Label(ref done);
        a.add(rsp, 40);
        a.pop(rsi);
        a.pop(rbx);
        a.xor(eax, eax);
        a.ret();
        using var ms = new MemoryStream();
        a.Assemble(new StreamCodeWriter(ms), rip);
        return ms.ToArray();
    }

    private static void ReportLoop()
    {
        for (int reports = 0; reports < SlotCount; reports++)
        {
            int slot = WaitHandle.WaitAny(s_crashed!);
            byte* data = s_page + slot * SlotSize;
            try
            {
                // the log's last lines first, before this thread's own lines enter the ring
                int recentCount = Log.CopyRecentLines(s_recentLines);
                uint code = *(uint*)(data + 4);
                ulong address = *(ulong*)(data + 8);
                uint threadId = *(uint*)(data + 16);
                (string? generated, string? state) = DescribeGeneratedCode(address, *(ulong*)(data + 40));
                // the line first: the crashing thread may hold the loader lock (a thread ending), which the module
                // and thread name lookups can need; if they block, the line is already in the file when the wait
                // times out
                Report(FormatLine(code, address, null, 0, threadId, null, generated, state));
                (string? module, ulong moduleBase) = ModuleOf(address);
                Report("FATAL native exception detail: " + FormatWhere(address, module, moduleBase, threadId, ThreadName(threadId), generated));
                Report(FormatRecentLines(s_recentLines.AsSpan(0, recentCount)));
                // last: the walk reads the crashing thread's stack; a corrupt one could fault here too
                Report(FormatCallChain(*(ulong*)(data + 40)));
            }
            finally
            {
                s_reported![slot].Set();
            }
        }
    }

    /// <summary>How many of the log's last lines the crash report quotes.</summary>
    public const int RecentLinesReported = 16;

    private static readonly string?[] s_recentLines = new string?[RecentLinesReported];

    /// <summary>"FATAL last log lines before the crash (oldest first):" and the lines, each on its own line: what the
    /// process was doing (the log file may also hold them, but a buffered Info line can be lost with the process and a
    /// capture or report may carry only the crash).</summary>
    public static string FormatRecentLines(ReadOnlySpan<string?> lines, string title = "FATAL last log lines before the crash")
    {
        System.Text.StringBuilder sb = new System.Text.StringBuilder(title).Append(" (oldest first):");
        if (lines.IsEmpty)
        {
            sb.Append(" none");
        }

        foreach (string? line in lines)
        {
            sb.Append(Environment.NewLine).Append("  | ").Append(line);
        }

        return sb.ToString();
    }

    /// <summary>Resolves what the reporter calls at crash time (P/Invoke targets, JIT) while the process is healthy.</summary>
    private static void WarmUp()
    {
        _ = FormatRecentLines(s_recentLines.AsSpan(0, Log.CopyRecentLines(s_recentLines)));
        (string? module, ulong moduleBase) = ModuleOf((ulong)(nint)(delegate*<void>)&WarmUp);
        _ = FormatLine(HeapCorruption, moduleBase, module, moduleBase, 0, ThreadName(GetCurrentThreadId()));
        ulong probe = 0;
        _ = DescribeGeneratedCode((ulong)(nint)(delegate*<void>)&WarmUp, (ulong)&probe);
        byte* context = stackalloc byte[ContextSize + 16];
        byte* aligned = (byte*)(((ulong)context + 15) & ~15UL);
        RtlCaptureContext(aligned);
        _ = FormatCallChain((ulong)aligned);
    }

    /// <summary>A line of the reporter: to the log (flushed) and, in a process without a log file that asked for it (the
    /// test host, <see cref="AlsoToStandardError"/>), to the standard error, which the test runner prints when its host
    /// crashes.</summary>
    private static void Report(string line)
    {
        Log.Error(line);
        Log.Flush();
        if (AlsoToStandardError)
        {
            Console.Error.WriteLine(line);
            Console.Error.Flush();
        }
    }

    /// <summary>The reporter's lines also go to the standard error (the test host: no log file, and the runner shows
    /// the crashed host's standard error).</summary>
    public static bool AlsoToStandardError { get; set; }

    // CONTEXT (x64): rbx, rsp, rbp, rip
    private const int ContextRbx = 0x90, ContextRsp = 0x98, ContextRbp = 0xA0, ContextRip = 0xF8;

    /// <summary>
    /// A pc in the JIT's code arena (<see cref="NativeCrashRecord.Locate"/>): its offset and guest block, then the guest
    /// R15/Thumb of the state (rbx, the x64 emitter's CpuState register) and rsp/rbp, read from the crashing thread's
    /// CONTEXT while it waits. Every read goes through ReadProcessMemory, so a bad pointer is a failed read, not a
    /// second fault. (null, null) outside the arena.
    /// </summary>
    private static (string? Generated, string? State) DescribeGeneratedCode(ulong pc, ulong context)
    {
        if (!NativeCrashRecord.Locate(pc, out ulong arenaOffset, out uint blockKey, out uint blockStart, out uint guestCode))
        {
            return (null, null);
        }

        string generated = NativeCrashRecord.FormatGenerated(arenaOffset, blockKey, blockStart);
        ulong rbx = 0;
        ulong rsp = 0;
        ulong rbp = 0;
        if (context == 0 || !TryRead(context + ContextRbx, &rbx, 8) || !TryRead(context + ContextRsp, &rsp, 8) || !TryRead(context + ContextRbp, &rbp, 8))
        {
            return (generated, null);
        }

        (uint r15Offset, uint thumbOffset) = NativeCrashRecord.StateOffsets();
        uint r15 = 0;
        uint thumb = 0;
        string registers = string.Create(System.Globalization.CultureInfo.InvariantCulture, $", rsp=0x{rsp:X} rbp=0x{rbp:X}");
        if (rbx == 0 || !TryRead(rbx + r15Offset, &r15, 4) || !TryRead(rbx + thumbOffset, &thumb, 4))
        {
            return (generated, string.Create(System.Globalization.CultureInfo.InvariantCulture, $", state rbx=0x{rbx:X} unreadable") + registers);
        }

        return (generated, NativeCrashRecord.FormatGuestState(r15, thumb, "rbx", rbx) + GuestRegisters(rbx + r15Offset - 15 * 4) + BlockCode(rbx, blockKey, guestCode) + registers);
    }

    private static readonly uint s_memBaseOffset = MemBaseOffset();

    private static uint MemBaseOffset()
    {
        Cpu.CpuState* probe = Cpu.CpuState.Allocate();
        uint offset = (uint)((byte*)&probe->MemBase - (byte*)probe);
        Cpu.CpuState.Free(probe);
        return offset;
    }

    /// <summary>
    /// ", block clean" / ", block dirty (...)": the guest code of the crashing block, read now from the guest memory of
    /// the state (its MemBase plus the block's guest address), against what it was translated from
    /// (<see cref="Cpu.Block.GuestCode"/>, kept in the block table). Dirty
    /// is code the guest rewrote without the block being invalidated (Box64 prints the same test, signals.c).
    /// </summary>
    private static string BlockCode(ulong statePointer, uint blockKey, uint guestCode)
    {
        int length = NativeCrashRecord.GuestCodeLength(guestCode);
        if (blockKey == uint.MaxValue || length == 0)
        {
            return NativeCrashRecord.BlockUnknown;
        }

        ulong memBase = 0;
        if (!TryRead(statePointer + s_memBaseOffset, &memBase, 8) || memBase == 0)
        {
            return ", block unknown (the state's guest memory base is unreadable)";
        }

        ulong address = memBase + (blockKey & ~1u);
        byte[] bytes = new byte[length];
        fixed (byte* buffer = bytes)
        {
            if (!TryRead(address, buffer, length))
            {
                return string.Create(System.Globalization.CultureInfo.InvariantCulture, $", block unknown (its guest code, {length} bytes at host 0x{address:X}, is unreadable)");
            }
        }

        return NativeCrashRecord.FormatBlockCode(guestCode, NativeCrashRecord.GuestCodeOf(bytes));
    }

    /// <summary>", guest r0=.. ... r12=.. sp=.. lr=..": the guest registers of the state (R[0..14], written back by
    /// the generated code at its exits and calls: a value cached in a host register since then is not seen), "" when
    /// unreadable.</summary>
    private static string GuestRegisters(ulong r0Address)
    {
        uint* guest = stackalloc uint[15];
        if (!TryRead(r0Address, guest, 15 * 4))
        {
            return "";
        }

        return NativeCrashRecord.FormatGuestRegisters(new ReadOnlySpan<uint>(guest, 15));
    }

    private static bool TryRead(ulong address, void* buffer, int size) =>
        ReadProcessMemory(-1, (void*)address, buffer, (nuint)size, out nuint read) && read == (nuint)size;

    /// <summary>How many frames <see cref="FormatCallChain"/> prints at most.</summary>
    public const int CallChainFrames = 48;

    // CONTEXT (x64): 1232 bytes, 16-byte aligned
    private const int ContextSize = 0x4D0;

    /// <summary>
    /// "FATAL native exception call chain: ..." from the crashing thread's CONTEXT: the faulting pc, then the return
    /// address of every frame above it, walked with the system's unwinder (RtlLookupFunctionEntry + RtlVirtualUnwind,
    /// the walk a debugger does), on a copy of the context. Through the JIT's code arena the walk goes on because the
    /// arena registers its unwind data (<see cref="Cpu.Native.X64Unwind"/>): the chain reaches the managed caller of
    /// the trampoline (CpuCore's run loop) instead of stopping at generated code. Each frame is "module+0x..",
    /// "(generated code ...)" in the arena, or the address (managed code: the runtime's own JIT code has no module).
    /// A frame without unwind data is a leaf: its return address is at rsp. The walk stops at a null pc, an unreadable
    /// or non-increasing rsp, or after <see cref="CallChainFrames"/> frames.
    /// </summary>
    public static string FormatCallChain(ulong context)
    {
        var sb = new System.Text.StringBuilder("FATAL native exception call chain (innermost first):");
        Span<ulong> pcs = stackalloc ulong[CallChainFrames];
        int count = WalkCallChain(context, pcs, out string? stop);
        for (int i = 0; i < count; i++)
        {
            sb.Append(i == 0 ? " " : " <- ").Append(DescribeFrame(pcs[i]));
        }

        if (stop != null)
        {
            sb.Append(count == 0 ? " none (" : " (").Append(stop).Append(')');
        }

        return sb.ToString();
    }

    /// <summary>
    /// The walk of <see cref="FormatCallChain"/>: the pcs from <paramref name="context"/> (a CONTEXT*) outwards into
    /// <paramref name="pcs"/>; <paramref name="stop"/> says why it ended early (null at a null pc or a full span).
    /// </summary>
    public static int WalkCallChain(ulong context, Span<ulong> pcs, out string? stop)
    {
        stop = null;
        if (context == 0)
        {
            stop = "no context";
            return 0;
        }

        byte* buffer = stackalloc byte[ContextSize + 16];
        byte* copy = (byte*)(((ulong)buffer + 15) & ~15UL);
        if (!TryRead(context, copy, ContextSize))
        {
            stop = "the context is unreadable";
            return 0;
        }

        ulong* rip = (ulong*)(copy + ContextRip);
        ulong* rsp = (ulong*)(copy + ContextRsp);
        int count = 0;
        while (*rip != 0 && count < pcs.Length)
        {
            ulong pc = *rip;
            ulong sp = *rsp;
            pcs[count++] = pc;
            ulong returnAddress = 0;
            if (!TryRead(sp, &returnAddress, 8))
            {
                stop = "stack unreadable";
                break;
            }

            ulong imageBase = 0;
            void* function = RtlLookupFunctionEntry(pc, &imageBase, null);
            if (function == null)
            {
                // a leaf function: no frame, the return address is at rsp
                *rip = returnAddress;
                *rsp = sp + 8;
            }
            else
            {
                void* handlerData = null;
                ulong establisherFrame = 0;
                RtlVirtualUnwind(0, imageBase, pc, function, copy, &handlerData, &establisherFrame, null);
            }

            if (*rsp <= sp)
            {
                stop = "the stack does not unwind";
                break;
            }
        }

        return count;
    }

    private static string DescribeFrame(ulong pc)
    {
        if (NativeCrashRecord.Locate(pc, out ulong arenaOffset, out uint blockKey, out uint blockStart, out _))
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0x{pc:X} {NativeCrashRecord.FormatGenerated(arenaOffset, blockKey, blockStart)}");
        }

        (string? module, ulong moduleBase) = ModuleOf(pc);
        return module != null
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{module[(module.LastIndexOfAny(['\\', '/']) + 1)..]}+0x{pc - moduleBase:X}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"0x{pc:X}");
    }

    [LibraryImport("kernel32.dll")]
    private static partial void RtlCaptureContext(void* contextRecord);

    [LibraryImport("ntdll.dll")]
    private static partial void* RtlLookupFunctionEntry(ulong controlPc, ulong* imageBase, void* historyTable);

    [LibraryImport("ntdll.dll")]
    private static partial void* RtlVirtualUnwind(uint handlerType, ulong imageBase, ulong controlPc, void* functionEntry, void* contextRecord, void** handlerData, ulong* establisherFrame, void* contextPointers);

    /// <summary>The log line of a fatal native exception.</summary>
    public static string FormatLine(uint code, ulong address, string? module, ulong moduleBase, uint threadId, string? threadName, string? generated = null, string? state = null)
    {
        // an access violation is seen before the native code's own handlers (if it has any) run
        string ends = code == AccessViolation ? "unless the native code handles it, the process ends" : "the process ends";
        return $"FATAL native exception 0x{code:X8} ({Describe(code)}) at {FormatWhere(address, module, moduleBase, threadId, threadName, generated)}{state}: {ends} with exit code 0x{code:X8} (Windows Error Reporting records it as an Application Error)";
    }

    private static string FormatWhere(ulong address, string? module, ulong moduleBase, uint threadId, string? threadName, string? generated = null)
    {
        // The module path is a Windows path (this log runs on Windows only), so the file name is cut at either
        // separator: Path.GetFileName on Linux and macOS would keep a backslash path whole.
        string where = module != null ? $"{module[(module.LastIndexOfAny(['\\', '/']) + 1)..]}+0x{address - moduleBase:X}" : $"0x{address:X}";
        string thread = string.IsNullOrEmpty(threadName) ? $"thread {threadId}" : $"thread {threadId} '{threadName}'";
        return generated != null ? $"{where} {generated} on {thread}" : $"{where} on {thread}";
    }

    /// <summary>What a Windows exception code means, for the log line.</summary>
    public static string Describe(uint code) => code switch
    {
        0xC0000005 => "access violation",
        0xC0000374 => "native heap corruption",
        0xC00000FD => "stack overflow",
        0xC000001D => "illegal instruction",
        0xC0000094 => "integer division by zero",
        0xC0000409 => "stack buffer overrun / fail fast",
        0xC0000420 => "assertion failure",
        0x80000003 => "breakpoint",
        _ => "native exception",
    };

    /// <summary>
    /// The image mapped at <paramref name="address"/> and its base, without the loader: VirtualQuery gives the
    /// allocation of a MEM_IMAGE region (an image is one allocation, so its base is the module base) and
    /// K32GetMappedFileNameW the file behind it (a "\Device\HarddiskVolumeN\..." path; the log keeps the file name).
    /// Neither call goes through the loader, so the lookup cannot wait for a loader lock that the crashing thread holds
    /// (a DLL's DLL_PROCESS_DETACH or a thread-exit callback at process exit). An address in a module that was already
    /// unloaded is named from ntdll's unload list (<see cref="UnloadedModuleOf"/>): the line used to have only the bare
    /// address there (02/12/2026, the TestGame ending with 0xC0000005 in "nvoglv64.dll_unloaded" after "Run finished").
    /// (null, 0) when no image is or was mapped there (a JIT arena, the runtime's own code heap).
    /// </summary>
    internal static (string? Module, ulong Base) ModuleOf(ulong address)
    {
        const uint MemImage = 0x1000000;
        MemoryBasicInformation info;
        if (VirtualQuery((void*)address, &info, (nuint)sizeof(MemoryBasicInformation)) == 0 || info.Type != MemImage || info.AllocationBase == 0)
        {
            return UnloadedModuleOf(address);
        }

        char* name = stackalloc char[520];
        uint length = K32GetMappedFileNameW(-1, (void*)info.AllocationBase, name, 520);
        return (length > 0 ? new string(name, 0, (int)length) : null, info.AllocationBase);
    }

    /// <summary>
    /// A pc in a module that was unloaded (code still running after FreeLibrary: a driver thread after the Vulkan loader
    /// freed the driver): "name.dll (unloaded)" and its old base, from ntdll's unload event trace (the last 64 unloads,
    /// the list Windows Error Reporting reads for its "_unloaded" module names; a plain array, no lock).
    /// </summary>
    private static (string? Module, ulong Base) UnloadedModuleOf(ulong address)
    {
        uint* elementSize;
        uint* elementCount;
        void** trace;
        RtlGetUnloadEventTraceEx(&elementSize, &elementCount, &trace);
        if (elementSize == null || elementCount == null || trace == null || *trace == null)
        {
            return (null, 0);
        }

        // RTL_UNLOAD_EVENT_TRACE: BaseAddress, SizeOfImage, Sequence, TimeDateStamp, CheckSum, ImageName[32 WCHAR]
        const int ImageNameOffset = 28;
        const int ImageNameChars = 32;
        byte* entries = (byte*)*trace;
        for (uint i = 0; i < *elementCount; i++)
        {
            byte* entry = entries + (i * *elementSize);
            ulong moduleBase = *(ulong*)entry;
            ulong size = *(ulong*)(entry + 8);
            if (moduleBase != 0 && address >= moduleBase && address - moduleBase < size)
            {
                var name = new ReadOnlySpan<char>(entry + ImageNameOffset, ImageNameChars);
                int end = name.IndexOf('\0');
                return (new string(end >= 0 ? name[..end] : name) + " (unloaded)", moduleBase);
            }
        }

        return (null, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public ulong BaseAddress;
        public ulong AllocationBase;
        public uint AllocationProtect;
        public uint PartitionId;
        public ulong RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint Alignment;
    }

    private static string? ThreadName(uint threadId)
    {
        const uint QueryLimitedInformation = 0x0800;
        nint thread = OpenThread(QueryLimitedInformation, false, threadId);
        if (thread == 0)
        {
            return null;
        }

        try
        {
            if (GetThreadDescription(thread, out char* description) < 0 || description == null)
            {
                return null;
            }

            string name = new(description);
            LocalFree(description);
            return name;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            CloseHandle(thread);
        }
    }

    /// <summary>
    /// Developer self-test (<see cref="EnvVars.DebugNativeCrash"/>): =heap frees a block of a private heap twice, which
    /// ntdll detects as heap corruption (0xC0000374); =access first dereferences a null reference in managed code (the
    /// runtime turns it into a NullReferenceException, caught here: not reported) and then writes through a bad pointer
    /// in native code (ntdll's RtlMoveMemory, called like the renderer calls the Vulkan driver: 0xC0000005). Both on a
    /// thread named like the one of the real crash.
    /// </summary>
    public static void CrashForTest(string kind)
    {
        Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: ending the process with a native crash (self-test)");
        Log.Flush();
        const uint NoFaultErrorBox = 0x0002;
        SetErrorMode(NoFaultErrorBox);
        if (kind == "heap")
        {
            var thread = new Thread(() =>
            {
                nint heap = HeapCreate(0, 0, 0);
                void* block = HeapAlloc(heap, 0, 64);
                HeapFree(heap, 0, block);
                HeapFree(heap, 0, block);
                HeapDestroy(heap);
            })
            {
                Name = "crash self-test",
            };
            thread.Start();
            thread.Join();
        }
        else if (kind == "access")
        {
            var thread = new Thread(() =>
            {
                try
                {
                    _ = NoString()!.Length;
                }
                catch (NullReferenceException)
                {
                    Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: a null reference in managed code was caught");
                }

                ulong source = 0;
                RtlMoveMemory((void*)8, &source, 8);
            })
            {
                Name = "crash self-test",
            };
            thread.Start();
            thread.Join();
        }
        else if (kind == "fastfail")
        {
            NativeCrashRecord.PrepareDeathForTest();
            FastFail();
        }
        else if (kind is "jit" or "jit-dirty")
        {
            CrashInGeneratedCode(dirty: kind == "jit-dirty");
        }

        Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: the process did not crash");
    }

    /// <summary>=fastfail: ends the process as Windows does for a refused address change (0xC0000409, parameter 0x30).</summary>
    private static void FastFail()
    {
        ReadOnlySpan<byte> code = [0xB9, 0x30, 0, 0, 0, 0xCD, 0x29]; // mov ecx, FAST_FAIL_SET_CONTEXT_DENIED; int 29h
        byte* page = (byte*)VirtualAlloc(null, 4096, MemCommit | MemReserve, PageReadWrite);
        code.CopyTo(new Span<byte>(page, code.Length));
        if (VirtualProtect(page, 4096, PageExecuteRead, out _))
        {
            ((delegate* unmanaged<void>)page)();
        }
    }

    /// <summary>
    /// =jit: a page of code standing in for the code arena, with one registered block (guest 0x81000100 thumb), is
    /// entered with a state whose R15 is 0x81000120 (in rbx, as the x64 emitter keeps it) and loads from 0xDEA0 on a
    /// thread named "crash self-test": the line names the generated code, the block and the guest R15 (the same
    /// self-test as Linux's, <see cref="NativeCrashRecord.CrashForTest"/>). The block's guest code (movs r0, #1;
    /// mov.w r1, #0; bx lr) sits in a buffer the state's MemBase addresses and is registered with its hash: the line says
    /// "block clean", and with <paramref name="dirty"/> (=jit-dirty) one byte of it is rewritten before the crash without
    /// the block being registered again, so the line says "block dirty". A last Info line before the crash is the marker
    /// the "last log lines" of the report must carry.
    /// </summary>
    private static void CrashInGeneratedCode(bool dirty)
    {
        byte* page = (byte*)VirtualAlloc(null, 4096, MemCommit | MemReserve, PageReadWrite);
        if (page == null)
        {
            Log.Warn($"{EnvVars.DebugNativeCrash}=jit: no code page");
            return;
        }

        var a = new Assembler(64);
        a.push(rbx);
        a.mov(rbx, rcx);
        a.mov(eax, 0xDEA0);
        a.mov(rax, __qword_ptr[rax]);
        a.pop(rbx);
        a.ret();
        using (var ms = new MemoryStream())
        {
            a.Assemble(new StreamCodeWriter(ms), (ulong)page);
            ms.ToArray().CopyTo(new Span<byte>(page, 4096));
        }

        if (!VirtualProtect(page, 4096, PageExecuteRead, out _))
        {
            Log.Warn($"{EnvVars.DebugNativeCrash}=jit: no code page");
            return;
        }

        NativeCrashRecord.SetCodeArena((ulong)page, 4096);
        uint guestCodeWord = NativeCrashRecord.SelfTestGuestCode(out byte* guestCode);
        NativeCrashRecord.RegisterBlock(0, 64, NativeCrashRecord.SelfTestBlock, thumb: true, guestCodeWord);
        Cpu.CpuState* state = Cpu.CpuState.Allocate();
        state->MemBase = guestCode - NativeCrashRecord.SelfTestBlock;
        state->R[15] = 0x81000120;
        state->R[0] = 0xDEA0;
        state->R[13] = 0x81FF0000;
        state->R[14] = 0x81000111;
        state->Thumb = 1;
        if (dirty)
        {
            // the guest rewrites its code (movs r0, #1 becomes movs r0, #2) and nothing invalidates the block
            guestCode[0] = 0x02;
        }

        Log.Info($"{EnvVars.DebugNativeCrash}=jit: the last line before the crash (the report quotes it)");
        var thread = new Thread(() => ((delegate* unmanaged<Cpu.CpuState*, void>)page)(state))
        {
            Name = "crash self-test",
        };
        thread.Start();
        thread.Join();
    }

    /// <summary>Null for the =access self-test (not inlined: the null reference is a real load in managed code).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string? NoString() => null;

    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;

    [LibraryImport("kernel32.dll")]
    private static partial void* VirtualAlloc(void* address, nuint size, uint type, uint protect);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool VirtualProtect(void* address, nuint size, uint protect, out uint oldProtect);

    [LibraryImport("kernel32.dll")]
    private static partial nint AddVectoredExceptionHandler(uint first, void* handler);

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(void* address, MemoryBasicInformation* buffer, nuint length);

    [LibraryImport("ntdll.dll")]
    private static partial void RtlGetUnloadEventTraceEx(uint** elementSize, uint** elementCount, void*** eventTrace);

    [LibraryImport("kernel32.dll")]
    private static partial uint K32GetMappedFileNameW(nint process, void* address, char* name, uint size);

    [LibraryImport("kernel32.dll")]
    private static partial nint OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint threadId);

    [LibraryImport("kernel32.dll")]
    private static partial int GetThreadDescription(nint thread, out char* description);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(void* memory);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetErrorMode(uint mode);

    [LibraryImport("kernel32.dll")]
    private static partial void RtlMoveMemory(void* destination, void* source, nuint length);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReadProcessMemory(nint process, void* address, void* buffer, nuint size, out nuint read);

    [LibraryImport("kernel32.dll")]
    private static partial nint HeapCreate(uint options, nuint initialSize, nuint maximumSize);

    [LibraryImport("kernel32.dll")]
    private static partial void* HeapAlloc(nint heap, uint flags, nuint bytes);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HeapFree(nint heap, uint flags, void* block);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HeapDestroy(nint heap);
}
