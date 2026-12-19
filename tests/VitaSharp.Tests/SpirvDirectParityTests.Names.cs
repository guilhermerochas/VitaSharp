using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Which values get a variable of their own: all but the names (<see cref="Val.IsName"/>). The rule was the look of the GLSL
/// text (under 24 letters, digits and <c>_ . [ ]</c>); the property says the same without reading it, so that the GLSL and the
/// SPIR-V stay the bytes they were.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    /// <summary>The rule the text gave.</summary>
    private static bool LooksSimple(string text) => text.Length < 24 && text.All(letter => char.IsLetterOrDigit(letter) || letter is '_' or '.' or '[' or ']');

    private static readonly Regex s_copyOfAName = new(@" t[0-9]+ = [A-Za-z0-9_.\[\]]{1,23};", RegexOptions.CultureInvariant);

    /// <summary>Floats of every kind: a step over all the bit patterns, the powers of ten and the neighbours of each place where
    /// the text changes form.</summary>
    private static IEnumerable<float> FloatsOfEveryKind()
    {
        for (ulong bits = 0; bits <= uint.MaxValue; bits += 40_503)
        {
            yield return BitConverter.UInt32BitsToSingle((uint)bits);
        }

        uint[] edges = [0, 0x00800000, 0x7F800000, 0x80000000, 0xFF800000, .. Enumerable.Range(-12, 25).Select(power => BitConverter.SingleToUInt32Bits(MathF.Pow(10, power)))];
        foreach (uint edge in edges)
        {
            for (uint distance = 0; distance <= 600; distance++)
            {
                yield return BitConverter.UInt32BitsToSingle(unchecked(edge + distance - 300));
            }
        }
    }

    private static IEnumerable<Val> ValuesOfEveryKind(IShaderEmitter emitter)
    {
        var translator = new UsseTranslator(new GxpProgram(FragmentGxp(0), 0x81000000), emitter);
        foreach (float value in FloatsOfEveryKind())
        {
            yield return translator.Literal(value);
        }

        foreach (int value in new[] { 0, 1, -1, int.MaxValue, int.MinValue })
        {
            yield return translator.Literal(value);
            yield return translator.Literal((uint)value);
        }

        foreach (DataType type in new[] { DataType.F32, DataType.Int32, DataType.UInt32, DataType.F16, DataType.Int16, DataType.UInt16 })
        {
            for (int number = 0; number < 64; number++)
            {
                for (int mask = 1; mask < 16; mask++)
                {
                    yield return translator.Load(Operand.Make(0) with { Bank = Bank.FpConstant, Num = number, Type = type }, mask);
                }
            }
        }

        Val word = emitter.Word(Bank.SecAttr, 255), sum = emitter.Apply(ShaderOp.Add, 'f', 1, word, word), minusOne = translator.Literal(-1f);
        Val sums = emitter.Apply(ShaderOp.Add, 'f', 4, emitter.Splat(word, 4), emitter.Splat(sum, 4)), integer = emitter.IndexRegister(1);
        Val[] vectors =
        [
            emitter.Input("in_attr15", 15, 'f', 4, centroid: false), emitter.Input("in_attr12[3]", 15, 'u', 4, centroid: false), emitter.Input("v_TexCoord9", 13, 'f', 4, centroid: true),
            emitter.Output("v_ClipPlanes1", 12), emitter.Global("out_color", 'f', 4), emitter.BuiltIn(ShaderBuiltIn.FragCoord), emitter.BuiltIn(ShaderBuiltIn.Position),
            emitter.Declare(sums, "t12345"), emitter.Splat(word, 4), sums, emitter.MemoryQuad(integer),
        ];
        Val[] scalars =
        [
            word, sum, minusOne, translator.Literal(1E-05f), translator.Literal(2f), integer, emitter.Predicate(3), emitter.ClipDistance(7), emitter.BufferWord("ub[16383]", 0, 16383),
            emitter.WordAt(Bank.Temp, integer), emitter.WordBySwitch(Bank.Temp, integer), emitter.ThreadWord(emitter.Apply(ShaderOp.ShiftRight, 'i', 1, integer, translator.Literal(2))), emitter.MemoryWord(integer), emitter.Convert(integer, 'f'),
            emitter.Declare(sum, "t0"), emitter.Choose(emitter.Predicate(0), word, sum), emitter.Constant("true", 'b', 1),
            .. Enum.GetValues<RenderInfoField>().Select(emitter.RenderInfo),
            .. Enum.GetValues<ShaderBuiltIn>().Where(builtIn => builtIn is not (ShaderBuiltIn.FragCoord or ShaderBuiltIn.Position or ShaderBuiltIn.PointCoord)).Select(emitter.BuiltIn),
        ];
        foreach (Val scalar in scalars)
        {
            yield return scalar;
            yield return emitter.Component(scalar, 0);
            yield return emitter.Compose([scalar], scalar.K);
            yield return emitter.Splat(scalar, 1);
            yield return emitter.Splat(scalar, 3);
            yield return emitter.Compose([scalar, scalar], scalar.K);
        }

        foreach (Val vector in vectors)
        {
            yield return vector;
            yield return emitter.Component(vector, 3);
            yield return emitter.Component(emitter.Swizzle(vector, "xyz"), 1);
            foreach (string components in new[] { "x", "xy", "xyzw" })
            {
                yield return emitter.Swizzle(vector, components);
            }
        }
    }

    /// <summary>Constants with a sign, an exponent or written by their bits, components of a name, vectors of one.</summary>
    [Fact]
    public void ANameIsWhatTheTextCalledSimple()
    {
        foreach (IShaderEmitter emitter in new IShaderEmitter[] { new GlslEmitter(), new SpirvEmitter() })
        {
            Val[] values = [.. ValuesOfEveryKind(emitter)];
            string[] different = [.. values.Where(value => value.IsName != LooksSimple(value.E)).Select(value => $"{value.E} (IsName {value.IsName})").Distinct()];
            Assert.True(different.Length == 0, $"{emitter.GetType().Name}, {different.Length} of {values.Length} values: {string.Join("; ", different.OrderBy(text => text.Length).Take(40))}");
            Assert.Contains(values, value => value.IsName);
            Assert.Contains(values, value => !value.IsName);

            var translator = new UsseTranslator(new GxpProgram(FragmentGxp(0), 0x81000000), emitter);
            foreach (float bound in new[] { -0f, -1f, 1E-05f, 1E+09f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon })
            {
                Assert.False(translator.Literal(bound).IsName, $"{bound} is a name");
            }

            foreach (float plain in new[] { 0f, 1f, 0.0001f, 999_999_940f })
            {
                Assert.True(translator.Literal(plain).IsName, $"{plain} is not a name");
            }
        }
    }

    private static IEnumerable<(string Name, GxpProgram Program, ShaderHints Hints)> NameCases(ShaderGenerator.FarPlaneClip farPlane)
    {
        foreach ((string name, ulong word, bool fragment, string? _, Exception? _) in ShaderFuzzTests.Programs())
        {
            ulong[] code = fragment ? [word] : [word, 0x6081000460600003, 0x50C9000A20200180];
            yield return ($"fuzz {name}", ShaderGlslSnapshotTests.CodeProgram(code, fragment), s_noHints);
        }

        // eight random instructions in a row: registers read again after they were written
        var random = new Random(20261219);
        for (int n = 0; n < 1000; n++)
        {
            ulong[] code = new ulong[8];
            for (int i = 0; i < code.Length; i++)
            {
                code[i] = ((ulong)random.Next(1, 18) << 59) | (uint)random.Next() | ((ulong)(uint)random.Next(1 << 24) << 32);
            }

            yield return ($"sequence {n}", ShaderGlslSnapshotTests.CodeProgram(code, fragment: (n & 1) != 0), s_noHints);
        }

        foreach ((string name, GxpProgram program, ShaderHints hints) in ShaderGeneratorVersionTests.Cases())
        {
            yield return ($"version {name}", program, hints);
        }

        int read = 0;
        foreach ((GxpProgram program, ShaderHints hints) in TextureReadPrograms.All())
        {
            yield return ($"texture read {read++}", program, hints);
        }

        // with PixelAccessPrograms.Cases
        foreach ((string name, byte[] gxp, ShaderHints hints) in ProfileCases(farPlane))
        {
            yield return ($"profile {name}", new GxpProgram(gxp, 0x81000000), hints);
        }

        foreach (VertexAttribute attribute in s_drawnAttributes.Concat(AllAttributes()))
        {
            yield return ("attribute", new GxpProgram(attribute.Program(), 0x81000000), attribute.Hints());
        }

        (string Name, ulong[] Code)[] codes =
        [
            .. CoveredPrograms(out _).Select(program => ($"covered {program.Code:X16}", new[] { program.Code })), .. TestedPrograms(out _).Select(program => (program.Name, program.Code)),
            .. AllColourPrograms(), .. s_flowPrograms.Select(program => (program.Key, program.Value.Code)),
        ];
        foreach ((string name, ulong[] code) in codes)
        {
            yield return (name, new GxpProgram(FlowGxp(code), 0x81000000), s_noHints);
        }

        foreach (byte[] gxp in (byte[][])[UniformFragmentGxp(), PointerFragmentGxp(), PointCoordinateGxp(), DiscardingGxp(0), .. s_iteratedColourPrograms, .. StorePrograms()])
        {
            yield return ("fragment", new GxpProgram(gxp, 0x81000000), s_noHints);
        }
    }

    /// <summary>Every synthetic program of the shader tests on each kind of device; null where the translation throws.</summary>
    private static IEnumerable<(string Name, GeneratedShader? Shader)> TranslatedOnEveryDevice(string? only = null)
    {
        foreach ((string profile, ShaderGenerator.DeviceOptions options) in s_deviceProfiles.Where(device => only == null || device.Name == only))
        {
            foreach ((string name, GxpProgram program, ShaderHints hints) in NameCases(options.FarPlane))
            {
                GeneratedShader? shader = null;
                try
                {
                    shader = ShaderGenerator.Generate(program, hints, options, spirvDirect: true);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    // random words the translator refuses
                }

                yield return ($"{profile}, {name}", shader);
            }
        }
    }

    /// <summary>A name the translator no longer knows as one would be copied to a variable first. One device is enough here (the one
    /// with the 128-bit loads): the recorded hashes have them all.</summary>
    [Fact]
    public void NoVariableIsOnlyACopyOfAName()
    {
        var copies = new List<string>();
        int translated = 0;
        foreach ((string name, GeneratedShader? shader) in TranslatedOnEveryDevice("Mali"))
        {
            if (shader == null)
            {
                continue;
            }

            translated++;
            if (s_copyOfAName.Match(shader.Glsl) is { Success: true } copy)
            {
                copies.Add($"{name}: {copy.Value.Trim()}");
            }
        }

        Assert.True(translated > 5_000, $"only {translated} programs");
        Assert.True(copies.Count == 0, $"{copies.Count} of {translated} programs: {string.Join("; ", copies.Take(20))}");
    }

    /// <summary>r0-r1 = max(r0-r1.yzxw, -35456): the third component reads the first as it was before the instruction (the test
    /// game's alu_overwritten_source).</summary>
    [Fact]
    public void AnInstructionThatOverwritesItsSourceReadsItFirst()
    {
        ulong code = UsseEncoding.Encode("00010pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj",
            ('s', 1), ('r', 1), ('c', 1), ('z', 0x11) /* YZXW */, ('e', 15), ('g', 6) /* max */, ('a', 1), ('l', 1) /* constants */, ('j', 20));
        Assert.Equal(0x10A507801008E014ul, code);
        string glsl = Direct(FlowGxp([code]), s_noHints, s_options).Glsl;
        Match bound = Regex.Match(glsl, @"vec4 (t\d+) = max\(.*-35456\.0.*\);");
        Assert.True(bound.Success, glsl);
        Assert.True(glsl.IndexOf($"{bound.Groups[1].Value}.z", StringComparison.Ordinal) > bound.Index, glsl);
    }
}
