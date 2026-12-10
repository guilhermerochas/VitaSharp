using Xunit;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "CoD Black Ops Declassified"): the bullet-hole decals'
/// fragment program (fs 0FB56AA17769C0EA) is declared U32x2 and created with FLOAT2 on the F16F16F16F16 G-buffer, so its
/// two output words are stored as the surface's four halves unconverted; it reads the pixel back for programmable
/// blending. Through the float copy of the surface the halves that its packed bytes form as NaNs (alpha 0xFF) were
/// canonicalised and the low byte lost: the decals showed as blue-purple squares (09c87e9bf: the single-sampled copy
/// is the surface's 16-bit unsigned view, packed two halves per word). The generator's side is
/// <see cref="NativeColorOutputTests.FetchedU32WordsOnHalfSurfaceAreReadThroughAnIntegerImage"/>; the pixels come from
/// <see cref="RendererFetchRoundTripTests"/> (whose half4 pairs on the same surface are a different, still open path).
/// </summary>
[Collection("guest")]
public sealed class HalfSurfaceRawWordsFetchTests(GuestMemoryFixture fixture)
{
    /// <summary>The decal program reads the copy through an unsigned-integer image and packs the halves into its
    /// register words unchanged (GLSL: runs on every machine).</summary>
    [Fact]
    public void CallOfDutysDecalProgramReadsTheGBufferAsRawWords()
    {
        new NativeColorOutputTests().FetchedU32WordsOnHalfSurfaceAreReadThroughAnIntegerImage(0x01000000u, 2);
    }

    /// <summary>In pixels, on the fetch pass's copy (rasterization-order access masked): the U32x2 identity program
    /// leaves every bit of the F16F16F16F16 surface as it was, NaN halves and packed bytes included.</summary>
    [SoftwareVulkanFact]
    public void CallOfDutysDecalWordsKeepTheirBitsThroughTheFetchCopy()
    {
        List<string> failures = new RendererFetchRoundTripTests(fixture).SingleSampledFailures("-RasterizationOrderColor", [RendererFetchRoundTripTests.s_callOfDutyWordsPair]);

        Assert.True(failures.Count == 0, string.Join(" | ", failures));
    }
}
