using System.Reflection;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Renderer.Vulkan;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// What the F8 capture says about a scene's tile buffer: the output register size (sceGxmColorSurfaceInit) and the
/// dither mode (sceGxmColorSurfaceSetDitherMode) of its colour surface, from the guest's structure to the scene command,
/// the GPU dump and the text of the scene lines; and the runs of half-float draws of the session
/// (VulkanRenderer.HalfTile.cs). Nothing of it changes what is rendered.
/// </summary>
[Collection("guest")]
public sealed class ColourSurfaceRegisterTests(GuestMemoryFixture fx)
{
    private static PropertyInfo Property(string name) =>
        typeof(ColorSurfaceInfo).GetProperty(name) ?? throw new Xunit.Sdk.XunitException($"a scene's colour surface has no {name}");

    private static (uint? Size, bool? Dither) RegistersOf(ColorSurfaceInfo surface) =>
        ((uint?)Property("OutputRegisterSize").GetValue(surface), (bool?)Property("Dither").GetValue(surface));

    private static ColorSurfaceInfo Surface(uint? size, bool? dither)
    {
        var surface = new ColorSurfaceInfo(0x60000000, 960, 544, 960, 0, 0, false, 0);
        Property("OutputRegisterSize").SetValue(surface, size);
        Property("Dither").SetValue(surface, dither);
        return surface;
    }

    private static MethodInfo RendererText(string name) =>
        typeof(VulkanRenderer).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic) ?? throw new Xunit.Sdk.XunitException($"the renderer has no {name}");

    /// <summary>Keeps the scenes the queue executes.</summary>
    private sealed class SceneRecorder : IGpuBackend
    {
        public readonly List<BeginSceneCommand> Scenes = [];

        public void Execute(GpuCommand command)
        {
            if (command is BeginSceneCommand scene)
            {
                Scenes.Add(scene);
            }
        }

        public void Dispose()
        {
        }
    }

    /// <summary>Two surfaces that differ only in the registers (and then in the dither mode) reach the backend as such:
    /// scenes share one record per distinct surface.</summary>
    [Fact]
    public void ASceneCarriesTheRegisterSizeAndTheDitherModeOfItsSurface()
    {
        using HleHarness harness = new(fx, "surfregs");
        var recorder = new SceneRecorder();
        harness.Emu.Gpu.Backend = recorder;
        RendererTextureTests.Workload workload = new(harness);
        try
        {
            Gxm gxm = harness.Module<Gxm>();
            void Scene()
            {
                Assert.Equal(0, Call(gxm, "sceGxmBeginScene", workload.Ctx, 0u, workload.Rt, 0u, 0u, 0u, workload.Color, 0u));
                Assert.Equal(0, Call(gxm, "sceGxmEndScene", workload.Ctx, 0u, 0u));
            }

            Scene();
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceInit", workload.Color, 0u, 0u, 0u, 1u, 64u, 64u, 64u, workload.Data));
            Scene();
            Assert.Equal(0, Call(gxm, "sceGxmColorSurfaceSetDitherMode", workload.Color, 8u));
            Scene();
            Assert.Equal(0, Call(gxm, "sceGxmFinish", workload.Ctx));
            harness.Emu.Gpu.WaitIdle();
        }
        finally
        {
            workload.Terminate();
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
        }

        (uint?, bool?)[] expected = [(0u, false), (1u, false), (1u, true)];
        Assert.Equal(expected, recorder.Scenes.Select(scene => RegistersOf(scene.Color!)));
    }

    /// <summary>A GPU dump keeps them; a surface the host made, and every surface of a version 4 file, reads as not
    /// known, with the records after it in place.</summary>
    [Fact]
    public void AGpuDumpKeepsThemAndAnOlderOneReadsAsNotKnown()
    {
        static BeginSceneCommand Scene(uint? size, bool? dither) => new() { Width = 960, Height = 544, Color = Surface(size, dither) };
        BeginSceneCommand[] scenes = [Scene(0, false), Scene(1, true), Scene(1, false), Scene(0, true), Scene(null, null)];
        var codec = new GpuDumpCodec();
        var body = new DumpBuffer();
        var definitions = new DumpBuffer();
        var record = new DumpBuffer();
        foreach (BeginSceneCommand scene in scenes)
        {
            definitions.Clear();
            record.Clear();
            Assert.True(codec.Write(scene, definitions, record));
            body.Append(definitions);
            body.Append(record);
        }

        body.U8((byte)GpuDumpRecord.Finish);
        // the begin scene record of a version 4 file: without the byte of version 5
        var older = new DumpBuffer();
        older.U8((byte)GpuDumpRecord.BeginScene);
        foreach (uint value in new uint[] { 960, 544, 0 })
        {
            older.U32(value);
        }

        older.Bool(true);
        foreach (uint value in new uint[] { 0x60000000, 960, 544, 960, 0, 0 })
        {
            older.U32(value);
        }

        older.Bool(false);
        older.U32(0);
        older.Bool(false);
        older.U8(0);
        older.U8(1);
        older.U8((byte)GpuDumpRecord.Finish);

        string directory = Path.Combine(Path.GetTempPath(), "vitasharp-surfregs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string newer = Path.Combine(directory, "new.vsgd"), old = Path.Combine(directory, "v4.vsgd");
            WriteDump(newer, body, GpuDumpFormat.Version);
            WriteDump(old, older, 4);
            using (var reader = new GpuDumpReader(newer))
            {
                foreach (BeginSceneCommand scene in scenes)
                {
                    Assert.True(reader.Next());
                    Assert.Equal(scene.Color, Assert.IsType<BeginSceneCommand>(reader.Command).Color);
                }

                Assert.True(reader.Next());
                Assert.IsType<FinishCommand>(reader.Command);
            }

            using (var reader = new GpuDumpReader(old))
            {
                Assert.True(reader.Next());
                BeginSceneCommand scene = Assert.IsType<BeginSceneCommand>(reader.Command);
                Assert.Equal(Surface(null, null), scene.Color);
                Assert.True(reader.Next());
                Assert.IsType<FinishCommand>(reader.Command);
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void WriteDump(string path, DumpBuffer body, uint version)
    {
        using FileStream file = File.Create(path);
        GpuDumpCodec.WriteFileHeader(file, new GpuDumpHeader(), version);
        byte[]? scratch = null;
        GpuDumpCodec.WriteChunk(file, GpuDumpFormat.ChunkRecords, body.Span, 3, ref scratch);
    }

    /// <summary>The scene lines of draws.txt and drawring/*.txt end with both.</summary>
    [Fact]
    public void TheSceneLinesNameThem()
    {
        MethodInfo text = RendererText("SurfaceRegisterText");
        Assert.Equal(" outreg=64 dither=on", text.Invoke(null, [Surface(1, true)]));
        Assert.Equal(" outreg=32 dither=off", text.Invoke(null, [Surface(0, false)]));
        Assert.Equal(" outreg=? dither=?", text.Invoke(null, [Surface(null, null)]));
    }

    /// <summary>The PERF gpu line counts the runs per presented frame, and says nothing for a game without any.</summary>
    [Fact]
    public void ThePerfLineCountsTheRunsPerFrame()
    {
        MethodInfo text = RendererText("FormatHalfTileRuns");
        Assert.Equal("", text.Invoke(null, [0L, 0L, 100L, 0L]));
        Assert.Equal("; half-float runs (HALF4 colour read back on U8 surfaces): 105, 3.00 per presented frame, 846 draws, 2 scenes in 8 bits without memory", text.Invoke(null, [105L, 846L, 35L, 2L]));
    }
}
