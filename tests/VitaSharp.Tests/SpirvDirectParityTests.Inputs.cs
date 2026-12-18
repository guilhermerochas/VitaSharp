using System.Buffers.Binary;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>The program inputs written as SPIR-V: the vertex attributes in every form the generator fetches them, the
/// pointer to a uniform buffer read in place and the point coordinate.</summary>
public sealed partial class SpirvDirectParityTests
{
    // SceGxmAttributeFormat
    private const byte U8 = 0, U16 = 2, S16 = 3, U16N = 6, S16N = 7, F16 = 8, F32 = 9, Untyped = 10;

    /// <summary>A vertex attribute: what the program declares (a register-format attribute takes the stream's bytes as they
    /// are) and what the stream has.</summary>
    internal sealed record VertexAttribute(string Name, ParamType Type, int Components, uint ArraySize, bool RegisterFormat, byte Format, byte Count, ushort Offset, ushort Stride)
    {
        /// <summary>The vertex program of <see cref="RendererTextureTests"/> (pa0-pa3 is the position and the coordinate) with
        /// this attribute in pa0.</summary>
        public byte[] Program()
        {
            byte[] gxp = RendererTextureTests.VertexGxp();
            gxp[0x84] = (byte)((byte)Type << 4);
            gxp[0x85] = (byte)Components;
            BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x88), ArraySize);
            BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(0x68), RegisterFormat ? 1u : 0u);
            return gxp;
        }

        public ShaderHints Hints()
        {
            byte format = ShaderGenerator.AttributeMisaligned(Format, Offset, Stride) ? (byte)(Format | ShaderGenerator.ByteFetchFlag) : Format;
            return new ShaderHints([], [(0, Count, format)], 0, false, 0);
        }

        /// <summary>Three vertices, over a quarter of the surface at least, with coordinates the format has.</summary>
        public byte[] Stream()
        {
            (float low, float high, float depth) = Format switch
            {
                U16 when !RegisterFormat => (0f, 2f, 0f),
                S16 => (-1f, 3f, 0f),
                U16N => (0f, 1f, 0.5f),
                S16N => (-1f, 1f, 0.5f),
                _ => (-1f, 3f, 0.5f),
            };
            float[][] vertices = [[low, low, depth, 1], [high, low, depth, 1], [low, high, depth, 1]];
            byte[] stream = new byte[Stride * 4];
            for (int vertex = 0; vertex < vertices.Length; vertex++)
            {
                for (int i = 0; i < Count; i++)
                {
                    float value = vertices[vertex][i];
                    byte[] bytes = Format switch
                    {
                        _ when RegisterFormat => BitConverter.GetBytes(value),
                        U16 or S16 => BitConverter.GetBytes((short)value),
                        U16N => BitConverter.GetBytes((ushort)(value * 65535)),
                        S16N => BitConverter.GetBytes((short)(value * 32767)),
                        F16 => BitConverter.GetBytes((Half)value),
                        _ => BitConverter.GetBytes(value),
                    };
                    bytes.CopyTo(stream, vertex * Stride + Offset + i * bytes.Length);
                }
            }

            return stream;
        }
    }

    internal static readonly VertexAttribute[] s_drawnAttributes =
    [
        .. new[] { U16, S16, U16N, S16N, F16 }.Select(format => new VertexAttribute($"bytes of format {format}", ParamType.F32, 4, 1, false, format, 4, 3, 19)),
        new("bytes of F32", ParamType.F32, 4, 1, false, F32, 4, 1, 21),
        new("bytes of three F32", ParamType.F32, 4, 1, false, F32, 3, 1, 21),
        new("bytes of words", ParamType.F32, 4, 1, false, Untyped, 4, 2, 22),
        new("words", ParamType.F32, 4, 1, false, Untyped, 4, 0, 16),
        new("U8 registers", ParamType.U8, 4, 4, true, U8, 4, 0, 16),
        new("U16 registers", ParamType.U16, 4, 2, true, U16, 4, 0, 16),
        new("F32 registers", ParamType.F32, 4, 2, true, F32, 4, 0, 32),
        new("array of F32", ParamType.F32, 4, 2, false, F32, 4, 0, 32),
    ];

    /// <summary>Every way the generator writes an attribute, whether or not a draw can show it.</summary>
    internal static IEnumerable<VertexAttribute> AllAttributes()
    {
        foreach (ParamType type in new[] { ParamType.F32, ParamType.F16, ParamType.U32, ParamType.S32, ParamType.U16, ParamType.S16, ParamType.U8, ParamType.S8 })
        {
            foreach (byte format in new[] { U16, S16, U16N, S16N, F16, F32, Untyped })
            {
                for (byte count = 1; count <= 4; count++)
                {
                    yield return new VertexAttribute($"bytes {type} {format} {count}", type, 4, 1, false, format, count, 1, 33);
                    yield return new VertexAttribute($"aligned {type} {format} {count}", type, count, 1, false, format, count, 0, 32);
                }

                yield return new VertexAttribute($"bytes {type} {format} of one", type, 1, 1, false, format, 1, 1, 33);
            }

            for (int components = 1; components <= 4; components++)
            {
                yield return new VertexAttribute($"registers {type} {components}", type, components, 1, true, U8, 4, 0, 32);
                yield return new VertexAttribute($"registers {type} {components} twice", type, components, 2, true, U8, 4, 0, 32);
            }

            yield return new VertexAttribute($"array {type}", type, 4, 3, false, F32, 4, 0, 48);
        }
    }

    [Fact]
    public void EveryVertexAttributeIsWrittenAsValidSpirv()
    {
        string[] uncovered = [.. s_drawnAttributes.Concat(AllAttributes()).Where(attribute => Direct(attribute.Program(), attribute.Hints(), s_options).Spirv == null).Select(attribute => attribute.Name)];
        Assert.True(uncovered.Length == 0, "by GLSL: " + string.Join(", ", uncovered));
        foreach (VertexAttribute attribute in s_drawnAttributes.Concat(AllAttributes().Where((_, i) => i % 5 == 0)))
        {
            AssertValid(Direct(attribute.Program(), attribute.Hints(), s_options), attribute.Name);
        }
    }

    [SoftwareVulkanFact]
    public void TheVertexAttributesDrawThePixelsOfTheGlsl()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        // one fragment program, a frame per attribute
        byte[][] programs = [.. s_drawnAttributes.Select(_ => FlowGxp([s_colourIsCoordinate, s_output]))];
        List<byte[]> glsl = Render(programs, direct: false, out _, draw: AttributeScene), spirv = Render(programs, direct: true, out string report, draw: AttributeScene);
        Assert.Contains("shader path: direct (", report, StringComparison.Ordinal);
        Assert.DoesNotContain("program inputs", report, StringComparison.Ordinal);
        string[] different = [.. s_drawnAttributes.Where((_, i) => !glsl[i].SequenceEqual(spirv[i])).Select(attribute => attribute.Name)];
        Assert.True(different.Length == 0, "other pixels: " + string.Join(", ", different));
        string[] empty = [.. s_drawnAttributes.Where((_, i) => glsl[i].Distinct().Count() < 8).Select(attribute => attribute.Name)];
        Assert.True(empty.Length == 0, "nothing drawn: " + string.Join(", ", empty));
    }

    private static void AttributeScene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, uint[] programs, int index, uint triangle, uint texture)
    {
        VertexAttribute attribute = s_drawnAttributes[index];
        byte[] stream = attribute.Stream();
        uint vertices = harness.Alloc((uint)stream.Length);
        stream.CopyTo(GuestMemory.Span(vertices, stream.Length));
        workload.Vp = workload.CreateVertexProgram(attribute.Program(), attribute.Format, attribute.Count, attribute.Offset, attribute.Stride);
        RendererNearPlaneTests.Scene(harness, workload, gxm, (programs[index], vertices, texture));
    }

    /// <summary><see cref="UniformFragmentGxp"/> with a buffer too large to be copied for each draw: sa0 is its pointer, which
    /// the renderer writes into the uniform data.</summary>
    internal static byte[] PointerFragmentGxp()
    {
        byte[] gxp = UniformFragmentGxp();
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x1A8), 0x20000);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x90), 0); // no words of it in registers
        BinaryPrimitives.WriteUInt16LittleEndian(gxp.AsSpan(0x30), 8); // primary registers: the symbols (the size) are kept
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x78), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x7C), 0x1C0 - 0x7C); // buffer pointers at 0x1C0
        BinaryPrimitives.WriteUInt64LittleEndian(gxp.AsSpan(0x1C0), UniformBuffer | 16ul << 32); // in sa0, plus 16 bytes
        return gxp;
    }

    /// <summary>A fragment program whose input is the point coordinate.</summary>
    internal static byte[] PointCoordinateGxp()
    {
        byte[] gxp = FragmentGxp(s_colourIsCoordinate);
        BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(0x130), 0x4000000F | (3u << 22));
        return gxp;
    }

    [Fact]
    public void TheBufferPointerAndThePointCoordinateAreWrittenAsValidSpirv()
    {
        GeneratedShader pointer = Direct(PointerFragmentGxp(), new ShaderHints([], [], 0, false, 0), s_options);
        Assert.True(pointer.Glsl.Contains("(int(ub[", StringComparison.Ordinal), pointer.Glsl);
        AssertValid(pointer);
        GeneratedShader point = Direct(PointCoordinateGxp(), new ShaderHints([], [], 0, false, 0), s_options);
        Assert.Contains("vec4(gl_PointCoord, 0.0, 1.0)", point.Glsl, StringComparison.Ordinal);
        AssertValid(point);
    }
}
