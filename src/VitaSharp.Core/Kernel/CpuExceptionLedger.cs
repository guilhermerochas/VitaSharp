using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Every CPU exception VitaSharp delivered to a guest exception handler (the SceExcpmgr chain, <see
/// cref="GuestThread.TryDeliverException"/>) and what came of it: the kind, the faulting instruction, the fault
/// address, the handler the vector entered and the outcome (the handler returned to some pc and mode, or the chain
/// reached the default handler and the fault was reported or let through). The F8 capture writes the counts and the
/// last records (<see cref="Lines"/>), and the log gets a line per delivery and per outcome (the first
/// <see cref="LoggedRecords"/>, then one line every <see cref="LogEvery"/>). Deliveries are rare (a kernel module's
/// handler registered and a guest fault), so recording costs nothing on the paths that do not fault.
/// </summary>
public sealed class CpuExceptionLedger
{
    /// <summary>How an exception delivered to the handlers ended.</summary>
    public enum Outcome
    {
        /// <summary>The thread is still in the handler chain (or it ended inside it).</summary>
        InHandler,

        /// <summary>A handler returned from the exception (RFE, SUBS PC, LR, LDM ^ with PC, the excpmgr return).</summary>
        Returned,

        /// <summary>No handler took it: the chain reached the default handler and the fault was reported.</summary>
        Reported,

        /// <summary>No handler took a data abort: the page was let through and reads zeros, as with no handler.</summary>
        LetThrough,
    }

    /// <summary>One delivery.</summary>
    public struct Record
    {
        public long Sequence;
        public uint Kind;
        public string Thread;
        public uint FaultPc;
        public uint FaultAddress;
        public bool Thumb;
        public uint Handler;
        public string HandlerName;
        public Outcome Outcome;
        public uint ResumePc;
        public uint ResumeMode;
    }

    /// <summary>Records kept for the capture: the last ones (older ones are counted only).</summary>
    public const int Kept = 64;

    /// <summary>Deliveries (and their outcomes) logged one by one; after them one line every <see cref="LogEvery"/>.</summary>
    public const int LoggedRecords = 64;

    public const int LogEvery = 1024;

    private readonly object _gate = new();
    private readonly Record[] _ring = new Record[Kept];
    private readonly long[] _deliveredByKind = new long[8];
    private readonly long[] _byOutcome = new long[4];
    private long _delivered;

    /// <summary>Deliveries so far.</summary>
    public long Delivered
    {
        get
        {
            lock (_gate)
            {
                return _delivered;
            }
        }
    }

    /// <summary>Records a delivery; returns its sequence number (1, 2, ...), which <see cref="Resolve"/> takes.</summary>
    public long Deliver(uint kind, string thread, uint faultPc, uint faultAddress, bool thumb, uint handler, string handlerName)
    {
        long sequence;
        lock (_gate)
        {
            sequence = ++_delivered;
            _deliveredByKind[kind & 7]++;
            _ring[(sequence - 1) % Kept] = new Record
            {
                Sequence = sequence,
                Kind = kind,
                Thread = thread,
                FaultPc = faultPc,
                FaultAddress = faultAddress,
                Thumb = thumb,
                Handler = handler,
                HandlerName = handlerName,
                Outcome = Outcome.InHandler,
            };
        }

        if (sequence <= LoggedRecords || sequence % LogEvery == 0)
        {
            Log.Info($"[cpu-exception] #{sequence} {KindName(kind)} at 0x{faultPc:X8} ({(thumb ? "Thumb" : "ARM")}, thread '{thread}'), address 0x{faultAddress:X8}: entering handler {handlerName}{(sequence > LoggedRecords ? $" ({sequence} delivered so far)" : "")}");
        }

        return sequence;
    }

    /// <summary>The outcome of delivery <paramref name="sequence"/> (0: none, nothing is recorded).</summary>
    public void Resolve(long sequence, Outcome outcome, uint resumePc, uint resumeMode)
    {
        if (sequence <= 0)
        {
            return;
        }

        uint kind = 0;
        lock (_gate)
        {
            _byOutcome[(int)outcome]++;
            ref Record record = ref _ring[(sequence - 1) % Kept];
            if (record.Sequence == sequence)
            {
                record.Outcome = outcome;
                record.ResumePc = resumePc;
                record.ResumeMode = resumeMode;
                kind = record.Kind;
            }
        }

        if (sequence <= LoggedRecords)
        {
            Log.Info($"[cpu-exception] #{sequence} {(kind == 0 ? "exception" : KindName(kind))}: {OutcomeText(outcome, resumePc, resumeMode)}");
        }
    }

    /// <summary>The records kept, oldest first.</summary>
    public List<Record> Records()
    {
        lock (_gate)
        {
            var records = new List<Record>(Kept);
            long first = Math.Max(1, _delivered - Kept + 1);
            for (long sequence = first; sequence <= _delivered; sequence++)
            {
                records.Add(_ring[(sequence - 1) % Kept]);
            }

            return records;
        }
    }

    /// <summary>The counts and the records kept, for the F8 capture.</summary>
    public List<string> Lines()
    {
        var lines = new List<string>();
        lock (_gate)
        {
            lines.Add($"CPU exceptions delivered to guest handlers: {_delivered} (undefined instruction {_deliveredByKind[GuestThread.ExceptionUndefined]}, prefetch abort {_deliveredByKind[GuestThread.ExceptionPrefetchAbort]}, data abort {_deliveredByKind[GuestThread.ExceptionDataAbort]}); returned by a handler {_byOutcome[(int)Outcome.Returned]}, reported (no handler took it) {_byOutcome[(int)Outcome.Reported]}, data aborts let through {_byOutcome[(int)Outcome.LetThrough]}");
        }

        foreach (Record record in Records())
        {
            lines.Add($"  cpu-exception #{record.Sequence} {KindName(record.Kind)} at 0x{record.FaultPc:X8} ({(record.Thumb ? "Thumb" : "ARM")}, thread '{record.Thread}'), address 0x{record.FaultAddress:X8}, handler {record.HandlerName}: {OutcomeText(record.Outcome, record.ResumePc, record.ResumeMode)}");
        }

        return lines;
    }

    public static string KindName(uint kind) => kind switch
    {
        GuestThread.ExceptionUndefined => "undefined instruction",
        GuestThread.ExceptionPrefetchAbort => "prefetch abort",
        GuestThread.ExceptionDataAbort => "data abort",
        _ => $"exception {kind}",
    };

    private static string OutcomeText(Outcome outcome, uint resumePc, uint resumeMode) => outcome switch
    {
        Outcome.Returned => $"handler returned to 0x{resumePc:X8} in {ModeName(resumeMode)} mode",
        Outcome.Reported => "no handler took it (default handler): fault reported",
        Outcome.LetThrough => "no handler took it (default handler): the page reads zeros, as without a handler",
        _ => "still in the handler",
    };

    private static string ModeName(uint mode) => mode switch
    {
        Cpu.ExceptionModes.User => "user",
        Cpu.ExceptionModes.Fiq => "FIQ",
        Cpu.ExceptionModes.Irq => "IRQ",
        Cpu.ExceptionModes.Supervisor => "supervisor",
        Cpu.ExceptionModes.Abort => "abort",
        Cpu.ExceptionModes.Undefined => "undefined",
        Cpu.ExceptionModes.System => "system",
        _ => $"0x{mode:X2}",
    };
}
