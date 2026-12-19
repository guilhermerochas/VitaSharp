using System.Buffers.Binary;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// What the translator decides by what the program is (its uniform slots, the register bank, the surface's format, the
/// varying's location) and not by looking for a name in the GLSL it has written.
/// </summary>
public sealed partial class SpirvDirectParityTests
{
    /// <summary>The store of the float 7 at +4 of uniform buffer 0, which is <paramref name="bufferBytes"/> long (0: the program has
    /// no uniform buffer).</summary>
    private static GxpProgram StoringProgram(bool vertex, uint bufferBytes)
    {
        byte[] gxp = BufferGxp([StoreWord(0, 1)], bufferBytes);
        if (vertex)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x14), 0);
        }

        if (bufferBytes == 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x24), 0); // parameters
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x78), 0); // uniform buffer pointers
        }

        return new GxpProgram(gxp, 0x81000000);
    }

    /// <summary>A store lands only in a slot read in place. Into a copied slot, or without any, it does nothing: the program
    /// is not one that writes memory, and a fragment program's tests stay where they were.</summary>
    [Theory]
    [InlineData(false, 0u, false)]
    [InlineData(false, CopiedBytes, false)]
    [InlineData(false, MappedBytes, true)]
    [InlineData(true, 0u, false)]
    [InlineData(true, CopiedBytes, false)]
    [InlineData(true, MappedBytes, true)]
    public void AStoreWithoutAMappedSlotIsDroppedWithoutReadingTheText(bool vertex, uint bufferBytes, bool lands)
    {
        GxpProgram program = StoringProgram(vertex, bufferBytes);
        Assert.Equal(vertex, program.IsVertex);
        (List<UniformBufferSlot> slots, int _) = ShaderGenerator.UniformLayout(program);
        Assert.Equal(bufferBytes == 0 ? 0 : 1, slots.Count);
        Assert.Equal(lands, ShaderGenerator.HasMappedSlot(slots));

        GeneratedShader shader = ShaderGenerator.Generate(program, s_noHints, s_options, spirvDirect: true);
        Assert.Equal(lands, shader.WritesMemory);
        Assert.Equal(lands && !vertex, shader.TestsEarly);
        Assert.Equal(!lands, shader.Warnings.Contains("buffer store without a mapped uniform buffer (dropped)"));
        Assert.Equal(!lands, shader.Glsl.Contains("void storeMemory(int addr, float v) { }", StringComparison.Ordinal));
        Assert.Equal(lands, shader.Glsl.Contains(") restrict buffer MappedData", StringComparison.Ordinal));
        AssertValid(shader);
    }

    /// <summary>A copied slot next to a mapped one does not hide it, in either order.</summary>
    [Fact]
    public void OneMappedSlotIsEnoughForAStore()
    {
        UniformBufferSlot copied = new(0, 0, 64), mapped = new(1, 64, 16, Mapped: true);
        Assert.True(ShaderGenerator.HasMappedSlot([copied, mapped]));
        Assert.True(ShaderGenerator.HasMappedSlot([mapped, copied]));
        Assert.False(ShaderGenerator.HasMappedSlot([copied, copied]));
        Assert.False(ShaderGenerator.HasMappedSlot([]));
    }

    [Fact]
    public void ARegisterBankIsOneWithAName()
    {
        Bank[] different = [.. Enum.GetValues<Bank>().Where(bank => ShaderEmitterText.IsRegisterBank(bank) != (ShaderEmitterText.BankName(bank).Length != 0))];
        Assert.True(different.Length == 0, string.Join(", ", different));
    }

    [Theory]
    [InlineData(0x00000000u, false, "rgba8", "image2D", 'f')]
    [InlineData(0x01000000u, false, "rgba16f", "image2D", 'f')]
    [InlineData(0x01000000u, true, "rgba16ui", "uimage2D", 'u')]
    public void TheStorageImageFollowsItsFormat(uint colorFormat, bool rawHalves, string name, string type, char kind)
    {
        foreach (bool samples in new[] { false, true })
        {
            var image = PixelImage.Storage(ShaderGenerator.InterlockImageFormat(colorFormat, rawHalves), samples);
            Assert.Equal((kind, type + (samples ? "MS" : ""), samples), (image.Kind, image.Type, image.Multisampled));
            Assert.Equal($"layout(set = 3, binding = {ShaderGenerator.InterlockColorBinding}, {name}) uniform coherent {image.Type} last_frag_img;", image.Declaration);
        }
    }

    /// <summary>The image format of the module (OpTypeImage read and written without a sampler) is the one the GLSL declares.</summary>
    [Fact]
    public void TheModuleDeclaresTheStorageFormatOfTheGlsl()
    {
        const uint TypeImage = 25, TwoDimensional = 1, WithoutSampler = 2;
        var formats = new HashSet<string>();
        foreach (PixelAccessPrograms.PixelCase pixel in PixelAccessPrograms.Cases().Where(pixel => pixel.Hints.FetchInterlock))
        {
            GeneratedShader shader = Direct(pixel.Gxp, pixel.Hints, s_options);
            Match declared = Regex.Match(shader.Glsl, @", (rgba\w+)\) uniform coherent");
            Assert.True(declared.Success && shader.Spirv != null, $"{pixel.Name}: {shader.NoModuleReason}\n{shader.Glsl}");
            uint[] words = [.. shader.Spirv.Chunk(4).Select(word => BinaryPrimitives.ReadUInt32LittleEndian(word))];
            var found = new List<uint>();
            for (int at = 5; at < words.Length; at += (int)(words[at] >> 16))
            {
                if ((words[at] & 0xFFFF) == TypeImage && words[at + 3] == TwoDimensional && words[at + 7] == WithoutSampler)
                {
                    found.Add(words[at + 8]);
                }
            }

            uint expected = declared.Groups[1].Value switch { "rgba16f" => 2, "rgba8" => 4, "rgba16ui" => 31, _ => 0 };
            Assert.Equal([expected], found);
            formats.Add(declared.Groups[1].Value);
        }

        Assert.Equal(3, formats.Count);
    }

    /// <summary>Each varying the draw's fragment program reads gets one value: the program's output or zeros, never both.</summary>
    [Fact]
    public void EveryDeclaredVaryingIsWrittenOnce()
    {
        const int VertexOutputs1 = 0x60 + 16, VertexOutputs2 = 0x60 + 20;
        const uint ColourAndFog = 0xE00;
        ulong swapped = GxmTexcoordRemap.Pack([1, 0, 0, 3, 4, 5, 6, 7, 9, 9]);
        foreach (uint outputs in new[] { 0u, 0x200u, ColourAndFog })
        {
            foreach (uint coordinates in new[] { 0u, 7u, 7u << 3, 7u | 7u << 27 })
            {
                byte[] gxp = RendererTextureTests.VertexGxp();
                BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(VertexOutputs1), outputs);
                BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(VertexOutputs2), coordinates);
                foreach (uint mask in new[] { 0u, 0x12u, 0x3FFEu })
                {
                    foreach (ulong remap in new[] { 0ul, swapped })
                    {
                        ShaderHints hints = new([], [(0, 4, 0)], 0, VaryingMask: mask, TexcoordRemap: remap);
                        string glsl = Direct(gxp, hints, s_options).Glsl;
                        for (int location = 1; location <= 13; location++)
                        {
                            string name = location switch { 1 => "v_Color0", 2 => "v_Color1", 3 => "v_Fog", _ => $"v_TexCoord{location - 4}" };
                            int writes = Regex.Count(glsl, $@"^ *{name} = ", RegexOptions.Multiline);
                            bool read = mask == 0 || (mask & (1u << location)) != 0;
                            Assert.True(writes == (read ? 1 : 0), $"{name} written {writes} times (outputs {outputs:X} {coordinates:X}, mask {mask:X}, remap {remap:X})\n{glsl}");
                        }
                    }
                }
            }
        }
    }
}
