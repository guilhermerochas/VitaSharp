using VitaSharp.Core.Hle.Audio;

namespace VitaSharp.Tests;

/// <summary>The log's "stuck on its ring": a streamed voice whose ring the game no longer refills.</summary>
public sealed class NgsRingLapsTests
{
    private static bool Lap(NgsRingLaps laps, uint hash, int good, int bad)
    {
        laps.Good += good;
        laps.Bad += bad;
        return laps.Lap(hash);
    }

    [Fact]
    public void TheSameBytesWithInvalidSuperframesAreAStuckVoiceSaidOnce()
    {
        var laps = new NgsRingLaps();
        Assert.False(Lap(laps, 1, 560, 0));
        Assert.False(Lap(laps, 2, 200, 360)); // refilled meanwhile, with the padding after a clip's end
        Assert.True(Lap(laps, 2, 200, 360));
        Assert.Equal((1, 200, 360), (laps.Stuck, laps.LastGood, laps.LastBad));
        Assert.False(Lap(laps, 2, 200, 360));
        Assert.Equal(2, laps.Stuck);
        Assert.False(Lap(laps, 3, 560, 0));
        Assert.Equal(0, laps.Stuck);
        Assert.False(Lap(laps, 4, 200, 360));
        Assert.True(Lap(laps, 4, 200, 360)); // stuck again: said again
    }

    /// <summary>The time said is that of the first invalid superframe of the bytes that then stayed: not of a lap
    /// refilled since, nor of the laps that repeated them.</summary>
    [Fact]
    public void TheFirstInvalidSuperframeOfTheStuckBytesHasItsTime()
    {
        var start = new DateTime(2026, 1, 1, 12, 0, 0);
        var laps = new NgsRingLaps();
        for (int lap = 0; lap < 4; lap++)
        {
            laps.Good = 3;
            laps.NoteBad(start.AddSeconds(10 * lap));
            laps.NoteBad(start.AddSeconds((10 * lap) + 1));
            Assert.Equal(2, laps.Bad);
            Assert.Equal(lap == 2, laps.Lap(lap == 0 ? 1u : 2u));
            Assert.Equal(start.AddSeconds(lap == 0 ? 0 : 10), laps.FirstBad);
        }
    }

    /// <summary>A sound looped on purpose repeats its bytes, and all of them decode.</summary>
    [Fact]
    public void ALoopedSoundIsNotStuck()
    {
        var laps = new NgsRingLaps();
        for (int i = 0; i < 5; i++)
        {
            Assert.False(Lap(laps, 7, 100, 0));
        }

        Assert.Equal(0, laps.Stuck);
    }

    /// <summary>A ring of zeros the game plays before its first clip: nothing in it decodes.</summary>
    [Fact]
    public void ASilentRingIsNotStuck()
    {
        var laps = new NgsRingLaps();
        for (int i = 0; i < 5; i++)
        {
            Assert.False(Lap(laps, 7, 0, 100));
        }

        Assert.Equal(0, laps.Stuck);
    }

    [Fact]
    public void APlayFromTheStartForgetsTheLapsBefore()
    {
        var laps = new NgsRingLaps();
        Lap(laps, 7, 1, 1);
        laps.Reset();
        Assert.False(Lap(laps, 7, 1, 1));
    }
}
