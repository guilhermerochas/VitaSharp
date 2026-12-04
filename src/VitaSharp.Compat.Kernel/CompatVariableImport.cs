namespace VitaSharp.Core.Compat.Kernel;

/// <summary>One place of a module's code or data with the address of another module's variable.</summary>
/// <param name="Address">The instruction or word.</param>
/// <param name="Type">How the variable's address goes into it.</param>
/// <param name="Original">What the module has there before the variable is known: the offset inside the variable.</param>
public readonly record struct CompatVariableReference(uint Address, CompatRelocationType Type, uint Original);

/// <summary>A variable a module uses and another one exports.</summary>
/// <param name="ModuleUid">The module that uses it.</param>
/// <param name="Module">Its name.</param>
/// <param name="References">Every place that has its address.</param>
public sealed record CompatVariableImport(int ModuleUid, string Module, string Library, uint Nid, IReadOnlyList<CompatVariableReference> References)
{
    internal static CompatVariableImport Transfer(CompatStateStream stream, CompatVariableImport? variable)
    {
        return new CompatVariableImport(
            stream.Value(variable?.ModuleUid ?? 0),
            stream.Name(variable?.Module),
            stream.Name(variable?.Library),
            stream.Value(variable?.Nid ?? 0),
            stream.Items(variable?.References ?? [], stream.Value));
    }

    /// <summary>Puts the variable's address in every place.</summary>
    public void Link(CompatKernelMemory memory, uint variable)
    {
        // a high half goes with the low half that follows it
        uint low = 0;
        for (int i = References.Count - 1; i >= 0; i--)
        {
            CompatVariableReference reference = References[i];
            if (CompatRelocation.IsLowHalf(reference.Type))
            {
                low = reference.Original;
            }

            Write(memory, reference, CompatRelocation.Apply(reference.Type, reference.Original, variable, low) ?? reference.Original);
        }
    }

    /// <summary>Puts back what the module has without the variable.</summary>
    public void Unlink(CompatKernelMemory memory)
    {
        foreach (CompatVariableReference reference in References)
        {
            Write(memory, reference, reference.Original);
        }
    }

    private static void Write(CompatKernelMemory memory, CompatVariableReference reference, uint value)
    {
        memory.Write32(reference.Address, value);
        memory.CodeWritten(reference.Address, 4);
    }
}
