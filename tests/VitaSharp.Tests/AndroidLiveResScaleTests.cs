using System.Runtime.CompilerServices;
using VitaSharp.Mobile.Core.Settings;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>
/// "Resolucao interna" in the Android pause menu, while the game runs (<see cref="LiveResScale"/>), as the desktop's F1:
/// the choices in order, the renderer replaced by one of the new scale, the choice saved for the game as the menu's MSAA
/// is, and a change the device refuses undone and told. The game screen does not run on the PC, so its
/// sources are checked for the wiring.
/// </summary>
[Collection("guest")]
public sealed class AndroidLiveResScaleTests(GuestMemoryFixture fixture)
{
    private static string AndroidSource(string file) => File.ReadAllText(Path.Combine(Root(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", file));

    private static string Root([CallerFilePath] string source = "")
    {
        for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)!); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VitaSharp.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("repository root");
    }

    [Fact]
    public void TheRowGoesThroughEveryChoiceAndWraps()
    {
        string value = "";
        var seen = new List<string>();
        foreach (Choice _ in SettingsChoices.ResScales)
        {
            value = SettingsChoices.NextResScale(value);
            seen.Add(value);
        }

        Assert.Equal(["0.75", "0.5", "2", "3", "4", ""], seen);
        Assert.Equal("0.75", SettingsChoices.NextResScale(null));
        Assert.Equal("", SettingsChoices.NextResScale("0.6")); // VITASHARP_RES_SCALE in env.txt: native first
    }

    [Fact]
    public void AScaleIsItsChoice()
    {
        Assert.Equal("", SettingsChoices.ResScaleOf(0));
        Assert.Equal("", SettingsChoices.ResScaleOf(1));
        foreach (Choice choice in SettingsChoices.ResScales.Where(choice => choice.Value.Length > 0))
        {
            float scale = EffectiveSettings.Resolve(new AppPreferences(), new GameSettings { ResScale = choice.Value }).ResScaleValue;
            Assert.Equal(choice.Value, SettingsChoices.ResScaleOf(scale));
        }
    }

    [Fact]
    public async Task AnAppliedChangeIsSavedAndNotToldAsRefused()
    {
        var swaps = new List<string>();
        var saved = new List<string>();
        var refusals = new List<string?>();
        var live = new LiveResScale("", (from, to) =>
        {
            swaps.Add($"{from}>{to}");
            return null;
        }, saved.Add, refusals.Add);
        await live.Set("2");
        Assert.Equal("2", live.Value);
        await live.Set(""); // native is a choice of its own: it wins over the global setting
        Assert.Equal([">2", "2>"], swaps);
        Assert.Equal(["2", ""], saved);
        Assert.Empty(refusals);
    }

    /// <summary>Refused (a GPU scene stayed open): the row and the renderer stay at the value before, nothing is saved,
    /// and the next change starts from it.</summary>
    [Fact]
    public async Task ARefusedChangeGoesBackAndIsTold()
    {
        string? why = "a GPU scene stayed open for 3000 ms";
        var swaps = new List<string>();
        var saved = new List<string>();
        var refusals = new List<string?>();
        LiveResScale live = null!;
        live = new LiveResScale("0.75", (from, to) =>
        {
            swaps.Add($"{from}>{to}");
            return why;
        }, saved.Add, reason =>
        {
            refusals.Add(reason);
            Assert.Equal("0.75", live.Value); // already back when the player is told
        });
        await live.Set("4");
        Assert.Equal("0.75", live.Value);
        Assert.Equal(["0.75>4"], swaps); // the renderer was not touched: nothing to undo
        Assert.Empty(saved);
        Assert.Equal([why], refusals);

        why = null;
        await live.Set("2");
        Assert.Equal("0.75>2", swaps[^1]);
        Assert.Equal(["2"], saved);
    }

    /// <summary>The new renderer could not be made (the GPU has no memory for it): the old one is already gone, so one of
    /// the old scale is made again.</summary>
    [Fact]
    public async Task AFailedRendererIsReplacedByOneOfTheOldScale()
    {
        var swaps = new List<string>();
        var saved = new List<string>();
        var refusals = new List<string?>();
        var live = new LiveResScale("", (from, to) =>
        {
            swaps.Add($"{from}>{to}");
            return to == "4" ? throw new InvalidOperationException("out of device memory") : null;
        }, saved.Add, refusals.Add);
        await live.Set("4");
        Assert.Equal([">4", "4>"], swaps);
        Assert.Equal("", live.Value);
        Assert.Empty(saved);
        Assert.Null(Assert.Single(refusals)); // a failure, with its reason in the log
    }

    /// <summary>Taps while a change is being made: the row shows the last one, and only it is made next.</summary>
    [Fact]
    public async Task TapsDuringAChangeMakeOnlyTheLastOne()
    {
        using var started = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var swaps = new List<string>();
        var saved = new List<string>();
        var live = new LiveResScale("", (from, to) =>
        {
            swaps.Add($"{from}>{to}");
            started.Set();
            go.Wait();
            return null;
        }, saved.Add, _ => Assert.Fail("refused"));
        Task running = live.Set("0.75");
        Assert.False(running.IsCompleted, "the change did not run");
        started.Wait();
        Task second = live.Set("0.5");
        Task third = live.Set("2");
        Assert.Equal("2", live.Value);
        go.Set();
        await Task.WhenAll(running, second, third);
        Assert.Equal([">0.75", "0.75>2"], swaps);
        Assert.Equal(["0.75", "2"], saved);
    }

    /// <summary>With a real renderer (software Vulkan): each change is a new renderer of that scale between two scenes,
    /// and the renderer a later state load makes keeps it; a scale refused leaves the running renderer.</summary>
    [SoftwareVulkanFact]
    public async Task TheRendererIsReplacedByOneOfTheNewScale()
    {
        using IDisposable driver = SoftwareVulkan.Use();
        using var harness = new HleHarness(fixture, "android-res-scale");
        var options = new VulkanRendererOptions { VSync = false, AsyncShaders = false, AsyncPipelines = false };
        Core.Gpu.GpuQueue gpu = harness.Emu.Gpu;
        gpu.Backend = new VulkanRenderer(options);
        var refusals = new List<string?>();
        bool fail = false;
        var live = new LiveResScale("", (_, to) =>
        {
            options.ResScale = to.Length > 0 ? float.Parse(to, System.Globalization.CultureInfo.InvariantCulture) : 1;
            return Core.SaveState.SaveStates.ReplaceBackendBetweenScenes(harness.Emu, () =>
                fail && to == "4" ? throw new InvalidOperationException("no memory") : new VulkanRenderer(options));
        }, _ => { }, refusals.Add);
        try
        {
            foreach ((string value, float scale) in new[] { ("0.75", 0.75f), ("0.5", 0.5f), ("2", 2f), ("", 1f) })
            {
                Core.Gpu.IGpuBackend? before = gpu.Backend;
                await live.Set(value);
                Assert.NotSame(before, gpu.Backend);
                Assert.Equal(scale, ((VulkanRenderer)gpu.Backend!).InternalScale);
                Assert.Equal(value, SettingsChoices.ResScaleOf(options.ResScale));
            }

            Assert.Empty(refusals);
            fail = true;
            await live.Set("4");
            Assert.Single(refusals);
            Assert.Equal(1f, ((VulkanRenderer)gpu.Backend!).InternalScale); // the game goes on at the scale before
            Assert.Equal("", live.Value);
        }
        finally
        {
            gpu.WaitIdle();
            gpu.Backend?.Dispose();
            gpu.Backend = null;
        }
    }

    [Fact]
    public void ThePauseMenuHasTheRowAndTheSessionMakesTheChange()
    {
        string menu = AndroidSource("GameActivity.PauseMenu.cs");
        Assert.Contains("SettingsChoices.NextResScale(", menu, StringComparison.Ordinal);
        Assert.Contains("SettingsChoices.NextMsaa(", menu, StringComparison.Ordinal);
        Assert.Contains("SettingsChoices.NextFrameRate(", menu, StringComparison.Ordinal);
        string session = AndroidSource("EmulationSession.ResScale.cs");
        Assert.Contains("SaveStates.ReplaceBackendBetweenScenes(_emu", session, StringComparison.Ordinal);
        Assert.Contains("(menu)", session, StringComparison.Ordinal);
    }
}
