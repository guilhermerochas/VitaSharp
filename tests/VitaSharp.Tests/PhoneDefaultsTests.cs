using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;
using VitaSharp.Mobile.Core.Performance;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>The paths that are on on the phone and off on the desktop, and the values of the keys that still turn one off.</summary>
public sealed class PhoneDefaultsTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void TheGpuWorkerPrefetchesOnThePhone(bool phone, bool expected) =>
        Assert.Equal(expected, GpuWorkerDefaults.PrefetchOnWorker(phone));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void TheBindingSettersAreGuestCodeOnThePhone(bool phone, bool expected) =>
        Assert.Equal(expected, GpuWorkerDefaults.GuestBindings(phone));

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void TheTranslatorKeepsRegistersAndFlagsInTheHostOnAndroid(bool android, bool expected) =>
        Assert.Equal(expected, Arm64Emitter.OnByDefault(android));

    /// <summary>Who waits too long for a core gets the turn the console would give it only when asked for: with the other three
    /// keys below it raised the frames per second and slowed the game itself (the match clock of FIFA 13, 14/12/2026).</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("x", false)]
    public void AStarvedThreadGetsItsTurnWhenAsked(string? value, bool expected) =>
        Assert.Equal(expected, VitaSharp.Core.Kernel.Scheduler.StarvedPickFrom(value));

    /// <summary>The gains measured together in a match (16/12/2026): on on the phone unless the variable says otherwise, and on
    /// the desktop only when it says so.</summary>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("", true, true)]
    [InlineData("0", true, false)]
    [InlineData("off", true, false)]
    [InlineData("1", true, true)]
    [InlineData(null, false, false)]
    [InlineData("0", false, false)]
    [InlineData("1", false, true)]
    public void TheGainsOfTheMatchAreOnOnThePhone(string? value, bool phone, bool expected) =>
        Assert.Equal(expected, PhoneDefaults.On(value, phone));

    [Theory]
    [InlineData(null, true, "Queue")]
    [InlineData("0", true, "Worker")]
    [InlineData("1", true, "Thread")]
    [InlineData(null, false, "Worker")]
    [InlineData("queue", false, "Queue")]
    public void ThePresentsHaveTheirOwnQueueOnThePhone(string? value, bool phone, string mode) =>
        Assert.Equal(mode, VulkanRenderer.PresentModeFrom(value, phone).ToString());

    [Theory]
    [InlineData(null, true, GcPacer.PhoneKb)]
    [InlineData("0", true, 0)]
    [InlineData("2048", true, 2048)]
    [InlineData(null, false, 0)]
    [InlineData("2048", false, 2048)]
    public void YoungCollectionsAreAtTheFrameBoundaryOnThePhone(string? value, bool phone, long expectedKb) =>
        Assert.Equal(expectedKb, GcPacer.ThresholdKb(value, phone));

    /// <summary>The gains of the phone's match that are code now (item 377, 01/01/2027): on where the process runs on
    /// Android, off on the desktop (not measured there), whatever the environment says. The Android build does not run
    /// here: each switch takes the platform rule, and the rule is the platform alone.</summary>
    [Theory]
    [InlineData("Util/IdleSavings.cs")]
    [InlineData("Cpu/CodeCache.cs")]
    [InlineData("Memory/ThreadSpaces.cs")]
    [InlineData("Gpu/GpuQueue.Prefetch.cs")]
    [InlineData("Gpu/GeometrySnapshot.IndexRange.cs")]
    public void TheMatchGainsTakeThePlatformAlone(string file)
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", file));
        Assert.Matches(@"=\s*(Util\.)?PhoneDefaults\.Phone;", source);
        Assert.DoesNotContain("PhoneDefaults.On(", source, StringComparison.Ordinal);
        string rule = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", "Util", "PhoneDefaults.cs"));
        Assert.Contains("public static bool Phone { get; } = OperatingSystem.IsAndroid();", rule, StringComparison.Ordinal);
    }

    /// <summary>The switches that still have a key read the phone's rule.</summary>
    [Theory]
    [InlineData("Cpu/Native/NativeRuntime.HotCode.cs", "JitHotCode")]
    [InlineData("Cpu/CodeStore.cs", "JitCodeStore")]
    [InlineData("Kernel/Scheduler.MinHold.cs", "SchedMinHold")]
    public void EverySwitchReadsThePhonesRule(string file, string key)
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", file));
        Assert.Matches($@"PhoneDefaults\.On\((Util\.)?EnvVars\.{key}\)", source);
    }

    /// <summary>The translation during a save state's load is off on the phone too until it is measured there.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    public void TheStatesBlocksAreTranslatedOnlyWhenAsked(string? value, bool expected)
    {
        Assert.Equal(expected, VitaSharp.Core.Cpu.StateWarmup.EnabledBy(value));
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Core", "Cpu", "StateWarmup.cs"));
        Assert.Contains("= EnabledBy(Environment.GetEnvironmentVariable(EnvVars.StateWarmup))", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "Worker")]
    [InlineData("", "Worker")]
    [InlineData("queue", "Queue")]
    [InlineData("1", "Thread")]
    [InlineData("0", "Worker")]
    [InlineData("x", "Worker")]
    public void ThePresentsHaveTheirOwnQueueWhenAsked(string? value, string mode) =>
        Assert.Equal(mode, VulkanRenderer.PresentModeFrom(value).ToString());

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("big", true)]
    [InlineData(" BIG ", true)]
    [InlineData("load", false)]
    [InlineData("0", false)]
    [InlineData("off", false)]
    public void TheSceneRecorderGoesToTheFastCoresWhenAsked(string? value, bool expected) =>
        Assert.Equal(expected, ThreadPlacementPlanner.ParseGxmThread(value));

    /// <summary>The Android app does not run here: its source uses the rule tested above.</summary>
    [Fact]
    public void TheAppUsesTheTestedRuleForTheSceneRecorder()
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", "GamePerformance.cs"));
        Assert.Contains("ThreadPlacementPlanner.ParseGxmThread(", source, StringComparison.Ordinal);
    }

    /// <summary>The young collections at the frame boundary: off unless the value (KB) asks for them.</summary>
    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("x", 0)]
    [InlineData("0", 0)]
    [InlineData("-5", 0)]
    [InlineData("2048", 2048)]
    public void YoungCollectionsAreAtTheFrameBoundaryWhenAsked(string? value, long expectedKb) =>
        Assert.Equal(expectedKb, GcPacer.ThresholdKb(value));

    /// <summary>The measured value stays below the smallest gen0 budget of the Android build: at or above it, the thread that
    /// allocates would cross the budget first and run the collection itself.</summary>
    [Fact]
    public void TheFrameBoundaryComesBeforeTheGen0BudgetOfTheAndroidBuild()
    {
        long budgetKb = Convert.ToInt64(PhoneProfile.Gen0Budget, 16) / 1024;

        Assert.InRange(GcPacer.PhoneKb, 1, budgetKb - 1);
    }
}
