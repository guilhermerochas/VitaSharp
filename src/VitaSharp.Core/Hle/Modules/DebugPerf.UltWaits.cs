using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

// The F8 capture's view of libult: its threads block inside the game's own library, so the kernel's wait graph
// (Kernel/HangCause.cs) does not know the mutex or queue they wait for. The objects are read as SceUlobjMgr's entries read
// them (DebugPerf.UlobjKernel.cs), without suspending the process: every chain is bounded.
public sealed partial class DebugPerf
{
    /// <summary>Prefix of context.txt's lines of libult's objects with waiting threads.</summary>
    internal const string UltWaitPrefix = "ult: ";

    const int UltMaxWaitLines = 32, UltMaxWaitersShown = 8, UltMaxChain = 1024;

    /// <summary>A kind of object threads wait on: the size read and where its waiting chain is.</summary>
    static readonly (byte Kind, string Name, int Size, int ChainAt)[] s_ultWaitable =
    [
        (UlobjMutex, "mutex", UlobjMutexSize, 0x34),
        (UlobjCond, "condition variable", UlobjCondSize, 0x2C),
        (UlobjSema, "semaphore", UlobjSemaSize, 0x2C),
        (UlobjRwLock, "reader/writer lock", UlobjRwLockSize, 0x2C),
        (UlobjQueue, "queue (empty)", UlobjQueueSize, 0x2C),
    ];

    /// <summary>One line per libult object of <paramref name="process"/> that threads wait on: its kind, name and address,
    /// who holds it (a mutex) and who waits. Empty for a process without libult or without waits.</summary>
    internal static List<string> UltWaitLines(Emulator process)
    {
        var lines = new List<string>();
        if (process.Hle.Modules.OfType<DebugPerf>().FirstOrDefault() is not { _ulobjStarted: true } objects)
        {
            return lines;
        }

        Span<byte> header = stackalloc byte[0x28];
        using (AddressSpace.Use(process.Space))
        {
            uint table = objects._ulobjTable + UlobjTableHeader;
            for (uint index = 0; index < objects._ulobjTableSize && lines.Count < UltMaxWaitLines; index++)
            {
                if (!GuestMemory.IsMapped(table + index * 4))
                {
                    break; // libult ended meanwhile
                }

                // bit 2: in use; the low bits 2: a synchronization object
                uint entry = GuestMemory.R32(table + index * 4);
                if ((entry & 7) != 6 || UlobjRead(process, entry & 0xFFFFFFF8, header) != 0)
                {
                    continue;
                }

                byte kind = header[0x22];
                int known = Array.FindIndex(s_ultWaitable, w => w.Kind == kind);
                if (known >= 0)
                {
                    AddUltWaits(lines, process, entry & 0xFFFFFFF8, s_ultWaitable[known]);
                }
            }
        }

        return lines;
    }

    static void AddUltWaits(List<string> lines, Emulator process, uint address, (byte Kind, string Name, int Size, int ChainAt) kind)
    {
        Span<byte> data = stackalloc byte[kind.Size];
        if (UlobjReadObject(process, address, data, kind.Kind) != 0)
        {
            return;
        }

        ReadOnlySpan<byte> name = data[..0x1C];
        int length = name.IndexOf((byte)0);
        string label = $"'{System.Text.Encoding.UTF8.GetString(length < 0 ? name : name[..length])}' 0x{address:X8}";
        List<string> waiters = UltWaiters(process, UlobjWord(data, kind.ChainAt), 0);
        if (waiters.Count > 0)
        {
            string holder = kind.Kind == UlobjMutex && UlobjWord(data, 0x30) != 0 ? $" held by {UltThread(process, UlobjWord(data, 0x28))}," : "";
            lines.Add($"{UltWaitPrefix}{kind.Name} {label}:{holder} waited by {UltWaiterText(waiters)}");
        }

        // the threads that wait to send are in the chain of the queue's data pool, with the queue they wait on
        Span<byte> pool = stackalloc byte[UlobjDataPoolSize];
        if (kind.Kind == UlobjQueue && UlobjReadObject(process, UlobjWord(data, 0x88), pool, UlobjDataPool) == 0)
        {
            waiters = UltWaiters(process, UlobjWord(pool, 0x84), address);
            if (waiters.Count > 0)
            {
                lines.Add($"{UltWaitPrefix}queue (full) {label}: waited by {UltWaiterText(waiters)}");
            }
        }
    }

    static string UltWaiterText(List<string> waiters)
    {
        string text = string.Join(", ", waiters.Take(UltMaxWaitersShown));
        return waiters.Count > UltMaxWaitersShown ? $"{text} and {waiters.Count - UltMaxWaitersShown} more" : text;
    }

    /// <summary>The threads in a waiting chain, only those on <paramref name="match"/> when it is not 0.</summary>
    static List<string> UltWaiters(Emulator process, uint head, uint match)
    {
        var waiters = new List<string>();
        Span<byte> node = stackalloc byte[12];
        Span<byte> waiter = stackalloc byte[12];
        uint address = head & 0xFFFFFFF8;
        for (int visited = 0; visited < UltMaxChain && address is not (0 or 0xFFFFFFF8) && UlobjRead(process, address, node) == 0; visited++)
        {
            // the head is no waiter
            if (visited > 0 && UlobjRead(process, UlobjWord(node, 8), waiter) == 0 && (match == 0 || UlobjWord(waiter, 8) == match))
            {
                waiters.Add(UltThread(process, UlobjWord(waiter, 0)));
            }

            address = UlobjWord(node, 4) & 0xFFFFFFF8;
        }

        return waiters;
    }

    /// <summary>The thread a libult word names: a kernel thread by its name and UID, else the id.</summary>
    static string UltThread(Emulator process, uint word)
    {
        if (UlobjThreadId(process, word, out uint id) != 0)
        {
            return $"thread at 0x{word:X8}";
        }

        GuestThread? thread = process.Kernel.Threads.FirstOrDefault(t => t.Uid == (int)id);
        return thread != null ? WaitGraph.Named(thread) : $"ulthread 0x{id:X}";
    }
}
