using VitaSharp.Core.Util;

namespace VitaSharp.Core.Kernel;

/// <summary>
/// Every CPU exception VitaSharp delivered to a guest exception handler (the SceExcpmgr chain, <see
/// cref="GuestThread.TryDeliverException"/>), and every data abort, with who got it at each step and where it stopped:
/// the kernel handler the vector entered (or why none), the process's exceptions (the thread that got it, or why it
/// was not delivered) and the outcome (a handler returned to some pc and mode, the process took it, or the default
/// handler reported it or let it through). The F8 capture writes the counts and the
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

        /// <summary>No kernel handler took it: it went to the thread of the process that waits for its exceptions.</summary>
        ToProcess,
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
        /// <summary>The kernel handler the vector entered (0: none, <see cref="HandlerName"/> says why).</summary>
        public uint Handler;
        public string HandlerName;

        /// <summary>What the process's exceptions answered: who got it, or why it was not delivered (null: not asked).</summary>
        public string? ProcessAnswer;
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
    private readonly long[] _byOutcome = new long[5];
    private long _recorded;
    private long _delivered;

    /// <summary>Exceptions that entered a guest handler so far.</summary>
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

    /// <summary>
    /// Records an exception; returns its sequence number (1, 2, ...), which <see cref="Resolve"/> takes. With
    /// <paramref name="handler"/> 0 it entered no kernel handler and <paramref name="handlerName"/> says why.
    /// </summary>
    public long Deliver(uint kind, string thread, uint faultPc, uint faultAddress, bool thumb, uint handler, string handlerName)
    {
        long sequence;
        lock (_gate)
        {
            sequence = ++_recorded;
            if (handler != 0)
            {
                _delivered++;
                _deliveredByKind[kind & 7]++;
            }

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
            Log.Info($"[cpu-exception] #{sequence} {KindName(kind)} at 0x{faultPc:X8} ({(thumb ? "Thumb" : "ARM")}, thread '{thread}'), address 0x{faultAddress:X8}: {(handler != 0 ? "entering handler" : "kernel handler:")} {handlerName}{(sequence > LoggedRecords ? $" ({sequence} so far)" : "")}");
        }

        return sequence;
    }

    /// <summary>The outcome of delivery <paramref name="sequence"/> (0: none, nothing is recorded).
    /// <paramref name="processAnswer"/>: what the process's exceptions answered (null: not asked).</summary>
    public void Resolve(long sequence, Outcome outcome, uint resumePc, uint resumeMode, string? processAnswer = null)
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
                record.ProcessAnswer = processAnswer;
                kind = record.Kind;
            }
        }

        if (sequence <= LoggedRecords)
        {
            Log.Info($"[cpu-exception] #{sequence} {(kind == 0 ? "exception" : KindName(kind))}: {OutcomeText(outcome, resumePc, resumeMode, processAnswer)}");
        }
    }

    /// <summary>The records kept, oldest first.</summary>
    public List<Record> Records()
    {
        lock (_gate)
        {
            var records = new List<Record>(Kept);
            long first = Math.Max(1, _recorded - Kept + 1);
            for (long sequence = first; sequence <= _recorded; sequence++)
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
            lines.Add($"CPU exceptions delivered to guest handlers: {_delivered} (undefined instruction {_deliveredByKind[GuestThread.ExceptionUndefined]}, prefetch abort {_deliveredByKind[GuestThread.ExceptionPrefetchAbort]}, data abort {_deliveredByKind[GuestThread.ExceptionDataAbort]}); returned by a handler {_byOutcome[(int)Outcome.Returned]}, reported (no handler took it) {_byOutcome[(int)Outcome.Reported]}, data aborts let through {_byOutcome[(int)Outcome.LetThrough]}, taken by the process's exceptions {_byOutcome[(int)Outcome.ToProcess]}");
        }

        foreach (Record record in Records())
        {
            lines.Add($"  cpu-exception #{record.Sequence} {KindName(record.Kind)} at 0x{record.FaultPc:X8} ({(record.Thumb ? "Thumb" : "ARM")}, thread '{record.Thread}'), address 0x{record.FaultAddress:X8}, handler {record.HandlerName}: {OutcomeText(record.Outcome, record.ResumePc, record.ResumeMode, record.ProcessAnswer)}");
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

    private static string OutcomeText(Outcome outcome, uint resumePc, uint resumeMode, string? processAnswer) => outcome switch
    {
        Outcome.Returned => $"handler returned to 0x{resumePc:X8} in {ModeName(resumeMode)} mode",
        Outcome.ToProcess => $"no kernel handler took it; process exceptions: {processAnswer}",
        Outcome.Reported => $"no kernel handler took it; process exceptions: {processAnswer ?? "not asked"}; default handler: fault reported",
        Outcome.LetThrough => $"no kernel handler took it; process exceptions: {processAnswer ?? "not asked"}; default handler: the page reads zeros, as without a handler",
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
