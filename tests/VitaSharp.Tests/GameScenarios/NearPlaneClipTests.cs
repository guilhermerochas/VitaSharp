using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Zero Time Dilemma" / Spider-Man; knowledge 13 B15 and
/// 14-contratos-renderer, the near plane / depth clamp row): which primitives the GXM near plane removes, drawn on the
/// software Vulkan device with the viewport's depth transform at zOffset 0, zScale 1 (screen z = clip z / w).
/// <para>The Amazing Spider-Man (PCSE00333) parks an invisible, depth-writing quad at the camera (vertices between the
/// eye and the near plane, w ~ +-0.005, z ~ -0.1). On the console the near plane clips it; with depth clamp on it got
/// depth 0 and covered the lower half of the loading screen, the pause menu and the hints (580f464b: pipelines clip the
/// near plane, no depth clamp, as Vita3K). The same rule clips any program that does not write its own depth at z &lt; 0.</para>
/// <para>Zero Time Dilemma (PCSE00781) draws its rooms with a GL-style logarithmic depth (vertex z = w*(2*ld - 1), -w &lt;
/// z &lt; 0 near the camera) and the real depth from DEPTHF: since 580f464b its 3D scenes are black. Its case (a DEPTHF
/// program in front of the near plane is drawn) enters this class with its fix (fix/ztdclip); until then the
/// catalogue lists it as open.</para>
/// </summary>
[Collection("guest")]
public sealed class NearPlaneClipTests(GuestMemoryFixture fixture)
{
    private const int W = 64, H = 64;
    private const uint DepthAlways = 0x01C00000; // SCE_GXM_DEPTH_FUNC_ALWAYS (gxm.h)

    /// <summary>DEPTHF pa0.x: the fragment depth is the sampled texel's red channel.</summary>
    private static readonly ulong s_depthfFromPa0 = UsseEncoding.Encode("11111011s-11recb----npp---tffa--kkddggggggghhhhhhhiiiiiiijjjjjjj", ('a', 1));

    private enum Expect
    {
        Drawn,
        Clipped,
    }

    /// <summary>One draw: a triangle over the whole surface whose three vertices have clip z <paramref name="Z"/> and
    /// w <paramref name="Ws"/> (x and y scaled by w, so the same pixels are covered whatever w is).</summary>
    private readonly record struct Case(string Name, bool WritesDepth, float Z, float[] Ws, Expect Expect);

    private static readonly Case[] s_cases =
    [
        // the reference pictures: inside the clip volume, with and without a program that writes its own depth
        new("inside, DEPTHF", true, 0.5f, [1, 1, 1], Expect.Drawn),
        new("inside", false, 0.5f, [1, 1, 1], Expect.Drawn),
        new("z = 0", false, 0f, [1, 1, 1], Expect.Drawn),
        // The Amazing Spider-Man: the invisible quad at the eye stays clipped
        new("quad at the eye, w = 0.005, z = -0.1 (Spider-Man)", false, -0.1f, [0.005f, 0.005f, 0.005f], Expect.Clipped),
        new("quad at the eye, w = +-0.005, z = -0.1 (Spider-Man)", false, -0.1f, [0.005f, -0.005f, 0.005f], Expect.Clipped),
        // a program without DEPTHF in front of the near plane: clipped (580f464b)
        new("-w < z < 0, no DEPTHF", false, -0.5f, [1, 1, 1], Expect.Clipped),
        // the far plane and the space behind the eye
        new("z > w", false, 1.5f, [1, 1, 1], Expect.Clipped),
        new("w < 0", false, -0.5f, [-1, -1, -1], Expect.Clipped),
    ];

    /// <summary>
    /// Every case drawn into its own colour surface: "drawn" equals the reference picture of the same fragment program
    /// (the texture over the whole surface), "clipped" equals a scene without draws. Desktop (the far plane is a clip
    /// distance) and the fragment-discard far plane (GpuQuirk.FarPlaneDiscard, as on a Mali with the quirk forced on).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("-TileBased")]
    [InlineData("+FarPlaneDiscard")]
    public void TheNearPlaneClipsSpiderMansQuadAtTheEye(string gpuQuirks)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        List<byte[]> images = Render(gpuQuirks, out byte[] empty);
        byte[] referenceDepth = images[0], reference = images[1];
        Assert.False(reference.SequenceEqual(empty), "the reference draw left the surface empty: the case cannot tell drawn from clipped");
        Assert.True(referenceDepth.SequenceEqual(reference), "the DEPTHF program draws other colours than the sampling one");

        var failures = new List<string>();
        for (int i = 0; i < s_cases.Length; i++)
        {
            Case c = s_cases[i];
            bool drawn = images[i].SequenceEqual(reference);
            bool clipped = images[i].SequenceEqual(empty);
            if (c.Expect == Expect.Drawn && !drawn)
            {
                failures.Add($"{c.Name}: {(clipped ? "clipped" : "partly drawn")}, expected drawn");
            }
            else if (c.Expect == Expect.Clipped && !clipped)
            {
                failures.Add($"{c.Name}: {(drawn ? "drawn" : "partly drawn")}, expected clipped (depth clamp on: Spider-Man's lower half hidden)");
            }
        }

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>The vertex epilogue every program shares: the far clip distance and no clamp of z in the shader (the
    /// near plane is the pipeline's clip, not GLSL), so the shader caches stay valid.</summary>
    [Fact]
    public void TheVertexEpilogueClipsOnlyTheFarPlane()
    {
        SpirvModules.AssertOnlyTheFarPlaneIsClipped(SpirvModules.Read(MaliDeviceTests.Program(false), new ShaderHints([], [], 0x00000000, false, 0)));
    }

    /// <summary>The DEPTHF program translates to gl_FragDepth (the Zero Time Dilemma shape).</summary>
    [Fact]
    public void TheDepthWritingProgramWritesFragDepth()
    {
        var hints = new ShaderHints([], [], 0x00000000, false, 0);
        GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(DepthFragmentGxp(), 0x81000000), hints, ShaderGenerator.CaptureDeviceOptions(), spirvDirect: true);
        Assert.True(shader.WritesDepth);
        SpirvReader module = SpirvModules.Read(shader);
        Assert.NotEmpty(module.ValuesOf("FragDepth"));
        Assert.True(module.HasMode(SpirvModules.DepthReplacing));

        SpirvReader sampling = SpirvModules.Read(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000), hints);
        Assert.DoesNotContain("FragDepth", sampling.Variables().Keys);
        Assert.False(sampling.HasMode(SpirvModules.DepthReplacing));
    }

    /// <summary>The sampling fragment program with one instruction: DEPTHF pa0.x.</summary>
    private static byte[] DepthFragmentGxp()
    {
        byte[] d = RendererTextureTests.SamplingFragmentGxp();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x3C), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(0x40), 0x180 - 0x40);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(0x180), s_depthfFromPa0);
        return d;
    }

    private List<byte[]> Render(string gpuQuirks, out byte[] empty)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-gsnearplane-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fixture, "gsnearplane"))
            {
                try
                {
                    harness.Emu.Gpu.Backend = renderer;
                    RendererTextureTests.Workload workload = new(harness);
                    try
                    {
                        DrawCases(harness, workload);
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

            string[] files = [.. Directory.GetFiles(frames, "frame_*.png").Order()];
            Assert.Equal(s_cases.Length + 1, files.Length);
            List<byte[]> images = [.. files.Select(Pixels)];
            empty = images[^1];
            images.RemoveAt(images.Count - 1);
            return images;
        }
        finally
        {
            TempFolder.DeleteQuietly(frames);
        }
    }

    private static byte[] Pixels(string png)
    {
        using var bitmap = SkiaSharp.SKBitmap.Decode(png);
        byte[] image = new byte[bitmap.Width * bitmap.Height * 3];
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                SkiaSharp.SKColor pixel = bitmap.GetPixel(x, y);
                int index = (y * bitmap.Width + x) * 3;
                image[index] = pixel.Red;
                image[index + 1] = pixel.Green;
                image[index + 2] = pixel.Blue;
            }
        }

        return image;
    }

    /// <summary>One scene and present per case, each into a fresh colour surface, then one scene without draws.</summary>
    private static void DrawCases(HleHarness harness, RendererTextureTests.Workload workload)
    {
        Gxm gxm = harness.Module<Gxm>();
        uint depthProgram = workload.CreateFragmentProgram(DepthFragmentGxp(), 0);
        uint texture = workload.Textures[workload.TextureFormats.IndexOf(TexBase.U8U8U8U8)];
        foreach (Case c in s_cases)
        {
            Scene(harness, workload, gxm, (c.WritesDepth ? depthProgram : workload.Fp, Triangle(harness, c.Z, c.Ws), texture));
        }

        Scene(harness, workload, gxm, null);
    }

    private static void Scene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, (uint Program, uint Vertices, uint Texture)? draw)
    {
        uint data = harness.Alloc(W * H * 4);
        uint color = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        if (draw is { } d)
        {
            Invoke(gxm, "sceGxmSetViewport", workload.Ctx, W / 2f, W / 2f, H / 2f, -H / 2f, 0f, 1f);
            Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
            Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, d.Program);
            Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
            Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
            Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, d.Vertices));
            Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, d.Texture));
            Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
        }

        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
        harness.Emu.Gpu.Submit(new PresentCommand { Frame = new DisplayFrame(data, W, W, H, DisplayPixelFormat.A8B8G8R8) });
        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
    }

    /// <summary>The triangle (-1, -1), (3, -1), (-1, 3) in normalised coordinates, as clip coordinates with z
    /// <paramref name="z"/> and the given w per vertex (x and y multiplied by w).</summary>
    private static uint Triangle(HleHarness harness, float z, float[] ws)
    {
        uint vertices = harness.Alloc(48);
        float[] xy = [-1, -1, 3, -1, -1, 3];
        for (int i = 0; i < 3; i++)
        {
            float w = ws[i];
            float[] vertex = [xy[i * 2] * w, xy[i * 2 + 1] * w, z, w];
            for (int k = 0; k < 4; k++)
            {
                GuestMemory.Write(vertices + (uint)(i * 4 + k) * 4, vertex[k]);
            }
        }

        return vertices;
    }
}
