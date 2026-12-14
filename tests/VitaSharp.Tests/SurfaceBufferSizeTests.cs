using System.Text.RegularExpressions;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>VITASHARP_ANDROID_SURFACE_SIZE: the size asked for the game surface's buffers.</summary>
public sealed class SurfaceBufferSizeTests
{
    [Theory]
    [InlineData("game", 2400, 1080, 1209, 544)]
    [InlineData(" Game ", 1920, 1080, 967, 544)]
    [InlineData("half", 2400, 1080, 1200, 540)]
    [InlineData("720", 2400, 1080, 1600, 720)]
    public void TheBuffersKeepTheViewsProportions(string asked, int viewWidth, int viewHeight, int width, int height)
    {
        Assert.True(SurfaceBufferSize.TryChoose(asked, viewWidth, viewHeight, out int w, out int h));
        Assert.Equal((width, height), (w, h));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("big")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1080")]
    [InlineData("2000")]
    public void OtherwiseTheyKeepTheViewsSize(string? asked)
    {
        Assert.False(SurfaceBufferSize.TryChoose(asked, 2400, 1080, out int w, out int h));
        Assert.Equal((2400, 1080), (w, h));
    }

    [Fact]
    public void AViewNoTallerThanTheGamesScreenIsNotScaled()
    {
        Assert.False(SurfaceBufferSize.TryChoose("game", 960, 544, out _, out _));
        Assert.False(SurfaceBufferSize.TryChoose("game", 0, 0, out _, out _));
    }

    /// <summary>The activity's static fields are set before its OnCreate applies config/env.txt: a key read there never
    /// has an effect. FAILS without the fix (the surface size was one).</summary>
    [Fact]
    public void TheGameActivityReadsNoKeyBeforeTheEnvironmentFileIsApplied()
    {
        string source = File.ReadAllText(Path.Combine(TestRepoRoot.Get(), "src", "VitaSharp.Android", "Platforms", "Android", "Game", "GameActivity.cs"));
        Assert.Contains("EnvVars.AndroidSurfaceSize", source, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"static[^;{(]*=[^;]*GetEnvironmentVariable"), source);
    }
}
