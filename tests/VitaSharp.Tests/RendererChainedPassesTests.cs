using System.Buffers.Binary;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Post-processing passes chained through regions of one surface inside one scene (Call of Duty Declassified's bloom:
/// a bright pass and four blur/reduce passes in one 1024x256 atlas, each quad placed by its vertices and sampling the
/// whole surface where the previous pass wrote). A draw's own tiles are still on chip and read the content from the
/// start of the scene; the rest of the surface reads what the scene drew so far. Read whole from the scene start, each
/// pass used the previous frame's result and the glow trailed behind the camera as loose squares.
/// </summary>
[Collection("guest")]
public sealed class RendererChainedPassesTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint DepthAlways = 0x01C00000; // SCE_GXM_DEPTH_FUNC_ALWAYS
    private const ushort VertexStride = 32;      // position F32x4, texture coordinate F32x4

    /// <summary>What the last draw of the second scene does.</summary>
    private enum Pattern
    {
        /// <summary>A quad on the right half samples the left half (Call of Duty Declassified's chained bloom).</summary>
        Elsewhere,
        /// <summary>A quad on the right half samples the right half itself (Killzone's environment map: scene start).</summary>
        OwnArea,
        /// <summary>A full-clip-space quad through a viewport of the right half samples the left half of a whole-surface texture.</summary>
        HalfViewport,
        /// <summary>The same through a texture of the left half only (Croixleur Sigma's bloom: the areas do not meet).</summary>
        HalfViewportHalfTexture,
        /// <summary>Three passes through quarters 0, 1 and 2, each sampling the quarter the previous one wrote.</summary>
        ChainOfThree,
    }

    /// <summary>
    /// Two scenes: the left half gets a source texture (another one in each scene), then a quad on the right half
    /// samples the surface's left half. The second scene's right half must show the left half of that same scene (what
    /// the scene drew so far); it used to show the first scene's (the scene-start copy). The neighbour that must not
    /// change: a quad on the right half that samples the right half itself (its own tiles) still reads the scene start.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void APassReadsWhatAnEarlierPassOfTheSceneWroteElsewhere(bool samplesItsOwnArea)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] frame, uint[] first, uint[] second) = Run(samplesItsOwnArea ? "vkchain-own" : "vkchain", samplesItsOwnArea ? Pattern.OwnArea : Pattern.Elsewhere);
        int wrong = 0;
        string firstWrong = "";
        for (int y = 0; y < H; y++)
        {
            for (int x = W / 2; x < W; x++)
            {
                // the right half's expected source column: the left half of this scene, or the right half at the scene start
                uint expected = samplesItsOwnArea ? first[x - W / 2] : second[x - W / 2];
                int i = (y * W + x) * 3;
                bool near = Math.Abs(frame[i] - (int)(expected & 0xFF)) <= 2 && Math.Abs(frame[i + 1] - (int)((expected >> 8) & 0xFF)) <= 2
                    && Math.Abs(frame[i + 2] - (int)((expected >> 16) & 0xFF)) <= 2;
                if (!near)
                {
                    if (wrong == 0)
                    {
                        firstWrong = $"({x},{y}) = {frame[i]:X2}{frame[i + 1]:X2}{frame[i + 2]:X2}, expected {expected & 0xFFFFFF:X6} (RGB in memory order)";
                    }

                    wrong++;
                }
            }
        }

        Assert.True(wrong == 0, $"{wrong} of {W * H / 2} right-half pixels differ; first {firstWrong}");
    }

    /// <summary>
    /// A full-clip-space quad through a viewport of the right half samples the left half of a texture that is the whole
    /// surface: the regions overlap, so only the box of the vertices (through the viewport) shows the draw writes the
    /// right half alone; the left half reads what the scene drew so far.
    /// </summary>
    [SoftwareVulkanFact]
    public void AHalfViewportPassReadsTheOtherHalfAsDrawnSoFar()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] frame, uint[] _, uint[] second) = Run("vkchain-viewport", Pattern.HalfViewport);
        AssertColumns(frame, W / 2, W, x => second[x - W / 2]);
    }

    /// <summary>
    /// Croixleur Sigma's bloom: the viewport keeps the draw on the right half and the texture is the left half only, so
    /// the draw does not write where it samples and reads what the scene drew so far; this never needed the vertex box.
    /// </summary>
    [SoftwareVulkanFact]
    public void AHalfViewportPassOverAHalfTextureReadsItAsDrawnSoFar()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] frame, uint[] _, uint[] second) = Run("vkchain-halftex", Pattern.HalfViewportHalfTexture);
        AssertColumns(frame, W / 2, W, x => second[x - W / 2]);
    }

    /// <summary>
    /// A chain of three passes in one scene (bloom passes through thirds/quarters of one surface): the third pass reads
    /// what the second wrote in this scene, which read what the first wrote. Read from the scene start, the result of the
    /// first pass reached the third one two scenes late.
    /// </summary>
    [SoftwareVulkanFact]
    public void EachPassOfAChainReadsThePreviousPassOfTheSameScene()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        (byte[] frame, uint[] _, uint[] second) = Run("vkchain-three", Pattern.ChainOfThree);
        AssertColumns(frame, W / 2, W * 3 / 4, x => second[x - W / 2]);
    }

    /// <summary>The F8 notes for a self-sampling draw whose area cannot be narrowed to its vertices, and the per-frame
    /// count of draws served by each copy.</summary>
    [Fact]
    public void TheCaptureSaysWhyTheVertexBoxIsUnknownAndCountsEachCopy()
    {
        ValueSource?[] copied = [ValueSource.Attr(0), ValueSource.Attr(1), ValueSource.Attr(2), ValueSource.Const(1f)];
        Assert.Null(VulkanRenderer.VertexBoxUnknownReason(copied, 0, 6, 0x81000000));
        Assert.Contains("does not copy its output position", VulkanRenderer.VertexBoxUnknownReason(null, 0, 6, 0x81000000));
        Assert.Contains("does not copy its output position", VulkanRenderer.VertexBoxUnknownReason([ValueSource.Attr(0), null, ValueSource.Attr(2), ValueSource.Const(1f)], 0, 6, 0x81000000));
        // the capture names the position components the translator could not follow
        Assert.Contains("unknown: y;", VulkanRenderer.VertexBoxUnknownReason([ValueSource.Attr(0), null, ValueSource.Attr(2), ValueSource.Const(1f)], 0, 6, 0x81000000));
        Assert.Contains("unknown: x, y, w;", VulkanRenderer.VertexBoxUnknownReason([null, null, ValueSource.Attr(2), null], 0, 6, 0x81000000));
        Assert.Contains("points or lines", VulkanRenderer.VertexBoxUnknownReason(copied, 1, 6, 0x81000000));
        Assert.Contains("no indices", VulkanRenderer.VertexBoxUnknownReason(copied, 0, 0, 0x81000000));
        Assert.Contains($"more than {VulkanRenderer.VertexBoxMaxIndices} indices", VulkanRenderer.VertexBoxUnknownReason(copied, 0, VulkanRenderer.VertexBoxMaxIndices + 1, 0x81000000));
        string note = VulkanRenderer.VertexBoxUnknownNote(0x0123456789ABCDEF, 0x663C0000, "more than 64 indices");
        Assert.Contains("0x663C0000", note);
        Assert.Contains("vertex program 0123456789ABCDEF: more than 64 indices", note);
        Assert.Equal("textures read from their own surface per presented frame: mixed copy 2.50, scene-start copy 0.50", VulkanRenderer.SelfSampleReport(2, 5, 1));
        Assert.Equal("textures read from their own surface per presented frame: mixed copy 0.00, scene-start copy 3.00", VulkanRenderer.SelfSampleReport(0, 0, 3));
    }

    /// <summary>Columns [<paramref name="from"/>, <paramref name="to"/>) of every row hold the expected source colour (RGB, 2 levels of slack).</summary>
    private static void AssertColumns(byte[] frame, int from, int to, Func<int, uint> expectedAt)
    {
        int wrong = 0;
        string firstWrong = "";
        for (int y = 0; y < H; y++)
        {
            for (int x = from; x < to; x++)
            {
                uint expected = expectedAt(x);
                int i = (y * W + x) * 3;
                bool near = Math.Abs(frame[i] - (int)(expected & 0xFF)) <= 2 && Math.Abs(frame[i + 1] - (int)((expected >> 8) & 0xFF)) <= 2
                    && Math.Abs(frame[i + 2] - (int)((expected >> 16) & 0xFF)) <= 2;
                if (!near)
                {
                    if (wrong == 0)
                    {
                        firstWrong = $"({x},{y}) = {frame[i]:X2}{frame[i + 1]:X2}{frame[i + 2]:X2}, expected {expected & 0xFFFFFF:X6} (RGB in memory order)";
                    }

                    wrong++;
                }
            }
        }

        Assert.True(wrong == 0, $"{wrong} of {(to - from) * H} pixels differ; first {firstWrong}");
    }

    /// <summary>The GXM viewport places clip-space vertices; the box holds every pixel centre a primitive inside it can cover.</summary>
    [Fact]
    public void TheVertexBoxIsThePixelsTheVerticesCover()
    {
        // a 240x136 quad in the top-left of a 1024x256 atlas (viewport 512,128 scale 512,-128)
        float[] xs = [-1f, -0.53125f, -1f, -0.53125f];
        float[] ys = [1f, 1f, -0.0625f, -0.0625f];
        float[] ws = [1f, 1f, 1f, 1f];
        Assert.Equal<(int, int, int, int)?>((0, 0, 239, 135), VulkanRenderer.VertexBox(xs, ys, ws, true, 512, 128, 512, -128));
        // the perspective divide is applied
        Assert.Equal<(int, int, int, int)?>((0, 0, 239, 135), VulkanRenderer.VertexBox([-2f, -1.0625f], [2f, -0.125f], [2f, 2f], true, 512, 128, 512, -128));
        // screen-space vertices without the viewport
        Assert.Equal<(int, int, int, int)?>((10, 20, 29, 39), VulkanRenderer.VertexBox([10f, 30f], [20f, 40f], [1f, 1f], false, 0, 0, 0, 0));
        // unknown: behind the eye, not finite, w other than 1 without the viewport, no vertex
        Assert.Null(VulkanRenderer.VertexBox([0f], [0f], [0f], true, 512, 128, 512, -128));
        Assert.Null(VulkanRenderer.VertexBox([float.NaN], [0f], [1f], true, 512, 128, 512, -128));
        Assert.Null(VulkanRenderer.VertexBox([10f], [20f], [2f], false, 0, 0, 0, 0));
        Assert.Null(VulkanRenderer.VertexBox([], [], [], true, 512, 128, 512, -128));
    }

    /// <summary>The translator knows where the output position comes from when the program copies it from an attribute:
    /// a plain move (the renderer tests' program), or Call of Duty Declassified's bloom quad (V32NMAD pa0.xyz1 * 1.0 into
    /// fi1, then two VMOVs into o0); a register never written is not known.</summary>
    [Fact]
    public void ThePositionSourceIsKnownWhenTheProgramCopiesAnAttribute()
    {
        ValueSource?[]? plain = ShaderGenerator.PositionSources(new GxpProgram(RendererTextureTests.VertexGxp(), 0x81000000));
        Assert.Equal(new ValueSource?[] { ValueSource.Attr(0), ValueSource.Attr(1), ValueSource.Attr(2), ValueSource.Attr(3) }, plain);

        ulong[] bloomQuad = [0x08C51F849F440001, 0x38800D2103000F40, 0x38800D5903040F40];
        ValueSource?[]? bloom = ShaderGenerator.PositionSources(VertexProgram(bloomQuad));
        Assert.Equal(new ValueSource?[] { ValueSource.Attr(0), ValueSource.Attr(1), ValueSource.Attr(2), ValueSource.Const(1f) }, bloom);

        ValueSource?[]? unwritten = ShaderGenerator.PositionSources(VertexProgram([0x38800D2103000F40, 0x38800D5903040F40]));
        Assert.NotNull(unwritten);
        Assert.All(unwritten, source => Assert.Null(source));
    }

    private static GxpProgram VertexProgram(ulong[] code)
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

        var program = new GxpProgram(d, 0x81000000);
        Assert.True(program.IsVertex);
        return program;
    }

    /// <summary>A vertex program with two F32x4 attributes, "pos" in pa0 and "uv" in pa4: position = pos, texture
    /// coordinate 0 = uv.</summary>
    private static byte[] PositionAndCoordinateGxp()
    {
        ulong[] code = [UsseEncoding.MovF32OutputFromPa(0, 0), UsseEncoding.MovF32OutputFromPa(4, 4)];
        byte[] d = new byte[0x100 + code.Length * 8];
        void W32(int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(o), v);
        W32(0, 0x00505847);
        W32(8, (uint)d.Length);
        W32(0x2C, 0x60 - 0x2C);  // varyings at 0x60
        W32(0x60 + 20, 7);       // vertex outputs 2: texture coordinate 0, four components
        W32(0x24, 2);            // two parameters at 0x80 and 0x90
        W32(0x28, 0x80 - 0x28);
        W32(0x80, 0xA0 - 0x80);  // "pos" at 0xA0
        d[0x85] = 4;             // attribute, F32, four components
        W32(0x88, 1);
        W32(0x8C, 0);            // pa0
        W32(0x90, 0xA4 - 0x90);  // "uv" at 0xA4
        d[0x95] = 4;
        W32(0x98, 1);
        W32(0x9C, 4);            // pa4
        "pos"u8.CopyTo(d.AsSpan(0xA0));
        "uv"u8.CopyTo(d.AsSpan(0xA4));
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x100 - 0x40); // primary program
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x100 + i * 8, (uint)code[i]);
            W32(0x104 + i * 8, (uint)(code[i] >> 32));
        }

        return d;
    }

    /// <summary>The presented frame (RGB per pixel) and the column colours of the two source textures.</summary>
    private (byte[] Frame, uint[] First, uint[] Second) Run(string tag, Pattern pattern)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-chain-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            uint[] first = Columns(0x9E3779B9u), second = Columns(0x85EBCA6Bu);
            using (HleHarness harness = new(fx, tag))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        RenderScenes(harness, workload, first, second, pattern);
                        harness.Emu.Gpu.WaitIdle();
                    }
                    finally
                    {
                        workload.Terminate();
                    }
                }
                finally
                {
                    harness.Emu.Gpu.WaitIdle();
                    harness.Emu.Gpu.Backend = null;
                    renderer.Dispose();
                }
            }

            string last = Directory.GetFiles(frames, "frame_*.png").Order().Last();
            using var bitmap = SkiaSharp.SKBitmap.Decode(last);
            Assert.Equal((W, H), (bitmap.Width, bitmap.Height));
            byte[] image = new byte[W * H * 3];
            for (int y = 0; y < H; y++)
            {
                for (int x = 0; x < W; x++)
                {
                    SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                    image[(y * W + x) * 3] = pixel.Red;
                    image[(y * W + x) * 3 + 1] = pixel.Green;
                    image[(y * W + x) * 3 + 2] = pixel.Blue;
                }
            }

            return (image, first, second);
        }
        finally
        {
            try
            {
                Directory.Delete(frames, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>One opaque colour per texture column (every row the same), A8B8G8R8 words.</summary>
    private static uint[] Columns(uint seed)
    {
        uint[] colours = new uint[W];
        for (uint x = 0; x < W; x++)
        {
            colours[x] = 0xFF000000u | ((x + 1) * seed >> 8);
        }

        return colours;
    }

    private static void RenderScenes(HleHarness harness, RendererTextureTests.Workload workload, uint[] first, uint[] second, Pattern pattern)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint vertexProgram = workload.CreateVertexProgram(PositionAndCoordinateGxp(), [(0, 0), (16, 4)], VertexStride);
        uint firstTexture = ColumnTexture(harness, gxm, first);
        uint secondTexture = ColumnTexture(harness, gxm, second);
        uint itself = harness.Alloc(16);
        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", itself, workload.Data, (uint)TexBase.U8U8U8U8, (uint)W, (uint)H, 1u));
        Call(gxm, "sceGxmTextureSetMinFilter", itself, 0u);
        Call(gxm, "sceGxmTextureSetMagFilter", itself, 0u);
        // left half from u 0-0.5 of a source; right half from u 0-0.5 (the left half) or 0.5-1 (its own area) of the surface
        uint left = Quad(harness, -1f, 0f, 0f, 0.5f);
        uint right = pattern == Pattern.OwnArea ? Quad(harness, 0f, 1f, 0.5f, 1f) : Quad(harness, 0f, 1f, 0f, 0.5f);
        uint indices = harness.Alloc(12);
        ushort[] quadIndices = [0, 1, 2, 2, 1, 3];
        for (int i = 0; i < quadIndices.Length; i++)
        {
            GuestMemory.Write(indices + (uint)i * 2, quadIndices[i]);
        }

        foreach (uint source in (uint[])[firstTexture, secondTexture])
        {
            // the first scene: the first source's columns 0-31 on both halves (the scene start of the second scene)
            Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
            if (source == firstTexture)
            {
                Draw(gxm, workload, vertexProgram, left, indices, source);
                Draw(gxm, workload, vertexProgram, Quad(harness, 0f, 1f, 0f, 0.5f), indices, source);
            }
            else if (pattern is Pattern.HalfViewport or Pattern.HalfViewportHalfTexture)
            {
                Draw(gxm, workload, vertexProgram, left, indices, source);
                Invoke(gxm, "sceGxmSetViewport", workload.Ctx, W * 0.75f, W * 0.25f, H * 0.5f, H * -0.5f, 0.5f, 0.5f);
                if (pattern == Pattern.HalfViewport)
                {
                    Draw(gxm, workload, vertexProgram, Quad(harness, -1f, 1f, 0f, 0.5f), indices, itself);
                }
                else
                {
                    uint leftHalf = harness.Alloc(16);
                    Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinearStrided", leftHalf, workload.Data, (uint)TexBase.U8U8U8U8, (uint)W / 2, (uint)H, (uint)W * 4));
                    Call(gxm, "sceGxmTextureSetMinFilter", leftHalf, 0u);
                    Call(gxm, "sceGxmTextureSetMagFilter", leftHalf, 0u);
                    Draw(gxm, workload, vertexProgram, Quad(harness, -1f, 1f, 0f, 1f), indices, leftHalf);
                }

                Invoke(gxm, "sceGxmSetViewport", workload.Ctx, W * 0.5f, W * 0.5f, H * 0.5f, H * -0.5f, 0.5f, 0.5f);
            }
            else if (pattern == Pattern.ChainOfThree)
            {
                // quarter 0 from the source, quarter 1 from quarter 0, quarter 2 from quarter 1
                Draw(gxm, workload, vertexProgram, Quad(harness, -1f, -0.5f, 0f, 0.25f), indices, source);
                Draw(gxm, workload, vertexProgram, Quad(harness, -0.5f, 0f, 0f, 0.25f), indices, itself);
                Draw(gxm, workload, vertexProgram, Quad(harness, 0f, 0.5f, 0.25f, 0.5f), indices, itself);
            }
            else
            {
                Draw(gxm, workload, vertexProgram, left, indices, source);
                Draw(gxm, workload, vertexProgram, right, indices, itself);
            }

            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            if (source == firstTexture)
            {
                // a scene that samples its own surface (the right half copies the left one, which holds the same columns):
                // from the next scene on the renderer keeps the scene-start content
                Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
                Draw(gxm, workload, vertexProgram, Quad(harness, 0f, 1f, 0f, 0.5f), indices, itself);
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            }
        }

        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(workload.Data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>A quad over clip-space x <paramref name="x0"/>-<paramref name="x1"/> (all of y), texture coordinates u
    /// <paramref name="u0"/>-<paramref name="u1"/>, v 0-1.</summary>
    private static uint Quad(HleHarness harness, float x0, float x1, float u0, float u1)
    {
        uint vertices = harness.Alloc(4 * VertexStride);
        float[][] corners = [[x0, -1f, u0, 0f], [x1, -1f, u1, 0f], [x0, 1f, u0, 1f], [x1, 1f, u1, 1f]];
        for (int i = 0; i < corners.Length; i++)
        {
            uint vertex = vertices + (uint)i * VertexStride;
            float[] values = [corners[i][0], corners[i][1], 0.5f, 1f, corners[i][2], corners[i][3], 0f, 1f];
            for (int k = 0; k < values.Length; k++)
            {
                GuestMemory.Write(vertex + (uint)k * 4, values[k]);
            }
        }

        return vertices;
    }

    /// <summary>A point-sampled, repeating U8U8U8U8 linear texture whose columns have the given colours.</summary>
    private static uint ColumnTexture(HleHarness harness, Gxm gxm, uint[] columns)
    {
        uint data = harness.Alloc(W * H * 4);
        for (uint y = 0; y < H; y++)
        {
            for (uint x = 0; x < W; x++)
            {
                GuestMemory.W32(data + (y * W + x) * 4, columns[x]);
            }
        }

        uint texture = harness.Alloc(16);
        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, (uint)TexBase.U8U8U8U8, (uint)W, (uint)H, 1u));
        Call(gxm, "sceGxmTextureSetMinFilter", texture, 0u);
        Call(gxm, "sceGxmTextureSetMagFilter", texture, 0u);
        return texture;
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertexProgram, uint vertices, uint indices, uint texture)
    {
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, vertexProgram);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, indices, 6u));
    }
}
