using Xunit;

namespace VitaSharp.Tests.GameScenarios;

/// <summary>
/// Game scenario (catalogue: .claude/banco-jogos/cenarios.md, "Zero Time Dilemma"; knowledge 14-contratos-renderer,
/// the near plane / depth clamp row): Zero Time Dilemma (PCSE00781) draws its rooms with a GL-style logarithmic depth
/// (vertex z = w*(2*ld - 1), -w &lt; z &lt; 0 near the camera) and the real depth from DEPTHF. Since 580f464b (the
/// Spider-Man near clip) its 3D scenes were black; a47d80106 lets a program that writes its own depth clamp instead of
/// clip. The scene is the renderer's own (<see cref="RendererNearPlaneTests"/>: every case of the near and far planes
/// with and without DEPTHF on the software Vulkan device), run here so the scenario stage keeps it; its neighbour
/// <see cref="NearPlaneClipTests"/> keeps Spider-Man's quad at the eye clipped.
/// </summary>
[Collection("guest")]
public sealed class DepthWritingProgramIsNotClippedTests(GuestMemoryFixture fixture)
{
    /// <summary>A DEPTHF program in front of the near plane (-w &lt; z &lt; 0) is drawn; a program without DEPTHF there,
    /// the far plane and the space behind the eye stay clipped. Desktop and the fragment-discard far plane.</summary>
    [SoftwareVulkanTheory]
    [InlineData("-TileBased")]
    [InlineData("+FarPlaneDiscard")]
    public void ZeroTimeDilemmasDepthWritingRoomsInFrontOfTheNearPlaneAreDrawn(string gpuQuirks)
    {
        new RendererNearPlaneTests(fixture).OnlyProgramsThatWriteTheirDepthDrawInFrontOfTheNearPlane(gpuQuirks);
    }
}
