namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A module loaded in the Allegrex's memory.</summary>
/// <param name="Uid">Its kernel id.</param>
/// <param name="Name">The name of its module info.</param>
/// <param name="Address">Its first byte.</param>
/// <param name="Size">From the first byte to the end of its last segment (the zeroed part included).</param>
/// <param name="Entry">Where it starts: its module_start export, else the ELF entry point.</param>
/// <param name="GlobalPointer">$gp of its threads.</param>
public sealed record CompatModule(int Uid, string Name, uint Address, uint Size, uint Entry, uint GlobalPointer)
{
    /// <summary>True for an address inside the module.</summary>
    public bool Contains(uint address)
    {
        return address - Address < Size;
    }
}
