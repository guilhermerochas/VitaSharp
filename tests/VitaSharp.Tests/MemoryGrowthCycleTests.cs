using System.Diagnostics;
using System.Runtime.CompilerServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// Memory that only grows: the same work repeated many times, measured after full collections at equal steps. What
/// levels off is a cache that filled; what grows by the same amount at every step is kept by something for good. Each
/// test asserts on what is held (objects, guest pages, renderer bytes) and prints the process's numbers beside it, which
/// a shared test process makes too noisy to assert on.
/// </summary>
[Collection("guest")]
public sealed class MemoryGrowthCycleTests(GuestMemoryFixture fixture, ITestOutputHelper output)
{
    private static VulkanRendererOptions Options() => new() { VSync = false, AsyncShaders = false, AsyncPipelines = false };

    private static void CollectAll()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    /// <summary>Prints the process's numbers after full collections.</summary>
    private void Report(string step, HleHarness harness, VulkanRenderer? renderer)
    {
        CollectAll();
        using var process = Process.GetCurrentProcess();
        BlockCache.HeapCensus census = BlockCache.Census();
        string held = renderer == null ? "" : $", renderer {HeldBytes(renderer) / 1024} KB, program entries {renderer.HeldProgramEntries}";
        output.WriteLine($"{step}: live heap {GC.GetTotalMemory(false) / 1024} KB, private {process.PrivateMemorySize64 / 1048576} MB, "
            + $"guest committed {harness.Emu.Memory.CommittedBytes / 1024} KB, {census.Blocks} blocks in {census.Caches} caches, {GuestThread.LiveCount} guest threads{held}");
        if (renderer != null)
        {
            foreach (MemCat category in Enum.GetValues<MemCat>())
            {
                (long device, long host) = renderer.HeldBytes(category);
                if (device + host != 0)
                {
                    output.WriteLine($"   {category}: {device / 1024} KB device-local, {host / 1024} KB host");
                }
            }
        }
    }

    private static long HeldBytes(VulkanRenderer renderer)
    {
        long total = 0;
        foreach (MemCat category in Enum.GetValues<MemCat>())
        {
            (long device, long host) = renderer.HeldBytes(category);
            total += device + host;
        }

        return total;
    }

    /// <summary>A program released to its last reference and created again, each time drawn with: the renderer must not
    /// keep the entries of the programs that are gone, and the guest memory of their handles must not add up.</summary>
    [SoftwareVulkanFact]
    public void ProgramsReleasedAndCreatedAgainAreNotKept()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "growth-programs");
        var renderer = new VulkanRenderer(Options());
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var scene = new FlashScene(harness);
            uint result = harness.Alloc(8);
            var programs = new List<WeakReference>();
            const int Step = 512; // two of the renderer's sweeps: every measurement is at the same distance from one
            Cycle(harness, scene, result, Step, programs);
            Report("warm", harness, renderer);
            int entries = renderer.HeldProgramEntries;
            long guest = harness.Emu.Memory.CommittedBytes;
            for (int step = 1; step <= 3; step++)
            {
                Cycle(harness, scene, result, Step, programs);
                Report($"{step * Step} cycles", harness, renderer);
            }

            int alive = programs.Count(program => program.IsAlive);
            output.WriteLine($"{alive} of {programs.Count} program objects alive, guest memory +{(harness.Emu.Memory.CommittedBytes - guest) / 1024} KB in {3 * Step} cycles");
            Assert.True(alive <= 2 * Step, $"{alive} of {programs.Count} released programs are still held");
            Assert.True(renderer.HeldProgramEntries <= entries + 8, $"the renderer's program entries went from {entries} to {renderer.HeldProgramEntries}");
            Assert.True(harness.Emu.Memory.CommittedBytes - guest <= 256 * 1024, $"the handles of released programs took {(harness.Emu.Memory.CommittedBytes - guest) / 1024} KB of guest memory");
            scene.Workload.Terminate();
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>The neighbour that must not change: the address of a released program is not given to another one (a
    /// context or a precomputed state may still name it), and a released handle names no program.</summary>
    [Fact]
    public void AReleasedHandleNeverNamesAnotherProgram()
    {
        using var harness = new HleHarness(fixture, "growth-handles");
        var scene = new FlashScene(harness);
        Gxm gxm = harness.Module<Gxm>();
        uint result = harness.Alloc(8);
        var handles = new HashSet<uint> { scene.Workload.Vp, scene.Workload.Fp };
        for (int i = 0; i < 400; i++)
        {
            (uint vertex, uint fragment) = (scene.Workload.Vp, scene.Workload.Fp);
            scene.Workload.RecreatePrograms(result);
            Assert.True(handles.Add(scene.Workload.Vp) && handles.Add(scene.Workload.Fp), $"cycle {i} got the address of a released program");
            Assert.Equal((null, null), gxm.ProgramsForTest(vertex, fragment));
            (GxmVertexProgram? newVertex, GxmFragmentProgram? newFragment) = gxm.ProgramsForTest(scene.Workload.Vp, scene.Workload.Fp);
            Assert.Equal(newVertex!.Info.Address, GuestMemory.R32(scene.Workload.Vp + 4));
            Assert.Equal(newFragment!.Info.Address, GuestMemory.R32(scene.Workload.Fp + 4));
        }

        scene.Workload.Terminate();
    }

    /// <summary>With program load and background pipelines on (the default of every front-end), each collection keyed by a
    /// program object, one by one: the shaders resolved for draws, the fragment programs and combinations program load
    /// predicted, and the vertex program objects it pairs them with. Released and created again 64 times, then the sweep:
    /// what is left is what the live programs had after one time.</summary>
    [SoftwareVulkanFact]
    public void EveryCollectionKeyedByAProgramObjectLetsTheReleasedOnesGo()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "growth-collections");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = true, AsyncPipelines = true, CompileOnProgramLoad = true });
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var scene = new FlashScene(harness);
            uint result = harness.Alloc(8);
            Recreate(harness, renderer, scene, result, 1);
            renderer.DropReleasedProgramsForTests();
            renderer.DropReleasedProgramsForTests();
            VulkanRenderer.ProgramEntryCounts live = renderer.ProgramEntriesForTests; // the workload's other programs too
            Recreate(harness, renderer, scene, result, 64); // under the 256 presents of the renderer's own sweep
            VulkanRenderer.ProgramEntryCounts before = renderer.ProgramEntriesForTests;
            renderer.DropReleasedProgramsForTests();
            VulkanRenderer.ProgramEntryCounts after = renderer.ProgramEntriesForTests;
            output.WriteLine($"after one time {live}; after 64, before the sweep {before}, after it {after}");
            Assert.True(before.LoadedFragmentPrograms >= live.LoadedFragmentPrograms + 32 && before.QueuedCombinations >= live.QueuedCombinations + 32
                && before.LoadedVertexPrograms > live.LoadedVertexPrograms, $"program load did not see the programs: {before}");
            Assert.True(before.VertexShaders >= live.VertexShaders + 32 && before.FragmentShaders >= live.FragmentShaders + 32, $"the draws did not resolve their shaders: {before}");
            Assert.True(after.VertexShaders <= live.VertexShaders, $"vertex shader entries {live.VertexShaders}, {before.VertexShaders} -> {after.VertexShaders}");
            Assert.True(after.FragmentShaders <= live.FragmentShaders, $"fragment shader entries {live.FragmentShaders}, {before.FragmentShaders} -> {after.FragmentShaders}");
            Assert.True(after.LoadedFragmentPrograms <= live.LoadedFragmentPrograms, $"fragment programs seen at load {live.LoadedFragmentPrograms}, {before.LoadedFragmentPrograms} -> {after.LoadedFragmentPrograms}");
            Assert.True(after.QueuedCombinations <= live.QueuedCombinations, $"combinations queued at load {live.QueuedCombinations}, {before.QueuedCombinations} -> {after.QueuedCombinations}");
            Assert.True(after.LoadedVertexPrograms <= live.LoadedVertexPrograms, $"vertex program objects kept for program load {live.LoadedVertexPrograms}, {before.LoadedVertexPrograms} -> {after.LoadedVertexPrograms}");

            // F8 (renderer.txt, PERF vram): what is kept per program and what went with the released ones
            string report = renderer.Report() ?? "";
            System.Text.RegularExpressions.Match kept = System.Text.RegularExpressions.Regex.Match(report,
                @"kept for guest programs (\d+) entries \((\d+) dropped with their programs\), \d+ pipelines, \d+ shader modules, \d+ destroys waiting for the GPU");
            Assert.True(kept.Success, report);
            Assert.Equal(renderer.HeldProgramEntries, int.Parse(kept.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(long.Parse(kept.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) >= before.LoadedFragmentPrograms - after.LoadedFragmentPrograms, kept.Value);
            scene.Workload.Terminate();
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static void Recreate(HleHarness harness, VulkanRenderer renderer, FlashScene scene, uint result, int count)
    {
        for (int i = 0; i < count; i++)
        {
            scene.Workload.RecreatePrograms(result);
            scene.Frame();
        }

        harness.Emu.Gpu.WaitIdle();
        Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
        harness.Emu.Gpu.WaitIdle();
    }

    /// <summary>A draw submitted before its program's release runs after the sweep and makes its entry again: the next
    /// sweep drops it, although no program was released in between.</summary>
    [SoftwareVulkanFact]
    public void AnEntryMadeAgainAfterTheSweepGoesAtTheNextOne()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "growth-pending");
        var renderer = new VulkanRenderer(new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false, CompileOnProgramLoad = true });
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var scene = new FlashScene(harness);
            uint result = harness.Alloc(8);
            scene.Frame();
            (_, GxmFragmentProgram? fragment) = harness.Module<Gxm>().ProgramsForTest(scene.Workload.Vp, scene.Workload.Fp);
            scene.Workload.RecreatePrograms(result);
            scene.Frame();
            harness.Emu.Gpu.WaitIdle();
            Assert.True(fragment!.Released);
            renderer.DropReleasedProgramsForTests(); // the sweep after the release
            int kept = renderer.ProgramEntriesForTests.LoadedFragmentPrograms;
            renderer.KeepFragmentProgramForTests(fragment); // the draw submitted before the release runs now
            Assert.Equal(kept + 1, renderer.ProgramEntriesForTests.LoadedFragmentPrograms);

            renderer.DropReleasedProgramsForTests(); // the next sweep, nothing released since

            Assert.Equal(kept, renderer.ProgramEntriesForTests.LoadedFragmentPrograms);
            scene.Workload.Terminate();
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    /// <summary>The draw signatures hold no program object, but one per program object and state: past the limit the set
    /// starts again at the sweep, also in a game that never releases a program.</summary>
    [SoftwareVulkanFact]
    public void TheDrawSignaturesStartAgainPastTheLimitWithNoProgramReleased()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        var renderer = new VulkanRenderer(Options());
        try
        {
            renderer.DropReleasedProgramsForTests(); // nothing released since this one
            renderer.AddDrawSignaturesForTests(65536);
            renderer.DropReleasedProgramsForTests();
            Assert.Equal(65536, renderer.ProgramEntriesForTests.DrawSignatures); // at the limit: kept

            renderer.AddDrawSignaturesForTests(65537);
            renderer.DropReleasedProgramsForTests();

            Assert.Equal(0, renderer.ProgramEntriesForTests.DrawSignatures);
        }
        finally
        {
            renderer.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Cycle(HleHarness harness, FlashScene scene, uint result, int cycles, List<WeakReference> programs)
    {
        Gxm gxm = harness.Module<Gxm>();
        for (int i = 0; i < cycles; i++)
        {
            scene.Workload.RecreatePrograms(result);
            (GxmVertexProgram? vertex, GxmFragmentProgram? fragment) = gxm.ProgramsForTest(scene.Workload.Vp, scene.Workload.Fp);
            programs.Add(new WeakReference(vertex));
            programs.Add(new WeakReference(fragment));
            scene.Frame();
        }

        harness.Emu.Gpu.WaitIdle();
    }

    /// <summary>Only running: the same scene frame after frame, over many of the renderer's expiry sweeps.</summary>
    [SoftwareVulkanFact]
    public void TheSameSceneFrameAfterFrameHoldsNoMore()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "growth-frames");
        var renderer = new VulkanRenderer(Options());
        try
        {
            harness.Emu.Gpu.Backend = renderer;
            var scene = new FlashScene(harness);
            Frames(harness, scene, 600);
            Report("warm", harness, renderer);
            long held = HeldBytes(renderer);
            for (int step = 1; step <= 4; step++)
            {
                Frames(harness, scene, 1500);
                Report($"{step * 1500} frames", harness, renderer);
            }

            Assert.True(HeldBytes(renderer) <= held, $"the renderer's memory went from {held} to {HeldBytes(renderer)} bytes");
            scene.Workload.Terminate();
        }
        finally
        {
            harness.Emu.Gpu.WaitIdle();
            harness.Emu.Gpu.Backend = null;
            renderer.Dispose();
        }
    }

    private static void Frames(HleHarness harness, FlashScene scene, int count)
    {
        for (int i = 0; i < count; i++)
        {
            scene.Frame();
        }

        harness.Emu.Gpu.WaitIdle();
    }

    /// <summary>The same state loaded again and again, as the app does it (a new renderer for each load, on the kept
    /// device): the renderers, programs and guest threads of the earlier loads are gone.</summary>
    [SoftwareVulkanFact]
    public void TheSameStateLoadedAgainAndAgainHoldsNoMore()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        SyntheticTitle.FreeLeftoverBlocks(fixture.Memory);
        using var harness = new HleHarness(fixture, "growth-loads");
        harness.Emu.LoadTitle(SyntheticTitle.Install(harness.Root));
        harness.Emu.Start();
        SaveStateBootFromStateTests.StartCounter(harness.Emu, "VsTestGrowthCounter");
        GpuQueue gpu = harness.Emu.Gpu;
        VulkanRendererOptions options = Options();
        gpu.Backend = new VulkanRenderer(options);
        try
        {
            string state = Path.Combine(harness.Root, "state.vss");
            var scene = new FlashScene(harness);
            Frames(harness, scene, 4);
            (uint Vertex, uint Fragment) saved = (scene.Workload.Vp, scene.Workload.Fp);
            SaveStates.Save(harness.Emu, state, timeoutMs: 60_000);
            var renderers = new List<WeakReference>();
            var threads = new List<WeakReference>();
            Loads(harness, scene, state, options, 5, renderers, threads);
            ReportCurrent("5 loads", harness);
            long guest = harness.Emu.Memory.CommittedBytes;
            long held = CurrentHeldBytes(gpu);
            for (int step = 1; step <= 4; step++)
            {
                Loads(harness, scene, state, options, 10, renderers, threads);
                ReportCurrent($"{5 + step * 10} loads", harness);
            }

            int aliveRenderers = renderers.Count(renderer => renderer.IsAlive);
            // a service thread the running session has (the GXM display queue) carries on through every load: one object,
            // seen at every load
            int aliveThreads = threads.Select(thread => thread.Target).OfType<GuestThread>().Distinct(ReferenceEqualityComparer.Instance).Count();
            output.WriteLine($"{aliveRenderers} of {renderers.Count} renderers and {aliveThreads} of {threads.Count} guest threads alive");
            Assert.True(aliveRenderers <= 2, $"{aliveRenderers} of {renderers.Count} renderers are still held");
            Assert.True(aliveThreads <= 2 * threads.Count / renderers.Count, $"{aliveThreads} of {threads.Count} guest threads are still held");
            Assert.Equal(guest, harness.Emu.Memory.CommittedBytes);
            // the renderer of each load takes the device: what the one before held went with it, also in the accounting
            // (one load may end with a render target more or less, ~0.5 MB; the bytes left behind were 21 MB in 40 loads)
            long heldNow = CurrentHeldBytes(gpu);
            Assert.True(heldNow <= held + 2 * 1024 * 1024, $"the renderer's memory went from {held / 1024} KB after 5 loads to {heldNow / 1024} KB after 45");

            // handles made after the save are in memory the load takes away: the next ones are in memory that is there
            uint result = scene.Workload.Idx; // (two words of the workload's own, not drawn with from here on)
            for (int i = 0; i < 300; i++)
            {
                scene.Workload.RecreatePrograms(result);
            }

            SaveStates.Load(harness.Emu, state, () => new VulkanRenderer(options));
            Assert.Equal(guest, harness.Emu.Memory.CommittedBytes);
            (scene.Workload.Vp, scene.Workload.Fp) = saved;
            scene.Workload.RecreatePrograms(result);
            Assert.NotNull(harness.Emu.Memory.FindBlock(scene.Workload.Vp));
            Assert.NotNull(harness.Emu.Memory.FindBlock(scene.Workload.Fp));
        }
        finally
        {
            harness.Emu.Stop();
            gpu.WaitIdle();
            IGpuBackend? last = gpu.Backend;
            gpu.Backend = null;
            last?.Dispose();
            options.ReleaseKeptDevice();
        }
    }

    /// <summary>The current renderer is read in a frame of its own: a temporary of the test method that named a renderer
    /// could keep it alive while the JIT left that stack slot live ("3 of 45 renderers are still held", about 1 run in
    /// 10: in the failure caught with a heap dump the extra one was the renderer of the 5th load, the one reported after
    /// it, and nothing else rooted it).</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReportCurrent(string step, HleHarness harness) => Report(step, harness, harness.Emu.Gpu.Backend as VulkanRenderer);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long CurrentHeldBytes(GpuQueue gpu) => HeldBytes((VulkanRenderer)gpu.Backend!);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Loads(HleHarness harness, FlashScene scene, string state, VulkanRendererOptions options, int count, List<WeakReference> renderers, List<WeakReference> threads)
    {
        for (int i = 0; i < count; i++)
        {
            SaveStates.Load(harness.Emu, state, () => new VulkanRenderer(options));
            renderers.Add(new WeakReference(harness.Emu.Gpu.Backend));
            foreach (GuestThread thread in harness.Emu.Kernel.Threads.ToArray())
            {
                threads.Add(new WeakReference(thread));
            }

            Frames(harness, scene, 2);
        }
    }
}
