using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// The colour instructions (SOP2, SOP2M, SOP3), the C10 data they and VPCK read and write, and the registers that hold the
/// pixel's position (G23, G24, G43), written as SPIR-V. Each colour program loads edge values, runs one instruction over them
/// and the bits of the coordinate, and shows the four bytes of one word of the result as the colour.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    private const string Sop2Pattern = "10000ppcsnaaderbmooofllggghhhittkkjjqqqqqqquvvwwxyzzzzzzzAAAAAAA";
    private const string Sop2mPattern = "10010ppmsnccderbowwwwaalllfff-ttkkgguuuuuuu-------hhhhhhhiiiiiii";
    private const string Sop3Pattern = "10001ppcsnooderbmallfgghhhiiikttjjqquuuuuuuvvvvvvvwwwwwwwxxxxxxx";
    private const string I32Mad2Pattern = "11010ppp-nssdercbooo00iga0000kttffhhjjjjjjjlllllllmmmmmmmqqqqqqq";

    private const uint C10Operand = 0x40, SpecialBank = 1, GlobalRegister = 0x40, PackedC10 = 7, PackedF32 = 6;

    /// <summary>A colour instruction: every value of every field in <paramref name="Fields"/> is in some program.</summary>
    /// <param name="Sources">number and bank field of each source</param>
    /// <param name="Primary">the bank field's value for the primary attributes, per source (0 is the temporaries)</param>
    /// <param name="Destination">the destination's number field</param>
    private sealed record ColourInstruction(string Name, string Pattern, (char Field, uint[] Values)[] Fields, string[] Sources, uint[] Primary, char Destination);

    private static readonly uint[] s_flag = [0, 1], s_fourOperations = [0, 1, 2, 3], s_vectorFactors = [0, 2, 3, 6, 7], s_colourFactors = [0, 2, 3, 4, 5, 6, 7];

    private static readonly ColourInstruction[] s_colourInstructions =
    [
        new("SOP2", Sop2Pattern,
            [
                ('g', [0, 1, 2, 3, 4]), ('h', [0, 1, 2, 3, 4]), ('a', [0, 1, 2]), ('l', [0, 1, 2]), ('v', s_fourOperations), ('w', s_fourOperations),
                ('c', s_flag), ('m', s_flag), ('f', s_flag), ('i', s_flag), ('u', s_flag), ('o', s_flag),
            ],
            ["zk", "Aj"], [PrimaryAttribute, PrimaryAttribute], 'q'),
        new("SOP2M", Sop2mPattern,
            [
                ('l', s_vectorFactors), ('f', s_vectorFactors), ('c', s_fourOperations), ('a', s_fourOperations), ('m', s_flag), ('o', s_flag),
                ('w', [.. Enumerable.Range(1, 15).Select(mask => (uint)mask)]),
            ],
            ["hk", "ig"], [PrimaryAttribute, PrimaryAttribute], 'u'),
        new("SOP3", Sop3Pattern,
            [
                ('h', s_colourFactors), ('i', s_colourFactors), ('l', s_fourOperations), ('o', s_flag), ('g', s_flag), ('c', s_flag), ('m', s_flag), ('a', s_flag),
            ],
            ["vk", "wj", "xq"], [1, PrimaryAttribute, PrimaryAttribute], 'u'),
    ];

    /// <summary>One program with <paramref name="value"/> in <paramref name="field"/>, the other fields drawn.</summary>
    /// <param name="c10">the operands are C10 or U8 at random, at least one of them C10; else all are U8</param>
    private static (string Name, ulong[] Code) ColourProgram(ColourInstruction instruction, char field, uint value, bool c10, Random random)
    {
        var fields = new List<(char Field, uint Value)>();
        foreach ((char other, uint[] values) in instruction.Fields)
        {
            fields.Add((other, other == field ? value : values[random.Next(values.Length)]));
        }

        int operands = instruction.Sources.Length + 1;
        int formats = c10 ? random.Next(1, 1 << operands) : 0;
        uint Format(int operand) => (formats & (1 << operand)) != 0 ? C10Operand : 0;
        for (int source = 0; source < instruction.Sources.Length; source++)
        {
            fields.Add((instruction.Sources[source][0], (uint)random.Next(4) | Format(source)));
            fields.Add((instruction.Sources[source][1], random.Next(2) == 0 ? Temporary : instruction.Primary[source]));
        }

        bool packed = Format(operands - 1) != 0;
        fields.Add((instruction.Destination, Result | Format(operands - 1)));

        // the words the instruction writes: four bytes, or the colour in one word and the alpha in the next
        uint repeats = 1 + fields.Find(entry => instruction.Name == "SOP2" && entry.Field == 'o').Value;
        uint mask = instruction.Name == "SOP2M" ? fields.Find(entry => entry.Field == 'w').Value : 15; // alpha is bit 0
        var written = new List<uint>();
        for (uint repeat = 0; repeat < repeats; repeat++)
        {
            if (!packed || (mask & 0b1110) != 0)
            {
                written.Add(Result + repeat * 2);
            }

            if (packed && (mask & 1) != 0)
            {
                written.Add(Result + repeat * 2 + 1);
            }
        }

        ulong[] load = [.. new uint[] { 0, 1, 2, 3, Result, Result + 1, Result + 2, Result + 3 }.Select(register => Load(register, s_edges[random.Next(s_edges.Length)]))];
        string name = $"{instruction.Name} {field}={value} {(c10 ? $"C10 {formats:X}" : "U8")}";
        return (name, [.. load, UsseEncoding.Encode(instruction.Pattern, [.. fields]), ShowBytes(written[random.Next(written.Count)])]);
    }

    private static IEnumerable<(string Name, ulong[] Code)> ColourPrograms()
    {
        var random = new Random(20261218);
        foreach (ColourInstruction instruction in s_colourInstructions)
        {
            foreach ((char field, uint[] values) in instruction.Fields)
            {
                foreach (uint value in values)
                {
                    yield return ColourProgram(instruction, field, value, c10: false, random);
                    yield return ColourProgram(instruction, field, value, c10: true, random);
                }
            }
        }
    }

    /// <summary>VPCK to C10 with every write mask, and from C10.</summary>
    private static IEnumerable<(string Name, ulong[] Code)> C10PackPrograms()
    {
        for (uint mask = 1; mask < 16; mask++)
        {
            ulong pack = UsseEncoding.Encode(VpckPattern, ('t', PackedC10), ('f', PackedF32), ('m', mask), ('g', Result),
                ('k', PrimaryAttribute), ('l', PrimaryAttribute), ('w', 1), ('i', 1), ('j', 2), ('o', 3));
            for (uint word = 0; word < 2; word++)
            {
                yield return ($"VPCK to C10, mask {mask:X}, word {word}", [Load(Result, 0x12345678), Load(Result + 1, 0x2468ACE1), pack, ShowBytes(Result + word)]);
            }
        }

        yield return ("VPCK from C10", [UsseEncoding.Encode(VpckPattern, ('t', PackedF32), ('f', PackedC10), ('m', 15), ('b', PrimaryAttribute),
            ('k', PrimaryAttribute), ('i', 1), ('j', 2), ('o', 3))]);
    }

    private static readonly uint[] s_pixelRegisters = [GlobalRegisters.QuadrantX, GlobalRegisters.TileY, GlobalRegisters.TileXY];

    /// <summary>pa0-pa3 = the four bytes of pa0, 0 to 1.</summary>
    private static readonly ulong s_showPa0 = UsseEncoding.Encode(VpckPattern,
        ('t', PackedF32), ('m', 15), ('b', PrimaryAttribute), ('k', PrimaryAttribute), ('h', 1), ('i', 1), ('j', 2), ('o', 3));

    /// <summary>I32MAD2: the word <see cref="Result"/> = 0 * 0 + the whole global register.</summary>
    private static ulong[] WholePixelRegister(uint register, bool signed) =>
    [
        Load(0, 0), Load(1, 0),
        UsseEncoding.Encode(I32Mad2Pattern, ('j', Result), ('m', 1), ('c', 1), ('h', SpecialBank), ('q', GlobalRegister | register), ('i', signed ? 1u : 0)),
        ShowBytes(Result),
    ];

    /// <summary>VTST: predicate 0 = a channel of the global register is not 0, as F16 or F32.</summary>
    private static ulong TestPixelRegister(uint register, bool halves, uint channel) => UsseEncoding.Encode(TestPattern,
        ('s', 1), ('a', halves ? 0u : 1), ('u', 14) /* subtract */, ('i', (uint)Test.NotEqual >> 2), ('z', (uint)Test.NotEqual & 1), ('h', channel),
        ('k', SpecialBank), ('c', 1), ('j', GlobalRegister | register), ('f', Temporary), ('q', 2));

    private static IEnumerable<(string Name, ulong[] Code)> PixelRegisterPrograms()
    {
        foreach (uint register in s_pixelRegisters)
        {
            yield return ($"G{register} as U32", WholePixelRegister(register, signed: false));
            yield return ($"G{register} as S32", WholePixelRegister(register, signed: true));
            foreach ((uint type, string name, uint components) in new[] { (0u, "U8", 4u), (1u, "S8", 4u), (2u, "O8", 4u), (3u, "U16", 2u), (4u, "S16", 2u) })
            {
                for (uint component = 0; component < components; component++)
                {
                    yield return ($"G{register} as {name} {component}", [GlobalRegisterPixelTests.PackGlobal(register, type, component), s_showPa0]);
                }
            }

            yield return ($"G{register} as F16", [Load(4, 0), Load(5, 0), s_colourIsCoordinate, TestPixelRegister(register, halves: true, 0), Kill(0), s_output]);
            yield return ($"G{register} in SOP2", [Load(1, 0xFFFFFFFF), UsseEncoding.Encode(Sop2Pattern, ('g', 3), ('h', 2), ('a', 1), ('l', 2), ('v', 2), ('u', 1),
                ('r', 1), ('k', SpecialBank), ('z', GlobalRegister | register), ('A', 1), ('q', Result)), ShowBytes(Result)]);
        }
    }

    /// <summary>A field of 10 bits is taken with its sign, or a value is cut to 10 bits.</summary>
    private static bool ReadsOrWritesC10(SpirvReader module) =>
        module.Find(SpirvOp.BitFieldSExtract).Any(field => module.ConstantBits(field.Operands[2]) == 10)
        || module.Find(SpirvOp.BitwiseAnd).Any(cut => module.ConstantBits(cut.Operands[0]) == 0x3FF || module.ConstantBits(cut.Operands[1]) == 0x3FF);

    /// <summary>The position is divided by the resolution multiplier and taken as unsigned integers.</summary>
    private static bool ReadsTheGuestPixel(SpirvReader module) => module.Find(SpirvOp.ConvertFToU).Select(whole => module.Describe(whole.Result))
        .Any(text => text.Contains("FragCoord.x", StringComparison.Ordinal) && text.Contains($"rinfo[{(int)RenderInfoField.ResMultiplier}]", StringComparison.Ordinal));

    private static (string Name, ulong[] Code)[] AllColourPrograms() => [.. ColourPrograms(), .. C10PackPrograms(), .. PixelRegisterPrograms()];

    /// <summary>Every factor, operation, modifier, write mask and repeat of the colour instructions, with U8 and C10 operands,
    /// C10 read and written by VPCK, and the pixel's position as each type: none needs GLSL.</summary>
    [Fact]
    public void ColourInstructionsC10AndPixelRegistersAreWrittenAsValidSpirv()
    {
        var refused = new List<string>();
        var modules = new List<(string Name, GeneratedShader Shader)>();
        foreach ((string name, ulong[] code) in AllColourPrograms())
        {
            byte[] gxp = FlowGxp(code);
            GeneratedShader shader = Direct(gxp, s_noHints, s_options);
            Assert.DoesNotContain(shader.Warnings, warning => warning.Contains("selector", StringComparison.Ordinal) || warning.Contains("special", StringComparison.Ordinal));
            Assert.Equal(ShaderGenerator.Generate(new GxpProgram(gxp, 0x81000000), s_noHints, s_options).Glsl, shader.Glsl);
            modules.Add((name, shader));
            if (shader.Spirv == null)
            {
                refused.Add($"{name}: {shader.NoModuleReason}");
                continue;
            }

            SpirvReader module = Reader(shader);
            Assert.True(name.Split(' ')[0] switch
            {
                "SOP2" or "SOP2M" or "SOP3" => name.Contains("C10", StringComparison.Ordinal) ? ReadsOrWritesC10(module) : module.Find(SpirvOp.BitFieldInsert).Any(),
                "VPCK" => ReadsOrWritesC10(module),
                _ => ReadsTheGuestPixel(module),
            }, $"{name}: not the operations of its group\n{string.Join('\n', module.Lines())}");
        }

        // compared as F32 the registers are denormals, which a driver may flush: not drawn
        modules.AddRange(s_pixelRegisters.Select(register => ($"G{register} as F32", Direct(FlowGxp([Load(4, 0), Load(5, 0), TestPixelRegister(register, halves: false, 0), Kill(0)]), s_noHints, s_options))));
        Assert.True(refused.Count == 0, $"{refused.Count} of {modules.Count} programs not translated:\n{string.Join('\n', refused)}");
        foreach ((string name, GeneratedShader shader) in modules)
        {
            AssertValid(shader, name);
        }
    }

    /// <summary>The shaders of Front Wars' sprites and text: a C10 iterated colour, VPCK to C10, SOP2M, VPCK from C10.</summary>
    private static readonly byte[][] s_iteratedColourPrograms =
        [C10ColourOperandTests.ColourTimesTextureGxp(C10ColourOperandTests.s_spriteCode), C10ColourOperandTests.ColourTimesTextureGxp(ShowAlpha(C10ColourOperandTests.s_swappedCode))];

    /// <summary>The program with its last VPCK writing the alpha as green and blue too: the text program changes the alpha
    /// alone, and the frames compared here hold no alpha.</summary>
    private static ulong[] ShowAlpha(ulong[] code) => [.. code[..^1], code[^1] | UsseEncoding.Encode(VpckPattern, ('i', 3), ('j', 3))];

    [Fact]
    public void TheC10IteratedColourIsWrittenAsValidSpirv()
    {
        foreach (byte[] gxp in s_iteratedColourPrograms)
        {
            GeneratedShader shader = Direct(gxp, s_noHints, s_options);
            AssertValid(shader);
            Assert.Contains(Reader(shader).ValuesOf("pa[0].y"), value => value.Contains("1023u", StringComparison.Ordinal)); // packed in fields of 10 bits
        }
    }

    private const string ColourScene = "colour", IteratedColourScene = "iterated colour";

    /// <summary>The names of <see cref="s_iteratedColourPrograms"/>.</summary>
    private static readonly string[] s_iteratedColourNames = ["sprite", "text"];

    /// <summary>The programs whose frozen modules are the family "colour".</summary>
    internal static FrozenShaders.Case[] ColourCases =>
    [
        .. AllColourPrograms().Select(program => new FrozenShaders.Case(ColourScene, program.Name, FlowGxp(program.Code))),
        new(ColourScene, FrozenShaders.VertexCase, RendererTextureTests.VertexGxp()),
        .. s_iteratedColourPrograms.Select((gxp, i) => new FrozenShaders.Case(IteratedColourScene, s_iteratedColourNames[i], gxp)),
        new(IteratedColourScene, FrozenShaders.VertexCase, C10ColourOperandTests.WhiteColourVertexGxp()),
    ];

    private static FrozenShaders.Scene ColourReference(string scene) =>
        FrozenShaders.Load("colour").SceneOf(scene, ColourCases, s_options, FrozenShaders.RecordsNow ? FrozenShaders.Compile : null);

    /// <summary>A frame of each program, all created before the first is drawn, with the frozen modules and with the
    /// translator's own, both with the generator options of the modules.</summary>
    private (List<byte[]> Frozen, List<byte[]> Direct, string FrozenReport, string DirectReport) RenderWithFrozen(byte[][] programs, FrozenShaders.Scene scene, DrawFrame draw)
    {
        List<byte[]> frozen = Draw(scene, out string frozenReport), spirv = Draw(null, out string directReport);
        return (frozen, spirv, frozenReport, directReport);

        List<byte[]> Draw(FrozenShaders.Scene? reference, out string report) =>
            RenderFrames(out report, gpuQuirks: "", programs.Length, (harness, workload, gxm) =>
            {
                uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
                uint triangle = RendererNearPlaneTests.Triangle(harness, 0.5f, [1, 1, 1]);
                uint[] created = [.. programs.Select(program => workload.CreateFragmentProgram(program, 0))];
                for (int i = 0; i < created.Length; i++)
                {
                    draw(harness, workload, gxm, created, i, triangle, texture);
                }
            }, scene.Pin, reference: reference);
    }

    private static void ProgramScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture) =>
        RendererNearPlaneTests.Scene(harness, workload, gxm, (programs[index], triangle, texture));

    [SoftwareVulkanFact]
    [Trait("ShaderReference", "colour")]
    public void TheColourInstructionsDrawThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (string Name, ulong[] Code)[] tested = AllColourPrograms();
        byte[][] programs = [.. tested.Select(program => FlowGxp(program.Code))];
        FrozenShaders.Scene scene = ColourReference(ColourScene);
        (List<byte[]> frozen, List<byte[]> spirv, string frozenReport, string directReport) = RenderWithFrozen(programs, scene, ProgramScene);
        Assert.Empty(scene.Problems());
        // the programs, their vertex program and the workload's four, all translated
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", frozenReport);
        AssertShaderPath($"direct ({programs.Length + 5} direct, 0 not translated)", directReport);
        string[] different = [.. tested.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])).Select(program => program.Name)];
        Assert.True(different.Length == 0, $"{different.Length} of {programs.Length} programs draw other pixels: {string.Join(", ", different)}");
        int pictures = frozen.Select(image => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image))).Distinct().Count();
        Assert.True(pictures >= programs.Length / 4, $"only {pictures} different pictures in {programs.Length} programs");
        scene.Keep();
    }

    /// <summary>The comparison sees the module of another colour program: the two cases that swapped theirs, and only they, differ.</summary>
    [SoftwareVulkanFact]
    public void TheModuleOfAnotherColourProgramDrawsOtherPixels()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        string[] names = ["VPCK to C10, mask F, word 0", "VPCK from C10", "G23 as U32"];
        FrozenShaders.Case[] cases = [.. ColourCases.Where(one => one.Scene == ColourScene && (one.Name == FrozenShaders.VertexCase || names.Contains(one.Name)))];
        byte[][] programs = [.. names.Select(name => cases.Single(one => one.Name == name).Gxp)];
        var swapped = FrozenShaders.Load("colour");
        swapped.Swap(ColourScene, names[0], names[1]);
        FrozenShaders.Scene scene = swapped.SceneOf(ColourScene, cases, s_options, compile: null);
        (List<byte[]> frozen, List<byte[]> spirv, _, _) = RenderWithFrozen(programs, scene, ProgramScene);
        Assert.DoesNotContain(scene.Problems(), problem => !problem.StartsWith("left over", StringComparison.Ordinal)); // the cases not drawn here
        Assert.Equal([names[0], names[1]], names.Where((_, i) => !frozen[i].SequenceEqual(spirv[i])));
    }

    [SoftwareVulkanFact]
    [Trait("ShaderReference", "colour")]
    public void TheC10IteratedColourDrawsThePixelsOfTheFrozenModules()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        uint white = 0;
        DrawFrame draw = (harness, workload, gxm, programs, index, triangle, texture) =>
        {
            if (index == 0)
            {
                white = workload.CreateVertexProgram(C10ColourOperandTests.WhiteColourVertexGxp());
            }

            workload.Vp = white;
            RendererNearPlaneTests.Scene(harness, workload, gxm, (programs[index], triangle, texture));
        };
        FrozenShaders.Scene scene = ColourReference(IteratedColourScene);
        (List<byte[]> frozen, List<byte[]> spirv, string frozenReport, string directReport) = RenderWithFrozen(s_iteratedColourPrograms, scene, draw);
        Assert.Empty(scene.Problems());
        AssertDirect(frozenReport, s_iteratedColourPrograms.Length + 1);
        AssertDirect(directReport, s_iteratedColourPrograms.Length + 1);
        Assert.Equal(s_iteratedColourNames.Length, frozen.Count);
        for (int i = 0; i < frozen.Count; i++)
        {
            Assert.True(frozen[i].Distinct().Count() > 1, $"program {s_iteratedColourNames[i]} draws one value");
            Assert.True(frozen[i].SequenceEqual(spirv[i]), $"program {s_iteratedColourNames[i]} draws other pixels");
        }

        scene.Keep();
    }

    /// <summary>The registers hold the pixel's place in its 16-pixel tile and the tile, by the numbers.</summary>
    [SoftwareVulkanFact]
    public void ThePixelRegistersHoldThePixelsPosition()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        byte[][] programs = [.. s_pixelRegisters.Select(register => FlowGxp(WholePixelRegister(register, signed: false)))];
        List<byte[]> images = Render(programs, out string report);
        AssertDirect(report, programs.Length + 1); // the programs and their vertex program

        int side = (int)Math.Sqrt(images[0].Length / 3);
        Assert.Equal(side * side * 3, images[0].Length);
        Assert.True(side > GlobalRegisters.TileSize, $"only {side} pixels: one tile");
        for (int y = 0; y < side; y++)
        {
            for (int x = 0; x < side; x++)
            {
                int at = (y * side + x) * 3;
                (int, int) tile = (images[2][at], images[2][at + 1]);
                Assert.True(images[0][at] == x % 16 && images[1][at] == y % 16 && tile == (x / 16, y / 16),
                    $"pixel {x}, {y}: G23 {images[0][at]}, G24 {images[1][at]}, G43 {tile}");
            }
        }
    }
}
