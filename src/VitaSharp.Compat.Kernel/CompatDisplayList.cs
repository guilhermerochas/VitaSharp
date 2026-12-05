using VitaSharp.Core.Compat.Ge;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>Where a display list is.</summary>
internal enum CompatDisplayListState
{
    /// <summary>Not a list any more.</summary>
    None,
    Queued,

    /// <summary>The GE is on it, or waits at its stall address.</summary>
    Running,

    /// <summary>It reached its end; asked about until the next full drawing sync.</summary>
    Completed,
    Paused,
}

/// <summary>What a display list's next stop means besides itself.</summary>
internal enum CompatDisplayListMark
{
    None,

    /// <summary>The title's signal function runs; the GE goes on with the list after it.</summary>
    SignalFunction,

    /// <summary>The list pauses at its next FINISH.</summary>
    Pausing,

    /// <summary>The list's next FINISH does not end it.</summary>
    Synchronizing,
}

/// <summary>The GE's registers a display list goes on with: EXEC's branch flag and call depth, the origins and return
/// addresses of its plain calls, and the last BASE.</summary>
internal readonly record struct CompatGraphicsRegisters(uint Exec, uint Origin, uint Origin1, uint Origin2, uint Return1, uint Return2, uint Base)
{
    private const uint FirstReturn = GeEngine.PhysicalBase + 0x110;
    private const uint FirstOrigin = GeEngine.PhysicalBase + 0x120;
    private const uint BaseCommand = GeEngine.PhysicalBase + 0x800 + (GeCommand.Base * 4);

    /// <summary>A stopped GE's.</summary>
    public static CompatGraphicsRegisters Read(GeEngine ge)
    {
        return new CompatGraphicsRegisters(
            ge.Read32(GeEngine.PhysicalBase + 0x100),
            ge.Read32(FirstOrigin),
            ge.Read32(FirstOrigin + 4),
            ge.Read32(FirstOrigin + 8),
            ge.Read32(FirstReturn),
            ge.Read32(FirstReturn + 4),
            ge.Read32(BaseCommand));
    }

    /// <summary>All but EXEC, which starts the GE. A list that never ran has no BASE of its own.</summary>
    public void Write(GeEngine ge)
    {
        ge.Write32(FirstOrigin, Origin);
        ge.Write32(FirstOrigin + 4, Origin1);
        ge.Write32(FirstOrigin + 8, Origin2);
        ge.Write32(FirstReturn, Return1);
        ge.Write32(FirstReturn + 4, Return2);
        if (Base != 0)
        {
            ge.Write32(BaseCommand, Base);
        }
    }
}

/// <summary>A place a display list's software call returns to.</summary>
internal readonly record struct CompatDisplayListCall(uint Address, CompatGraphicsRegisters Registers);

/// <summary>A display list a title gave the GE.</summary>
internal sealed class CompatDisplayList(int id, uint start, uint stall, int callbacks, uint context, uint stack)
{
    public int Id => id;

    /// <summary>Where it was put on the queue, or stopped by the title: a new list may not be there too.</summary>
    public uint Start { get; set; } = start;

    /// <summary>Where the GE goes on with it.</summary>
    public uint Address { get; set; } = start;

    public uint Stall { get; set; } = stall;

    /// <summary>The title's functions for it (sceGeSetCallback); negative: none.</summary>
    public int Callbacks => callbacks;

    /// <summary>Where the GE's state is kept while it runs; 0: nowhere.</summary>
    public uint Context => context;

    public uint Stack => stack;

    /// <summary>What the GE goes on with; nothing for a list it was not on yet.</summary>
    public CompatGraphicsRegisters Registers { get; set; }

    public CompatDisplayListState State { get; set; }

    public CompatDisplayListMark Mark { get; set; }

    /// <summary>The GE was on it once.</summary>
    public bool Started { get; set; }

    /// <summary>The argument of the signal that pauses it.</summary>
    public uint PauseToken { get; set; }

    public Stack<CompatDisplayListCall> Calls { get; } = [];

    public static CompatDisplayList? Transfer(CompatStateStream stream, CompatDisplayList? list)
    {
        return stream.Object(
            list,
            kept => new CompatDisplayList(
                stream.Value(kept?.Id ?? 0),
                stream.Value(kept?.Start ?? 0),
                stream.Value(kept?.Stall ?? 0),
                stream.Value(kept?.Callbacks ?? 0),
                stream.Value(kept?.Context ?? 0),
                stream.Value(kept?.Stack ?? 0)),
            kept =>
            {
                kept.Address = stream.Value(kept.Address);
                kept.Registers = stream.Value(kept.Registers);
                kept.State = stream.Value(kept.State);
                kept.Mark = stream.Value(kept.Mark);
                kept.Started = stream.Value(kept.Started);
                kept.PauseToken = stream.Value(kept.PauseToken);
                stream.Stack(kept.Calls, stream.Value);
            });
    }
}

/// <summary>The title's function for a signal or the end of a display list, on interrupt 25.</summary>
internal sealed class CompatDisplayListHandler(CompatDisplayList list, CompatSubInterrupt function, uint token, uint next) : CompatInterruptHandler
{
    private CompatDisplayList List => list;

    private CompatSubInterrupt Function => function;

    private uint Token => token;

    private uint Next => next;

    public override uint Entry => function.Entry;

    public override string Description => function.Description;

    public static CompatDisplayListHandler Make(CompatStateStream stream, CompatDisplayListHandler? handler)
    {
        return new CompatDisplayListHandler(
            CompatDisplayList.Transfer(stream, handler?.List)!,
            CompatSubInterrupt.Transfer(stream, handler?.Function)!,
            stream.Value(handler?.Token ?? 0),
            stream.Value(handler?.Next ?? 0));
    }

    /// <summary>(the command's argument, the title's own, where the list goes on)</summary>
    public override void SetArguments(CompatKernel kernel, CompatThread context)
    {
        function.SetArguments(kernel, context);
        context.Gpr[4] = token;
        context.Gpr[6] = kernel.CompiledSdkVersion > CompatKernel.OldSignalSdk ? next : 0;
    }

    public override void Returned(CompatKernel kernel, uint result)
    {
        kernel.AfterDisplayListFunction(list);
    }
}
