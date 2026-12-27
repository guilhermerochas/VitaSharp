using VitaSharp.Core.Util;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>The game surface at the size of the Vita's screen and the picture turned by the renderer: both on by default on
/// Android, where they were measured together in matches (26/12/2026), off elsewhere, and config/env.txt still turns each
/// one off.</summary>
public sealed class PhonePresentDefaultsTests
{
    [Theory]
    [InlineData(null, true, 1209, 544)]
    [InlineData("", true, 1209, 544)]
    [InlineData("game", true, 1209, 544)]
    [InlineData("half", true, 1200, 540)]
    [InlineData("view", true, 2400, 1080)]
    [InlineData("0", true, 2400, 1080)]
    [InlineData(null, false, 2400, 1080)]
    [InlineData("", false, 2400, 1080)]
    [InlineData("game", false, 1209, 544)]
    public void TheSurfaceHasTheGamesHeightOnThePhone(string? value, bool phone, int width, int height)
    {
        SurfaceBufferSize.TryChoose(SurfaceBufferSize.Asked(value, phone), 2400, 1080, out int chosenWidth, out int chosenHeight);

        Assert.Equal((width, height), (chosenWidth, chosenHeight));
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("", true, true)]
    [InlineData("1", true, true)]
    [InlineData("0", true, false)]
    [InlineData(null, false, false)]
    [InlineData("", false, false)]
    [InlineData("0", false, false)]
    [InlineData("1", false, true)]
    [InlineData(" 1 ", false, true)]
    public void TheRendererTurnsThePictureOnThePhone(string? value, bool phone, bool expected) =>
        Assert.Equal(expected, VulkanRenderer.PrerotateFrom(value, phone));

    /// <summary>The Android build does not run here: the activity and the renderer read the rules tested above.</summary>
    [Theory]
    [InlineData("VitaSharp.Android/Platforms/Android/Game/GameActivity.cs", "SurfaceBufferSize.Asked(")]
    [InlineData("VitaSharp.Renderer.Vulkan/VulkanRenderer.PresentRotation.cs",
        "_presentPrerotate = PrerotateFrom(Environment.GetEnvironmentVariable(EnvVars.PresentPrerotate), OperatingSystem.IsAndroid())")]
    public void TheAppReadsTheTestedRules(string file, string call)
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", file));

        Assert.Contains(call, source, StringComparison.Ordinal);
    }
}
