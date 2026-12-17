using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Gxm.Shader;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Which primitives the GXM near and far planes remove, drawn on the software Vulkan device with the viewport's depth
/// transform at zOffset 0, zScale 1 (screen z = clip z / w).
/// <para>Zero Time Dilemma (PCSE00781) draws its 3D scenes with a GL-style logarithmic depth: the vertex z is
/// w*(2*ld - 1), negative for everything near the camera, and the real depth comes from the fragment program's DEPTHF
/// (gl_FragDepth). Since 580f464b (The Amazing Spider-Man: no depth clamp, the near plane clips at z &lt; 0) the
/// whole room was clipped away and the scene stayed black. A program that writes its own depth decides it per
/// fragment, so its pipeline clamps depth instead of clipping it; every other pipeline keeps the near clip that the
/// Spider-Man fix needs (its invisible quad at the eye: w ~ +-0.005, z ~ -0.1).</para>
/// </summary>
[Collection("guest")]
public sealed class RendererNearPlaneTests(GuestMemoryFixture fx)
{
    private const int W = 64, H = 64;
    private const uint DepthAlways = 0x00E00000; // SCE_GXM_DEPTH_FUNC_ALWAYS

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
        // the reference pictures: inside the clip volume
        new("inside, DEPTHF", true, 0.5f, [1, 1, 1], Expect.Drawn),
        new("inside", false, 0.5f, [1, 1, 1], Expect.Drawn),
        // Zero Time Dilemma: GL-style depth in front of the middle of the range, depth from DEPTHF
        new("-w < z < 0, DEPTHF (Zero Time Dilemma)", true, -0.5f, [1, 1, 1], Expect.Drawn),
        new("z = 0, DEPTHF", true, 0f, [1, 1, 1], Expect.Drawn),
        new("z = -w, DEPTHF", true, -1f, [1, 1, 1], Expect.Drawn),
        new("z = 0", false, 0f, [1, 1, 1], Expect.Drawn),
        // everything that does not write its own depth keeps the near clip of 580f464b
        new("-w < z < 0 (no DEPTHF: unchanged, clipped)", false, -0.5f, [1, 1, 1], Expect.Clipped),
        new("quad at the eye, w = 0.005, z = -0.1 (Spider-Man)", false, -0.1f, [0.005f, 0.005f, 0.005f], Expect.Clipped),
        new("quad at the eye, w = +-0.005, z = -0.1 (Spider-Man)", false, -0.1f, [0.005f, -0.005f, 0.005f], Expect.Clipped),
        // the far plane and the space behind the eye stay clipped with or without DEPTHF
        new("z > w, DEPTHF", true, 1.5f, [1, 1, 1], Expect.Clipped),
        new("z > w", false, 1.5f, [1, 1, 1], Expect.Clipped),
        new("w < 0, DEPTHF", true, -0.5f, [-1, -1, -1], Expect.Clipped),
        new("w < 0", false, -0.5f, [-1, -1, -1], Expect.Clipped),
    ];

    /// <summary>
    /// Every case drawn into its own colour surface: "drawn" equals the reference picture of the same fragment program
    /// (the texture over the whole surface), "clipped" equals a scene without draws. Desktop (the far plane is a clip
    /// distance), the fragment-discard far plane (GpuQuirk.FarPlaneDiscard, as on a Mali with the quirk forced on) and
    /// the Mali profile (depth clamp, no shaderClipDistance: the far plane of the DEPTHF pipelines is a fragment discard,
    /// the hardware clips it for every other one).
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData("-TileBased", null)]
    [InlineData("+FarPlaneDiscard", null)]
    [InlineData("", "mali")]
    public void OnlyProgramsThatWriteTheirDepthDrawInFrontOfTheNearPlane(string gpuQuirks, string? gpuProfile = null)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        List<byte[]> images = Render("nearplane", gpuQuirks, gpuProfile, out byte[] empty);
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
                failures.Add($"{c.Name}: {(drawn ? "drawn" : "partly drawn")}, expected clipped");
            }
        }

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }

    /// <summary>The DEPTHF program translates to gl_FragDepth, so its pipeline is the one that clamps depth.</summary>
    [Fact]
    public void TheDepthWritingTestProgramWritesFragDepth()
    {
        GeneratedShader shader = ShaderGenerator.Generate(new GxpProgram(DepthFragmentGxp(), 0x81000000), new ShaderHints([], [], 0x00000000, false, 0));
        Assert.True(shader.WritesDepth);
        Assert.Contains("gl_FragDepth = ", shader.Glsl);
    }

    /// <summary>The vertex shader is the same for every fragment program: the clamp is pipeline state only, so the
    /// GLSL (and the shader caches) of every program stay byte for byte what they were.</summary>
    [Fact]
    public void TheVertexEpilogueIsUnchanged()
    {
        string vs = ShaderGenerator.Generate(MaliDeviceTests.Program(false), new ShaderHints([], [], 0x00000000, false, 0)).Glsl;
        Assert.Contains("gl_Position.z = vpos.z * rinfo.z_scale + rinfo.z_offset * vpos.w;", vs);
        Assert.Contains("gl_ClipDistance[0] = gl_Position.w - gl_Position.z;", vs);
        Assert.DoesNotContain("gl_ClipDistance[1]", vs);
        Assert.DoesNotContain("max(gl_Position.z", vs);
    }

    /// <summary>Mali (depth clamp, no shaderClipDistance): both shaders of a draw whose program writes its own depth (its
    /// pipeline clamps depth, so the hardware no longer clips its far plane) carry the far plane: the vertex shader passes
    /// w - z and the fragment shader discards beyond it. Without the hint nothing changes.</summary>
    [Fact]
    public void OnMaliOnlyTheDepthWritingProgramDiscardsBeyondTheFarPlane()
    {
        const string Discard = "if (clippedFragment()) discard;";
        var plain = new ShaderHints([], [], 0x00000000, false, 0);
        ShaderHints clipping = plain with { FragmentClip = ShaderGenerator.FragmentClipFar };
        ShaderGenerator.DeviceOptions options = ShaderGenerator.CaptureDeviceOptions() with { FarPlane = ShaderGenerator.FarPlaneClip.Hardware };
        string vertex = ShaderGenerator.Generate(MaliDeviceTests.Program(false), clipping, options).Glsl;
        string depth = ShaderGenerator.Generate(new GxpProgram(DepthFragmentGxp(), 0x81000000), clipping, options).Glsl;
        Assert.Contains("layout(location = 14) out float v_FarClip;", vertex);
        Assert.Contains("v_FarClip = gl_Position.w - gl_Position.z;", vertex);
        Assert.DoesNotContain("gl_ClipDistance", vertex);
        Assert.Contains("layout(location = 14) in float v_FarClip;", depth);
        Assert.Contains("bool clippedFragment() { return v_FarClip < 0.0; }", depth);
        Assert.Contains(Discard, depth);

        Assert.DoesNotContain("v_FarClip", ShaderGenerator.Generate(MaliDeviceTests.Program(false), plain, options).Glsl);
        Assert.DoesNotContain("discard", ShaderGenerator.Generate(new GxpProgram(DepthFragmentGxp(), 0x81000000), plain, options).Glsl);
        Assert.NotEqual(plain.Key(), clipping.Key());
    }

    /// <summary>The renderer of the Mali profile gives the far plane to the draws of DEPTHF programs only: a program
    /// without its own depth gets no discard (its early depth/stencil tests stay, the reason the profile never got
    /// GpuQuirk.FarPlaneDiscard) and keeps the shaders it had in the cache. The desktop profile gives it to none.</summary>
    [SoftwareVulkanTheory]
    [InlineData("mali", ShaderGenerator.FarPlaneClip.Hardware, ShaderGenerator.FragmentClipFar)]
    [InlineData(null, ShaderGenerator.FarPlaneClip.ClipDistance, 0u)]
    public void TheMaliRendererDiscardsOnlyInTheDepthWritingPrograms(string? gpuProfile, ShaderGenerator.FarPlaneClip farPlane, uint expected)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, GpuProfile = gpuProfile });
        try
        {
            Assert.Equal(farPlane, renderer.GeneratorOptions.FarPlane);
            GxpProgram vertex = MaliDeviceTests.Program(false);
            Assert.Equal(0u, renderer.FragmentClip(vertex, new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000)));
            Assert.Equal(expected, renderer.FragmentClip(vertex, new GxpProgram(DepthFragmentGxp(), 0x81000000)));
        }
        finally
        {
            renderer.Dispose();
        }
    }

    /// <summary>The DEPTHF scan finds what the translation finds (gl_FragDepth) in every synthetic program of the
    /// generator's version test (every opcode group, both stages) and in the two programs of these cases.</summary>
    [Fact]
    public void TheDepthScanAgreesWithTheTranslation()
    {
        Assert.True(new GxpProgram(DepthFragmentGxp(), 0x81000000).WritesFragmentDepth);
        Assert.False(new GxpProgram(RendererTextureTests.SamplingFragmentGxp(), 0x81000000).WritesFragmentDepth);
        int translated = 0;
        foreach ((string name, GxpProgram program, ShaderHints hints) in ShaderGeneratorVersionTests.Cases())
        {
            GeneratedShader shader;
            try
            {
                shader = ShaderGenerator.Generate(program, hints);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                continue; // a random word the translator refuses: the draw fails with it, whatever the scan says
            }

            translated++;
            Assert.True(shader.WritesDepth == program.WritesFragmentDepth, $"{name}: the translation writes depth {shader.WritesDepth}, the scan says {program.WritesFragmentDepth}");
        }

        Assert.True(translated > 100, $"only {translated} programs translated");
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

    private List<byte[]> Render(string tag, string gpuQuirks, string? gpuProfile, out byte[] empty)
    {
        string frames = Path.Combine(Path.GetTempPath(), "vitasharp-nearplane-" + Guid.NewGuid().ToString("N"));
        try
        {
            VulkanRenderer renderer = new(new VulkanRendererOptions
            {
                VSync = false,
                AsyncShaders = false,
                AsyncPipelines = false,
                GpuQuirks = gpuQuirks,
                GpuProfile = gpuProfile,
                DumpFramesDir = frames,
                DumpEvery = 1,
            });
            using (HleHarness harness = new(fx, tag))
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

    internal static void Scene(HleHarness harness, RendererTextureTests.Workload workload, Gxm gxm, (uint Program, uint Vertices, uint Texture)? draw)
    {
        uint data = harness.Alloc(W * H * 4);
        uint color = harness.Alloc(0x40);
        Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0u, 0u, 0u, 0u, (uint)W, (uint)H, (uint)W, data));
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, color, 0u));
        if (draw is { } d)
        {
            // screen z = clip z / w: the depth transform of the Zero Time Dilemma scene (zOffset 0, zScale 1)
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
    internal static uint Triangle(HleHarness harness, float z, float[] ws)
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
