using System.Globalization;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// What a SPIR-V module asks of the pipeline it is put in, a line each: its execution modes and every block, image, input and
/// output its code uses, with the set and binding or the location, the type and the layout, and the interpolation; and the
/// sizes of its register banks. The text is the same for the module glslang wrote (<see cref="FrozenShaders"/>) and for the
/// translator's, which say some of it in other ways:
/// <list type="bullet">
/// <item>glslang declares the variables of the source that nothing uses: only the used ones are told;</item>
/// <item>its position and clip distances are members of one output block: each used member is told as the variable it is;</item>
/// <item>attributes of several locations are an array: each used location is told;</item>
/// <item>it puts Restrict in the block and the translator in the variable: no driver reads it here, so it is left out.</item>
/// </list>
/// </summary>
internal static class ModuleInterface
{
    private const uint BufferBlock = 3, ArrayStride = 6, BuiltIn = 11, NonWritable = 24, Location = 30, Binding = 33, DescriptorSet = 34, Offset = 35;

    /// <summary>The decorations of a variable that change how it is read: Flat, Centroid, Coherent and InputAttachmentIndex.</summary>
    private static readonly (uint Decoration, string Name)[] s_qualifiers = [(14, "flat"), (16, "centroid"), (23, "coherent"), (43, "attachment")];

    public static string[] Of(byte[] module)
    {
        var reader = SpirvReader.Read(module);
        var members = new Dictionary<(uint Type, uint Member, uint Decoration), uint>();
        foreach (SpirvInstruction decorated in reader.Find(SpirvOp.MemberDecorate))
        {
            ReadOnlySpan<uint> operands = decorated.Operands;
            members[(operands[0], operands[1], operands[2])] = operands.Length > 3 ? operands[3] : 0;
        }

        var lines = new SortedSet<string>(StringComparer.Ordinal);
        foreach (SpirvInstruction mode in reader.Find(SpirvOp.ExecutionMode))
        {
            lines.Add($"mode {string.Join(' ', mode.Operands[1..].ToArray())}");
        }

        foreach (SpirvInstruction access in reader.Instructions)
        {
            if (access.Op is SpirvOp.Load or SpirvOp.Store or SpirvOp.AccessChain or SpirvOp.ArrayLength && reader.Definition(access.Operands[0]) is { Op: SpirvOp.Variable } variable
                && (SpirvStorage)variable.Operands[0] is not (SpirvStorage.Function or SpirvStorage.Private))
            {
                uint? element = access.Op == SpirvOp.AccessChain && access.Operands.Length > 1 ? reader.ConstantBits(access.Operands[1]) : null;
                lines.UnionWith(Used(reader, members, variable, element));
            }
        }

        lines.Add($"banks {string.Join(' ', BankSizes(reader))}");
        return [.. lines];
    }

    /// <summary>The vec4 registers of the five banks, from the smallest: the names are not in the modules, and each compiler
    /// declares the banks in an order of its own.</summary>
    public static int[] BankSizes(SpirvReader reader)
    {
        const string Vectors = "float4[";
        return
        [
            .. reader.Find(SpirvOp.Variable).Where(variable => (SpirvStorage)variable.Operands[0] == SpirvStorage.Private)
                .Select(variable => reader.TypeName(Pointee(reader, variable))).Where(type => type.StartsWith(Vectors, StringComparison.Ordinal))
                .Select(type => int.Parse(type.AsSpan(Vectors.Length..^1), CultureInfo.InvariantCulture)).Order(),
        ];
    }

    /// <summary>What <paramref name="module"/> declares that <paramref name="reference"/> does not and the other way, or null.</summary>
    public static string? Difference(byte[] reference, byte[] module)
    {
        string[] expected = Of(reference);
        string[] found = Of(module);
        string[] lacking = [.. expected.Except(found, StringComparer.Ordinal)];
        string[] added = [.. found.Except(expected, StringComparer.Ordinal)];
        return lacking.Length + added.Length == 0 ? null : $"only the reference has [{string.Join("; ", lacking)}], only the translator has [{string.Join("; ", added)}]";
    }

    private static uint Pointee(SpirvReader reader, in SpirvInstruction variable) => reader.Definition(variable.Type).Operands[1];

    /// <summary>The lines of one use of a variable; <paramref name="element"/> is the member or element it names, if one.</summary>
    private static List<string> Used(SpirvReader reader, Dictionary<(uint Type, uint Member, uint Decoration), uint> members, in SpirvInstruction variable, uint? element)
    {
        uint id = variable.Result;
        uint type = Pointee(reader, variable);
        var storage = (SpirvStorage)variable.Operands[0];
        SpirvInstruction declared = reader.Definition(type);
        if (element is { } member && members.TryGetValue((type, member, BuiltIn), out uint memberBuiltIn))
        {
            return [$"{storage} builtin {memberBuiltIn}: {reader.TypeName(declared.Operands[(int)member])}"];
        }

        string qualifiers = string.Concat(s_qualifiers.Where(one => reader.Decoration(id, one.Decoration) != null).Select(one => $" {one.Name} {reader.Decoration(id, one.Decoration)}"));
        if (reader.Decoration(id, BuiltIn) is { } builtIn)
        {
            return [$"{storage} builtin {builtIn}:{qualifiers} {reader.TypeName(type)}"];
        }

        if (reader.Decoration(id, Location) is not { } location)
        {
            string place = reader.Decoration(id, Binding) is { } binding ? $" set {reader.Decoration(id, DescriptorSet)} binding {binding}" : "";
            return [$"{storage}{place}:{qualifiers} {Layout(reader, members, type)}"];
        }

        if (declared.Op != SpirvOp.TypeArray)
        {
            return [$"{storage} location {location}:{qualifiers} {reader.TypeName(type)}"];
        }

        string elementType = reader.TypeName(declared.Operands[0]);
        uint first = element ?? 0;
        uint count = element == null ? reader.ConstantBits(declared.Operands[1]) ?? 0 : 1;
        var lines = new List<string>();
        for (uint i = first; i < first + count; i++)
        {
            lines.Add($"{storage} location {location + i}:{qualifiers} {elementType}");
        }

        return lines;
    }

    /// <summary>A type with what its memory or its texels look like: the offset, stride and access of the members of a block,
    /// the dimensions, samples and format of an image.</summary>
    private static string Layout(SpirvReader reader, Dictionary<(uint Type, uint Member, uint Decoration), uint> members, uint type)
    {
        SpirvInstruction declared = reader.Definition(type);
        uint[] operands = declared.Operands.ToArray();
        switch (declared.Op)
        {
            case SpirvOp.TypeSampledImage:
                return "sampled " + Layout(reader, members, operands[0]);
            case SpirvOp.TypeImage:
                return $"image of {reader.TypeName(operands[0])} ({string.Join(' ', operands.Skip(1))})";
            case SpirvOp.TypeArray or SpirvOp.TypeRuntimeArray:
                return $"{reader.TypeName(type)} every {reader.Decoration(type, ArrayStride)}";
            case SpirvOp.TypeStruct:
                IEnumerable<string> fields = operands.Select((field, i) =>
                    $"{Layout(reader, members, field)} at {members.GetValueOrDefault((type, (uint)i, Offset))}{(members.ContainsKey((type, (uint)i, NonWritable)) ? " read only" : "")}");
                return $"{(reader.Decoration(type, BufferBlock) != null ? "buffer" : "block")} {{ {string.Join(", ", fields)} }}";
            default:
                return reader.TypeName(type);
        }
    }
}
