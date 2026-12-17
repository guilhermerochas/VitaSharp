using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The measurement build's key line names every key with the state the program runs with.</summary>
public sealed class MeasureKeysTests
{
    [Fact]
    public void EveryKeyIsNamedWithItsOwnState()
    {
        Assert.Equal("PERF measure keys: VITASHARP_GC_PACE 3072 KB", MeasureKeys.Format(3072));
        Assert.Equal("PERF measure keys: VITASHARP_GC_PACE off", MeasureKeys.Format(0));
        Assert.Contains(", VITASHARP_PRESENT_PREROTATE no window", MeasureKeys.Line(null));
    }

    /// <summary>The log and the F8 report say which side of each comparison the program runs.</summary>
    [Theory]
    [InlineData("VITASHARP_IDLE_SAVINGS")]
    [InlineData("VITASHARP_JIT_GAME_FIRST")]
    [InlineData("VITASHARP_PRECOMPILE_LISTED_ONLY")]
    [InlineData("VITASHARP_STATE_WARMUP")]
    [InlineData("VITASHARP_THREAD_SPACES")]
    [InlineData("VITASHARP_PREFETCH_SETTLED")]
    [InlineData("VITASHARP_INDEX_RANGE_CARRY")]
    [InlineData("VITASHARP_JIT_HOTCODE")]
    [InlineData("VITASHARP_JIT_CODE_STORE")]
    [InlineData("VITASHARP_JIT_FAULTMARKS")]
    public void TheSwitchesOfTheCpuWorkAreInTheLine(string key)
    {
        Assert.Matches($", {key} (on|off|no ARM64 code)(,|$)", MeasureKeys.Line(null));
    }

    /// <summary>A switch that is set is on only with a 1; what unset means is in PhoneDefaultsTests.</summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData(" 1 ", true)]
    public void TheKeysOfTheCpuWorkTakeAOne(string? value, bool on)
    {
        Assert.Equal(on, IdleSavings.AskedFor(value));
    }
}
