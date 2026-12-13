using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Gpu;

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
}
