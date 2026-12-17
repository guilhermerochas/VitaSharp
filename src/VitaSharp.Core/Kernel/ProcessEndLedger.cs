using System.Globalization;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Why each process ended (F8 capture, log): the process, how it ended (its own exit with its status, or ended by a
/// call: sceAppMgrDestroyAppByName, the shell's destroy, a kernel kill), and who asked for it: the guest thread that
/// made the call, its process and the module and offset of the code that called (the return address, LR). With it a
/// title that "closes as soon as it opens" is explained from the capture alone: which module ended it and with what
/// code. Process ends are rare, so recording costs nothing on any hot path.
/// </summary>
public sealed class ProcessEndLedger
{
    /// <summary>Records kept for the capture: the last ones (older ones are counted only).</summary>
    public const int Kept = 32;

    /// <summary>Prefix of each context.txt line (report.txt's "Process ends").</summary>
    public const string Prefix = "process-end: ";

    private readonly object _gate = new();
    private readonly string[] _ring = new string[Kept];
    private long _recorded;

    /// <summary>Process ends recorded so far.</summary>
    public long Recorded
    {
        get
        {
            lock (_gate)
            {
                return _recorded;
            }
        }
    }

    /// <summary>
    /// Records one end: <paramref name="process"/> (as <see cref="Emulator.Describe"/>), <paramref name="how"/> (the
    /// process's own words: "exited (0x0)", "ended by the shell (...)"), <paramref name="status"/> (the exit status, or
    /// null for a kill, which has none) and <paramref name="requester"/> (<see cref="DescribeRequester"/>). Returns the
    /// line, which the caller logs.
    /// </summary>
    public string Record(string process, string how, int? status, string requester)
    {
        string code = status is { } s ? string.Create(CultureInfo.InvariantCulture, $"status 0x{s:X8}") : "killed (no status)";
        string line = $"{process} {how}; {code}; asked by {requester}";
        lock (_gate)
        {
            _ring[_recorded % Kept] = line;
            _recorded++;
        }

        return line;
    }

    /// <summary>context.txt's lines: one per recorded end (the last <see cref="Kept"/>), oldest first, each with
    /// <see cref="Prefix"/>; none when no process ended.</summary>
    public List<string> Lines()
    {
        var lines = new List<string>();
        lock (_gate)
        {
            long first = Math.Max(0, _recorded - Kept);
            if (first > 0)
            {
                lines.Add(Prefix + string.Create(CultureInfo.InvariantCulture, $"({first} earlier ends not kept)"));
            }

            for (long i = first; i < _recorded; i++)
            {
                lines.Add(Prefix + _ring[i % Kept]);
            }
        }

        return lines;
    }

    /// <summary>
    /// Who asked for the end: the guest thread running the call (its name and uid), its process, and the code that made
    /// the call as "module+0xOFFSET" of the module segment holding the return address (LR), looked up in the thread's
    /// process and then in the kernel process (a kernel module's call); "the host" when no guest thread runs it (the
    /// host closing the session, a launch helper).
    /// </summary>
    public static unsafe string DescribeRequester(GuestThread? thread)
    {
        if (thread == null)
        {
            return "the host (no guest thread)";
        }

        uint returnAddress = thread.Core.State->R[14] & ~1u;
        Emulator process = thread.Process;
        string where = ModuleAt(process, returnAddress)
            ?? (process.Vita.KernelProcess is { } kernel && !ReferenceEquals(kernel, process) ? ModuleAt(kernel, returnAddress) : null)
            ?? string.Create(CultureInfo.InvariantCulture, $"0x{returnAddress:X8} (outside every module)");
        return string.Create(CultureInfo.InvariantCulture, $"thread '{thread.Name}' 0x{thread.Uid:X} of {process.Describe()}, called from {where}");
    }

    private static string? ModuleAt(Emulator process, uint address)
    {
        foreach (Loader.LoadedModule module in process.Kernel.Modules.Values)
        {
            foreach (Loader.SegmentInfo segment in module.Segments.Values)
            {
                if (address - segment.Address < segment.Size)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{module.DisplayName}+0x{address - segment.Address:X}");
                }
            }
        }

        return null;
    }
}
