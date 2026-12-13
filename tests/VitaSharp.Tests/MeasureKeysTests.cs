using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>The measurement build's key line names every key with the state the program runs with.</summary>
public sealed class MeasureKeysTests
{
    [Fact]
    public void EveryKeyIsNamedWithItsOwnState()
    {
        Assert.Equal("PERF measure keys: VITASHARP_JIT_SRA on, VITASHARP_JIT_NFLAGS off, VITASHARP_GXM_INDEX_SCAN on, "
            + "VITASHARP_UB_REUSE off, VITASHARP_GPU_PREFETCH on, VITASHARP_GXM_GUEST_BINDINGS off, "
            + "VITASHARP_GXM_HELD_PAGES on, VITASHARP_JIT_VFP64 off", MeasureKeys.Format(true, false, true, false, true, false, true, false));
        Assert.Equal("PERF measure keys: VITASHARP_JIT_SRA off, VITASHARP_JIT_NFLAGS on, VITASHARP_GXM_INDEX_SCAN off, "
            + "VITASHARP_UB_REUSE on, VITASHARP_GPU_PREFETCH off, VITASHARP_GXM_GUEST_BINDINGS on, "
            + "VITASHARP_GXM_HELD_PAGES off, VITASHARP_JIT_VFP64 on", MeasureKeys.Format(false, true, false, true, false, true, false, true));
        Assert.Contains("VITASHARP_JIT_SRA no ARM64 code, VITASHARP_JIT_NFLAGS no ARM64 code", MeasureKeys.Format(null, null, false, false, false, false, false, null));
    }
}
