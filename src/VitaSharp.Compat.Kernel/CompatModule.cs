namespace VitaSharp.Core.Compat.Kernel;

/// <summary>Where a module is between its load and its end.</summary>
public enum CompatModuleStatus
{
    Loaded,

    /// <summary>Its module_start runs.</summary>
    Starting,
    Started,

    /// <summary>Its module_stop runs.</summary>
    Stopping,
    Stopped,
}

/// <summary>How the thread of a module's start or stop function is made; 0 leaves the kernel's default.</summary>
public readonly record struct CompatThreadParameters(int Priority, uint StackSize, uint Attributes);

/// <summary>One loaded segment of a module.</summary>
public readonly record struct CompatModuleSegment(uint Address, uint Size);

/// <summary>A module loaded in the Allegrex's memory.</summary>
/// <param name="Uid">Its kernel id.</param>
/// <param name="Name">The name of its module info.</param>
/// <param name="Address">Its first byte.</param>
/// <param name="Size">From the first byte to the end of its last segment (the zeroed part included).</param>
/// <param name="Entry">Where it starts: its module_start export, else the ELF entry point; 0: nowhere.</param>
/// <param name="GlobalPointer">$gp of its threads.</param>
public sealed record CompatModule(int Uid, string Name, uint Address, uint Size, uint Entry, uint GlobalPointer)
{
    public CompatModuleStatus Status { get; set; }

    /// <summary>Its module_stop export; 0: none.</summary>
    public uint StopEntry { get; init; }

    public CompatThreadParameters StartThread { get; init; }

    public CompatThreadParameters StopThread { get; init; }

    /// <summary>The module info's attributes (low half) and version (high half).</summary>
    public uint AttributesAndVersion { get; init; }

    public IReadOnlyList<CompatModuleSegment> Segments { get; init; } = [];

    /// <summary>The bytes of its code, of its data and of what the file leaves zeroed.</summary>
    public (uint Text, uint Data, uint Zeroed) Sizes { get; init; }

    public int RelocationCount { get; init; }

    /// <summary>The file it came in.</summary>
    public CompatProgramKind File { get; init; }

    internal static CompatModule? Transfer(CompatStateStream stream, CompatModule? module)
    {
        return stream.Object(
            module,
            kept => new CompatModule(
                stream.Value(kept?.Uid ?? 0),
                stream.Name(kept?.Name),
                stream.Value(kept?.Address ?? 0),
                stream.Value(kept?.Size ?? 0),
                stream.Value(kept?.Entry ?? 0),
                stream.Value(kept?.GlobalPointer ?? 0))
            {
                StopEntry = stream.Value(kept?.StopEntry ?? 0),
                StartThread = stream.Value(kept?.StartThread ?? default),
                StopThread = stream.Value(kept?.StopThread ?? default),
                AttributesAndVersion = stream.Value(kept?.AttributesAndVersion ?? 0),
                Segments = stream.Items(kept?.Segments ?? [], stream.Value),
                Sizes = stream.Value(kept?.Sizes ?? default),
                RelocationCount = stream.Value(kept?.RelocationCount ?? 0),
                File = stream.Value(kept?.File ?? default),
            },
            kept => kept.Status = stream.Value(kept.Status));
    }

    /// <summary>True for an address inside the module.</summary>
    public bool Contains(uint address)
    {
        return address - Address < Size;
    }
}
