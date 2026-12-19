using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// Every USSE register bank of a generated shader is a private array, and a private variable without an initializer
/// is undefined: a driver may hand out whatever its registers held. Programs read registers nothing loaded (secondary
/// attributes no container, literal or secondary program fills, predicates before a test, outputs before a write) and
/// later overwrite the result, but NVIDIA's compiler let that garbage reach unrelated results (The Amazing Spider-Man's
/// pause menu: skinned glass shards drawn somewhere else on every run). So every bank starts at zero, in both stages.
/// </summary>
[Collection("guest")]
public sealed class ShaderRegisterInitTests(ITestOutputHelper output)
{
    /// <summary>The register banks the generator declares (primary/secondary attributes, temporaries, outputs, internal
    /// registers, predicates, index registers).</summary>
    private static readonly string[] s_banks = ["pa", "sa", "r", "o", "fi", "p", "idx"];

    /// <summary>Whether <paramref name="bank"/> starts at zero: the first instruction that touches it, on every path to the
    /// others, stores zeros to the whole array. Predicates and index registers are only there when the program uses them.</summary>
    private static bool Initialized(SpirvReader module, string bank)
    {
        SpirvInstruction[] touching = [.. module.Instructions.Where(instruction => instruction.Op is SpirvOp.Store or SpirvOp.Load && Touches(module.Place(instruction.Operands[0]), bank))];
        if (touching.Length == 0)
        {
            return bank is "p" or "idx" && !module.Variables().ContainsKey(bank);
        }

        SpirvInstruction first = touching[0];
        return ZeroesTheBank(module, first, bank) && touching.Skip(1).All(other => module.RunsBefore(first, other));
    }

    private static bool Touches(string place, string bank) => place == bank || place.StartsWith(bank + "[", StringComparison.Ordinal);

    /// <summary>The instruction stores the whole array, every element zero.</summary>
    private static bool ZeroesTheBank(SpirvReader module, in SpirvInstruction instruction, string bank)
    {
        string zero = bank switch
        {
            "p" => "false",
            "idx" => "0",
            _ => "float4(0)",
        };
        return instruction.Op == SpirvOp.Store && module.Place(instruction.Operands[0]) == bank
            && module.Describe(instruction.Operands[1]) == $"{module.Variables()[bank]}({zero})";
    }

    /// <summary>The same in the GLSL, for a program the translator does not write as SPIR-V: an initializer at its
    /// declaration, or a zeroing of the whole array before the program's first instruction.</summary>
    private static bool Initialized(string glsl, string bank)
    {
        Match declaration = Regex.Match(glsl, $@"^(vec4|bool|int) {bank}\[(\d+)\]( = [^;]+)?;", RegexOptions.Multiline);
        Assert.True(declaration.Success, $"no declaration of {bank}");
        if (declaration.Groups[3].Success)
        {
            return true;
        }

        int main = glsl.IndexOf("void main() {", StringComparison.Ordinal);
        int firstInstruction = glsl.IndexOf("    // 0: ", main, StringComparison.Ordinal);
        string preamble = firstInstruction < 0 ? glsl[main..] : glsl[main..firstInstruction];
        if (preamble.Contains($"for (int k = 0; k < {bank}.length(); k++) {bank}[k] = ", StringComparison.Ordinal))
        {
            return true;
        }

        int count = int.Parse(declaration.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        for (int i = 0; i < count; i++)
        {
            if (!preamble.Contains($"{bank}[{i}] = ", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    [Fact]
    public void EveryRegisterBankStartsDefinedInBothStages()
    {
        int vertex = 0, fragment = 0;
        List<string> undefined = [], byGlsl = [];
        foreach ((string name, GxpProgram program, ShaderHints hints) in ShaderGeneratorVersionTests.Cases())
        {
            GeneratedShader generated;
            try
            {
                generated = ShaderGenerator.Generate(program, hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);
            }
            catch (Exception)
            {
                // programs the translator rejects produce no shader, in either form
                Assert.ThrowsAny<Exception>(() => ShaderGenerator.Generate(program, hints));
                continue;
            }

            if (generated.IsVertex)
            {
                vertex++;
            }
            else
            {
                fragment++;
            }

            SpirvReader? module = generated.Spirv == null ? null : SpirvReader.Read(generated.Spirv);
            if (module == null)
            {
                Assert.False(string.IsNullOrEmpty(generated.NoModuleReason), name);
                byGlsl.Add($"{name}: {generated.NoModuleReason}");
            }

            foreach (string bank in s_banks)
            {
                // a fragment program's output registers keep what the tile holds (TileWord1: the word an earlier
                // program of the scene left), so they are not cleared
                if (bank == "o" && !generated.IsVertex)
                {
                    continue;
                }

                if (!(module == null ? Initialized(generated.Glsl, bank) : Initialized(module, bank)))
                {
                    undefined.Add($"{name}: {bank}");
                }
            }
        }

        Assert.True(vertex > 0 && fragment > 0, $"cases: {vertex} vertex, {fragment} fragment");
        output.WriteLine($"{byGlsl.Count} of {vertex + fragment} not translated: {string.Join("; ", byGlsl)}");
        Assert.True(undefined.Count == 0, $"{undefined.Count} register banks start undefined, e.g. {string.Join("; ", undefined.Take(8))}");
    }

    /// <summary>The pattern of the shard program: a secondary attribute past every container, literal and secondary
    /// program write is read; it reads zero, like the registers loaded with zero, not what the GPU held.</summary>
    [Fact]
    public void AnUnloadedSecondaryAttributeReadsZero()
    {
        GxpProgram program = new(RendererTextureTests.VertexGxp(), 0x82000000);
        SpirvReader module = SpirvModules.Read(program, new ShaderHints(new uint[16], [(0u, 4, 0)], 0));
        Assert.True(ZeroesTheBank(module, module.StoresTo("sa").First(), "sa"), "sa does not start with zeros");
        Assert.True(Initialized(module, "sa"), "sa is used before it is zero");
    }
}
