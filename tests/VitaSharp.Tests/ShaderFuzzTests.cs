using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// The USSE translator over every opcode group with pseudo-random operand fields, in vertex and fragment programs: a
/// game can hand the GPU any program, so the translation must never throw (a throw on the GPU worker drops the
/// draw), and the module it writes must be valid SPIR-V, which the renderer gives to the driver.
/// </summary>
[Collection("guest")]
public sealed class ShaderFuzzTests
{
    private static GxpProgram Program(ulong[] code, bool fragment)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }

        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        return new GxpProgram(d, 0x81000000);
    }

    /// <summary>12 programs per opcode (bits 59-63) and stage, from a fixed seed: (name, instruction word, shader or the
    /// exception the translation threw).</summary>
    internal static IEnumerable<(string Name, ulong Word, bool Fragment, GeneratedShader? Shader, Exception? Error)> Programs()
    {
        var rng = new Random(20261110);
        for (uint opcode = 0; opcode < 32; opcode++)
        {
            for (int n = 0; n < 12; n++)
            {
                ulong low = (ulong)(uint)rng.Next() | ((ulong)(uint)rng.Next(1 << 27) << 32);
                ulong word = ((ulong)opcode << 59) | (low & ((1UL << 59) - 1));
                foreach (bool fragment in new[] { false, true })
                {
                    // the instruction, then the plain moves that write the position (vertex) as in the other tests
                    ulong[] code = fragment ? [word] : [word, 0x6081000460600003, 0x50C9000A20200180];
                    GeneratedShader? shader = null;
                    Exception? error = null;
                    try
                    {
                        shader = RegisterModules.Translate(Program(code, fragment), new ShaderHints([], [], 0x00000000, false, 0));
                    }
                    catch (Exception e)
                    {
                        error = e;
                    }
                    yield return ($"{(fragment ? "fs" : "vs")} 0x{word:X16}", word, fragment, shader, error);
                }
            }
        }
    }

    [Fact]
    public void EveryOpcodeTranslatesWithoutThrowing()
    {
        var all = Programs().ToList();
        var throws = all.Where(p => p.Error != null).Select(p => $"{p.Name}: {p.Error!.GetType().Name}: {p.Error.Message}").ToList();
        Assert.True(throws.Count == 0, $"{throws.Count} of {all.Count} translations threw: " + string.Join(" | ", throws.Take(15)));
    }

    private static GeneratedShader Translate(ulong word, bool fragment) =>
        RegisterModules.Translate(Program(fragment ? [word] : [word, 0x6081000460600003, 0x50C9000A20200180], fragment),
            new ShaderHints([], [], 0x00000000, false, 0));

    /// <summary>The fuzz programs that did not compile: a derivative in a vertex program (the USSE takes it across the
    /// pixel quad, which a vertex has none of: 0), DEPTHF in a vertex program (no fragment depth: ignored) and the
    /// index bank past its two registers (i.l / i.h: a write changes nothing, a read gives 0).</summary>
    [Fact]
    public void StageAndRegisterLimitsFollowTheHardware()
    {
        const ulong Dsx = 0x0DBA30DF384131F5, Depthf = 0xFB7092E470237659, Index = 0x1A3B247670E1028A;
        Assert.False(TakesDerivatives(Translate(Dsx, false)));
        Assert.True(TakesDerivatives(Translate(Dsx, true)));
        GeneratedShader v = Translate(Depthf, false);
        Assert.DoesNotContain("FragDepth", RegisterModules.VariableNames(RegisterModules.Read(v)));
        Assert.Contains("DEPTHF in a vertex program (ignored)", v.Warnings);
        Assert.NotEmpty(RegisterModules.Read(Translate(Depthf, true)).StoresTo("FragDepth"));
        GeneratedShader i = Translate(Index, true);
        Assert.Contains(i.Warnings, w => w.StartsWith("write to index register", StringComparison.Ordinal));
        Assert.DoesNotContain(RegisterModules.Places(RegisterModules.Read(i)), place => place.StartsWith("idx[", StringComparison.Ordinal) && place is not ("idx[0]" or "idx[1]"));

        static bool TakesDerivatives(GeneratedShader shader) =>
            RegisterModules.Read(shader).Instructions.Any(instruction => instruction.Op is SpirvOp.DPdx or SpirvOp.DPdy);
    }

    /// <summary>Every program has a whole module, valid for spirv-val where it is installed.</summary>
    [Fact]
    public void EveryTranslationGivesAWholeModule()
    {
        var all = Programs().Where(p => p.Shader != null).ToList();
        string[] missing = [.. all.Where(p => p.Shader!.Spirv == null).Select(p => $"{p.Name}: {p.Shader!.NoModuleReason}")];
        Assert.True(missing.Length == 0, $"{missing.Length} of {all.Count} programs were not translated: " + string.Join(" | ", missing.Take(15)));

        string?[] checkedModules = ModuleCheck.Errors([.. all.Select(p => p.Shader!.Spirv!)]);
        string[] errors = [.. all.Zip(checkedModules).Where(pair => pair.Second != null).Select(pair => $"{pair.First.Name}: {pair.Second}")];
        Assert.True(errors.Length == 0, $"{errors.Length} of {all.Count} programs have no valid module: " + string.Join(" | ", errors.Take(15)));
    }

    /// <summary>A whole module with a value of the wrong type is told, alone and among the others.</summary>
    [SpirvValidatorFact]
    public void AWholeModuleWithAnInvalidOperandIsTold()
    {
        byte[] valid = Programs().First(p => p.Shader?.Spirv != null).Shader!.Spirv!;
        byte[] invalid = ModuleCheck.WithAStoreOfTheWrongType(valid);

        Assert.Null(ShaderCorpusTable.ModuleError(invalid));
        Assert.StartsWith("spirv-val: ", ModuleCheck.Error(invalid));
        Assert.Equal([true, false, true], ModuleCheck.Errors([valid, invalid, valid]).Select(error => error == null));
    }
}
