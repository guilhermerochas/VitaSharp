using System.Globalization;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Which values get a variable of their own: all but the names (<see cref="Val.IsName"/>). The rule was the look of the GLSL
/// text the translator wrote (under 24 letters, digits and <c>_ . [ ]</c>); the property says the same without it, so that the
/// SPIR-V stays the bytes it was.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    /// <summary>A variable, a part of one at fixed places, or a number without a sign or an exponent, as
    /// <see cref="SpirvReader"/> writes them.</summary>
    private static readonly Regex s_name = new(@"^[A-Za-z0-9_.]+(\[[0-9]+\][A-Za-z0-9_.]*)*$", RegexOptions.CultureInvariant);

    /// <summary>The rule for a number: digits and a point say all of it. A float that is not a normal one is written by its
    /// bits.</summary>
    private static bool IsPlain(char kind, uint bits)
    {
        if (kind == 'f')
        {
            float value = BitConverter.UInt32BitsToSingle(bits);
            return bits == 0 || (float.IsNormal(value) && value.ToString("R", CultureInfo.InvariantCulture).All(letter => char.IsAsciiDigit(letter) || letter == '.'));
        }

        return kind != 'i' || (int)bits >= 0;
    }

    /// <summary>A constant is a name when it is plain; what is computed or put together is none.</summary>
    private static bool IsPlainConstant(Val value) => value.Node is { Op: ShaderOp.Constant } constant && IsPlain(constant.Kind, constant.Data);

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

    /// <summary>Values and whether each is a name.</summary>
    private static IEnumerable<(string What, Val Value, bool IsName)> ValuesOfEveryKind(IShaderEmitter emitter)
    {
        var translator = new UsseTranslator(new GxpProgram(FragmentGxp(0), 0x81000000), emitter);
        foreach (float value in FloatsOfEveryKind())
        {
            yield return ($"float 0x{BitConverter.SingleToUInt32Bits(value):X8}", translator.Literal(value), IsPlain('f', BitConverter.SingleToUInt32Bits(value)));
        }

        foreach (int value in new[] { 0, 1, -1, int.MaxValue, int.MinValue })
        {
            yield return ($"int {value}", translator.Literal(value), value >= 0);
            yield return ($"uint {(uint)value}", translator.Literal((uint)value), true);
        }

        foreach (DataType type in new[] { DataType.F32, DataType.Int32, DataType.UInt32, DataType.F16, DataType.Int16, DataType.UInt16 })
        {
            for (int number = 0; number < 64; number++)
            {
                for (int mask = 1; mask < 16; mask++)
                {
                    Val loaded = translator.Load(Operand.Make(0) with { Bank = Bank.FpConstant, Num = number, Type = type }, mask);
                    // a word of the 32-bit table is written by its bits as a float or an int (the text was uintBitsToFloat(..u) and
                    // int(..u)): never a name; as a uint it is a plain number
                    bool byItsBits = type is DataType.F32 or DataType.Int32;
                    yield return ($"constant {number} as {type}, mask {mask}", loaded, !byItsBits && IsPlainConstant(loaded));
                }
            }
        }

        Val word = emitter.Word(Bank.SecAttr, 255), sum = emitter.Apply(ShaderOp.Add, 'f', 1, word, word), minusOne = translator.Literal(-1f);
        Val sums = emitter.Apply(ShaderOp.Add, 'f', 4, emitter.Splat(word, 4), emitter.Splat(sum, 4)), integer = emitter.IndexRegister(1);
        (string What, Val Value, bool IsName)[] vectors =
        [
            ("input", emitter.Input(15, 'f', 4, centroid: false), true),
            ("integer input", emitter.Input(15, 'u', 4, centroid: false), true),
            ("centroid input", emitter.Input(13, 'f', 4, centroid: true), true),
            ("output", emitter.Output(12), true),
            ("global", emitter.Global('f', 4), true),
            ("fragment position", emitter.BuiltIn(ShaderBuiltIn.FragCoord), true),
            ("position", emitter.BuiltIn(ShaderBuiltIn.Position), true),
            ("variable of a vector", emitter.Declare(sums), true),
            ("word in each component", emitter.Splat(word, 4), false),
            ("sum of vectors", sums, false),
            ("four words of memory", emitter.MemoryQuad(integer), false),
        ];
        (string What, Val Value, bool IsName)[] scalars =
        [
            ("word", word, true), ("sum", sum, false), ("-1", minusOne, false), ("1E-05", translator.Literal(1E-05f), false), ("2", translator.Literal(2f), true),
            ("index register", integer, true), ("predicate", emitter.Predicate(3), true), ("clip distance", emitter.ClipDistance(7), true),
            ("word of a buffer", emitter.BufferWord(0, 16383), true),
            ("word at an index", emitter.WordAt(Bank.Temp, integer), false),
            ("word by a switch", emitter.WordBySwitch(Bank.Temp, integer), false),
            ("word of the thread buffer", emitter.ThreadWord(emitter.Apply(ShaderOp.ShiftRight, 'i', 1, integer, translator.Literal(2))), false),
            ("word of memory", emitter.MemoryWord(integer), false),
            ("conversion", emitter.Convert(integer, 'f'), false),
            ("variable", emitter.Declare(sum), true),
            ("choice", emitter.Choose(emitter.Predicate(0), word, sum), false),
            ("true", emitter.Constant('b', 1), true),
            .. Enum.GetValues<RenderInfoField>().Select(field => (field.ToString(), emitter.RenderInfo(field), true)),
            .. Enum.GetValues<ShaderBuiltIn>().Where(builtIn => builtIn is not (ShaderBuiltIn.FragCoord or ShaderBuiltIn.Position or ShaderBuiltIn.PointCoord))
                .Select(builtIn => (builtIn.ToString(), emitter.BuiltIn(builtIn), true)),
        ];
        foreach ((string what, Val scalar, bool isName) in scalars)
        {
            yield return (what, scalar, isName);
            yield return ($"component of {what}", emitter.Component(scalar, 0), isName);
            yield return ($"vector of one: {what}", emitter.Compose([scalar], scalar.K), isName);
            yield return ($"once {what}", emitter.Splat(scalar, 1), isName);
            yield return ($"three times {what}", emitter.Splat(scalar, 3), false);
            yield return ($"{what} twice", emitter.Compose([scalar, scalar], scalar.K), false);
        }

        // the components of a name are one
        foreach ((string what, Val vector, bool isName) in vectors)
        {
            yield return (what, vector, isName);
            yield return ($"w of {what}", emitter.Component(vector, 3), isName);
            yield return ($"y of xyz of {what}", emitter.Component(emitter.Swizzle(vector, "xyz"), 1), isName);
            foreach (string components in new[] { "x", "xy", "xyzw" })
            {
                yield return ($"{components} of {what}", emitter.Swizzle(vector, components), isName);
            }
        }
    }

    /// <summary>Constants with a sign, an exponent or written by their bits, components of a name, vectors of one.</summary>
    [Fact]
    public void ANameIsWhatTheTextCalledSimple()
    {
        var emitter = new SpirvEmitter();
        (string What, Val Value, bool IsName)[] values = [.. ValuesOfEveryKind(emitter)];
        string[] different = [.. values.Where(one => one.Value.IsName != one.IsName).Select(one => $"{one.What} (IsName {one.Value.IsName})").Distinct()];
        Assert.True(different.Length == 0, $"{different.Length} of {values.Length} values: {string.Join("; ", different.OrderBy(text => text.Length).Take(40))}");
        Assert.Contains(values, one => one.Value.IsName);
        Assert.Contains(values, one => !one.Value.IsName);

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

    private static IEnumerable<(string Name, GxpProgram Program, ShaderHints Hints)> NameCases(ShaderGenerator.FarPlaneClip farPlane)
    {
        foreach ((string name, ulong word, bool fragment, _, _) in ShaderFuzzTests.Programs())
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
            .. s_basePrograms.Concat(s_aluPrograms).Select(program => (program.Name, program.Code)),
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

    /// <summary>The variables written once, with nothing but a name: the copies of the translator. The ones of a choice, of a switch
    /// and of a loop's rounds are written more than once.</summary>
    private static string[] CopiesOfNames(SpirvReader module)
    {
        ILookup<uint, SpirvInstruction> stores = module.Find(SpirvOp.Store).ToLookup(store => store.Operands[0]);
        return
        [
            .. module.Find(SpirvOp.Variable).Where(variable => (SpirvStorage)variable.Operands[0] == SpirvStorage.Function)
                .Select(variable => (Name: module.NameOf(variable.Result), Stores: stores[variable.Result].ToArray()))
                .Where(local => local.Stores.Length == 1 && s_name.IsMatch(module.Describe(local.Stores[0].Operands[1])))
                .Select(local => $"{local.Name} = {module.Describe(local.Stores[0].Operands[1])}"),
        ];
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
            if (shader?.Spirv == null)
            {
                continue;
            }

            translated++;
            string[] found = CopiesOfNames(SpirvReader.Read(shader.Spirv));
            if (found.Length > 0)
            {
                copies.Add($"{name}: {found[0]}");
            }
        }

        Assert.True(translated > 5_000, $"only {translated} programs");
        Assert.True(copies.Count == 0, $"{copies.Count} of {translated} programs: {string.Join("; ", copies.Take(20))}");
    }

    /// <summary>A memory load of a program without uniform data reads zeros (fetchMemory's fallback): the zero goes into the
    /// registers itself, not through a variable that only holds it. One word and four (the 128-bit loads of the Mali profile).</summary>
    [Theory]
    [InlineData(1u)]
    [InlineData(4u)]
    public void AMemoryLoadWithoutUniformDataIsNoCopyOfAZero(uint words)
    {
        ShaderGenerator.DeviceOptions mali = s_deviceProfiles.Single(device => device.Name == "Mali").Options;
        GeneratedShader shader = Direct(FlowGxp([LoadWords(0, words), ShowBytes(Result)]), s_noHints, mali);
        AssertValid(shader, $"load of {words}");
        Assert.Empty(shader.UniformBuffers);
        string[] copies = CopiesOfNames(SpirvReader.Read(shader.Spirv!));
        Assert.True(copies.Length == 0, $"{copies.Length} copies: {string.Join("; ", copies)}");
    }

    /// <summary>r0-r1 = max(r0-r1.yzxw, -35456): the third component reads the first as it was before the instruction (the test
    /// game's alu_overwritten_source).</summary>
    [Fact]
    public void AnInstructionThatOverwritesItsSourceReadsItFirst()
    {
        ulong code = UsseEncoding.Encode("00010pppsrrydcbawwwwneeeemmoiittkkllffffffzzzzzzzggghhhhhhjjjjjj",
            ('s', 1), ('r', 1), ('c', 1), ('z', 0x11) /* YZXW */, ('e', 15), ('g', 6) /* max */, ('a', 1), ('l', 1) /* constants */, ('j', 20));
        Assert.Equal(0x10A507801008E014ul, code);
        SpirvReader module = Reader(Direct(FlowGxp([code]), s_noHints, s_options));
        SpirvInstruction bound = Assert.Single(module.Find(SpirvOp.Store), store => module.Describe(store.Operands[1]) is string value
            && value.Contains("FMax(", StringComparison.Ordinal) && value.Contains("-35456", StringComparison.Ordinal));
        string name = module.Place(bound.Operands[0]);
        Assert.StartsWith("local", name, StringComparison.Ordinal);
        SpirvInstruction[] results = [.. module.StoresTo("r").Where(store => module.Place(store.Operands[0]) != "r")]; // past the zeros of the whole bank
        Assert.All(results, store => Assert.True(module.RunsBefore(bound, store), "a register is written before its old value is read"));
        // the halves are packed into the words of r through a local of each word: the third component goes into the local of
        // r0.y (its first half) and that local into r0.y, after the bound value was computed
        SpirvInstruction third = Assert.Single(module.Find(SpirvOp.Store), store => module.Describe(store.Operands[1]) == $"{name}.z");
        string half = module.Place(third.Operands[0]);
        Assert.StartsWith("local", half, StringComparison.Ordinal);
        SpirvInstruction word = Assert.Single(results, store => module.Describe(store.Operands[1]).Contains($"PackHalf2x16({half[..half.IndexOf('.', StringComparison.Ordinal)]})", StringComparison.Ordinal));
        Assert.Equal("r[0].y", module.Place(word.Operands[0]));
        Assert.True(module.RunsBefore(bound, third) && module.RunsBefore(third, word), "the third component is not the bound value's");
    }
}
