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
}
