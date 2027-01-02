using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>[Fact] on the machine's own GPU through the system Vulkan loader: skipped without a Vulkan driver,
/// or when the only device is a software one.</summary>
public sealed class MachineVulkanFactAttribute : FactAttribute
{
    private static readonly Lazy<string?> s_reason = new(Probe);

    public MachineVulkanFactAttribute()
    {
        if (s_reason.Value is { } reason)
        {
            Skip = reason;
        }
    }

    private static unsafe string? Probe()
    {
        try
        {
            Silk.NET.Vulkan.Vk vk = VulkanLoader.Load();
            var app = new Silk.NET.Vulkan.ApplicationInfo { SType = Silk.NET.Vulkan.StructureType.ApplicationInfo, ApiVersion = Silk.NET.Vulkan.Vk.Version11 };
            var create = new Silk.NET.Vulkan.InstanceCreateInfo { SType = Silk.NET.Vulkan.StructureType.InstanceCreateInfo, PApplicationInfo = &app };
            if (vk.CreateInstance(in create, null, out Silk.NET.Vulkan.Instance instance) != Silk.NET.Vulkan.Result.Success)
            {
                return "no Vulkan driver on this machine (vkCreateInstance failed)";
            }

            // the instance stays alive for the whole process: the last vkDestroyInstance unloads the NVIDIA driver, and
            // once that call never returned, so the test host hung while it discovered the tests
            uint count = 0;
            vk.EnumeratePhysicalDevices(instance, ref count, null);
            var devices = new Silk.NET.Vulkan.PhysicalDevice[count];
            fixed (Silk.NET.Vulkan.PhysicalDevice* first = devices)
            {
                vk.EnumeratePhysicalDevices(instance, ref count, first);
            }

            foreach (Silk.NET.Vulkan.PhysicalDevice device in devices)
            {
                if (vk.GetPhysicalDeviceProperties(device).DeviceType != Silk.NET.Vulkan.PhysicalDeviceType.Cpu)
                {
                    return null;
                }
            }

            return "no GPU with a Vulkan driver on this machine (none, or only a software device)";
        }
        catch (Exception e)
        {
            return $"no Vulkan on this machine: {e.Message}";
        }
    }
}

/// <summary><see cref="MachineVulkanFactAttribute"/> for theories.</summary>
public sealed class MachineVulkanTheoryAttribute : TheoryAttribute
{
    public MachineVulkanTheoryAttribute()
    {
        Skip = new MachineVulkanFactAttribute().Skip;
    }
}

/// <summary>
/// Sequences of sceGxm calls through the whole path (HLE, command list, Vulkan renderer, guest memory read back), each
/// with the pixels the console's documentation gives: what a scene's fragment notification promises, the 4x MSAA resolve
/// of a half covered pixel, and one texel value of each compressed and video texture format.
/// </summary>
[Collection("guest")]
public sealed class GxmSequenceTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    private const uint Size = 64;
    private const uint DepthAlways = 0x00E00000u;
    private const uint Red = 0xFF0000FFu, White = 0xFFFFFFFFu, Black = 0xFF000000u;

    private void WithWorkload(string tag, ushort multisample, uint scaleMode, Action<HleHarness, Gxm, RendererTextureTests.Workload> body)
    {
        using var harness = new HleHarness(fx, tag);
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = false });
        output.WriteLine($"device: {renderer.DeviceName}");
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var workload = new RendererTextureTests.Workload(harness, multisample, scaleMode: scaleMode);
            try
            {
                harness.Emu.Running = true; // sceGxmNotificationWait waits only while the emulation runs
                body(harness, harness.Module<Gxm>(), workload);
            }
            finally
            {
                harness.Emu.Running = false;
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

    private static void BeginScene(Gxm gxm, RendererTextureTests.Workload workload, uint renderTarget, uint color, uint fragmentSync)
    {
        Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, renderTarget, 0u, 0u, fragmentSync, color, 0u));
        Invoke(gxm, "sceGxmSetVertexProgram", workload.Ctx, workload.Vp);
        Invoke(gxm, "sceGxmSetFragmentProgram", workload.Ctx, workload.Fp);
        Invoke(gxm, "sceGxmSetFrontDepthFunc", workload.Ctx, DepthAlways);
        Invoke(gxm, "sceGxmSetCullMode", workload.Ctx, 0u);
    }

    private static void Draw(Gxm gxm, RendererTextureTests.Workload workload, uint vertices, uint texture)
    {
        Assert.Equal(0, Call(gxm, "sceGxmSetVertexStream", workload.Ctx, 0u, vertices));
        Assert.Equal(0, Call(gxm, "sceGxmSetFragmentTexture", workload.Ctx, 3u, texture));
        Assert.Equal(0, Call(gxm, "sceGxmDraw", workload.Ctx, 0u, 0u, workload.Idx, 3u));
    }

    /// <summary>An 8x8 texture of one colour (0xAABBGGRR), in memory of its own.</summary>
    private static uint Solid(HleHarness harness, Gxm gxm, uint color)
    {
        uint texels = harness.Alloc(8 * 8 * 4), texture = harness.Alloc(16);
        for (uint i = 0; i < 64; i++)
        {
            GuestMemory.W32(texels + i * 4, color);
        }

        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, texels, (uint)TexBase.U8U8U8U8, 8u, 8u, 1u));
        return texture;
    }

    private static uint Pixel(uint data, uint x, uint y) => GuestMemory.R32(data + (y * Size + x) * 4);

    private static bool Near(uint expected, uint actual, int tolerance, int channels = 4)
    {
        for (int channel = 0; channel < channels; channel++)
        {
            int shift = channel * 8;
            if (Math.Abs((int)(expected >> shift & 0xFF) - (int)(actual >> shift & 0xFF)) > tolerance)
            {
                return false;
            }
        }

        return true;
    }

    private static uint Notification(HleHarness harness, uint word, uint value)
    {
        uint notification = harness.Alloc(8);
        GuestMemory.W32(notification, word);
        GuestMemory.W32(notification + 4, value);
        return notification;
    }

    /// <summary>
    /// Two scenes with sync objects, the second sampling the surface the first rendered. The GPU writes a scene's fragment
    /// notification once its fragments are processed (vita-headers gxm.h): when the second one is written, the first
    /// already was, and after sceGxmFinish the second surface holds the colour the first scene drew this frame.
    /// </summary>
    [MachineVulkanFact]
    public void ASecondScenesNotificationFollowsTheFirstAndItShowsThatScenesPixels()
    {
        WithWorkload("gxmseq-sync", 0, 0, (harness, gxm, workload) =>
        {
            uint word = harness.Word(0), parameters = harness.Alloc(0x14);
            GuestMemory.Write(parameters + 4, (ushort)Size);
            GuestMemory.Write(parameters + 6, (ushort)Size);
            GuestMemory.Write(parameters + 8, (ushort)1);
            Assert.Equal(0, Call(gxm, "sceGxmCreateRenderTarget", parameters, new Ptr<uint>(word)));
            uint firstTarget = GuestMemory.R32(word), firstColor = harness.Alloc(0x40), firstData = harness.Alloc(Size * Size * 4);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", firstColor, 0u, 0u, 0u, 0u, Size, Size, Size, firstData));
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint firstSync = GuestMemory.R32(word);
            Assert.Equal(0, Call(gxm, "sceGxmSyncObjectCreate", new Ptr<uint>(word)));
            uint secondSync = GuestMemory.R32(word);
            uint firstView = harness.Alloc(16), firstWord = harness.Word(0), secondWord = harness.Word(0);
            Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", firstView, firstData, (uint)TexBase.U8U8U8U8, Size, Size, 1u));
            uint[] colors = [Red, 0xFF00FF00u, 0xFFFF0000u, 0xFF204080u];
            for (uint frame = 1; frame <= colors.Length; frame++)
            {
                uint color = colors[frame - 1];
                BeginScene(gxm, workload, firstTarget, firstColor, firstSync);
                Draw(gxm, workload, workload.Verts, Solid(harness, gxm, color));
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, Notification(harness, firstWord, frame)));
                BeginScene(gxm, workload, workload.Rt, workload.Color, secondSync);
                Draw(gxm, workload, workload.Verts, firstView);
                uint second = Notification(harness, secondWord, frame);
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, second));

                Assert.Equal(0, Call(gxm, "sceGxmNotificationWait", second));
                Assert.Equal(frame, GuestMemory.R32(firstWord));
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                foreach ((uint x, uint y) in new[] { (0u, 0u), (31u, 32u), (63u, 63u) })
                {
                    uint shown = Pixel(workload.Data, x, y);
                    Assert.True(Near(color, shown, 1), $"frame {frame} ({x},{y}): 0x{shown:X8}, the first scene drew 0x{color:X8}");
                }
            }
        });
    }

    /// <summary>
    /// SCE_GXM_MULTISAMPLE_4X with SCE_GXM_COLOR_SURFACE_SCALE_MSAA_DOWNSCALE: each pixel is the average of its four
    /// samples, one in each quadrant of the pixel. A white triangle whose right angle is at the centre of pixel (20, 20)
    /// over black gives white inside, half white (2 of 4 samples) along both sides, a quarter (1 of 4) in the corner pixel
    /// and black outside, wherever in its quadrant each sample lies.
    /// </summary>
    [MachineVulkanFact]
    public void FourSampleSceneResolvesEachPixelToTheAverageOfItsSamples()
    {
        WithWorkload("gxmseq-msaa", 2, 1, (harness, gxm, workload) =>
        {
            const uint Corner = 20;
            float near = (Corner + 0.5f) / (Size / 2f) - 1f, far = near + 8f;
            uint vertices = harness.Alloc(48);
            // the viewport has y up: the pixel rows count down from y = 1
            float[] triangle = [near, -near, 0.5f, 1, far, -near, 0.5f, 1, near, -far, 0.5f, 1];
            for (int i = 0; i < triangle.Length; i++)
            {
                GuestMemory.Write(vertices + (uint)i * 4, triangle[i]);
            }

            BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
            Draw(gxm, workload, workload.Verts, Solid(harness, gxm, Black));
            Draw(gxm, workload, vertices, Solid(harness, gxm, White));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));

            var failures = new List<string>();
            for (uint y = 0; y < Size; y++)
            {
                for (uint x = 0; x < Size; x++)
                {
                    int samples = (x < Corner ? 0 : x == Corner ? 1 : 2) * (y < Corner ? 0 : y == Corner ? 1 : 2);
                    uint level = (uint)Math.Round(samples * 255 / 4.0), expected = Black | level | level << 8 | level << 16;
                    uint shown = Pixel(workload.Data, x, y);
                    if (!Near(expected, shown, 1))
                    {
                        failures.Add($"({x},{y}): 0x{shown:X8}, {samples} of 4 samples give 0x{expected:X8}");
                    }
                }
            }

            Assert.True(failures.Count == 0, $"{failures.Count} pixels\n" + string.Join("\n", failures.Take(12)));
        });
    }

    /// <summary>A bone palette's size: the renderer binds a buffer of this size apart (a split uniform slot).</summary>
    private const uint LargeBufferBytes = 16384;

    /// <summary>The workload's vertex program with w (pa3) loaded from byte <paramref name="byteOffset"/> of uniform buffer
    /// 0, <see cref="LargeBufferBytes"/> long.</summary>
    private static byte[] LargeBufferVertexGxp(uint byteOffset)
    {
        ulong[] code = [RendererMemoryStoreTests.LoadAtLiteralToPa(3), .. RendererTextureTests.s_vertexCode];
        byte[] gxp = new byte[0x180 + code.Length * 8];
        void W32(int offset, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(gxp.AsSpan(offset), value);
        W32(0, 0x00505847);
        W32(8, (uint)gxp.Length);
        W32(0x24, 2);              // two parameters
        W32(0x28, 0xE0 - 0x28);    // parameters at 0xE0
        W32(0x2C, 0xA0 - 0x2C);    // varyings at 0xA0
        W32(0xA0 + 20, 7);         // texture coordinate 0, four components
        gxp[0x30] = 4;             // primary registers (symbols not stripped: the buffer has its declared size)
        W32(0x3C, (uint)code.Length);
        W32(0x40, 0x180 - 0x40);   // primary program
        W32(0x78, 1);              // one uniform buffer info
        W32(0x7C, 0x140 - 0x7C);   // at 0x140: buffer 0, its pointer at sa0
        // the attribute "pos": F32x4 in pa0
        W32(0xE0, 0x110 - 0xE0);
        gxp[0xE5] = 4;
        W32(0xE8, 1);
        "pos"u8.CopyTo(gxp.AsSpan(0x110));
        // uniform buffer 0
        W32(0xF0, 0x120 - 0xF0);
        gxp[0xF4] = (byte)VitaSharp.Core.Gxm.Shader.ParamCategory.UniformBuffer;
        W32(0xF8, LargeBufferBytes);
        "buf"u8.CopyTo(gxp.AsSpan(0x120));
        for (int i = 0; i < code.Length; i++)
        {
            W32(0x180 + i * 8, (uint)code[i]);
            W32(0x184 + i * 8, (uint)(code[i] >> 32));
        }

        RendererMemoryStoreTests.OffsetLiteral(gxp, 0x150, byteOffset);
        return gxp;
    }

    /// <summary>
    /// A uniform buffer of 16 KB (a bone palette), read by the vertex program (the position's w: 1 fills the surface, 0
    /// gives no triangle) and by the fragment program (the colour): every word up to the last one is read, and a word past
    /// the buffer reads 0, not the data of the next draw's buffer.
    /// </summary>
    [MachineVulkanTheory]
    [InlineData(false, 0u)]
    [InlineData(false, LargeBufferBytes - 4)]
    [InlineData(false, LargeBufferBytes)]
    [InlineData(true, 0u)]
    [InlineData(true, LargeBufferBytes - 4)]
    [InlineData(true, LargeBufferBytes)]
    public void ALargeUniformBufferIsReadUpToItsEnd(bool vertex, uint byteOffset)
    {
        const uint Colour = 0xFF204080u;
        WithWorkload("gxmseq-ub", 0, 0, (harness, gxm, workload) =>
        {
            uint word = vertex ? 0x3F800000u /* 1.0 */ : Colour, next = harness.Alloc(LargeBufferBytes), buffer = harness.Alloc(LargeBufferBytes);
            for (uint i = 0; i < LargeBufferBytes; i += 4)
            {
                GuestMemory.W32(buffer + i, word);
                GuestMemory.W32(next + i, word);
            }

            uint program = vertex ? workload.CreateVertexProgram(LargeBufferVertexGxp(byteOffset))
                : workload.CreateFragmentProgram(RendererMemoryStoreTests.ReadingAtGxp(byteOffset, LargeBufferBytes), 1 /* UCHAR4 */);
            uint texture = Solid(harness, gxm, Colour), noTriangle = harness.Alloc(48);
            BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
            Draw(gxm, workload, workload.Verts, Solid(harness, gxm, Black));
            Invoke(gxm, vertex ? "sceGxmSetVertexProgram" : "sceGxmSetFragmentProgram", workload.Ctx, program);
            foreach ((uint bound, uint vertices) in new[] { (buffer, workload.Verts), (next, noTriangle) })
            {
                Assert.Equal(0, Call(gxm, vertex ? "sceGxmSetVertexUniformBuffer" : "sceGxmSetFragmentUniformBuffer", workload.Ctx, 0u, bound));
                Draw(gxm, workload, vertices, texture);
            }

            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));

            uint expected = byteOffset < LargeBufferBytes ? Colour : vertex ? Black : 0u, shown = Pixel(workload.Data, 32, 32);
            Assert.True(Near(expected, shown, 1), $"0x{shown:X8}, expected 0x{expected:X8}");
        });
    }

    /// <summary>One texture of a single colour: <see cref="Data"/> repeated over its memory (after a luma plane for the
    /// planar formats), and the colour a fetch gives in the first <see cref="Channels"/> channels.</summary>
    private sealed record FormatCase(string Name, uint Format, bool Swizzled, byte[] Data, uint Expected, int Channels = 4);

    private static byte[] Repeat(byte[] element, int length)
    {
        byte[] data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = element[i % element.Length];
        }

        return data;
    }

    /// <summary>A 32x32 planar YUV420 picture of one luma and two chroma values, interleaved or in two planes.</summary>
    private static byte[] Planar(byte luma, byte first, byte second, bool threePlanes)
    {
        const int Luma = 32 * 32, Chroma = Luma / 4;
        byte[] data = new byte[Luma + Chroma * 2];
        Array.Fill(data, luma, 0, Luma);
        for (int i = 0; i < Chroma; i++)
        {
            data[threePlanes ? Luma + i : Luma + i * 2] = first;
            data[threePlanes ? Luma + Chroma + i : Luma + i * 2 + 1] = second;
        }

        return data;
    }

    private static IEnumerable<FormatCase> FormatCases()
    {
        const int Texels = 32 * 32;
        // S3TC / RGTC blocks with every index 0 give the first endpoint: 0xF800 = red; the alpha/red/green endpoint is literal
        byte[] redBlock = [0x00, 0xF8, 0x1F, 0x00, 0, 0, 0, 0];
        byte[] value80 = [0x80, 0x10, 0, 0, 0, 0, 0, 0], value40 = [0x40, 0x10, 0, 0, 0, 0, 0, 0];
        yield return new("UBC1_ABGR", (uint)TexBase.UBC1, false, Repeat(redBlock, Texels / 2), Red);
        yield return new("UBC2_ABGR", (uint)TexBase.UBC2, false, Repeat([.. Repeat([0x88], 8), .. redBlock], Texels), 0x880000FFu);
        yield return new("UBC3_ABGR", (uint)TexBase.UBC3, false, Repeat([.. value80, .. redBlock], Texels), 0x800000FFu);
        yield return new("UBC4_R", (uint)TexBase.UBC4, false, Repeat(value80, Texels / 2), 0x80u, 1);
        yield return new("UBC5_GR", (uint)TexBase.UBC5, false, Repeat([.. value80, .. value40], Texels), 0x4080u, 2);
        // PVRTC: both colours opaque RGB red (A in 554 bits, B in 555), so every modulation gives red
        byte[] pvrRed = [0, 0, 0, 0, 0x00, 0xFC, 0x00, 0xFC];
        yield return new("PVRT4BPP_ABGR", (uint)TexBase.PVRT4BPP, true, Repeat(pvrRed, Texels / 2), Red);
        yield return new("PVRT2BPP_ABGR", (uint)TexBase.PVRT2BPP, true, Repeat(pvrRed, Texels / 4), Red);
        // ITU studio range red: BT.601 (CSC0's default) Y 81 Cb 90 Cr 240, BT.709 (CSC1's) Y 63 Cb 102 Cr 240
        foreach ((uint csc, byte y, byte u, byte v) in new[] { (0u, (byte)81, (byte)90, (byte)240), (1u, (byte)63, (byte)102, (byte)240) })
        {
            uint swizzle = csc << 13;
            yield return new($"YUV420P2_CSC{csc}", (uint)TexBase.YUV420P2 | swizzle, false, Planar(y, u, v, false), Red);
            yield return new($"YVU420P2_CSC{csc}", (uint)TexBase.YUV420P2 | swizzle | 0x1000u, false, Planar(y, v, u, false), Red);
            yield return new($"YUV420P3_CSC{csc}", (uint)TexBase.YUV420P3 | swizzle, false, Planar(y, u, v, true), Red);
            yield return new($"YVU420P3_CSC{csc}", (uint)TexBase.YUV420P3 | swizzle | 0x1000u, false, Planar(y, v, u, true), Red);
            uint packed = (uint)TexBase.YUV422 | csc << 14;
            // the YUV422 names go from the word's high byte down: memory holds them reversed (YuvTextureTests)
            yield return new($"YUYV422_CSC{csc}", packed, false, Repeat([v, y, u, y], Texels * 2), Red);
            yield return new($"UYVY422_CSC{csc}", packed | 0x2000u, false, Repeat([y, v, y, u], Texels * 2), Red);
            yield return new($"VYUY422_CSC{csc}", packed | 0x3000u, false, Repeat([y, u, y, v], Texels * 2), Red);
        }
    }

    /// <summary>The compressed and video formats <see cref="GpuTextureFormatTableTests"/> leaves out: the value each
    /// format's specification gives for a hand-written block, sampled by a draw and read back from the surface.</summary>
    [MachineVulkanFact]
    public void CompressedAndVideoTexturesShowTheColourOfTheirSpecification()
    {
        WithWorkload("gxmseq-tex", 0, 0, (harness, gxm, workload) =>
        {
            var failures = new List<string>();
            foreach (FormatCase format in FormatCases())
            {
                uint data = harness.Alloc((uint)format.Data.Length + 256), texture = harness.Alloc(16);
                format.Data.CopyTo(GuestMemory.Span(data, format.Data.Length));
                Assert.Equal(0, Call(gxm, format.Swizzled ? "sceGxmTextureInitSwizzled" : "sceGxmTextureInitLinear", texture, data, format.Format, 32u, 32u, 1u));
                BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
                Draw(gxm, workload, workload.Verts, texture);
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                foreach ((uint x, uint y) in new[] { (34u, 2u), (47u, 16u), (61u, 29u) })
                {
                    uint shown = Pixel(workload.Data, x, y);
                    if (!Near(format.Expected, shown, 2, format.Channels))
                    {
                        failures.Add($"{format.Name} ({x},{y}): 0x{shown:X8}, the format gives 0x{format.Expected:X8}");
                    }
                }
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        });
    }

    /// <summary>Where sceGxmTextureInitLinear's mip count puts the chroma of a 48x24 planar YUV420 texture. With a mip
    /// count of 1 the luma level takes its power-of-two size (64x32) and the chroma starts after it: Resident Evil Code:
    /// Veronica X's movie, a 320x352 texture with its chroma 512x512 bytes on, was green, as the bytes right after the
    /// luma rows were read as chroma. With 0 (no mip chain) the chroma follows the luma rows, as the movies of the other
    /// games have it. The bytes the other layout would read are zero, which shows as green.</summary>
    [MachineVulkanFact]
    public void PlanarYuvChromaFollowsThePowerOfTwoLumaLevelOfAMipCount()
    {
        const uint Width = 48, Height = 24;
        WithWorkload("gxmseq-yuvplanes", 0, 0, (harness, gxm, workload) =>
        {
            var failures = new List<string>();
            foreach ((uint mipCount, int chromaOffset, int planeBytes) in new[] { (0u, 48 * 24, 24 * 12), (1u, 64 * 32, 32 * 16) })
            {
                foreach (bool threePlanes in new[] { false, true })
                {
                    foreach (bool vFirst in new[] { false, true })
                    {
                        // BT.601 red: Y 81 Cb 90 Cr 240
                        byte first = vFirst ? (byte)240 : (byte)90, second = vFirst ? (byte)90 : (byte)240;
                        byte[] planes = new byte[64 * 32 * 3 / 2];
                        Array.Fill(planes, (byte)81, 0, (int)(Width * Height));
                        for (int i = 0; i < 24 * 12; i++)
                        {
                            planes[chromaOffset + (threePlanes ? i : i * 2)] = first;
                            planes[chromaOffset + (threePlanes ? planeBytes + i : i * 2 + 1)] = second;
                        }

                        uint data = harness.Alloc((uint)planes.Length + 256), texture = harness.Alloc(16);
                        planes.CopyTo(GuestMemory.Span(data, planes.Length));
                        uint format = (uint)(threePlanes ? TexBase.YUV420P3 : TexBase.YUV420P2) | (vFirst ? 0x1000u : 0u);
                        Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, format, Width, Height, mipCount));
                        BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
                        Draw(gxm, workload, workload.Verts, texture);
                        Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                        Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                        foreach ((uint x, uint y) in new[] { (34u, 2u), (47u, 16u), (61u, 29u) })
                        {
                            uint shown = Pixel(workload.Data, x, y);
                            if (!Near(Red, shown, 2, 4))
                            {
                                failures.Add($"mip count {mipCount} format 0x{format:X8} ({x},{y}): 0x{shown:X8}, the texture holds 0x{Red:X8}");
                            }
                        }
                    }
                }
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        });
    }

    /// <summary>Two textures over the same memory that differ only in the mip count (0 and 1) read their own chroma.</summary>
    [MachineVulkanFact]
    public void TheMipCountTellsTwoPlanarTexturesOfTheSameMemoryApart()
    {
        const uint Width = 48, Height = 24;
        WithWorkload("gxmseq-yuvalias", 0, 0, (harness, gxm, workload) =>
        {
            uint data = harness.Alloc(16384), texture = harness.Alloc(32);
            GuestMemory.Span(data, (int)(Width * Height)).Fill(81);
            GuestMemory.Span(data + Width * Height, (int)(Width * Height / 2)).Fill(128);
            Span<byte> reserved = GuestMemory.Span(data + 64 * 32, (int)(Width * Height / 2));
            for (int i = 0; i < reserved.Length; i += 2)
            {
                reserved[i] = 90;
                reserved[i + 1] = 240;
            }

            foreach ((uint mipCount, uint expected) in new[] { (0u, 0xFF4C4C4Cu), (1u, Red), (0u, 0xFF4C4C4Cu) })
            {
                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, (uint)TexBase.YUV420P2, Width, Height, mipCount));
                BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
                Draw(gxm, workload, workload.Verts, texture);
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                uint shown = Pixel(workload.Data, 34, 2);
                Assert.True(Near(expected, shown, 2, 4), $"mip count {mipCount}: 0x{shown:X8}, not 0x{expected:X8}");
            }
        });
    }

    /// <summary>The bytes a planar YUV texture is checked over reach its chroma, also after the power-of-two luma level:
    /// a picture whose chroma alone was rewritten is uploaded again.</summary>
    [MachineVulkanFact]
    public void ARewrittenChromaPlaneIsUploadedAgain()
    {
        const uint Width = 48, Height = 24;
        WithWorkload("gxmseq-yuvdirty", 0, 0, (harness, gxm, workload) =>
        {
            foreach ((uint mipCount, int chromaOffset) in new[] { (0u, 48 * 24), (1u, 64 * 32) })
            {
                uint data = harness.Alloc(16384), texture = harness.Alloc(16);
                GuestMemory.Span(data, (int)(Width * Height)).Fill(81);
                Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, (uint)TexBase.YUV420P2, Width, Height, mipCount));
                // BT.601 with Y 81: neutral chroma is a grey of 76, Cb 90 Cr 240 is red
                foreach ((byte blue, byte red, uint expected) in new[] { ((byte)128, (byte)128, 0xFF4C4C4Cu), ((byte)90, (byte)240, Red) })
                {
                    Span<byte> chroma = GuestMemory.Span(data + (uint)chromaOffset, (int)(Width * Height / 2));
                    for (int i = 0; i < chroma.Length; i += 2)
                    {
                        chroma[i] = blue;
                        chroma[i + 1] = red;
                    }

                    BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
                    Draw(gxm, workload, workload.Verts, texture);
                    Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                    Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                    uint shown = Pixel(workload.Data, 61, 29);
                    Assert.True(Near(expected, shown, 2, 4), $"mip count {mipCount} chroma {blue}/{red}: 0x{shown:X8}, not 0x{expected:X8}");
                }
            }
        });
    }

    /// <summary>The bit fields of each U4U4U4U4 component order (vita-headers gxm.h: fields named from the top bits down).</summary>
    [Theory]
    [InlineData(0u, 0xF840)] // ABGR
    [InlineData(1u, 0xF048)] // ARGB
    [InlineData(2u, 0x048F)] // RGBA
    [InlineData(3u, 0x840F)] // BGRA
    public void FourBitPixelsFollowTheOrderOfTheSurfaceFormat(uint swizzle, int expected)
    {
        ushort[] pixel = new ushort[1];
        VulkanRenderer.Rgba8ToU4([0x00, 0x44, 0x88, 0xFF], pixel, swizzle);
        Assert.Equal(expected, pixel[0]);
        byte[] components = new byte[4];
        VulkanRenderer.U4ToRgba8(pixel, components, swizzle);
        Assert.Equal([0x00, 0x44, 0x88, 0xFF], components);
    }

    /// <summary>A scene into a U4U4U4U4 surface reaches guest memory, also on a GPU that cannot render that format (NVIDIA:
    /// the memory kept its old contents). The order of the fields is the test above's.</summary>
    [MachineVulkanFact]
    public void AFourBitSurfaceIsStoredInGuestMemory()
    {
        WithWorkload("gxmseq-u4", 0, 0, (harness, gxm, workload) =>
        {
            uint color = harness.Alloc(0x40), data = harness.Alloc(Size * Size * 2);
            GuestMemory.Fill(data, 0x5A, Size * Size * 2);
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0x50000000u, 0u, 0u, 0u, Size, Size, Size, data));
            BeginScene(gxm, workload, workload.Rt, color, 0);
            Draw(gxm, workload, workload.Verts, Solid(harness, gxm, 0xFF884400u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            uint pixel = GuestMemory.Read<ushort>(data + (Size + 1) * 2);
            int[] fields = [.. new[] { 0, 4, 8, 12 }.Select(shift => (int)(pixel >> shift & 0xF)).Order()];
            Assert.Equal([0x0, 0x4, 0x8, 0xF], fields);
        });
    }

    /// <summary>Where gxm.h puts red, green, blue and alpha in a 16-bit U4U4U4U4 pixel of each order (ABGR, ARGB, RGBA,
    /// BGRA): the name lists the fields from the top bits down, for surfaces and textures alike.</summary>
    private static readonly (int Red, int Green, int Blue, int Alpha)[] s_fourBitFields = [(0, 4, 8, 12), (8, 4, 0, 12), (12, 8, 4, 0), (4, 8, 12, 0)];

    /// <summary>
    /// A U4U4U4U4 surface of each component order, on GPUs that render some of those orders themselves (Intel: ARGB, RGBA and
    /// BGRA) and on those that render none (NVIDIA): the stored pixel has the fields where gxm.h names them, pixels the
    /// scene does not draw keep what the CPU stored, and a texture over the surface reads its fields in the texture's order.
    /// </summary>
    [MachineVulkanFact]
    public void AFourBitSurfaceKeepsTheFieldOrderOfItsFormat()
    {
        const ushort Filled = 0x1234;
        WithWorkload("gxmseq-u4order", 0, 0, (harness, gxm, workload) =>
        {
            var failures = new List<string>();
            uint drawn = Solid(harness, gxm, 0xFF884400u);
            uint corner = harness.Alloc(48);
            float[] cornerPositions = [-1, -1, 0.5f, 1, 0, -1, 0.5f, 1, -1, 0, 0.5f, 1]; // the bottom left eighth
            for (int i = 0; i < cornerPositions.Length; i++)
            {
                GuestMemory.Write(corner + (uint)i * 4, cornerPositions[i]);
            }

            for (uint order = 0; order < 4; order++)
            {
                (int red, int green, int blue, int alpha) = s_fourBitFields[order];
                int expected = 0x0 << red | 0x4 << green | 0x8 << blue | 0xF << alpha;
                uint color = harness.Alloc(0x40), data = harness.Alloc(Size * Size * 2);
                for (uint i = 0; i < Size * Size; i++)
                {
                    GuestMemory.Write(data + i * 2, Filled);
                }

                Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0x50000000u | order << 20, 0u, 0u, 0u, Size, Size, Size, data));
                BeginScene(gxm, workload, workload.Rt, color, 0);
                Draw(gxm, workload, corner, drawn);
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                int stored = GuestMemory.Read<ushort>(data + ((Size - 4) * Size + 3) * 2), kept = GuestMemory.Read<ushort>(data + (4 * Size + 60) * 2);
                if (stored != expected)
                {
                    failures.Add($"surface order {order}: drawn pixel 0x{stored:X4}, gxm.h gives 0x{expected:X4}");
                }

                if (kept != Filled)
                {
                    failures.Add($"surface order {order}: pixel outside the draw 0x{kept:X4}, the CPU stored 0x{Filled:X4}");
                }

                // orders 4-7 are 0-3 with the alpha field ignored (X4U4U4U4_1BGR ...)
                for (uint textureOrder = 0; textureOrder < 8; textureOrder++)
                {
                    uint texture = harness.Alloc(16);
                    Assert.Equal(0, Call(gxm, "sceGxmTextureInitLinear", texture, data, (uint)TexBase.U4U4U4U4 | textureOrder << 12, Size, Size, 1u));
                    BeginScene(gxm, workload, workload.Rt, color, 0);
                    Draw(gxm, workload, workload.Verts, drawn);
                    Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                    BeginScene(gxm, workload, workload.Rt, workload.Color, 0);
                    Draw(gxm, workload, workload.Verts, texture);
                    Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
                    Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
                    (int readRed, int readGreen, int readBlue, int readAlpha) = s_fourBitFields[textureOrder & 3];
                    uint Field(int shift) => (uint)(expected >> shift & 0xF) * 0x11;
                    uint read = Field(readRed) | Field(readGreen) << 8 | Field(readBlue) << 16 | (textureOrder < 4 ? Field(readAlpha) : 0xFF) << 24;
                    uint shown = Pixel(workload.Data, 32, 32);
                    if (!Near(read, shown, 2))
                    {
                        failures.Add($"surface order {order} as texture order {textureOrder}: 0x{shown:X8}, the fields give 0x{read:X8}");
                    }
                }
            }

            Assert.True(failures.Count == 0, string.Join("\n", failures));
        });
    }

    /// <summary>
    /// A U2F10F10F10 surface (4 bytes per pixel in guest memory) is rendered in a 16-bit float image (8 bytes per pixel).
    /// Its first scene starts with the pixels the CPU stored: copied as they were, the image took two guest pixels for
    /// each of its own and the copy read past the uploaded bytes. Uncharted's state loaded early in the boot read past
    /// the end of the upload buffer that way and lost the device. A <paramref name="stride"/> above 64
    /// gives the surface rows longer than the scene.
    /// </summary>
    [SoftwareVulkanTheory]
    [InlineData(Size)]
    [InlineData(Size * 2)]
    public void ATenBitFloatSurfaceStartsWithItsGuestMemory(uint stride)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        WithWorkload("gxmseq-f10", 0, 0, (harness, gxm, workload) =>
        {
            uint color = harness.Alloc(0x40), data = harness.Alloc(stride * Size * 4);
            // every pixel of its own: red, green and blue are finite 10-bit floats, alpha takes its four values
            static uint Stored(uint index) => (index & 0x1FF) | ((index * 7) & 0x1FF) << 10 | ((index * 13) & 0x1FF) << 20 | (index & 3) << 30;
            for (uint i = 0; i < stride * Size; i++)
            {
                GuestMemory.Write(data + i * 4, Stored(i));
            }

            uint corner = harness.Alloc(48);
            float[] cornerPositions = [-1, -1, 0.5f, 1, 0, -1, 0.5f, 1, -1, 0, 0.5f, 1]; // the bottom left eighth
            for (int i = 0; i < cornerPositions.Length; i++)
            {
                GuestMemory.Write(corner + (uint)i * 4, cornerPositions[i]);
            }

            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", color, 0x41000000u, 0u, 0u, 0u, Size, Size, stride, data));
            BeginScene(gxm, workload, workload.Rt, color, 0);
            Draw(gxm, workload, corner, Solid(harness, gxm, 0xFF884400u));
            Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));

            uint drawn = (Size - 4) * stride + 3;
            Assert.NotEqual(Stored(drawn), GuestMemory.Read<uint>(data + drawn * 4)); // the scene was written back
            var failures = new List<string>();
            for (uint y = 0; y < Size / 2; y++)
            {
                for (uint x = 0; x < Size; x++)
                {
                    uint index = y * stride + x, kept = GuestMemory.Read<uint>(data + index * 4);
                    if (kept != Stored(index))
                    {
                        failures.Add($"pixel {x},{y}: 0x{kept:X8}, the CPU stored 0x{Stored(index):X8}");
                    }
                }
            }

            Assert.True(failures.Count == 0, $"{failures.Count} pixels outside the draw changed\n" + string.Join("\n", failures.Take(5)));
        });
    }
}
