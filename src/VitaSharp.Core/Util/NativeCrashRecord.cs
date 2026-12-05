using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;

namespace VitaSharp.Core.Util;

/// <summary>
/// Linux, Android and macOS: a SIGSEGV, SIGILL or SIGBUS in native code (the JIT's generated code above all) ends the
/// process with nothing of ours in the log, since a signal handler cannot enter the runtime. This installs a handler
/// written in machine code (async-signal-safe: no allocation, no lock, no call but the kernel's) in front of the
/// runtime's, for those three signals. It writes a record into one page of a file mapped MAP_SHARED in the log folder
/// (<see cref="FileName"/>), which the kernel keeps when the process dies: the signal, the host pc, the fault address,
/// two registers (ARM64: x16, the target of a <c>br</c>, and x30, the return address; x86-64: rsp and rbp), the thread
/// (id and name), and, when the pc is in the code arena, its offset there, the guest block whose code holds it (from a
/// table of the arena's 256-byte granules, <see cref="RegisterBlock"/>) and the guest R15/Thumb of the state (x19 on
/// ARM64, rbx on x86-64). Then it calls the previous handler (the .NET runtime's, Android's debuggerd behind it), so a
/// managed null reference still becomes an exception and the system crash report still runs.
/// <para>The record's state: a fault in the code arena is fatal at once (the runtime never resumes one; Mono's handler
/// aborts without returning); any other one is "pending" until the previous handler returns: the pc unchanged means the
/// fault runs again and kills the process (fatal), a changed pc means the runtime took it (the record is cleared).
/// The next start (<see cref="Open"/>) turns a fatal record into a FATAL line ("previous session crashed: ...") and keeps
/// it for the F8 capture (context.txt, report.txt "Previous session"); a pending record of a session that did not exit
/// cleanly is a WARN line. An orderly exit clears the record (<see cref="MarkCleanExit"/>).</para>
/// Every host, Windows included: the file also says that the session runs, until its orderly exit, and keeps its last log
/// lines and its host fault data aborts (<see cref="HostFaultLedger"/>). A session that died with no handler run (a fast
/// fail, 0xC0000409; a kill) is reported by the next start. Windows installs no handler here: its crash line is
/// <see cref="NativeCrashLog"/>'s, written by the crashing process.
/// docs/notes/debug-mode.md says what the line holds.
/// </summary>
public static unsafe partial class NativeCrashRecord
{
    /// <summary>The record file, next to the log.</summary>
    public const string FileName = "native-crash.bin";

    /// <summary>The record page (the file's size).</summary>
    public const int PageBytes = 4096;

    // the record page: header written at the start of the session, the rest by the signal handler
    internal const int OffMagic = 0, OffVersion = 4, OffState = 8, OffSignal = 12, OffPc = 16, OffAddress = 24,
        OffReg1 = 32, OffReg2 = 40, OffArenaOffset = 48, OffStatePointer = 56, OffGuestR15 = 64, OffGuestThumb = 68,
        OffBlockKey = 72, OffBlockOffset = 76, OffThreadId = 80, OffArch = 84, OffThreadName = 88, OffPid = 104,
        OffOs = 108, OffStartMs = 112, OffInArena = 120;

    // the crashing block's guest code: its length and hash at compile time (the block table's 4th word), how many of
    // its bytes the handler read back (process_vm_readv of its own pid, Linux/Android: a bad address is an error, not a
    // second fault), the two iovecs of that call, and the bytes
    internal const int OffGuestCode = 124, OffGuestCodeRead = 128, OffIovLocal = 192, OffIovRemote = 208,
        OffGuestBytes = 1024, GuestBytesMax = 2048;

    /// <summary>The guest r0-r14 of the state (in the code arena, the state register valid: else zero), and whether
    /// the handler already wrote its stderr line (<see cref="s_lineFields"/>).</summary>
    internal const int OffGuestRegisters = 132, GuestRegisterCount = 15, OffLineWritten = 224;

    /// <summary>1 while the session runs, 0 once it exited in order (<see cref="MarkCleanExit"/>).</summary>
    internal const int OffRunning = 228;

    /// <summary>The log ring after the record page: [0] lines written (uint), then <see cref="RingSlots"/> slots of
    /// <see cref="RingSlotBytes"/> (a ushort length and the line's UTF-8, cut to fit) from <see cref="RingSlotsOffset"/>.</summary>
    internal const int RingSlots = 64, RingSlotBytes = 128, RingSlotsOffset = 64, RingBytes = 2 * PageBytes + 64;

    /// <summary>The host fault ledger (<see cref="HostFaultLedger"/>), after the log ring.</summary>
    internal const int LedgerOffset = PageBytes + RingBytes;

    /// <summary>The record file's size: the record page, the log ring and the host fault ledger.</summary>
    public const int FileBytes = LedgerOffset + HostFaultLedger.Bytes;

    /// <summary>How many emulators running at once on one log folder have a record.</summary>
    private const int MaxSessions = 4;

    internal const uint RecordMagic = 0x52435356; // "VSCR"
    internal const uint RecordVersion = 1;
    internal const uint StateEmpty = 0, StatePending = 1, StateFatal = 2;
    internal const uint ArchArm64 = 1, ArchX64 = 2;
    internal const uint OsLinux = 1, OsAndroid = 2, OsMac = 3, OsWindows = 4;

    // the handler's data block: the code arena, the block table, libc's signal (macOS), the previous actions
    // (Linux kernel sigaction layout: handler, flags, restorer, mask) by signal number, a zeroed SIG_DFL action
    internal const int DataArenaLo = 0, DataArenaHi = 8, DataTable = 16, DataSignalFn = 24, DataDefaultAction = 32,
        DataOld = 64;

    // macOS: libc's write and mach_vm_read_overwrite with the task port (mach_task_self()); all: the hex digits and
    // the stderr line's template (LineTemplate), filled in place by the handler
    internal const int DataWriteFn = DataOld + 32 * 32, DataMachReadFn = DataWriteFn + 8, DataMachTask = DataWriteFn + 16,
        DataHexDigits = DataWriteFn + 32, DataLine = DataHexDigits + 16, DataLineMax = 1024, DataSize = DataLine + DataLineMax;

    /// <summary>The block table's granule: one 16-byte entry (start offset, size, guest pc | thumb) per 256 bytes.</summary>
    internal const int GranuleShift = 8;

    private const ulong SaSiginfo = 4, SaOnstack = 0x0800_0000, SaRestorer = 0x0400_0000;
    private const int MacSaSiginfo = 0x40, MacSaOnstack = 0x1;

    private static MemoryMappedFile? s_file;
    private static MemoryMappedViewAccessor? s_view;
    private static byte* s_page;
    private static byte* s_data;
    private static byte* s_table;
    private static long s_tableEntries;
    private static ulong s_arenaLo;
    private static ulong s_arenaHi;

    /// <summary>The handler is installed (Linux, Android, macOS; x86-64 or ARM64).</summary>
    public static bool Installed { get; private set; }

    /// <summary>How the previous session ended, as read at this start (null: in order).</summary>
    public static string? PreviousSession { get; private set; }

    private static readonly List<string> s_previousSessionLines = [];

    /// <summary><see cref="PreviousSession"/>, then its last log lines and host faults, for the F8 capture.</summary>
    public static IReadOnlyList<string> PreviousSessionLines => s_previousSessionLines;

    /// <summary>The signals recorded: SIGILL, SIGBUS, SIGSEGV.</summary>
    internal static int[] Signals => OperatingSystem.IsMacOS() ? [4, 10, 11] : [4, 7, 11];

    /// <summary>
    /// At the start of a session, once the log is open: reports the previous session that left its record in
    /// <paramref name="logDir"/> without exiting in order, maps the file for this one and installs the signal handlers.
    /// Returns the previous session's line (also logged), or null. Windows: the file only, no handler (its crash log is
    /// <see cref="NativeCrashLog"/>).
    /// </summary>
    public static string? Open(string logDir)
    {
        if (s_page != null)
        {
            MarkRunning(); // Android: another session in the same process
            return null;
        }

        Architecture arch = RuntimeInformation.ProcessArchitecture;
        if (arch is not (Architecture.Arm64 or Architecture.X64))
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(logDir);
            FileStream? file = TakeFile(logDir);
            if (file == null)
            {
                return null;
            }

            Map(file, arch);
            Installed = !OperatingSystem.IsWindows() && InstallHandlers(arch);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            Log.Warn($"native crash record not installed: {e.Message}");
        }

        return PreviousSession;
    }

    /// <summary>The record file of the emulator number <paramref name="slot"/> of those running at once on the folder.</summary>
    private static string PathOf(string logDir, int slot)
    {
        return Path.Combine(logDir, slot == 0 ? FileName : $"{Path.GetFileNameWithoutExtension(FileName)}-{slot + 1}{Path.GetExtension(FileName)}");
    }

    /// <summary>
    /// The first record file no running emulator holds. Every file not held belongs to a session that ended: its end is
    /// reported, and the files this session does not take are deleted.
    /// </summary>
    internal static FileStream? TakeFile(string logDir)
    {
        FileStream? taken = null;
        for (int slot = 0; slot < MaxSessions; slot++)
        {
            string path = PathOf(logDir, slot);
            if (taken != null && !File.Exists(path))
            {
                continue;
            }

            FileStream? stream = Hold(path);
            if (stream == null)
            {
                continue;
            }

            ReportPrevious(stream);
            if (taken == null)
            {
                taken = stream;
            }
            else
            {
                stream.Dispose();
                File.Delete(path);
            }
        }

        return taken;
    }

    /// <summary>Opens a record file for this process alone until it ends, in any way (null: a running emulator has it).
    /// Windows refuses a second writer; elsewhere the lock is the flock of a file .NET does not share.</summary>
    private static FileStream? Hold(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static void Map(FileStream stream, Architecture arch)
    {
        stream.SetLength(FileBytes);
        s_file = MemoryMappedFile.CreateFromFile(stream, null, FileBytes, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        s_view = s_file.CreateViewAccessor(0, FileBytes, MemoryMappedFileAccess.ReadWrite);
        byte* page = null;
        s_view.SafeMemoryMappedViewHandle.AcquirePointer(ref page);
        page += s_view.PointerOffset;
        s_page = page;
        new Span<byte>(page + PageBytes, FileBytes - PageBytes).Clear();
        WriteHeader(page, arch == Architecture.Arm64 ? ArchArm64 : ArchX64);
        MarkRunning();
        // the log's lines and the host faults from here on also go to the file (kept by the system if the process dies)
        HostFaultLedger.Use(page + LedgerOffset);
        Log.NativeRing = page + PageBytes;
    }

    private static void WriteHeader(byte* page, uint arch)
    {
        new Span<byte>(page, PageBytes).Clear();
        *(uint*)(page + OffVersion) = RecordVersion;
        *(uint*)(page + OffArch) = arch;
        *(uint*)(page + OffOs) = HostOs;
        *(uint*)(page + OffPid) = (uint)Environment.ProcessId;
        System.Text.Encoding.UTF8.TryGetBytes(HostProcessMitigations.Line(), new Span<byte>(page + OffMitigations, MitigationsBytes), out _);
        *(uint*)(page + OffMagic) = RecordMagic;
    }

    /// <summary>The session runs from now on: a file found in this state was left by a process that died.</summary>
    private static void MarkRunning()
    {
        *(long*)(s_page + OffStartMs) = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Volatile.Write(ref *(uint*)(s_page + OffRunning), 1);
    }

    /// <summary>Logs how the session of a record file ended (nothing when it exited in order) and keeps it for the F8
    /// capture; the file is left for the caller to overwrite.</summary>
    private static void ReportPrevious(FileStream stream)
    {
        byte[] bytes = new byte[Math.Min(stream.Length, FileBytes)];
        stream.ReadExactly(bytes);
        List<string> lines = PreviousSessionReport(bytes, out bool fatal);
        if (lines.Count == 0)
        {
            return;
        }

        string details = string.Join(Environment.NewLine, lines.Skip(1));
        if (fatal)
        {
            Log.Error("FATAL " + lines[0]);
            Log.Error("FATAL " + details);
        }
        else
        {
            Log.Warn(lines[0]);
            Log.Warn(details);
        }

        Log.Flush();
        PreviousSession ??= lines[0];
        s_previousSessionLines.AddRange(lines);
    }

    /// <summary>
    /// How the session of a record file ended: a recorded crash, or an end without "Process exit" that no handler saw,
    /// then its last log lines and its host fault data aborts. Empty when it exited in order.
    /// </summary>
    internal static List<string> PreviousSessionReport(byte[] file, out bool fatal)
    {
        fatal = false;
        string? line = null;
        if (TryParse(file, out CrashRecord record))
        {
            fatal = record.State == StateFatal;
            line = PreviousSessionLine(record);
        }
        else if (file.Length >= PageBytes && U32(file, OffMagic) == RecordMagic && U32(file, OffVersion) == RecordVersion && U32(file, OffRunning) != 0)
        {
            line = "previous session ended without \"Process exit\" and without a crash record: a fast fail (0xC0000409), an unhandled exception, "
                + $"a kill or the computer going off ({SessionName(U32(file, OffPid), U32(file, OffOs), (long)U64(file, OffStartMs))})";
        }

        if (line == null)
        {
            return [];
        }

        string lastLines = NativeCrashLog.FormatRecentLines(RingLines(file, NativeCrashLog.RecentLinesReported), "previous session's last log lines");
        List<string> lines = [line, .. EndLines(file).Select(end => "previous session's " + end), .. lastLines.Split(Environment.NewLine)];
        if (file.Length >= FileBytes)
        {
            List<string> faults = HostFaultLedger.Lines(file.AsSpan(LedgerOffset, HostFaultLedger.Bytes));
            lines.Add("previous session's " + faults[0]);
            lines.AddRange(faults.Skip(1));
        }

        return lines;
    }

    private static string SessionName(uint pid, uint os, long startMs)
    {
        string started = DateTimeOffset.FromUnixTimeMilliseconds(startMs).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        return $"pid {pid}, {OsName(os)}, started {started}";
    }

    private static Capture.CapturePrivacy? s_privacy;

    /// <summary>A log line as the record keeps it: one naming the user, their home folder or their computer gets the F8
    /// capture's placeholders before the slot cuts it; any other is returned as it is, with no allocation.</summary>
    internal static string WithoutPersonalNames(string line)
    {
        Capture.CapturePrivacy privacy = s_privacy ??= Capture.CapturePrivacy.ForThisComputer(null);
        return privacy.NamesThisComputer(line) ? privacy.Redact(line) : line;
    }

    /// <summary>A record read back from the page.</summary>
    public readonly record struct CrashRecord(uint State, int Signal, ulong Pc, ulong Address, ulong Reg1, ulong Reg2,
        bool InArena, ulong ArenaOffset, ulong StatePointer, uint GuestR15, uint GuestThumb, uint BlockKey,
        uint BlockOffset, uint ThreadId, string ThreadName, uint Arch, uint Os, uint Pid, long StartMs,
        uint GuestCode = 0, uint GuestCodeNow = 0, uint[]? GuestRegisters = null);

    /// <summary>
    /// The previous session's last log lines from its record file (oldest first, at most <paramref name="max"/>): the
    /// ring after the record page (<see cref="AppendRingLine"/>). Empty when the file has no ring.
    /// </summary>
    public static string[] RingLines(ReadOnlySpan<byte> file, int max)
    {
        if (file.Length < PageBytes + RingBytes)
        {
            return [];
        }

        ReadOnlySpan<byte> ring = file.Slice(PageBytes, RingBytes);
        uint written = U32(ring, 0);
        int count = (int)Math.Min(Math.Min(written, (uint)RingSlots), (uint)max);
        string[] lines = new string[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> slot = ring.Slice(RingSlotsOffset + (int)((written - (uint)count + (uint)i) % RingSlots) * RingSlotBytes, RingSlotBytes);
            int length = Math.Min((int)System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(slot), RingSlotBytes - 2);
            lines[i] = System.Text.Encoding.UTF8.GetString(slot.Slice(2, length));
        }

        return lines;
    }

    /// <summary>
    /// A log line into the ring (<see cref="Log.NativeRing"/>, called under the log's lock): its UTF-8, cut to the
    /// slot, then the count (a crash between the two leaves the older line in that slot). No allocation.
    /// </summary>
    internal static void AppendRingLine(byte* ring, string line)
    {
        uint written = *(uint*)ring;
        byte* slot = ring + RingSlotsOffset + (int)(written % RingSlots) * RingSlotBytes;
        System.Text.Unicode.Utf8.FromUtf16(line, new Span<byte>(slot + 2, RingSlotBytes - 2), out _, out int length, replaceInvalidSequences: true, isFinalBlock: true);
        *(ushort*)slot = (ushort)length;
        Volatile.Write(ref *(uint*)ring, written + 1);
    }

    /// <summary>Reads a record page (false: not one, or empty).</summary>
    public static bool TryParse(ReadOnlySpan<byte> page, out CrashRecord record)
    {
        record = default;
        if (page.Length < 128 || U32(page, OffMagic) != RecordMagic || U32(page, OffVersion) != RecordVersion)
        {
            return false;
        }

        uint state = U32(page, OffState);
        if (state is not (StatePending or StateFatal))
        {
            return false;
        }

        ReadOnlySpan<byte> name = page.Slice(OffThreadName, 16);
        int end = name.IndexOf((byte)0);
        string threadName = System.Text.Encoding.UTF8.GetString(end >= 0 ? name[..end] : name);
        record = new CrashRecord(state, (int)U32(page, OffSignal), U64(page, OffPc), U64(page, OffAddress),
            U64(page, OffReg1), U64(page, OffReg2), U32(page, OffInArena) != 0, U64(page, OffArenaOffset),
            U64(page, OffStatePointer), U32(page, OffGuestR15), U32(page, OffGuestThumb), U32(page, OffBlockKey),
            U32(page, OffBlockOffset), U32(page, OffThreadId), threadName, U32(page, OffArch), U32(page, OffOs),
            U32(page, OffPid), (long)U64(page, OffStartMs), U32(page, OffGuestCode), GuestCodeReadBack(page),
            GuestRegistersOf(page));
        return true;
    }

    /// <summary>The guest r0-r14 the handler copied from the state (null: a fault outside the arena or no valid state).</summary>
    private static uint[]? GuestRegistersOf(ReadOnlySpan<byte> page)
    {
        ulong state = U64(page, OffStatePointer);
        if (U32(page, OffInArena) == 0 || state == 0 || (state & 7) != 0)
        {
            return null;
        }

        uint[] registers = new uint[GuestRegisterCount];
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            registers[i] = U32(page, OffGuestRegisters + i * 4);
        }

        return registers;
    }

    /// <summary>", guest r0=0x.. ... r12=0x.. sp=0x.. lr=0x..": the guest r0-r14 of the state, in both crash lines.</summary>
    public static string FormatGuestRegisters(ReadOnlySpan<uint> guest)
    {
        var sb = new System.Text.StringBuilder(", guest");
        for (int i = 0; i < 13; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $" r{i}=0x{guest[i]:X}");
        }

        sb.Append(CultureInfo.InvariantCulture, $" sp=0x{guest[13]:X8} lr=0x{guest[14]:X8}");
        return sb.ToString();
    }

    /// <summary>The guest code word of the bytes the handler read back at the crash (0: none, or not all of them).</summary>
    private static uint GuestCodeReadBack(ReadOnlySpan<byte> page)
    {
        int length = GuestCodeLength(U32(page, OffGuestCode));
        uint read = U32(page, OffGuestCodeRead);
        if (length == 0 || read != (uint)length || length > GuestBytesMax || page.Length < OffGuestBytes + length)
        {
            return 0;
        }

        return GuestCodeOf(page.Slice(OffGuestBytes, length));
    }

    private static uint U32(ReadOnlySpan<byte> page, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(page[offset..]);

    private static ulong U64(ReadOnlySpan<byte> page, int offset) => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(page[offset..]);

    /// <summary>The next session's line for a record: "previous session crashed: ..." (fatal) or "previous session
    /// ended without a clean exit; its last native fault ..." (pending).</summary>
    public static string? PreviousSessionLine(in CrashRecord record)
    {
        string session = SessionName(record.Pid, record.Os, record.StartMs);
        return record.State switch
        {
            StateFatal => $"previous session crashed: {FormatLine(record)} ({session})",
            StatePending => $"previous session ended without a clean exit; its last native fault, which the runtime may have handled (a managed null reference): {FormatLine(record)} ({session})",
            _ => null,
        };
    }

    /// <summary>The crash itself, in the words of <see cref="NativeCrashLog.FormatLine"/>.</summary>
    public static string FormatLine(in CrashRecord record)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"native exception {SignalName(record.Signal, record.Os)} ({DescribeSignal(record.Signal, record.Os)}) at 0x{record.Pc:X}");
        if (record.InArena)
        {
            sb.Append(' ').Append(FormatGenerated(record.ArenaOffset, record.BlockKey, record.BlockOffset));
        }
        else
        {
            sb.Append(" (outside the generated code)");
        }

        string thread = record.ThreadName.Length > 0 ? $"thread {record.ThreadId} '{record.ThreadName}'" : $"thread {record.ThreadId}";
        sb.Append(" on ").Append(thread);
        (string reg1, string reg2) = record.Arch == ArchArm64 ? ("x16", "x30") : ("rsp", "rbp");
        sb.Append(CultureInfo.InvariantCulture, $": address 0x{record.Address:X}, {reg1}=0x{record.Reg1:X} {reg2}=0x{record.Reg2:X}");
        if (record.InArena)
        {
            string stateReg = record.Arch == ArchArm64 ? "x19" : "rbx";
            sb.Append(FormatGuestState(record.GuestR15, record.GuestThumb, stateReg, record.StatePointer));
            if (record.GuestRegisters is { Length: GuestRegisterCount } guest)
            {
                sb.Append(FormatGuestRegisters(guest));
            }

            // the guest code read back by the handler (process_vm_readv on Linux/Android, mach_vm_read_overwrite on
            // macOS); none read: clean or dirty is not known
            sb.Append(record.GuestCode != 0 && record.GuestCodeNow != 0 ? FormatBlockCode(record.GuestCode, record.GuestCodeNow) : BlockUnknown);
        }

        return sb.ToString();
    }

    private static string OsName(uint os) => os switch
    {
        OsAndroid => "Android",
        OsMac => "macOS",
        OsWindows => "Windows",
        _ => "Linux",
    };

    /// <summary>The signal's name (SIGBUS is 7 on Linux, 10 on macOS).</summary>
    public static string SignalName(int signal, uint os) => (signal, os == OsMac) switch
    {
        (4, _) => "SIGILL",
        (5, _) => "SIGTRAP",
        (6, _) => "SIGABRT",
        (7, false) => "SIGBUS",
        (10, true) => "SIGBUS",
        (8, _) => "SIGFPE",
        (9, _) => "SIGKILL",
        (11, _) => "SIGSEGV",
        (15, _) => "SIGTERM",
        _ => $"signal {signal}",
    };

    private static string DescribeSignal(int signal, uint os) => SignalName(signal, os) switch
    {
        "SIGILL" => "illegal instruction",
        "SIGBUS" => "bus error",
        "SIGSEGV" => "segmentation fault",
        "SIGTRAP" => "trap",
        "SIGFPE" => "arithmetic exception",
        _ => "signal",
    };

    /// <summary>An orderly exit: the next start has nothing to report, the record of a handled fault included.</summary>
    public static void MarkCleanExit()
    {
        if (s_page != null)
        {
            Volatile.Write(ref *(uint*)(s_page + OffState), StateEmpty);
            Volatile.Write(ref *(uint*)(s_page + OffRunning), 0);
            s_view?.Flush();
        }
    }

    /// <summary>The code arena (the native runtime, once it exists): faults there name their guest block.</summary>
    public static void SetCodeArena(ulong execBase, long size)
    {
        // Windows: no signal handler, but NativeCrashLog's reporter names the block from the same table
        if (s_data == null && !NativeCrashLog.Installed)
        {
            return;
        }

        if (s_table == null)
        {
            s_tableEntries = size >> GranuleShift;
            s_table = (byte*)NativeMemory.AllocZeroed((nuint)(s_tableEntries * 16));
        }

        s_arenaHi = execBase + (ulong)size;
        s_arenaLo = execBase;
        if (s_data != null)
        {
            *(ulong*)(s_data + DataArenaHi) = execBase + (ulong)size;
            *(ulong*)(s_data + DataArenaLo) = execBase;
            Volatile.Write(ref *(ulong*)(s_data + DataTable), (ulong)s_table);
        }
    }

    /// <summary>
    /// Where a host pc is in the code arena, for a reporter running in managed code (Windows'
    /// <see cref="NativeCrashLog"/>, whose crashing thread waits for it): false when the pc is outside the arena or no
    /// arena exists; otherwise its offset and the block whose code holds it (key <see cref="uint.MaxValue"/>: none).
    /// </summary>
    public static bool Locate(ulong pc, out ulong arenaOffset, out uint blockKey, out uint blockStart, out uint guestCode)
    {
        arenaOffset = 0;
        blockKey = uint.MaxValue;
        blockStart = 0;
        guestCode = 0;
        ulong lo = s_arenaLo;
        if (lo == 0 || pc < lo || pc >= s_arenaHi)
        {
            return false;
        }

        arenaOffset = pc - lo;
        uint* entry = s_table != null ? FindEntry(s_table, s_tableEntries, arenaOffset) : null;
        if (entry != null)
        {
            blockKey = entry[2];
            blockStart = entry[0];
            guestCode = entry[3];
        }

        return true;
    }

    /// <summary>"(generated code +0x..., guest block 0x... thumb +0x...)" for a pc in the code arena: the words of both
    /// crash lines (<see cref="FormatLine(in CrashRecord)"/>, <see cref="NativeCrashLog.FormatLine"/>).</summary>
    public static string FormatGenerated(ulong arenaOffset, uint blockKey, uint blockStart)
    {
        if (blockKey == uint.MaxValue)
        {
            return string.Create(CultureInfo.InvariantCulture, $"(generated code +0x{arenaOffset:X}, guest block unknown)");
        }

        bool thumb = (blockKey & 1) != 0;
        return string.Create(CultureInfo.InvariantCulture, $"(generated code +0x{arenaOffset:X}, guest block 0x{blockKey & ~1u:X8} {(thumb ? "thumb" : "arm")} +0x{arenaOffset - blockStart:X})");
    }

    /// <summary>", guest R15=0x... thumb (state rbx=0x...)": the guest pc last written to the state the generated code
    /// runs on (the block entered last, or a later one of a chain).</summary>
    public static string FormatGuestState(uint guestR15, uint guestThumb, string stateRegister, ulong statePointer) =>
        string.Create(CultureInfo.InvariantCulture, $", guest R15=0x{guestR15:X8} {(guestThumb != 0 ? "thumb" : "arm")} (state {stateRegister}=0x{statePointer:X})");

    /// <summary>A block's code (the arena offset and size), its guest pc and <paramref name="guestCode"/> (the guest
    /// bytes it was translated from, <see cref="Block.GuestCode"/>; 0: unknown): written
    /// into every granule it covers (callers serialize: the native runtime's block registry lock).</summary>
    public static void RegisterBlock(ulong arenaOffset, int size, uint guestPc, bool thumb, uint guestCode = 0)
    {
        if (s_table == null || size <= 0)
        {
            return;
        }

        WriteEntries(s_table, s_tableEntries, arenaOffset, size, (guestPc & ~1u) | (thumb ? 1u : 0u), guestCode);
    }

    /// <summary>
    /// The guest code a block was translated from (<see cref="Block.GuestCode"/>), the 4th word of its table entries:
    /// the length in bytes (low 16 bits) and a 16-bit fold of the FNV-1a 32 of those bytes in memory order (high 16
    /// bits), hashed by the decoder from the halfwords it read (<see cref="HashHalfword"/>, <see cref="PackGuestCode"/>):
    /// not from <see cref="DecodedInst.Raw"/>, which a Thumb VFP/NEON instruction rewrites into its ARM form. A crash
    /// reporter hashes the bytes in memory at the crash the same way (<see cref="GuestCodeOf"/>): another value is guest
    /// code changed without the block being invalidated (Box64's "dirty" block, src/libtools/signals.c). 0: unknown.
    /// </summary>
    public const uint GuestHashSeed = 0x811C9DC5;

    /// <summary>Folds a halfword of guest code (its low byte first, as in memory) into a guest code hash.</summary>
    public static uint HashHalfword(uint hash, uint halfword)
    {
        hash = (hash ^ (halfword & 0xFF)) * FnvPrime;
        return (hash ^ ((halfword >> 8) & 0xFF)) * FnvPrime;
    }

    /// <summary>The guest code word of <paramref name="length"/> bytes hashed to <paramref name="hash"/> (0: none).</summary>
    public static uint PackGuestCode(uint hash, int length) =>
        length <= 0 ? 0 : (((hash >> 16) ^ (hash & 0xFFFF)) << 16) | (uint)Math.Min(length, 0xFFFF);

    /// <summary>The guest code word (<see cref="GuestHashSeed"/>) of bytes as they are in memory.</summary>
    public static uint GuestCodeOf(ReadOnlySpan<byte> bytes)
    {
        uint hash = GuestHashSeed;
        foreach (byte value in bytes)
        {
            hash = (hash ^ value) * FnvPrime;
        }

        return PackGuestCode(hash, bytes.Length);
    }

    /// <summary>The words of a crash whose block's guest code could not be compared with memory.</summary>
    public const string BlockUnknown = ", block unknown (guest code not compared)";

    /// <summary>The length in bytes a guest code value covers.</summary>
    public static int GuestCodeLength(uint guestCode) => (int)(guestCode & 0xFFFF);

    /// <summary>", block clean" or ", block dirty (...)": the guest code of the block at compile time against the bytes
    /// read back at the crash (<paramref name="now"/>, <see cref="GuestCodeOf(ReadOnlySpan{byte})"/>).</summary>
    public static string FormatBlockCode(uint atCompile, uint now) => atCompile == now
        ? ", block clean"
        : string.Create(CultureInfo.InvariantCulture, $", block dirty (guest code hash 0x{atCompile >> 16:X4} at compile, 0x{now >> 16:X4} now: the guest code changed without the block being invalidated)");

    private const uint FnvPrime = 0x01000193;

    /// <summary>A block's code given back: its granules forget it.</summary>
    public static void ReleaseBlock(ulong arenaOffset, int size)
    {
        if (s_table == null || size <= 0)
        {
            return;
        }

        for (ulong g = arenaOffset >> GranuleShift; g <= (arenaOffset + (ulong)size - 1) >> GranuleShift && g < (ulong)s_tableEntries; g++)
        {
            uint* entry = (uint*)(s_table + g * 16);
            if (entry[0] == (uint)arenaOffset)
            {
                entry[1] = 0;
            }
        }
    }

    /// <summary>Fills the granule entries of a block (start offset, size, key, guest code), the size last.</summary>
    internal static void WriteEntries(byte* table, long entries, ulong arenaOffset, int size, uint key, uint guestCode = 0)
    {
        for (ulong g = arenaOffset >> GranuleShift; g <= (arenaOffset + (ulong)size - 1) >> GranuleShift && g < (ulong)entries; g++)
        {
            uint* entry = (uint*)(table + g * 16);
            entry[1] = 0;
            entry[0] = (uint)arenaOffset;
            entry[2] = key;
            entry[3] = guestCode;
            Volatile.Write(ref entry[1], (uint)size);
        }
    }

    /// <summary>The handler's lookup, in C# (the tests, and Windows' reporter through <see cref="Locate"/>): the key and start of the block holding <paramref name="offset"/>,
    /// from its granule's entry or the one before (null: unknown).</summary>
    internal static (uint Key, uint Start)? Lookup(byte* table, long entries, ulong offset)
    {
        uint* entry = FindEntry(table, entries, offset);
        return entry != null ? (entry[2], entry[0]) : null;
    }

    /// <summary>The table entry of the block holding <paramref name="offset"/> (null: unknown).</summary>
    private static uint* FindEntry(byte* table, long entries, ulong offset)
    {
        ulong g = offset >> GranuleShift;
        for (int tries = 0; tries < 2 && g < (ulong)entries; tries++)
        {
            uint* entry = (uint*)(table + g * 16);
            if (entry[1] != 0 && offset >= entry[0] && offset < (ulong)entry[0] + entry[1])
            {
                return entry;
            }

            if (g == 0)
            {
                break;
            }

            g--;
        }

        return null;
    }

    private static bool InstallHandlers(Architecture arch)
    {
        s_data = (byte*)NativeMemory.AllocZeroed(DataSize);
        CpuState* probe = CpuState.Allocate();
        uint r15 = (uint)((byte*)&probe->R[15] - (byte*)probe);
        uint thumb = (uint)((byte*)&probe->Thumb - (byte*)probe);
        uint memBase = (uint)((byte*)&probe->MemBase - (byte*)probe);
        CpuState.Free(probe);
        bool mac = OperatingSystem.IsMacOS();
        if (mac)
        {
            nint libSystem = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
            *(ulong*)(s_data + DataSignalFn) = (ulong)NativeLibrary.GetExport(libSystem, "signal");
            *(ulong*)(s_data + DataWriteFn) = (ulong)NativeLibrary.GetExport(libSystem, "write");
            // mach_task_self() is the global mach_task_self_ (the task's port name, fixed for the process)
            if (NativeLibrary.TryGetExport(libSystem, "mach_vm_read_overwrite", out nint machRead)
                && NativeLibrary.TryGetExport(libSystem, "mach_task_self_", out nint taskSelf))
            {
                *(uint*)(s_data + DataMachTask) = *(uint*)taskSelf;
                *(ulong*)(s_data + DataMachReadFn) = (ulong)machRead;
            }
        }

        WriteLineTemplate(s_data);

        var layout = SignalFrameLayout.For(arch, mac);
        byte* code = PlaceCode(arch, rip => arch == Architecture.Arm64
            ? EmitHandlerArm64(layout, (ulong)s_page, (ulong)s_data, r15, thumb, linuxSyscalls: !mac, memBase)
            : EmitHandlerX64(rip, layout, (ulong)s_page, (ulong)s_data, r15, thumb, linuxSyscalls: !mac, memBase));
        if (code == null)
        {
            Log.Warn("native crash record not installed: no executable page for the handler");
            return false;
        }

        int installed = 0;
        foreach (int signal in Signals)
        {
            if (mac ? InstallMac(signal, code) : InstallLinux(signal, code, arch == Architecture.X64, s_data))
            {
                installed++;
            }
        }

        if (installed > 0)
        {
            Log.Info($"Native crash record: {installed} signal handlers (SIGSEGV/SIGILL/SIGBUS) in front of the runtime's, record in {FileName}");
        }

        return installed > 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MacSigaction
    {
        public ulong Handler;
        public uint Mask;
        public int Flags;
    }

    /// <summary>
    /// Puts the handler in front of <paramref name="signal"/>'s current action and keeps that action in the data block
    /// (the one the handler chains to). SIGSEGV with the data aborts' handler already installed
    /// (<see cref="HostFaultSignals"/>): behind it instead, so a data abort it resumes never reaches the record (in front,
    /// one resumed at the same pc, the page made read/write again, would stay a fatal crash). The previous action goes
    /// into <paramref name="data"/>, the handler's data block. The tests call it with a table in place of the kernel's
    /// actions and a data block of their own, never the installed handler's (the test host has one: TestHostCrashLog).
    /// </summary>
    internal static bool InstallLinux(int signal, byte* code, bool x64, byte* data)
    {
        if (signal == KernelSignalActions.Sigsegv && HostFaultSignals.InsertBehind((ulong)code, out KernelSigaction behind))
        {
            WritePrevious(data, signal, behind);
            return true;
        }

        if (!KernelSignalActions.Get(signal, out KernelSigaction old))
        {
            return false;
        }

        ulong restorer = old.Restorer;
        ulong restorerFlag = old.Flags & SaRestorer;
        if (x64 && restorerFlag == 0)
        {
            // x86-64 returns from a handler through its restorer: reuse one the runtime's libc installed
            foreach (int other in Signals)
            {
                if (KernelSignalActions.Get(other, out KernelSigaction any) && (any.Flags & SaRestorer) != 0)
                {
                    restorer = any.Restorer;
                    restorerFlag = SaRestorer;
                    break;
                }
            }

            if (restorerFlag == 0)
            {
                return false;
            }
        }

        WritePrevious(data, signal, old);
        KernelSigaction action = new()
        {
            Handler = (ulong)code,
            Flags = SaSiginfo | SaOnstack | restorerFlag,
            Restorer = restorer,
            Mask = 0,
        };
        return KernelSignalActions.Set(signal, action);
    }

    /// <summary>The action the handler chains to for <paramref name="signal"/> (the handler address last).</summary>
    private static void WritePrevious(byte* data, int signal, in KernelSigaction previous)
    {
        byte* slot = data + DataOld + signal * 32;
        *(ulong*)(slot + 8) = previous.Flags;
        *(ulong*)(slot + 16) = previous.Restorer;
        *(ulong*)(slot + 24) = previous.Mask;
        Volatile.Write(ref *(ulong*)slot, previous.Handler);
    }

    private static bool InstallMac(int signal, byte* code)
    {
        MacSigaction old = default;
        if (sigaction(signal, null, &old) != 0)
        {
            return false;
        }

        byte* slot = s_data + DataOld + signal * 32;
        *(ulong*)(slot + 8) = (ulong)old.Flags;
        *(ulong*)slot = old.Handler;
        MacSigaction action = new()
        {
            Handler = (ulong)code,
            Mask = 0,
            Flags = MacSaSiginfo | MacSaOnstack,
        };
        return sigaction(signal, &action, null) == 0;
    }

    /// <summary>One page of machine code of its own (mmap read/write, then read/execute): the handler exists before
    /// the native runtime and its arena, and also when the native backend is off.</summary>
    private static byte* PlaceCode(Architecture arch, Func<ulong, byte[]> assemble)
    {
        const int ProtRead = 1, ProtWrite = 2, ProtExec = 4;
        int flags = OperatingSystem.IsMacOS() ? 0x1002 : 0x22; // MAP_PRIVATE | MAP_ANON(YMOUS)
        void* page = mmap(null, PageBytes, ProtRead | ProtWrite, flags, -1, 0);
        if (page == (void*)-1 || page == null)
        {
            return null;
        }

        byte[] code = assemble((ulong)page);
        if (code.Length > PageBytes)
        {
            return null;
        }

        code.CopyTo(new Span<byte>(page, PageBytes));
        if (mprotect(page, PageBytes, ProtRead | ProtExec) != 0)
        {
            return null;
        }

        if (arch == Architecture.Arm64 && OperatingSystem.IsMacOS())
        {
            sys_icache_invalidate(page, PageBytes);
        }

        return (byte*)page;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial int sigaction(int signal, MacSigaction* action, MacSigaction* old);

    [LibraryImport("libc", SetLastError = true)]
    private static partial void* mmap(void* address, nuint length, int prot, int flags, int fd, long offset);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int mprotect(void* address, nuint length, int prot);

    [LibraryImport("libc")]
    private static partial void sys_icache_invalidate(void* start, nuint length);
}
