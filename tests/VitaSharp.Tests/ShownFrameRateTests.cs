using VitaSharp.Mobile.Core.Performance;

namespace VitaSharp.Tests;

/// <summary>The overlay's number (Mobile.Core ShownFrameRate): the frames over the time that passed, not over the second
/// the timer was asked for.</summary>
public sealed class ShownFrameRateTests
{
    private const long Frequency = 1000; // milliseconds

    [Fact]
    public void AGameAtASteadyRateShowsItWhenTheUpdatesAreLate()
    {
        var rate = new ShownFrameRate();
        rate.Update(0, 0, Frequency);
        foreach (int ms in (int[])[1000, 2300, 3000, 4440, 5000, 6000]) // due each second; some run late
        {
            Assert.Equal(50, rate.Update(ms / 20, ms, Frequency)); // a frame each 20 ms
        }
    }

    [Fact]
    public void ADropOfTheGameStillShows()
    {
        var rate = new ShownFrameRate();
        rate.Update(0, 0, Frequency);
        Assert.Equal(60, rate.Update(60, 1000, Frequency));
        Assert.Equal(25, rate.Update(85, 2000, Frequency));
        Assert.Equal(0, rate.Update(85, 3000, Frequency));
        Assert.Equal(60, rate.Update(145, 4000, Frequency));
    }

    [Fact]
    public void TwoUpdatesAtOnceKeepTheNumberAndLoseNoFrame()
    {
        var rate = new ShownFrameRate();
        rate.Update(0, 0, Frequency);
        Assert.Equal(50, rate.Update(100, 2000, Frequency));
        Assert.Equal(50, rate.Update(100, 2003, Frequency)); // the update that waited behind it
        Assert.Equal(30, rate.Update(130, 3000, Frequency)); // over the whole second since the last number
    }

    [Fact]
    public void TheFirstUpdateShowsNothingAndTheLongestWaitIsForTheLog()
    {
        var rate = new ShownFrameRate();
        Assert.Equal(0, rate.Update(5000, 70_000, Frequency));
        rate.Update(5050, 71_000, Frequency);
        rate.Update(5120, 72_400, Frequency);
        Assert.Equal(1.4, rate.TakeLongest(), 3);
        Assert.Equal(0, rate.TakeLongest());
    }
}
