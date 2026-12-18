using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>
/// The address changes of the host fault handler (<see cref="HostFaultAborts"/>): each data abort it takes resumes the
/// thread at another host address, which the system can refuse by ending the process with no handler run (Windows with
/// CET, 0xC0000409). The count of the session and its last <see cref="EntryCount"/> changes are kept in the crash record
/// file (<see cref="NativeCrashRecord"/>), which outlives the process: the next start says how many there were and
/// whether the last one never went on.
/// <list type="bullet">
/// <item><see cref="Enter(CpuState*, ulong, uint, uint)"/> runs inside the exception (Windows): it only writes to this
/// memory, reserved before the handler exists. No allocation, no lock, no log.</item>
/// <item><see cref="Taken"/> runs once the thread left the generated code through the abort's exit: it completes the
/// entry (the exact guest pc) and logs the 1st, 10th, 100th... change.</item>
/// </list>
/// Linux and Android: the signal handler is machine code and only marks the state (<see cref="CpuState.AbortFault"/>);
/// <see cref="Taken"/> writes the whole entry. Hosts without host faults (macOS) have no address change to count.
/// </summary>
public static unsafe class HostFaultLedger
{
    /// <summary>How many of the last changes are kept.</summary>
    public const int EntryCount = 16;

    /// <summary>The bytes the ledger takes: the count (a long), then the entries.</summary>
    public const int Bytes = EntriesOffset + EntryCount * EntryBytes;

    /// <summary>The value of <see cref="CpuState.AbortFault"/> for a change the ledger has no entry of yet (the signal
    /// handler's).</summary>
    internal const uint NotEntered = uint.MaxValue;

    internal const int EntriesOffset = 64, EntryBytes = 64;

    // an entry: its number (from 1; written last; 0 when never used, the mark ~number while it is written: a thread takes
    // the slot with a compare-exchange and never takes it from a newer change, so a thread stalled while the ring went
    // round cannot replace the newer entry), the address, the fault status, the guest pc, whether the thread went on, the
    // host thread's id, the thread's name (UTF-8, zero padded). Readers show an entry only when its word is the number they
    // look for. Fields can still mix when a newer change takes a slot while an older thread is in the middle of writing
    // it (a sequence lock would cost more in the handler); the number of every entry stays right.
    // Note: the word is read by NativeCrashRecord (next start) with no change of format.
    internal const int OffNumber = 0, OffAddress = 4, OffStatus = 8, OffPc = 12, OffWentOn = 16, OffThreadId = 20,
        OffName = 32;

    // no initializer: a static constructor would run inside the exception
    private static byte* s_memory;

    /// <summary>The ledger goes to <paramref name="memory"/> (<see cref="Bytes"/> zeroed bytes: the mapped record file's,
    /// or a test's); returns the one used until now.</summary>
    internal static byte* Use(byte* memory)
    {
        byte* before = s_memory;
        s_memory = memory;
        return before;
    }

    /// <summary>Reserves the memory when no record file is open and runs the handler's code once (its compilation must
    /// not happen inside an exception). Called before the fault handler is installed.</summary>
    internal static void Prepare()
    {
        if (s_memory == null)
        {
            s_memory = (byte*)NativeMemory.AllocZeroed(Bytes);
        }

        byte* scratch = stackalloc byte[Bytes];
        new Span<byte>(scratch, Bytes).Clear();
        CpuState state = default;
        Enter(scratch, &state, hostPc: 0, address: 0, status: 0);
        // the next change takes the same slot: one that held an older change goes another way than an empty one. No loop
        // here: the JIT would optimise this method at once, with the methods inlined and not compiled on their own
        *(long*)scratch = EntryCount;
        Enter(scratch, &state, hostPc: 0, address: 0, status: 0);
    }

    /// <summary>The fault handler is about to resume the thread of <paramref name="state"/> at another address.</summary>
    internal static void Enter(CpuState* state, ulong hostPc, uint address, uint status)
    {
        Enter(s_memory, state, hostPc, address, status);
    }

    internal static void Enter(byte* memory, CpuState* state, ulong hostPc, uint address, uint status)
    {
        // the block's address: the instruction's is only known once its exit stored the guest pc
        bool known = NativeCrashRecord.Locate(hostPc, out _, out uint blockKey, out _, out _) && blockKey != uint.MaxValue;
        state->AbortFault = Write(memory, state, known ? blockKey & ~1u : 0, address, status, wentOn: false);
    }

    private static uint Write(byte* memory, CpuState* state, uint pc, uint address, uint status, bool wentOn)
    {
        uint number = Claim(memory);
        Fill(memory, number, state, pc, address, status, wentOn);
        return number;
    }

    /// <summary>Counts a change and takes its entry for writing (the first half of <see cref="Write"/>): the entry's
    /// number word becomes the mark ~number, unless the slot already holds a newer change (the ring went round while this
    /// thread was stalled), which keeps it.</summary>
    internal static uint Claim(byte* memory)
    {
        uint number = (uint)Interlocked.Increment(ref *(long*)memory);
        ref uint word = ref *(uint*)(EntryOf(memory, number) + OffNumber);
        while (true)
        {
            uint current = Volatile.Read(ref word);
            if (current != 0 && OrderOf(current) >= number)
            {
                return number; // a newer change has the slot: this one keeps only its count
            }

            if (Interlocked.CompareExchange(ref word, ~number, current) == current)
            {
                return number;
            }
        }
    }

    /// <summary>Writes the entry of change <paramref name="number"/> and publishes it (the second half of
    /// <see cref="Write"/>), only while the slot is still its own.</summary>
    internal static void Fill(byte* memory, uint number, CpuState* state, uint pc, uint address, uint status, bool wentOn)
    {
        byte* entry = EntryOf(memory, number);
        ref uint word = ref *(uint*)(entry + OffNumber);
        if (Volatile.Read(ref word) != ~number)
        {
            return;
        }

        *(uint*)(entry + OffAddress) = address;
        *(uint*)(entry + OffStatus) = status;
        *(uint*)(entry + OffPc) = pc;
        *(uint*)(entry + OffWentOn) = wentOn ? 1u : 0u;
        *(uint*)(entry + OffThreadId) = state->HostThreadId;
        for (int i = 0; i < CpuState.ThreadNameBytes / 8; i++)
        {
            ((ulong*)(entry + OffName))[i] = state->ThreadName[i];
        }

        // fails when a newer change took the slot meanwhile: it writes every field again before publishing
        Interlocked.CompareExchange(ref word, number, ~number);
    }

    /// <summary>The change a number word stands for: a published number, or the mark ~number of one being written
    /// (numbers stay under 2^31: two billion host faults in one session).</summary>
    private static uint OrderOf(uint word)
    {
        return (word & 0x8000_0000u) != 0 ? ~word : word;
    }

    private static byte* EntryOf(byte* memory, uint number)
    {
        return memory + EntriesOffset + (int)((number - 1) % EntryCount) * EntryBytes;
    }

    /// <summary>The thread of <paramref name="state"/> reached its data abort (<see cref="ExitReason.DataAbort"/>): when a
    /// host fault brought it here, its entry is completed and the 1st, 10th, 100th... of the session is logged.</summary>
    internal static void Taken(CpuState* state)
    {
        uint number = state->AbortFault;
        if (number == 0)
        {
            return; // a guard's or the interpreter's: no address change
        }

        state->AbortFault = 0;
        if (number == NotEntered)
        {
            number = Write(s_memory, state, state->SvcPc, state->AbortAddr, state->AbortStatus, wentOn: true);
        }
        else if (Reopen(s_memory, number))
        {
            Complete(s_memory, number, state->SvcPc);
        }

        if (IsMilestone(number))
        {
            string last = Describe(state->SvcPc, state->AbortAddr, state->AbortStatus, NameOf(new ReadOnlySpan<byte>(state->ThreadName, CpuState.ThreadNameBytes)), state->HostThreadId);
            Log.Info($"Data aborts through host faults: {number} in this session; this one: {last}");
        }
    }

    /// <summary>Takes back the published entry of change <paramref name="number"/> for writing (the first half of
    /// completing it in <see cref="Taken"/>): false when a newer change has the slot.</summary>
    internal static bool Reopen(byte* memory, uint number)
    {
        ref uint word = ref *(uint*)(EntryOf(memory, number) + OffNumber);
        return Interlocked.CompareExchange(ref word, ~number, number) == number;
    }

    /// <summary>The thread of change <paramref name="number"/> went on at guest pc <paramref name="pc"/> (the second half
    /// of completing it in <see cref="Taken"/>): written and published again only while the slot is still its own.</summary>
    internal static void Complete(byte* memory, uint number, uint pc)
    {
        byte* entry = EntryOf(memory, number);
        ref uint word = ref *(uint*)(entry + OffNumber);
        if (Volatile.Read(ref word) != ~number)
        {
            return;
        }

        *(uint*)(entry + OffPc) = pc;
        *(uint*)(entry + OffWentOn) = 1;
        Interlocked.CompareExchange(ref word, number, ~number);
    }

    /// <summary>1, 10, 100, ...</summary>
    internal static bool IsMilestone(uint number)
    {
        while (number >= 10 && number % 10 == 0)
        {
            number /= 10;
        }

        return number == 1;
    }

    /// <summary>This session's count and last changes (the F8 capture's context.txt).</summary>
    public static List<string> Lines()
    {
        return Lines(s_memory == null ? default : new ReadOnlySpan<byte>(s_memory, Bytes));
    }

    /// <summary>Whether the process ended while the thread of the last change was being resumed at its new address.</summary>
    internal static bool LastNeverWentOn(ReadOnlySpan<byte> ledger)
    {
        long total = MemoryMarshal.Read<long>(ledger);
        if (total <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> entry = ledger.Slice(EntriesOffset + (int)((total - 1) % EntryCount) * EntryBytes, EntryBytes);
        return U32(entry, OffNumber) == (uint)total && U32(entry, OffWentOn) == 0;
    }

    /// <summary>A ledger as text: the count, then its last changes, oldest first.</summary>
    internal static List<string> Lines(ReadOnlySpan<byte> ledger)
    {
        const string Title = "data aborts through host faults (the thread resumed at another address)";
        long total = ledger.IsEmpty ? 0 : MemoryMarshal.Read<long>(ledger);
        if (total <= 0)
        {
            return [Title + ": none"];
        }

        List<string> lines = [string.Create(CultureInfo.InvariantCulture, $"{Title}: {total}; the last ones, oldest first:")];
        for (long number = Math.Max(1, total - EntryCount + 1); number <= total; number++)
        {
            ReadOnlySpan<byte> entry = ledger.Slice(EntriesOffset + (int)((number - 1) % EntryCount) * EntryBytes, EntryBytes);
            if (U32(entry, OffNumber) != (uint)number)
            {
                continue; // being written
            }

            string what = Describe(U32(entry, OffPc), U32(entry, OffAddress), U32(entry, OffStatus), NameOf(entry.Slice(OffName, CpuState.ThreadNameBytes)), U32(entry, OffThreadId));
            string end = U32(entry, OffWentOn) != 0 ? "" : " (the block's pc: the thread had NOT gone on yet)";
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"  #{number} {what}{end}"));
        }

        return lines;
    }

    private static string Describe(uint pc, uint address, uint status, string thread, uint threadId)
    {
        string access = (status & DataAborts.WriteNotRead) != 0 ? "write to" : "read of";
        return string.Create(CultureInfo.InvariantCulture, $"guest pc 0x{pc:X8}, {access} 0x{address:X8}, thread '{thread}' (host thread {threadId})");
    }

    private static string NameOf(ReadOnlySpan<byte> name)
    {
        int end = name.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end >= 0 ? name[..end] : name);
    }

    private static uint U32(ReadOnlySpan<byte> entry, int offset)
    {
        return MemoryMarshal.Read<uint>(entry[offset..]);
    }
}
