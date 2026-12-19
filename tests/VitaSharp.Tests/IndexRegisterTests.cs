using System.Buffers.Binary;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// Index registers built from partly written temporaries (Tearaway's skinned meshes, vs E4A5458A1E5E81D8): a 16-bit
/// VBW writes the bone offset into the low half of r0.w, then a 32-bit VBW moves the whole word to idx1. The upper
/// half of r0.w was never written: with an uninitialised GLSL temporary it was driver garbage (bone matrices read far
/// out of range, black spiky "vertex explosions" changing every frame).
/// </summary>
[Collection("guest")]
public class IndexRegisterTests
{
    // 19: VBW r0.w.u16 = (o0.x.u16 << 3); 20: VBW idx1 = r0.w | 0
    private static readonly ulong[] s_boneIndex = [0x6081000460600003, 0x50C9000A20200180];

    private static SpirvReader Generate(ulong[] code)
    {
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40); // primary program
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }
        var p = new GxpProgram(d, 0x81000000);
        Assert.True(p.IsVertex);
        return RegisterModules.Read(p, new ShaderHints([], [], 0x00000000, false, 0));
    }

    [Fact]
    public void WholeWordMoveToIndexKeepsTheLow16Bits()
    {
        SpirvReader module = Generate(s_boneIndex);
        SpirvInstruction store = Assert.Single(module.StoresTo("idx[0]"));
        Assert.Equal("BitwiseAnd(Bitcast<int>(BitwiseOr(Bitcast<uint>(r[0].w), 0u)), 65535)", module.Describe(store.Operands[1]));
        // only the index register is cut to 16 bits
        Assert.Single(module.Find(SpirvOp.BitwiseAnd));
    }

    [Fact]
    public void TemporariesStartAtZero()
    {
        SpirvReader module = Generate(s_boneIndex);
        SpirvInstruction[] stores = [.. module.StoresTo("r")];
        Assert.Equal("r", module.Place(stores[0].Operands[0]));
        Assert.Equal("float4[8](float4(0))", module.Describe(stores[0].Operands[1]));
        Assert.Contains(stores, store => module.Place(store.Operands[0]) == "r[0].w");
        Assert.All(stores[1..], store => Assert.True(module.RunsBefore(stores[0], store)));
    }

    // GTA: Vice City's port (reVC through vitaGL and the firmware's shader compiler), skinned-ped vertex program
    // AD4D4B2E21DD78EE: the lighting loop indexes the light table in the secondary attributes through idx0.
    // 77: VTST.F16 in its double form, src1 = 7-bit field 0x6E (indexed bank sa, offset 14 pairs = word 28)
    private const ulong LightEnabledTest = 0x488B01811003B700;
    // 89: VMAD2 (F16 x4), src1 = 6-bit field 0x3E (indexed bank sa, offset 14 pairs = word 28), the same light colour
    private const ulong LightColourMad = 0x048292822183CF86;

    /// <summary>An indexed operand's base bank is the two top bits of its register field, whatever the field's width:
    /// the doubled 7-bit field of a double-form VTST and the doubled 6-bit field of VMAD2 name the same secondary-attribute
    /// word. Reading the bank from fixed bits 5-6 of the doubled number took the VTST's operand from the primary
    /// attributes: the light test always saw 0, the loop ended before the first light and the lit models (the peds,
    /// the bottles on the table) came out black.</summary>
    [Theory]
    [InlineData(LightEnabledTest)]
    [InlineData(LightColourMad)]
    public void IndexedOperandsKeepTheirBankInEveryFieldWidth(ulong instruction)
    {
        // the test reads one half; the light colour is four halves, in two words
        string[] words = instruction == LightColourMad ? [SecondaryWord(0), SecondaryWord(1)] : [SecondaryWord(0)];
        Assert.Equal(words, RegisterModules.IndexedPlaces(Generate([instruction])));

        static string SecondaryWord(int word) => RegisterModules.IndexedWord("sa", $"IAdd(IAdd(IMul(idx[0], 2), 28), {word})");
    }

    // Jak and Daxter's alpha test (fs D1302A9E4A2A4EAD and seven more programs of one frame), 31: VBW i0.x = sa[idx0] | 0
    private const ulong AlphaTestTable = 0x508300082F803000;
    // the same read with its offset field at 4: VBW i0.x = sa[idx0 + 4] | 0
    private const ulong AlphaTestTableOffset = 0x508300082F803200;

    /// <summary>An index register counts registers of the operand's own width: a 32-bit operand steps one word, a double
    /// (64-bit) one a pair. Jak and Daxter's alpha test keeps its result for less, equal and greater in three words next
    /// to each other, followed by the reference value and then the fog colour, and picks one with an index of 0 to 2.
    /// Counted in pairs, "greater" read the fog colour: where that was 0 every opaque pixel was discarded, and the sails
    /// of the boat in the opening were missing.</summary>
    [Theory]
    [InlineData(AlphaTestTable, 0)]
    [InlineData(AlphaTestTableOffset, 4)]
    public void A32BitIndexedOperandStepsOneWord(ulong instruction, int offset)
    {
        SpirvReader module = Generate([instruction]);
        Assert.Equal([RegisterModules.IndexedWord("sa", $"IAdd(IAdd(idx[0], {offset}), 0)")], RegisterModules.IndexedPlaces(module));
        Assert.Empty(module.Find(SpirvOp.IMul));
    }

    // LIMM r[idx0 + 1] = 0x12345678
    private const ulong IndexedWordWrite = 0xFC20411300345678;
    // V16NMAD pa0..pa1 = r[idx0 * 2 + 4] and the word after it, the read of the test game's alu_index_pair
    private const ulong IndexedPairRead = 0x10C1478A00121002;

    /// <summary>A 32-bit write through an index register steps one word, as the read does: a word written and read with the
    /// same index is the same word. No game program with such a write was found; that it steps as the read is assumed.</summary>
    [Fact]
    public void A32BitIndexedWriteStepsOneWord()
    {
        SpirvReader module = Generate([IndexedWordWrite]);
        string word = RegisterModules.IndexedWord("r", "IAdd(IAdd(idx[0], 1), 0)");
        Assert.Equal([word], RegisterModules.IndexedPlaces(module));
        SpirvInstruction store = Assert.Single(module.StoresTo(word));
        Assert.Equal($"Bitcast<float>({0x12345678}u)", module.Describe(store.Operands[1]));
        Assert.Empty(module.Find(SpirvOp.IMul));
    }

    /// <summary>The index of a 64-bit operand counts pairs of words, in the temporaries as in the secondary attributes of
    /// <see cref="IndexedOperandsKeepTheirBankInEveryFieldWidth"/>.</summary>
    [Fact]
    public void A64BitIndexedOperandStepsAPair()
    {
        string[] words = [.. Enumerable.Range(0, 2).Select(word => RegisterModules.IndexedWord("r", $"IAdd(IAdd(IMul(idx[0], 2), 4), {word})"))];
        Assert.Equal(words, RegisterModules.IndexedPlaces(Generate([IndexedPairRead])));
    }
}
