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
