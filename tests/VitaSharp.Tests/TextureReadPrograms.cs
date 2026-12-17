using System.Buffers.Binary;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;

namespace VitaSharp.Tests;

/// <summary>Small programs that read the texture of unit 3: by instruction (SMP, texture coordinate 0 in pa0-pa3 and the
/// texture's state in sa0) or by the fragment inputs, without code.</summary>
internal static class TextureReadPrograms
{
    private const string SmpPattern = "11100pppsn-ymrceffaaddlltbbggkhhiijjoooooooqqqqqqquuuuuuuvvvvvvv";
    private const string PackPattern = "01000pppsnuydercaaaaffftttmmmmbbkkllgggggggoohiijjqqqqqqvwwwwwwx";

    /// <summary>The types of a VPCK operand.</summary>
    public const uint U8 = 0, S8 = 1, U16 = 3, S16 = 4, F16 = 5;

    /// <summary>SMP pa<paramref name="dest"/> = the texture at pa0.</summary>
    /// <param name="dimensions">1, 2 or 3 coordinates</param>
    /// <param name="level">0 implicit, 1 bias, 2 level, 3 gradients, from pa<paramref name="levelRegister"/>, an even register</param>
    /// <param name="mode">0 read, 1 gather, 2 level and weights, 3 gather and weights</param>
    /// <param name="format">result: 0 the texture's own type, 2 F16, 3 F32</param>
    public static ulong Smp(uint dimensions = 2, uint level = 0, uint mode = 0, uint format = 3, uint levelRegister = 0, uint dest = 0, uint coordinateType = 0) =>
        UsseEncoding.Encode(SmpPattern, ('s', 1), ('k', 1), ('i', 3), ('t', 1), ('j', 2), ('d', dimensions - 1), ('l', level), ('b', mode), ('f', format),
            ('v', levelRegister / 2), ('o', dest), ('g', coordinateType));

    /// <summary>VPCK.F16 pa0-pa1 = the four <paramref name="type"/> values from pa<paramref name="register"/>, an even register.</summary>
    public static ulong ToHalves(uint type, uint register) =>
        UsseEncoding.Encode(PackPattern, ('s', 1), ('f', type), ('t', F16), ('m', 15), ('b', 2), ('k', 2), ('h', 1), ('i', 1), ('j', 2), ('o', 3),
            ('q', register / 2));

    /// <summary>A fragment program with the colour in pa0: F32x4, or F16x4 with <paramref name="halves"/>.</summary>
    /// <param name="input">the texture coordinate 0 descriptor's attribute word: 0xF is no texture read, 0xF000 no register input</param>
    /// <param name="storeType">type of the read by the inputs: 0 the texture's own, 2 F16, 3 F32</param>
    public static byte[] Fragment(ulong[] code, bool halves, bool cube = false, uint input = 0xF | 3u << 22, uint storeType = 3)
    {
        byte[] gxp = RendererTextureTests.SamplingFragmentGxp(output: halves ? ParamType.F16 : ParamType.F32);
        bool readByInput = (input & 0xF) != 0xF;
        Write(gxp, 0x130, input);
        Write(gxp, 0x134, readByInput ? 3u : 0);
        Write(gxp, 0x138, readByInput ? 3u << 6 : 3u << 4);
        Write(gxp, 0x13C, storeType << 4);
        BindSampler(gxp, cube);
        return WithCode(gxp, code, 0x180);
    }

    /// <summary>A vertex program: position pa0-pa3, texture coordinate 0 the texture at pa0.</summary>
    public static byte[] Vertex()
    {
        byte[] gxp = RendererTextureTests.VertexGxp();
        gxp.AsSpan(0x80, 0x18).Clear(); // its parameter table lies over the sampler fields: moved
        Write(gxp, 0x28, 0xB0 - 0x28);
        Write(gxp, 0xB0, 0xC0 - 0xB0);
        gxp[0xB5] = 4; // an attribute, F32x4
        Write(gxp, 0xB8, 1);
        "pos"u8.CopyTo(gxp.AsSpan(0xC0));
        BindSampler(gxp, cube: false);
        return WithCode(gxp, [Smp(dest: 4), UsseEncoding.MovF32OutputFromPa(0, 0), UsseEncoding.MovF32OutputFromPa(4, 4)], 0x100);
    }

    private static void Write(byte[] gxp, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(offset), value);

    /// <summary>The state of unit 3 in sa0-sa3 (a dependent sampler in container 19) and, for a cube, its parameter.</summary>
    private static void BindSampler(byte[] gxp, bool cube)
    {
        Write(gxp, 0x80, 1);
        Write(gxp, 0x84, 0xE0 - 0x84);
        Write(gxp, 0xE0, 3 * 4);
        Write(gxp, 0x90, 1);
        Write(gxp, 0x94, 0xE8 - 0x94);
        Write(gxp, 0xE8, 19);
        Write(gxp, 0xEC, 4u << 16);
        if (cube)
        {
            Write(gxp, 0x24, 1);
            Write(gxp, 0x28, 0xB0 - 0x28);
            Write(gxp, 0xB0, 0xC0 - 0xB0);
            gxp[0xB4] = (byte)ParamCategory.Sampler;
            gxp[0xB7] = 1 << 4;
            Write(gxp, 0xBC, 3);
            "env"u8.CopyTo(gxp.AsSpan(0xC0));
        }
    }

    private static byte[] WithCode(byte[] gxp, ulong[] code, int at)
    {
        Array.Resize(ref gxp, Math.Max(gxp.Length, at + code.Length * 8));
        Write(gxp, 8, (uint)gxp.Length);
        Write(gxp, 0x3C, (uint)code.Length);
        Write(gxp, 0x40, (uint)at - 0x40);
        for (int i = 0; i < code.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(at + i * 8), code[i]);
        }

        return gxp;
    }

    /// <summary>The hints of a draw with a texture of <paramref name="format"/> in unit 3.</summary>
    public static ShaderHints Hints(uint format) => new([0, 0, 0, format], [(0, 4, 9)], 0, false, 0);

    /// <summary>Every combination of the instruction's fields and of the fragment inputs that read a texture.</summary>
    public static IEnumerable<(GxpProgram Program, ShaderHints Hints)> All()
    {
        uint scaledAlias = ShaderGenerator.RtReinterpretHint(2, 2);
        uint[] formats = [(uint)TexBase.U8U8U8U8, (uint)TexBase.U8, (uint)TexBase.S16S16, (uint)TexBase.F16F16F16F16, (uint)TexBase.U8U8U8U8 | scaledAlias];
        foreach (uint format in formats)
        {
            foreach (bool cube in new[] { false, true })
            {
                for (uint fields = 0; fields < 4 * 4 * 4 * 3 * 3; fields++)
                {
                    uint result = (fields >> 6) % 3;
                    ulong code = Smp((fields & 3) + 1, fields >> 2 & 3, fields >> 4 & 3, result == 0 ? 0 : result + 1, levelRegister: 2, coordinateType: (fields >> 6) / 3);
                    yield return (new GxpProgram(Fragment([code], halves: false, cube), 0x81000000), Hints(format));
                }

                foreach (uint input in new uint[] { 0xF000, 0xF100, 0xF200, 0xF300, 0xF400, 0xF001, 3u << 22 })
                {
                    foreach (uint storeType in new uint[] { 0, 2, 3 })
                    {
                        yield return (new GxpProgram(Fragment([], halves: false, cube, input, storeType), 0x81000000), Hints(format));
                    }
                }
            }

            yield return (new GxpProgram(Vertex(), 0x81000000), Hints(format));
        }
    }
}
