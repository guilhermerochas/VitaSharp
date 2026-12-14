using VitaSharp.Mobile.Core.Settings;
using VitaSharp.Renderer.Vulkan;

namespace VitaSharp.Tests;

/// <summary>VITASHARP_MEASURE_RES_SCALE (<see cref="MeasuredResScale"/>): over the game's saved scale, never saved itself.</summary>
public sealed class MeasuredResScaleTests
{
    /// <summary>Neighbours: passes with the rule as it was inside the Android session.</summary>
    [Theory]
    [InlineData("0.5", 2f, 0.5f)]
    [InlineData(" 0.75 ", 0f, 0.75f)]
    [InlineData("1", 2f, 1f)] // native asked for, over the game's 2x
    [InlineData("4", 0.5f, 4f)]
    [InlineData(null, 2f, 2f)]
    [InlineData("", 0.5f, 0.5f)]
    [InlineData(" ", 0f, 0f)]
    [InlineData("half", 2f, 2f)]
    [InlineData("0,5", 2f, 2f)]
    public void TheKeyWinsOverTheSavedScaleAndWithoutItTheSavedOneStays(string? measured, float saved, float expected)
    {
        Assert.Equal(expected, MeasuredResScale.Resolve(measured, saved));
    }

    /// <summary>Fails without the fix: a number the renderer has no scale for replaced the game's 2x by native.</summary>
    [Theory]
    [InlineData("8")]
    [InlineData("1.5")]
    [InlineData("0.1")]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public void ANumberThatIsNoScaleLeavesTheSavedOne(string measured)
    {
        Assert.Equal(2f, MeasuredResScale.Resolve(measured, 2f));
    }

    /// <summary>Neighbour: what the rule lets through is what the renderer then draws at.</summary>
    [Theory]
    [InlineData("0.25")]
    [InlineData("0.6")]
    [InlineData("1")]
    [InlineData("2")]
    [InlineData("3")]
    [InlineData("4")]
    public void TheRendererDrawsAtTheScaleTheRuleGives(string measured)
    {
        Assert.Equal(VulkanRenderer.ParseResScale(measured), MeasuredResScale.Resolve(measured, 0f));
    }

    /// <summary>Neighbour: a later choice in the menu starts from the measured scale, wins over it and is the only one saved.</summary>
    [Fact]
    public async Task AChoiceInTheMenuWinsOverTheKeyAndOnlyItIsSaved()
    {
        var options = new VulkanRendererOptions { ResScale = MeasuredResScale.Resolve("0.5", 2f) };
        var saved = new List<string>();
        var live = new LiveResScale(SettingsChoices.ResScaleOf(options.ResScale), (_, to) =>
        {
            options.ResScale = to.Length > 0 ? float.Parse(to, System.Globalization.CultureInfo.InvariantCulture) : 1;
            return null;
        }, saved.Add, _ => Assert.Fail("refused"));
        Assert.Equal("0.5", live.Value);
        Assert.Empty(saved);

        await live.Set("3");
        Assert.Equal(3f, options.ResScale);
        Assert.Equal(["3"], saved);
        Assert.Equal(0.5f, MeasuredResScale.Resolve("0.5", 3f)); // the next session measures again
    }
}
