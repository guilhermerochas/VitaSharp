using System.Reflection;
using System.Text.RegularExpressions;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;
using Xunit.Abstractions;

namespace VitaSharp.Tests;

/// <summary>
/// The shaders of a title translate once: the first session fills the title's shader pack, and the next one (the same
/// programs) translates nothing, on the GPU thread or on the shader workers. When the pack is incomplete (a pack the
/// GLSL compiler wrote, whose modules are never taken for the translator's, or one that lost its pipelines list), the
/// translator's code is compiled by the JIT before the first draw, and the shaders that are missing are translated by
/// the boot rebuild before the game starts ("Carregar o cache de shaders antes de jogar") or queued to the workers
/// ahead of the game's draws, never translated by the GPU thread in the middle of a frame.
/// </summary>
[Collection("guest")]
public sealed partial class ShaderSessionTests(GuestMemoryFixture fx, ITestOutputHelper output)
{
    /// <summary>The shaders in each title's pack at the end of its last session that began without one.</summary>
    private readonly Dictionary<string, HashSet<ulong>> _firstSessionKeys = [];

    private const string FirstDraw = "[shader-session-test] first draw";

    [GeneratedRegex(@"\[shadercache\] session (\S+): shaders (\d+) from cache, (\d+) translated\+compiled, (\d+) prewarmed/shared")]
    private static partial Regex SessionCounts();

    [GeneratedRegex(@"translator per shader p50 [\d.]+ ms, p90 [\d.]+ ms, worst ([\d.]+) ms; (\d+) translated on the GPU thread, (\d+) by the shader workers")]
    private static partial Regex SessionThreads();

    /// <summary>What a session's line says: shaders from the cache, translated on the GPU thread's own path, prewarmed or
    /// shared, the translations on the GPU thread and on the workers, and the worst translation.</summary>
    private readonly record struct SessionLine(int FromCache, int Translated, int Prewarmed, int GpuThread, int Workers, double WorstMs, string Text);

    private static SessionLine Parse(List<string> lines, string title)
    {
        string text = Assert.Single(lines, line => line.Contains($"[shadercache] session {title}:", StringComparison.Ordinal));
        Match counts = SessionCounts().Match(text);
        Match threads = SessionThreads().Match(text);
        Assert.True(counts.Success && threads.Success, "no shader counts in: " + text);
        return new SessionLine(Int(counts, 2), Int(counts, 3), Int(counts, 4), Int(threads, 2), Int(threads, 3),
            double.Parse(threads.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), text);
    }

    private static int Int(Match match, int group) => int.Parse(match.Groups[group].Value, System.Globalization.CultureInfo.InvariantCulture);

    private static int Stat(VulkanRenderer r, string field) =>
        (int)typeof(VulkanRenderer).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r)!;

    /// <summary>One session of <paramref name="title"/> on <paramref name="cache"/>: begin the title, optionally load the
    /// shader cache before the game (or wait until the boot rebuild has queued its work), then draw. Returns the
    /// pipelines the GPU thread compiled itself.</summary>
    /// <param name="holdWorkers">the shader workers take no job until the draws are done: every draw that needs a queued
    /// shader runs its job itself (<see cref="VulkanRenderer"/>'s ShaderJob.RunOrWait); the pipelines are built on the
    /// GPU thread (no worker would build them)</param>
    private int Session(string cache, string title, bool async, bool loadBeforeStart, bool waitForRebuild = false, bool holdWorkers = false)
    {
        using var h = new HleHarness(fx, "shadersession");
        string pack = Path.Combine(TitleDir(cache, title), "shaders.pack");
        bool firstSession = !File.Exists(pack);
        using var workersHeld = new ManualResetEventSlim(!holdWorkers);
        var renderer = new VulkanRenderer(new VulkanRendererOptions
        {
            VSync = false,
            AsyncShaders = async,
            AsyncPipelines = async && !holdWorkers,
            CompileOnProgramLoad = false,
            ShaderCacheDir = cache,
        });
        if (holdWorkers)
        {
            typeof(VulkanRenderer).GetProperty("TestWorkerGate", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(renderer, workersHeld);
        }

        try
        {
            h.Emu.Gpu.Backend = renderer;
            renderer.BeginTitle(title);
            if (loadBeforeStart)
            {
                ((IGpuBackend)renderer).LoadShaderCacheBeforeStart(null, CancellationToken.None);
            }

            if (waitForRebuild)
            {
                // the game starts at once; the draws below come after the workers rebuilt what the pack lacked (a draw
                // that comes earlier takes its shader's queued job: ShaderJob.RunOrWait)
                Assert.True(SpinWait.SpinUntil(() => !RebuildRunning(renderer), 120_000), "the rebuild never ended");
            }

            var workload = new RendererTextureTests.Workload(h);
            Log.Info(FirstDraw);
            workload.Run(16);
            workload.RunFetch();
            h.Emu.Gpu.WaitIdle();
            workersHeld.Set();
            Assert.True(renderer.WaitForBackgroundCompiles(CancellationToken.None));
            workload.Terminate();
            return Stat(renderer, "_statGpuPipelines");
        }
        finally
        {
            workersHeld.Set();
            h.Emu.Gpu.WaitIdle();
            h.Emu.Gpu.Backend = null;
            renderer.Dispose();
            if (firstSession)
            {
                _firstSessionKeys[title] = ShaderKeys(pack);
            }
        }
    }

    /// <summary>True while the boot rebuild runs (on the shader workers).</summary>
    private static bool RebuildRunning(VulkanRenderer r) =>
        (bool)typeof(VulkanRenderer).GetField("_rebuildActive", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(r)!;

    /// <summary>Runs <paramref name="scenario"/> on a fresh cache folder and returns the info lines it logged (the
    /// capture may run it again: each run starts from an empty cache).</summary>
    private static List<string> Run(Action<string> scenario)
    {
        var folders = new List<string>();
        try
        {
            return LogCapture.Lines(LogLevel.Info, () =>
            {
                string cache = Path.Combine(Path.GetTempPath(), "vitasharp-shadersession-" + Guid.NewGuid().ToString("N"));
                folders.Add(cache);
                scenario(cache);
            });
        }
        finally
        {
            foreach (string folder in folders)
            {
                TempFolder.DeleteQuietly(folder);
            }
        }
    }

    /// <summary>The keys of the shaders (not of the option records) in a pack.</summary>
    private static HashSet<ulong> ShaderKeys(string path)
    {
        if (BlobPack.PeekVersion(path) is not { } version)
        {
            return [];
        }

        using BlobPack pack = BlobPack.Open(path, version)!;
        return pack.Keys().Where(key => (key & (1ul << 63)) == 0).ToHashSet();
    }

    private static string TitleDir(string cache, string title) => Path.Combine(cache, "titles", title);

    /// <summary>Leaves only the option records of the title's shader pack: every shader is then known but its module is
    /// stored under no key the translator reads, as in a pack the GLSL compiler wrote (bit 8 of the compiler key clear,
    /// <see cref="VulkanRenderer.CompilerKey"/>).</summary>
    private static void KeepOnlyOptionRecords(string cache, string title)
    {
        string path = Path.Combine(TitleDir(cache, title), "shaders.pack");
        uint version = BlobPack.PeekVersion(path) ?? throw new InvalidOperationException("no shader pack");
        var options = new List<(ulong Key, byte[] Data)>();
        int shaders = 0;
        using (BlobPack old = BlobPack.Open(path, version)!)
        {
            foreach (ulong key in old.Keys())
            {
                if ((key & (1ul << 63)) != 0)
                {
                    options.Add((key, old.TryRead(key)!));
                }
                else
                {
                    shaders++;
                }
            }
        }

        Assert.True(shaders >= 3 && options.Count >= 3, $"{shaders} shaders and {options.Count} option records in the first session's pack");
        File.Delete(path);
        using BlobPack fresh = BlobPack.Open(path, version)!;
        foreach ((ulong key, byte[] data) in options)
        {
            fresh.Add(key, data);
        }
    }

    /// <summary>How many shaders the draws of a session use: the translations of a session without shader workers on an
    /// empty cache of its own, where nothing is predicted or queued and each shader is translated by the draw that needs
    /// it. A session with workers is no reference: it may translate more, and its counts are what these tests check. When
    /// <paramref name="first"/> did translate more, the test's output says which shaders no draw needs, or that one was
    /// translated twice.</summary>
    private int ShadersTheDrawsUse(SessionLine first, string title)
    {
        const string Alone = "PCSA00096";
        SessionLine alone = Parse(Run(cache => Session(cache, Alone, async: false, loadBeforeStart: false)), Alone);
        Assert.True(alone.Translated >= 3 && alone.Translated == alone.GpuThread && alone.Workers == 0 && alone.FromCache == 0, "session without workers: " + alone.Text);
        int extra = first.GpuThread + first.Workers - alone.Translated;
        if (extra > 0)
        {
            string[] unused = _firstSessionKeys[title].Except(_firstSessionKeys[Alone]).Select(key => key.ToString("X16")).ToArray();
            output.WriteLine($"{extra} translations more than the {alone.Translated} shaders the draws use; "
                + (unused.Length > 0 ? "predicted, needed by no draw: " + string.Join(", ", unused) : "no other shader in the pack: one was translated twice")
                + "; first session: " + first.Text);
        }

        return alone.Translated;
    }

    /// <summary>Session 2 with the same programs translates nothing on either thread: every shader comes from the pack
    /// (or the prewarm that loaded it from there), and the line says so, with the worst translation of the session.</summary>
    [SoftwareVulkanTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSecondSessionTranslatesNothing(bool async)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const string Title = "PCSA00091";
        List<string> lines = Run(cache =>
        {
            Session(cache, Title, async, loadBeforeStart: false);
            Session(cache, Title, async, loadBeforeStart: false);
        });
        var sessions = lines.Where(line => line.Contains($"[shadercache] session {Title}:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sessions.Count);
        SessionLine first = Parse([sessions[0]], Title);
        SessionLine second = Parse([sessions[1]], Title);
        Assert.True(first.GpuThread + first.Workers >= 3, "first session: " + first.Text);
        Assert.True(first.WorstMs > 0, "first session: " + first.Text);
        Assert.True(second.Translated == 0 && second.GpuThread == 0 && second.Workers == 0, "second session: " + second.Text);
        int used = ShadersTheDrawsUse(first, Title);
        Assert.True(second.FromCache + second.Prewarmed >= used,
            $"second session covers {second.FromCache + second.Prewarmed} of the {used} shaders the draws use: " + second.Text + " | first session: " + first.Text);
        Assert.Contains("worst 0.00 ms; 0 translated on the GPU thread, 0 by the shader workers", second.Text);
    }

    [GeneratedRegex(@"(\d+) waited for by the GPU thread")]
    private static partial Regex WaitedForByTheGpuThread();

    /// <summary>A draw that reaches a shader whose queued job no worker took yet runs the job itself (in session 2 the
    /// job only loads the shader from the pack): the line counts that shader like one a worker had already published,
    /// so its shaders add up to those of the first session, and nothing is translated.</summary>
    [SoftwareVulkanFact]
    public void ADrawThatRunsAQueuedJobCountsItsShader()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const string Title = "PCSA00094";
        List<string> lines = Run(cache =>
        {
            Session(cache, Title, async: true, loadBeforeStart: false);
            // nothing to prewarm: every shader of session 2 reaches the GPU thread through a draw
            File.Delete(Path.Combine(TitleDir(cache, Title), "pipelines.list"));
            Session(cache, Title, async: true, loadBeforeStart: false, holdWorkers: true);
        });
        var sessions = lines.Where(line => line.Contains($"[shadercache] session {Title}:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sessions.Count);
        SessionLine first = Parse([sessions[0]], Title);
        SessionLine second = Parse([sessions[1]], Title);
        Match waited = WaitedForByTheGpuThread().Match(second.Text);
        Assert.True(waited.Success && Int(waited, 1) > 0, "no draw ran a queued job: " + second.Text);
        Assert.True(second.Translated == 0 && second.GpuThread == 0 && second.Workers == 0, "second session: " + second.Text);
        int used = ShadersTheDrawsUse(first, Title);
        Assert.True(second.FromCache + second.Translated + second.Prewarmed >= used,
            $"second session covers {second.FromCache + second.Translated + second.Prewarmed} of the {used} shaders the draws use: " + second.Text + " | first session: " + first.Text);
    }

    /// <summary>With the shader cache loaded before the game ("Carregar o cache de shaders antes de jogar"), session 2
    /// translates nothing and builds no pipeline on the GPU thread: nothing is prepared in the middle of a frame. On a
    /// failure the detailed log (on here) says, for each pipeline the GPU thread built, what the workers had predicted
    /// for its fragment program and which key fields differ.</summary>
    [SoftwareVulkanFact]
    public void WithTheCacheLoadedBeforeTheGameTheSecondSessionBuildsNothingOnTheGpuThread()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const string Title = "PCSA00095";
        int gpuThreadPipelines = -1;
        List<string> lines;
        DebugMode.CaptureStarted();
        try
        {
            lines = Run(cache =>
            {
                Session(cache, Title, async: true, loadBeforeStart: true);
                gpuThreadPipelines = Session(cache, Title, async: true, loadBeforeStart: true);
            });
        }
        finally
        {
            DebugMode.CaptureStopped();
        }

        var sessions = lines.Where(line => line.Contains($"[shadercache] session {Title}:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sessions.Count);
        SessionLine second = Parse([sessions[1]], Title);
        Assert.True(second.Translated == 0 && second.GpuThread == 0 && second.Workers == 0, "second session: " + second.Text);
        int secondStart = lines.IndexOf(sessions[0]);
        Assert.True(gpuThreadPipelines == 0,
            $"{gpuThreadPipelines} pipelines compiled on the GPU thread in session 2: "
            + string.Join(" | ", lines.Skip(secondStart).Where(line => line.Contains("pipeline built on the GPU thread", StringComparison.Ordinal) || line.Contains("reached a pipeline the GPU thread built", StringComparison.Ordinal)))
            + " | " + second.Text);
    }

    /// <summary>With an incomplete cache the translator is warmed up before the game's first draw, as with a complete
    /// one: a pack whose modules the translator never takes (the boot rebuild path) and a pack with no pipelines list
    /// (nothing to prewarm). The shader cache load waits for the boot work, so the line comes before the first draw.</summary>
    [SoftwareVulkanTheory]
    [InlineData("glsl-era pack")]
    [InlineData("no pipelines list")]
    public void AnIncompleteCacheWarmsTheTranslatorBeforeTheFirstDraw(string damage)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const string Title = "PCSA00092";
        List<string> lines = Run(cache =>
        {
            Session(cache, Title, async: true, loadBeforeStart: true);
            if (damage == "glsl-era pack")
            {
                KeepOnlyOptionRecords(cache, Title);
            }
            else
            {
                File.Delete(Path.Combine(TitleDir(cache, Title), "pipelines.list"));
            }

            Session(cache, Title, async: true, loadBeforeStart: true);
        });
        int secondDraw = lines.FindLastIndex(line => line.Contains(FirstDraw, StringComparison.Ordinal));
        int firstSessionEnd = lines.FindIndex(line => line.Contains($"[shadercache] session {Title}:", StringComparison.Ordinal));
        Assert.True(secondDraw > firstSessionEnd && firstSessionEnd >= 0, "two sessions expected");
        int warm = lines.FindIndex(firstSessionEnd, line => line.Contains("[shadercache] shader translator warmed up", StringComparison.Ordinal));
        Assert.True(warm > firstSessionEnd && warm < secondDraw,
            $"{damage}: the translator was not warmed up before the first draw: " + string.Join(" | ", lines.Skip(firstSessionEnd + 1).Where(line => line.Contains("[shadercache]", StringComparison.Ordinal))));
    }

    /// <summary>A pack the GLSL compiler wrote is not taken: its shaders are rebuilt from programs.pack. With the shader
    /// cache load the rebuild ends before the game starts, so the first frame translates nothing on the GPU thread;
    /// without it the rebuild queues the missing shaders to the workers first, and the game's draws take them from there.</summary>
    [SoftwareVulkanTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AGlslEraPackIsRebuiltBeforeTheGameOrByTheWorkers(bool loadBeforeStart)
    {
        using IDisposable driver = SoftwareVulkan.Use();
        const string Title = "PCSA00093";
        List<string> lines = Run(cache =>
        {
            Session(cache, Title, async: true, loadBeforeStart: false);
            KeepOnlyOptionRecords(cache, Title);
            Session(cache, Title, async: true, loadBeforeStart, waitForRebuild: !loadBeforeStart);
        });
        var sessions = lines.Where(line => line.Contains($"[shadercache] session {Title}:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, sessions.Count);
        SessionLine first = Parse([sessions[0]], Title);
        SessionLine second = Parse([sessions[1]], Title);
        int secondDraw = lines.FindLastIndex(line => line.Contains(FirstDraw, StringComparison.Ordinal));
        int firstEnd = lines.IndexOf(sessions[0]);
        // the boot check sees the old modules as missing and rebuilds them from the recipes
        int rebuilding = lines.FindIndex(firstEnd, line => line.Contains("shaders missing from the shader pack", StringComparison.Ordinal) && line.Contains("rebuilding", StringComparison.Ordinal));
        Assert.True(rebuilding > firstEnd && rebuilding < secondDraw, "no rebuild at boot");
        if (loadBeforeStart)
        {
            int rebuilt = lines.FindIndex(firstEnd, line => line.Contains("[shadercache] rebuilt ", StringComparison.Ordinal));
            Assert.True(rebuilt > firstEnd && rebuilt < secondDraw, "the rebuild did not end before the game started");
        }

        Assert.True(second.Translated == 0 && second.GpuThread == 0, "second session translated on the GPU thread: " + second.Text);
        int used = ShadersTheDrawsUse(first, Title);
        Assert.True(second.Workers >= used, $"second session rebuilt {second.Workers} of the {used} shaders the draws use: " + second.Text + " | first session: " + first.Text);
    }
}
