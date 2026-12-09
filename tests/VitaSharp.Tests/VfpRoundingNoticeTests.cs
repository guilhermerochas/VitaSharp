using VitaSharp.Core.Capture;
using VitaSharp.Core.Memory;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// Guest code that selects a rounding mode with VMSR, divides and puts its own mode back, through the dispatcher on each
/// CPU backend (interpreted first, then compiled): the mode holds for the operation after the VMSR and not after it is
/// put back. F8: the log and the capture say once which title took the VFP out of round to nearest, and where; a title
/// that never does has no line. Each instruction form on its own: VfpRoundingModeTests.
/// </summary>
[Collection("guest")]
public sealed class VfpRoundingNoticeTests(GuestMemoryFixture fixture)
{
    private const uint Vita = 0x0300_0000;
    private const uint One = 0x3F80_0000;
    private const uint Three = 0x4040_0000;

    public static TheoryData<string> Backends => new() { "interp", "il", "native" };

    /// <summary>f(fpscr, a, b): s2 = a / b under the FPSCR, the caller's FPSCR put back; returns s2.</summary>
    private static uint Divide(HleHarness harness)
    {
        uint[] code =
        [
            0xEEF1CA10, // vmrs r12, fpscr
            0xEE001A10, // vmov s0, r1
            0xEE002A90, // vmov s1, r2
            0xEEE10A10, // vmsr fpscr, r0
            0xEE801A20, // vdiv.f32 s2, s0, s1
            0xEE110A10, // vmov r0, s2
            0xEEE1CA10, // vmsr fpscr, r12
            0xE12FFF1E, // bx lr
        ];
        uint at = harness.Alloc((uint)(4 * code.Length + 16));
        for (int i = 0; i < code.Length; i++)
        {
            GuestMemory.W32(at + (uint)(4 * i), code[i]);
        }

        return at;
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public void TheModeOfVmsrRoundsTheOperationAfterItAndTheCaptureSaysWhoChangedIt(string backend)
    {
        using var harness = new HleHarness(fixture, "vfpround", cpuBackend: backend);
        uint divide = Divide(harness);
        harness.OnGuest(thread =>
        {
            for (int round = 0; round < 40; round++) // interpreted first, then compiled
            {
                Assert.Equal(0x3EAAAAABu, thread.CallGuest(divide, Vita, One, Three));
                Assert.Equal(0x3EAAAAABu, thread.CallGuest(divide, Vita | (1u << 22), One, Three));
                Assert.Equal(0x3EAAAAAAu, thread.CallGuest(divide, Vita | (2u << 22), One, Three));
                Assert.Equal(0x3EAAAAAAu, thread.CallGuest(divide, Vita | (3u << 22), One, Three));
            }
        });
        string line = Assert.IsType<string>(harness.Emu.Vita.RoundingMode.Line);
        Assert.StartsWith("vfp rounding: ", line, StringComparison.Ordinal);
        Assert.Contains("toward +infinity", line, StringComparison.Ordinal); // the first change only
        Assert.Contains(harness.Emu.Describe(), line, StringComparison.Ordinal);
        Assert.Single(CaptureContext.Describe(harness.Emu, "stop").Split('\n'), text => text.StartsWith("vfp rounding:", StringComparison.Ordinal));
    }

    [Fact]
    public void ATitleThatKeepsRoundToNearestHasNoLine()
    {
        using var harness = new HleHarness(fixture, "vfpnearest");
        uint divide = Divide(harness);
        harness.OnGuest(thread => Assert.Equal(0x3EAAAAABu, thread.CallGuest(divide, Vita, One, Three)));
        Assert.Null(harness.Emu.Vita.RoundingMode.Line);
        Assert.DoesNotContain(CaptureContext.Describe(harness.Emu, "stop").Split('\n'), text => text.StartsWith("vfp rounding:", StringComparison.Ordinal));
    }
}
