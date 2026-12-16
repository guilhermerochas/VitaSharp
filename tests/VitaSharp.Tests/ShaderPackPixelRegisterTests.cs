using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// A shader pack written before the translator read the pixel-position global registers (G23/G24/G43,
/// GlobalRegisterPixelTests) keeps, for each shader, an option record without that bit: its key still matched and the
/// pack served the old SPIR-V (the registers read as 0: Killzone Mercenary stayed dark for a player with a pack). The
/// lookup (draw, shader workers, prewarm, program-load alias) adds the bit to the key of the fragment programs that read
/// those registers only: they are rebuilt once; every other shader keeps its key (no pack-wide rebuild).
/// </summary>
public sealed class ShaderPackPixelRegisterTests : IDisposable
{
    private const ulong ProgramHash = 0x5BE0257525072B57, HintKey = 0x1234, RecordBit = 1ul << 63;
    /// <summary>The options a shader read before the bit existed (an old option record's mask).</summary>
    private const ulong OldMask = ShaderOptions.VectorLoads | ShaderOptions.SplitUniformSlots;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vs-pixreg-" + Guid.NewGuid().ToString("N"));

    public ShaderPackPixelRegisterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static ulong Word => ShaderOptions.VectorLoads | ShaderOptions.SplitUniformSlots | ShaderOptions.PixelPositionRegisters;

    /// <summary>A pack with the shader stored the old way: its record under the key of the old mask.</summary>
    private BlobPack OldPack()
    {
        BlobPack pack = BlobPack.Open(Path.Combine(_dir, "shaders.pack"), 1)!;
        pack.Add(VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, OldMask, Word, 0), [1, 2, 3]);
        return pack;
    }

    private static ulong Key(ulong mask) => VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, mask, Word, 0);

    [Fact]
    public void AnOldRecordIsNotServedToAProgramThatReadsThePixelRegisters()
    {
        using BlobPack pack = OldPack();
        var check = new ShaderPackPixelRegisters();
        int translations = 0;
        ulong mask = check.Mask(pack, ProgramHash, false, OldMask, RecordBit, () =>
        {
            translations++;
            return true;
        });
        Assert.False(pack.Contains(Key(mask))); // the old SPIR-V is not served: the shader is rebuilt
        Assert.Equal(1, check.Refreshed);
        // checked once per program: the other hint keys and later lookups do not translate again
        Assert.Equal(mask, check.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => throw new InvalidOperationException("checked twice")));
        Assert.Equal(1, translations);
        // the rebuilt shader's record (its translation read the bit) is served from then on, in this session and the next
        check.Stored(pack, ProgramHash, false, OldMask | ShaderOptions.PixelPositionRegisters, RecordBit);
        var nextSession = new ShaderPackPixelRegisters();
        Assert.Equal(mask, nextSession.Mask(pack, ProgramHash, false, OldMask | ShaderOptions.PixelPositionRegisters, RecordBit,
            () => throw new InvalidOperationException("the new record needs no check")));
        Assert.Equal(0, nextSession.Refreshed);
    }

    /// <summary>A pack written while the position below native scale was the attachment's (option bit 14): the programs
    /// that read the registers are known from its markers, so they are rebuilt without a check, and every other shader
    /// is served as before.</summary>
    [Fact]
    public void ARecordWithTheUnscaledPositionIsRebuiltAlone()
    {
        const ulong OldBit = 1ul << 14;
        const ulong OtherProgram = 0x1234567890ABCDEF;
        const ulong ReaderMask = OldMask | OldBit;
        using BlobPack pack = BlobPack.Open(Path.Combine(_dir, "shaders.pack"), 1)!;
        ulong oldWord = OldMask | OldBit;
        pack.Add(VulkanRenderer.ShaderPackKey(ProgramHash, HintKey, ReaderMask, oldWord, 0), [1, 2, 3]);
        pack.Add(VulkanRenderer.ShaderPackKey(OtherProgram, HintKey, OldMask, oldWord, 0), [4, 5, 6]);
        pack.Add(ShaderPackPixelRegisters.MarkerKey(ProgramHash, RecordBit), [1]);
        pack.Add(ShaderPackPixelRegisters.MarkerKey(OtherProgram, RecordBit), [0]);

        var check = new ShaderPackPixelRegisters();
        Func<bool?> noCheck = () => throw new InvalidOperationException("the pack's marker already says it");
        ulong reader = check.Mask(pack, ProgramHash, false, ReaderMask, RecordBit, noCheck);
        ulong other = check.Mask(pack, OtherProgram, false, OldMask, RecordBit, noCheck);
        Assert.False(pack.Contains(Key(reader)));
        Assert.Equal(OldMask, other);
        Assert.True(pack.Contains(VulkanRenderer.ShaderPackKey(OtherProgram, HintKey, other, Word, 0)));
    }

    [Fact]
    public void AProgramThatDoesNotReadThemKeepsItsRecord()
    {
        using BlobPack pack = OldPack();
        var check = new ShaderPackPixelRegisters();
        ulong mask = check.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => false);
        Assert.Equal(OldMask, mask);
        Assert.True(pack.Contains(Key(mask))); // served as before, nothing rebuilt
        Assert.Equal(0, check.Refreshed);
        // the answer is kept in the pack: the next session does not translate it again
        var nextSession = new ShaderPackPixelRegisters();
        Assert.Equal(OldMask, nextSession.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => throw new InvalidOperationException("checked again")));
    }

    [Fact]
    public void VertexShadersAndTheBootCheckDoNotTranslate()
    {
        using BlobPack pack = OldPack();
        var check = new ShaderPackPixelRegisters();
        Assert.Equal(OldMask, check.Mask(pack, ProgramHash, true, OldMask, RecordBit, () => throw new InvalidOperationException("vertex")));
        // the boot check (no program at hand): the record's mask, and the program is still checked at its first load
        Assert.Equal(OldMask, check.Mask(pack, ProgramHash, false, OldMask, RecordBit, null));
        Assert.NotEqual(OldMask, check.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => true));
    }

    [Fact]
    public void AProgramThatCannotBeCheckedIsRebuiltOnceAndThenKnown()
    {
        using BlobPack pack = OldPack();
        var check = new ShaderPackPixelRegisters();
        Assert.False(pack.Contains(Key(check.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => null))));
        // its rebuilt translation did not read them: the store records it, and the old key is used again
        check.Stored(pack, ProgramHash, false, OldMask, RecordBit);
        var nextSession = new ShaderPackPixelRegisters();
        Assert.Equal(OldMask, nextSession.Mask(pack, ProgramHash, false, OldMask, RecordBit, () => throw new InvalidOperationException("checked again")));
    }

    [Fact]
    public void TheMarkersAreNotCountedAsShaders()
    {
        Assert.Equal(RecordBit, ShaderPackPixelRegisters.MarkerKey(ProgramHash, RecordBit) & RecordBit);
        Assert.NotEqual(VulkanRenderer.ShaderOptionRecordKey(ProgramHash, HintKey), ShaderPackPixelRegisters.MarkerKey(ProgramHash, RecordBit));
    }
}
