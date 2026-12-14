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

    /// <summary>Who waits too long for a core gets the turn the console would give it: on Android unless the key says
    /// otherwise, on the desktop only when asked for.</summary>
    [Theory]
    [InlineData(null, true, true)]
    [InlineData("", true, true)]
    [InlineData("1", true, true)]
    [InlineData("0", true, false)]
    [InlineData("x", true, false)]
    [InlineData(null, false, false)]
    [InlineData("1", false, true)]
    public void AStarvedThreadGetsItsTurnOnAndroid(string? value, bool android, bool expected) =>
        Assert.Equal(expected, VitaSharp.Core.Kernel.Scheduler.StarvedPickFrom(value, android));

    [Theory]
    [InlineData(null, "Queue")]
    [InlineData("", "Queue")]
    [InlineData("queue", "Queue")]
    [InlineData("1", "Thread")]
    [InlineData("0", "Worker")]
    [InlineData("x", "Worker")]
    public void ThePresentsHaveTheirOwnQueueOnAndroid(string? value, string mode) =>
        Assert.Equal(mode, VulkanRenderer.PresentModeFrom(value, android: true).ToString());

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("big", true)]
    [InlineData(" BIG ", true)]
    [InlineData("load", false)]
    [InlineData("0", false)]
    [InlineData("off", false)]
    public void TheSceneRecorderGoesToTheFastCores(string? value, bool expected) =>
        Assert.Equal(expected, ThreadPlacementPlanner.ParseGxmThread(value));

    /// <summary>The Android app does not run here: its source uses the rule tested above.</summary>
    [Fact]
    public void TheAppUsesTheTestedRuleForTheSceneRecorder()
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", "GamePerformance.cs"));
        Assert.Contains("ThreadPlacementPlanner.ParseGxmThread(", source, StringComparison.Ordinal);
    }

    /// <summary>The young collections at the frame boundary: 3 MB on Android, off elsewhere, the value (KB) forces them
    /// and 0 turns them off.</summary>
    [Theory]
    [InlineData(null, true, 3072)]
    [InlineData(null, false, 0)]
    [InlineData("", true, 3072)]
    [InlineData("x", true, 3072)]
    [InlineData("0", true, 0)]
    [InlineData("-5", true, 0)]
    [InlineData("2048", true, 2048)]
    [InlineData("2048", false, 2048)]
    public void YoungCollectionsAreAtTheFrameBoundaryOnAndroid(string? value, bool android, long expectedKb) =>
        Assert.Equal(expectedKb, GcPacer.ThresholdKb(value, android));

    /// <summary>The default stays below the smallest gen0 budget of the Android build: at or above it, the thread that
    /// allocates would cross the budget first and run the collection itself.</summary>
    [Fact]
    public void TheFrameBoundaryComesBeforeTheGen0BudgetOfTheAndroidBuild()
    {
        long budgetKb = Convert.ToInt64(PhoneProfile.Gen0Budget, 16) / 1024;

        Assert.InRange(GcPacer.ThresholdKb(null, android: true), 1, budgetKb - 1);
    }
}
