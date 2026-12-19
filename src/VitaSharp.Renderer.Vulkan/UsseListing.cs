using System.Globalization;
using System.Text;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// The text of a GXP program in the F8 capture: where its module came from, its interface and every USSE instruction as
/// "index: opcode word" (the words the translator's GLSL comments have), with its predicate, the target of a branch and
/// the fields of the word that are not zero, by the letter they have in <see cref="UsseDecoder"/>'s patterns. Made only
/// while a capture or a draw trace writes its files.
/// </summary>
internal static class UsseListing
{
    private const string FieldLetters = "abcdefghijklmnopqrstuvwxyzAB";

    /// <param name="hintKey">the variant of the shader</param>
    /// <param name="origin">where its module came from, in words</param>
    /// <param name="hasModule">the SPIR-V the draws ran is written next to the text</param>
    public static string Write(GxpProgram program, ulong hintKey, string origin, bool hasModule, IReadOnlyCollection<string> warnings)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"program {program.Hash:X16} hint {hintKey:X16}: {(program.IsVertex ? "vertex" : "fragment")}, {program.Data.Length} bytes, flags 0x{program.Flags:X8}");
        text.AppendLine(CultureInfo.InvariantCulture, $"origin: {origin}");
        text.AppendLine(hasModule ? "module: the .spv next to this file" : "module: not kept (compiled from GLSL without a shader pack, or none)");
        foreach (string warning in warnings.Order(StringComparer.Ordinal))
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"warning: {warning}");
        }

        text.AppendLine(CultureInfo.InvariantCulture, $"registers: {program.PrimaryRegCount} primary, {program.SecondaryRegCount} secondary");
        text.AppendLine(program.IsVertex
            ? string.Create(CultureInfo.InvariantCulture, $"outputs: 0x{program.VertexOutputs1:X8} 0x{program.VertexOutputs2:X8}")
            : string.Create(CultureInfo.InvariantCulture, $"output: {program.OutputParamType}x{program.OutputCompCount} from register {program.FragmentOutputStart}"));
        if (program.IsFragment)
        {
            // interpolated values and the texture reads made before the program runs: a program can be nothing else
            foreach (GxpAttributeDescriptor input in program.FragmentAttributeDescriptors())
            {
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"input: attribute 0x{input.AttributeInfo:X8} resource {input.ResourceIndex} size 0x{input.Size:X8} components 0x{input.ComponentInfo:X8}");
            }
        }

        foreach (GxpParameter parameter in program.Parameters)
        {
            text.AppendLine(CultureInfo.InvariantCulture,
                $"parameter: {parameter.Category} {parameter.RawName} {parameter.Type}x{parameter.ComponentCount}[{parameter.ArraySize}] container {parameter.ContainerIndex} resource {parameter.ResourceIndex}");
        }

        foreach (GxpLiteral literal in program.Literals)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"literal: offset {literal.Offset} = {literal.Data}");
        }

        AppendCode(text, program, "secondary", program.SecondaryProgramStart, (uint)program.SecondaryInstrCount);
        AppendCode(text, program, "primary", program.PrimaryProgramStart, program.PrimaryInstrCount);
        return text.ToString();
    }

    private static void AppendCode(StringBuilder text, GxpProgram program, string name, int start, uint count)
    {
        text.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"{name} program, {count} instructions:");
        // a damaged program can name more instructions than it has
        long stored = start < 0 ? 0 : Math.Max(0, (program.Data.Length - (long)start) / 8);
        for (int index = 0; index < Math.Min(count, stored); index++)
        {
            AppendInstruction(text, index, program.ReadInstruction(start, index));
        }

        if (count > stored)
        {
            text.AppendLine(CultureInfo.InvariantCulture, $"(the program ends after {stored})");
        }
    }

    private static void AppendInstruction(StringBuilder text, int index, ulong word)
    {
        UsseInst instruction = UsseDecoder.Decode(word);
        text.Append(CultureInfo.InvariantCulture, $"{index}: {instruction.Op} {word:X16}");
        byte predicate = UsseControlFlow.GetPredicate(word);
        if (UsseControlFlow.IsBranch(word, out byte branchPredicate, out int offset))
        {
            predicate = branchPredicate;
            text.Append(CultureInfo.InvariantCulture, $" -> {index + offset}");
        }

        if (predicate != 0)
        {
            text.Append(" if ").Append(PredicateName(predicate));
        }

        foreach (char letter in FieldLetters)
        {
            if (instruction[letter] is var value and not 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" {letter}={value}");
            }
        }

        text.AppendLine();
    }

    private static string PredicateName(byte predicate) => predicate switch
    {
        1 => "p0",
        2 => "p1",
        3 => "p2",
        4 => "p3",
        5 => "!p0",
        6 => "!p1",
        _ => "pn",
    };
}
