using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// The USSE global registers that hold the pixel position (SGX543, Imagination's SGX DDK sgxusespecialbankdefs.h):
/// G43 TILEXY is the 16x16 tile (x in bits 0-7, y in bits 8-15), G23 QUADRANTX / G24 TILEY the pixel inside it.
/// Killzone Mercenary's luminance pass (fs 5BE0257525072B57) takes the tile from G43 in its secondary program and adds
/// G23/G24 in its primary program to address the four words each pixel stores (VLDST). The translator read them as 0,
/// so every pixel stored to the same word (the game came out dark). The instructions are the game's.
/// </summary>
[Collection("guest")]
public sealed class GlobalRegisterPixelTests
{
    /// <summary>I32MAD2 fi0 = sa3.y * 16 + G23 (Killzone fs 5BE0257525072B57, primary instruction 17).</summary>
    private const ulong MadPlusQuadrantX = 0xD08380049F834857;
    /// <summary>I32MAD2 fi0 = sa3.x * sa0.y + G24 (primary instruction 15).</summary>
    private const ulong MadPlusTileY = 0xD0C18004DF8300D8;
    /// <summary>VPCK.U8 sa0.y byte 0 = byte 1 of G43 (secondary instruction 0).</summary>
    private const ulong PackTileXY = 0x40C3000660203581;
    private const string PackPattern = "01000pppsnuydercaaaaffftttmmmmbbkkllgggggggoohiijjqqqqqqvwwwwwwx";
    private const string PixelX = "ConvertFToU(FDiv(FragCoord.x, rinfo[5]))", PixelY = "ConvertFToU(FDiv(FragCoord.y, rinfo[5]))"; // 5: res_multiplier
    private const string QuadrantX = $"BitwiseAnd({PixelX}, 15u)", TileY = $"BitwiseAnd({PixelY}, 15u)";
    private const string TileXY = $"BitwiseOr(BitwiseAnd(ShiftRightLogical({PixelX}, 4u), 255u), ShiftLeftLogical(BitwiseAnd(ShiftRightLogical({PixelY}, 4u), 255u), 8u))";

    /// <summary>The same I32MAD2 with its third source register field (q) set to the special register
    /// <paramref name="special"/> (0x40 | global register number).</summary>
    private static ulong MadPlusSpecial(uint special) => (MadPlusQuadrantX & ~0x7Ful) | special;

    /// <summary>VPCK.U8 pa0 (<paramref name="mask"/>) = components of global register <paramref name="register"/> read as
    /// <paramref name="sourceType"/> (VPCK's numbers: 0 U8, 1 S8, 2 O8, 3 U16, 4 S16).</summary>
    internal static ulong PackGlobal(uint register, uint sourceType, uint first, uint second = 0, uint mask = 1) =>
        UsseEncoding.Encode(PackPattern, ('s', 1), ('n', 1), ('r', 1), ('c', 1), ('k', 1), ('l', 2), ('b', 2), ('g', 0), ('m', mask), ('f', sourceType),
            ('q', (0x40 | register) >> 1), ('v', register & 1), ('x', first & 1), ('w', first >> 1), ('i', second));

    private static readonly ShaderHints s_hints = new([], [], 0x00000000, false, 0);

    /// <summary>A fragment (or vertex) GXP running <paramref name="primary"/>, and <paramref name="secondary"/> as its
    /// secondary program.</summary>
    private static GxpProgram Program(ulong[] primary, ulong[] secondary, bool fragment = true)
    {
        byte[] baseGxp = RendererMemoryStoreTests.BufferProgramGxp(primary, nativeColour: false);
        byte[] d = new byte[baseGxp.Length + secondary.Length * 8];
        baseGxp.CopyTo(d, 0);
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(8, (uint)d.Length);
        if (!fragment)
        {
            W32(0x14, 0);
        }

        int start = baseGxp.Length;
        W32(0x48, (uint)(start - 0x48));
        W32(0x4C, (uint)(start + secondary.Length * 8 - 0x4C));
        for (int i = 0; i < secondary.Length; i++)
        {
            W32(start + i * 8, (uint)secondary[i]);
            W32(start + 4 + i * 8, (uint)(secondary[i] >> 32));
        }

        return new GxpProgram(d, 0x81000000);
    }

    private static GeneratedShader Translate(GxpProgram program) => RegisterModules.Translate(program, s_hints);

    /// <summary>The stored values that come from the fragment's position.</summary>
    private static string[] PixelValues(GeneratedShader shader) =>
        [.. RegisterModules.StoredValues(RegisterModules.Read(shader)).Where(value => value.Contains("FragCoord", StringComparison.Ordinal))];

    /// <summary>What the I32MAD2s of a program add to their products.</summary>
    private static string[] Addends(GeneratedShader shader)
    {
        SpirvReader module = RegisterModules.Read(shader);
        return [.. module.Find(SpirvOp.IAdd).Where(add => module.Definition(add.Operands[0]).Op == SpirvOp.IMul).Select(add => module.Describe(add.Operands[1]))];
    }

    private static bool ReadsThePosition(GeneratedShader shader) => RegisterModules.VariableNames(RegisterModules.Read(shader)).Contains("FragCoord");

    /// <summary>Runs <paramref name="body"/> with the pixel-position option set to <paramref name="on"/>
    /// (VITASHARP_GLOBAL_PIXEL=0 is off), then puts the default back.</summary>
    private static T WithPixelPositions<T>(bool on, Func<T> body)
    {
        try
        {
            ShaderGenerator.PixelPositionRegisters = on;
            return body();
        }
        finally
        {
            ShaderGenerator.PixelPositionRegisters = true;
        }
    }

    /// <summary>The pixel offset inside the tile (G23 x, G24 y) comes from the fragment position, per pixel, not 0.</summary>
    [Fact]
    public void ThePixelInsideTheTileComesFromTheFragmentPosition()
    {
        GeneratedShader shader = Translate(Program([MadPlusQuadrantX, MadPlusTileY], []));
        Assert.DoesNotContain(shader.Warnings, w => w.Contains("Global register 23") || w.Contains("Global register 24"));
        Assert.Equal([QuadrantX, TileY], Addends(shader));
    }

    /// <summary>A signed integer instruction (I32MAD2 with its signed bit, pattern field 'i' = bit 41) reads the same
    /// pixel offset as an int.</summary>
    [Fact]
    public void ASignedInstructionReadsThePixelOffsetAsAnInt()
    {
        Assert.Equal([$"Bitcast<int>({QuadrantX})"], Addends(Translate(Program([MadPlusQuadrantX | 1ul << 41], []))));
    }

    /// <summary>The tile (G43) read by the secondary program is the tile of the pixel, not a secondary attribute
    /// nobody writes (sa[10].w read 0: every pixel stored to tile 0).</summary>
    [Fact]
    public void TheSecondaryProgramReadsTheTileOfThePixel()
    {
        GeneratedShader shader = Translate(Program([MadPlusQuadrantX], [PackTileXY]));
        Assert.DoesNotContain("sa[10].w", RegisterModules.Places(RegisterModules.Read(shader)));
        // the byte the secondary program packs is the tile's y; the primary program's pixel offset is not touched
        Assert.Equal($"BitFieldUExtract({TileXY}, 8, 8)", PixelValues(shader)[0]);
        Assert.Equal([QuadrantX], Addends(shader));
    }

    /// <summary>The encoder above writes the game's instruction (but for its destination, sa1).</summary>
    [Fact]
    public void TheEncodedPackIsTheGames()
    {
        Assert.Equal(PackTileXY & ~(0x7Ful << 21), PackGlobal(43, 0, 1));
    }

    /// <summary>A pack of one component reads the part of the 32-bit register its swizzle selects, in every integer
    /// type: byte 1 of G43 is the tile's y. The translator ignored the swizzle and every pack got byte 0, the tile's x
    /// (Killzone Mercenary's light classes landed in the right place only on the tiles with x = y).</summary>
    [Theory]
    [InlineData(0u, 0u, "bitfieldExtract({0}, 0, 8)")]
    [InlineData(0u, 1u, "bitfieldExtract({0}, 8, 8)")]
    [InlineData(0u, 2u, "bitfieldExtract({0}, 16, 8)")]
    [InlineData(0u, 3u, "bitfieldExtract({0}, 24, 8)")]
    [InlineData(1u, 0u, "bitfieldExtract(int({0}), 0, 8)")]
    [InlineData(1u, 1u, "bitfieldExtract(int({0}), 8, 8)")]
    [InlineData(2u, 1u, "bitfieldExtract({0}, 8, 8)")]
    [InlineData(3u, 0u, "bitfieldExtract({0}, 0, 16)")]
    [InlineData(3u, 1u, "bitfieldExtract({0}, 16, 16)")]
    [InlineData(4u, 0u, "bitfieldExtract(int({0}), 0, 16)")]
    [InlineData(4u, 1u, "bitfieldExtract(int({0}), 16, 16)")]
    public void APackReadsTheComponentItsSwizzleSelects(uint sourceType, uint component, string expected)
    {
        string extraction = expected.Replace("bitfieldExtract(int({0})", "BitFieldSExtract(Bitcast<int>({0})", StringComparison.Ordinal)
            .Replace("bitfieldExtract(", "BitFieldUExtract(", StringComparison.Ordinal);
        Assert.Equal([extraction.Replace("{0}", TileXY, StringComparison.Ordinal)], PixelValues(Translate(Program([PackGlobal(43, sourceType, component)], []))));
    }

    /// <summary>A pack of two components takes one byte for each: the tile's y and x, in the order asked.</summary>
    [Fact]
    public void APackOfTwoComponentsReadsTwoBytes()
    {
        string[] values = PixelValues(Translate(Program([PackGlobal(43, 0, 1, 0, 0b11)], [])));
        Assert.Equal([$"uint2(BitFieldUExtract({TileXY}, 8, 8), BitFieldUExtract({TileXY}, 0, 8))"], values);
    }

    /// <summary>A 16-bit component past the register's 32 bits (its z or w): not known on the console; it reads the
    /// register again and the shader says so.</summary>
    [Fact]
    public void AComponentPastTheRegisterIsReported()
    {
        GeneratedShader past = Translate(Program([PackGlobal(43, 3, 2)], []));
        Assert.Equal([$"BitFieldUExtract({TileXY}, 0, 16)"], PixelValues(past));
        Assert.Contains(past.Warnings, w => w.Contains("Global register 43") && w.Contains("past its 32 bits"));
        GeneratedShader inside = ShaderGenerator.Generate(Program([PackGlobal(43, 3, 1)], []), s_hints);
        Assert.DoesNotContain(inside.Warnings, w => w.Contains("Global register 43"));
    }

    /// <summary>Neighbour: a 32-bit instruction takes the whole register, as before.</summary>
    [Fact]
    public void A32BitInstructionReadsTheWholeRegister()
    {
        GeneratedShader shader = Translate(Program([MadPlusSpecial(0x40 | 43)], []));
        Assert.Equal([TileXY], Addends(shader));
        Assert.DoesNotContain(PixelValues(shader), value => value.Contains("BitField", StringComparison.Ordinal));
    }

    /// <summary>A shader pack written while every pack read byte 0 (option bit 12) does not keep serving those shaders:
    /// the option has another bit, so only the programs that read these registers are translated again
    /// (ShaderPackPixelRegisterTests). The same for bit 14: there the position was the attachment's below native
    /// scale.</summary>
    [Fact]
    public void TheOptionHasANewBitSinceTheByteIsSelected()
    {
        Assert.Equal(1ul << 15, ShaderOptions.PixelPositionRegisters);
        Assert.DoesNotContain(ShaderOptions.All, o => (o.Mask & (1ul << 12 | 1ul << 14)) != 0);
    }

    /// <summary>F8/log: the shader line says which global registers the shader reads and where each value comes from.</summary>
    [Fact]
    public void TheLogLineNamesTheRegistersAndTheirSource()
    {
        GeneratedShader shader = ShaderGenerator.Generate(Program([MadPlusQuadrantX, MadPlusTileY, MadPlusSpecial(0x40 | 21)], [PackTileXY]), s_hints);
        Assert.Equal([21, 23, 24, 43], shader.GlobalRegistersRead);
        Assert.Equal("G21 TASKID = 0 (no value), G23 QUADRANTX = pixel x in the 16-pixel tile, G24 TILEY = pixel y in the 16-pixel tile, "
            + "G43 TILEXY = tile x | tile y << 8", GlobalRegisters.Describe(shader));
    }

    /// <summary>The shader pack keys a shader by this option only when its program reads the pixel registers
    /// (VulkanRenderer.ShaderPackKey): a fragment program that reads them records the read, a vertex program with the
    /// same instructions does not (there they are not the pixel position).</summary>
    [Fact]
    public void OnlyAFragmentProgramReadingThePixelRegistersReadsTheOption()
    {
        GeneratedShader fragment = ShaderGenerator.Generate(Program([MadPlusQuadrantX], []), s_hints);
        GeneratedShader secondaryOnly = ShaderGenerator.Generate(Program([MadPlusSpecial(0x40 | 21)], [PackTileXY]), s_hints);
        GeneratedShader vertex = ShaderGenerator.Generate(Program([MadPlusQuadrantX], [], fragment: false), s_hints);
        Assert.NotEqual(0ul, fragment.OptionsRead & ShaderOptions.PixelPositionRegisters);
        Assert.NotEqual(0ul, secondaryOnly.OptionsRead & ShaderOptions.PixelPositionRegisters);
        Assert.Equal(0ul, vertex.OptionsRead & ShaderOptions.PixelPositionRegisters);
    }

    /// <summary>Neighbour: a fragment program without G23/G24/G43 does not read the option (its pack key is unchanged)
    /// and its module is the same with the option on or off (off = the translation before the change).</summary>
    [Theory]
    [InlineData(0x40 | 21)]
    [InlineData(0x40 | 16)]
    [InlineData(5)]
    public void AProgramWithoutThePixelRegistersKeepsItsTranslation(uint special)
    {
        GxpProgram program = Program([MadPlusSpecial(special), MadPlusSpecial(special)], []);
        GeneratedShader on = WithPixelPositions(true, () => Translate(program));
        GeneratedShader off = WithPixelPositions(false, () => Translate(program));
        Assert.Equal(0ul, on.OptionsRead & ShaderOptions.PixelPositionRegisters);
        Assert.True(on.Spirv != null && off.Spirv != null, $"not translated: {on.NoModuleReason ?? off.NoModuleReason}");
        Assert.Equal(off.Spirv, on.Spirv);
    }

    /// <summary>VITASHARP_GLOBAL_PIXEL=0 (the A/B): the registers read 0 again, with their warning, in both programs;
    /// the option is still read, so the two translations get different pack keys.</summary>
    [Fact]
    public void WithTheOptionOffThePixelRegistersReadZero()
    {
        GxpProgram program = Program([MadPlusQuadrantX, MadPlusTileY], [PackTileXY]);
        GeneratedShader off = WithPixelPositions(false, () => Translate(program));
        Assert.False(ReadsThePosition(off));
        Assert.Equal(["0u", "0u"], Addends(off));
        Assert.Contains(off.Warnings, w => w.Contains("Global register 23"));
        Assert.Contains(off.Warnings, w => w.Contains("Global register 24"));
        Assert.Contains("sa[10].w", RegisterModules.Places(RegisterModules.Read(off)));
        Assert.NotEqual(0ul, off.OptionsRead & ShaderOptions.PixelPositionRegisters);
        Assert.Equal(0ul, off.OptionValues & ShaderOptions.PixelPositionRegisters);
        Assert.Equal("G23 QUADRANTX = 0 (no value), G24 TILEY = 0 (no value)", GlobalRegisters.Describe(off));
    }

    /// <summary>Neighbour: G16 (the facing, Zero Time Dilemma / Tearaway) keeps its translation.</summary>
    [Fact]
    public void TheFacingRegisterIsUnchanged()
    {
        GeneratedShader shader = Translate(Program([MadPlusSpecial(0x40 | 16)], []));
        Assert.Equal(["Select(LogicalAnd(FrontFacing, FOrdGreaterThan(rinfo[8], 0.5)), 1u, 0u)"], Addends(shader)); // 8: face_cull
        Assert.False(ReadsThePosition(shader));
    }

    /// <summary>Neighbour: a global register with no value here still reads 0 with its warning.</summary>
    [Fact]
    public void OtherGlobalRegistersStillReadZero()
    {
        GeneratedShader shader = Translate(Program([MadPlusSpecial(0x40 | 21)], []));
        Assert.Contains(shader.Warnings, w => w.Contains("Global register 21"));
        Assert.Equal(["0u"], Addends(shader));
        Assert.False(ReadsThePosition(shader));
    }
}
