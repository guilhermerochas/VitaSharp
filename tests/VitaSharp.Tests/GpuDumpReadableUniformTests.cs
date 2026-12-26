using System.Buffers.Binary;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>
/// A GPU dump holds of each uniform slot only what the program can read (<see cref="ShaderGenerator.ReadableSlotBytes"/>),
/// zeros elsewhere. Assassin's Creed III Liberation's programs declare <c>float4 g_WorldViewProj[4]</c>, preloaded into
/// registers: 64 bytes read, but the slot is copied up to 16 KB (arrays may be indexed past their end) and what the guest
/// left there differs in every draw. Recorded whole, those bytes were half of the uniform data
/// the recorder's compressors had to keep up with. The programs here are synthetic, with the same declaration.
/// </summary>
[Collection("guest")]
public sealed class GpuDumpReadableUniformTests
{
    private const ulong MemoryLoad = 0xE8833084A3C58000; // VLDST, four words through the pointer in sa[5].z (VectorLoadsTests)
    private const ulong PositionMoveA = 0x6081000460600003;
    private const ulong PositionMoveB = 0x50C9000A20200180;
    private const int SlotBytes = (int)ProgramInput.MaxUbArrayInFloat * 4;
    private const int PreloadedBytes = 64;

    /// <summary>A program with <c>float4 [4]</c> in uniform buffer 1, preloaded into sa0-sa15, and <paramref name="code"/>.</summary>
    private static GxmProgramInfo Info(bool fragment, params ulong[] code)
    {
        byte[] data = new byte[0x100 + code.Length * 8];
        void W32(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), value);
        void W16(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(offset), value);
        if (fragment)
        {
            W32(0x14, GxpProgram.FlagFragment);
        }

        W32(0x24, 1); // parameter count
        W32(0x28, 0xC0 - 0x28); // parameter table
        W32(0xC0, 0xF0 - 0xC0); // name (empty)
        data[0xC4] = (byte)ParamCategory.Uniform | ((byte)ParamType.F32 << 4);
        data[0xC5] = 4 | (1 << 4); // four components, container 1
        W32(0xC8, 4); // array size
        W32(0x90, 1); // container count
        W32(0x94, 0xE0 - 0x94); // container table
        W16(0xE0, 1); // container 1
        W16(0xE4, 0); // first secondary attribute
        W16(0xE6, PreloadedBytes / 4); // words preloaded
        W32(0x30, 4); // primary registers: the symbols are not stripped
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x100 + i * 8), code[i]);
        }

        var program = new GxpProgram(data, 0x81000000);
        (List<UniformBufferSlot> slots, int bytes) = ShaderGenerator.UniformLayout(program);
        return new GxmProgramInfo { Address = 0x81000000, Program = program, UniformSlots = slots, UniformBytes = bytes, TexturesUsed = 0, CubeSamplers = 0 };
    }

    private static GxmProgramInfo WithoutLoads(bool fragment = false) => Info(fragment, PositionMoveA, PositionMoveB);

    private static byte[] RandomBytes(int seed, int length)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Records one draw per block and returns the blocks read back and the bytes stored for them.</summary>
    private static (List<byte[]> Read, long StoredBytes) RoundTrip(GxmProgramInfo info, params byte[][] blocks)
    {
        var program = new GxmVertexProgram { Handle = 1, Info = info, Attributes = [], Streams = [] };
        var fragment = new GxmFragmentProgram { Handle = 2, Info = WithoutLoads(fragment: true), Blend = null };
        var codec = new GpuDumpCodec();
        var body = new DumpBuffer(1 << 16);
        foreach (byte[] block in blocks)
        {
            var draw = new DrawCommand { VertexProgram = program, FragmentProgram = fragment };
            draw.Reset();
            draw.VertexUniforms = block;
            draw.VertexUniformsLength = block.Length;
            var definitions = new DumpBuffer();
            var record = new DumpBuffer();
            Assert.True(codec.Write(draw, definitions, record));
            body.Append(definitions);
            body.Append(record);
        }

        var stream = new MemoryStream();
        GpuDumpCodec.WriteFileHeader(stream, new GpuDumpHeader());
        byte[]? scratch = null;
        GpuDumpCodec.WriteChunk(stream, GpuDumpFormat.ChunkRecords, body.Span, 1, ref scratch);
        stream.Position = 0;
        using var reader = new GpuDumpReader(stream);
        var read = new List<byte[]>();
        while (reader.Next())
        {
            read.Add(((DrawCommand)reader.Command!).VertexUniformSpan.ToArray());
        }

        return (read, codec.UniformStats.StoredBytes);
    }

    [Fact]
    public void OnlyTheBytesAProgramWithoutLoadsReadsAreRecorded()
    {
        byte[][] blocks = [.. Enumerable.Range(0, 8).Select(seed => RandomBytes(seed, SlotBytes))];

        (List<byte[]> read, long stored) = RoundTrip(WithoutLoads(), blocks);

        Assert.Equal(blocks.Length, read.Count);
        for (int i = 0; i < blocks.Length; i++)
        {
            Assert.Equal(SlotBytes, read[i].Length); // the layout's length: the format and the replay do not change
            Assert.Equal(blocks[i][..PreloadedBytes], read[i][..PreloadedBytes]);
            Assert.Equal(-1, read[i].AsSpan(PreloadedBytes).IndexOfAnyExcept((byte)0));
        }

        // one whole block, then a delta of the 64 bytes read per draw
        Assert.True(stored <= SlotBytes + blocks.Length * (PreloadedBytes + 32), $"{stored} bytes stored for {blocks.Length} blocks of {SlotBytes} with {PreloadedBytes} readable");
    }

    /// <summary>A load may compute its address at run time: everything is recorded.</summary>
    [Fact]
    public void AProgramThatLoadsMemoryKeepsItsWholeBlock()
    {
        byte[] block = RandomBytes(1, SlotBytes);
        (List<byte[]> read, _) = RoundTrip(Info(false, MemoryLoad, PositionMoveA, PositionMoveB), block);
        Assert.Equal(block, Assert.Single(read));
    }

    /// <summary>Data that is not laid out as the program's slots is recorded as it is.</summary>
    [Fact]
    public void DataOfAnotherLengthIsRecordedAsItIs()
    {
        byte[] block = RandomBytes(2, 256);
        (List<byte[]> read, _) = RoundTrip(WithoutLoads(), block);
        Assert.Equal(block, Assert.Single(read));
    }

    /// <summary>A program whose code lies outside its bytes tells nothing about what it reads.</summary>
    [Fact]
    public void AProgramWithCodeOutsideItsBytesCountsAsReadingEverything()
    {
        GxmProgramInfo info = WithoutLoads();
        byte[] data = (byte[])info.Program.Data.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x3C), 1000);
        Assert.Null(ShaderGenerator.ReadableSlotBytes(new GxpProgram(data, 0x81000000), info.UniformSlots));
    }

    /// <summary>The recorder's limit and the translated shader agree: no uniform word the module loads is past it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheTranslatedShaderReadsNothingPastTheReadableBytes(bool fragment)
    {
        GxmProgramInfo info = WithoutLoads(fragment);
        Assert.Equal([PreloadedBytes], info.ReadableSlotBytes!);
        SpirvReader module = RegisterModules.Read(info.Program, new ShaderHints([], [], 0x00000000, false, 0));
        Match[] loads = [.. RegisterModules.BufferLoads(module).Select(load => Regex.Match(module.Place(load.Operands[0]), $@"^set0\.b{(fragment ? 1 : 0)}\[(\d+)\]$"))];
        Assert.All(loads, load => Assert.True(load.Success, "a load of a computed word, or of another buffer"));
        int[] addresses = [.. loads.Select(load => int.Parse(load.Groups[1].Value) * 4)];
        Assert.Equal(PreloadedBytes / 4, addresses.Length);
        Assert.Equal(PreloadedBytes - 4, addresses.Max());
    }
}
