using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The draw paths that are on by default on the phone and off on the desktop, and the values that force them.</summary>
public sealed class PhoneDefaultsTests
{
    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("", true, true)]
    [InlineData("worker", false, true)]
    [InlineData("1", false, true)]
    [InlineData("guest", true, false)]
    [InlineData("0", true, false)]
    public void TheGpuWorkerPrefetchesOnThePhone(string? value, bool phone, bool expected) =>
        Assert.Equal(expected, GpuWorkerDefaults.PrefetchOnWorker(value, phone));

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("on", false, true)]
    [InlineData("1", false, true)]
    [InlineData("0", true, false)]
    public void TheBindingSettersAreGuestCodeOnThePhone(string? value, bool phone, bool expected) =>
        Assert.Equal(expected, GpuWorkerDefaults.GuestBindings(value, phone));

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("1", false, true)]
    [InlineData("0", true, false)]
    public void TheTranslatorKeepsRegistersAndFlagsInTheHostOnAndroid(string? value, bool android, bool expected) =>
        Assert.Equal(expected, Arm64Emitter.OnByDefault(value, android));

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
