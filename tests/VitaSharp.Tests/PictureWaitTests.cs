using System.Diagnostics;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>
/// The libretro core's wait for the picture of the period's flip (<see cref="PictureWait"/>, <see cref="PictureQueue.WaitFor"/>):
/// a picture that comes in time goes out in the same call; without a flip, paused, or after the limit, the call gives the
/// picture it has, as without a wait. The order between the threads is forced (the queue's waiter); a limit of zero is the
/// limit running out, and a long one only ends a test that fails.
/// </summary>
[Collection("guest")]
public sealed class PictureWaitTests : IDisposable
{
    private static readonly TimeSpan s_long = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _limit = PictureWait.Limit;

    public void Dispose()
    {
        PictureWait.Limit = _limit;
    }

    /// <summary>The GPU worker publishes once the frontend's thread waits.</summary>
    private static Task PublishWhenWaited(PictureQueue pictures)
    {
        return Task.Run(() =>
        {
            var hang = Stopwatch.StartNew();
            while (!pictures.HasWaiter)
            {
                Assert.True(hang.Elapsed < s_long, "nobody waited for the picture");
                Thread.Yield();
            }

            pictures.Drawing.Resize(Picture.MaxWidth, Picture.MaxHeight);
            pictures.Publish();
        });
    }

    /// <summary>A queue that published one picture per flip up to flip 10, and the wait that counted them.</summary>
    private static (PictureQueue Pictures, PictureWait Wait, Picture Shown) Steady()
    {
        var pictures = new PictureQueue();
        pictures.Publish();
        Picture shown = pictures.Latest();
        var wait = new PictureWait();
        Assert.Equal(0, wait.Due(10, pictures.Published, paused: false)); // the first call only counts
        return (pictures, wait, shown);
    }

    [Fact]
    public async Task APictureThatComesInTimeGoesOutInTheSameCall()
    {
        PictureWait.Limit = s_long;
        (PictureQueue pictures, PictureWait wait, Picture shown) = Steady();
        Picture coming = pictures.Drawing;
        Task gpu = PublishWhenWaited(pictures);

        Assert.True(wait.Await(pictures, 11, paused: false));
        await gpu;
        Assert.Same(coming, pictures.Latest());
        Assert.NotSame(shown, coming);
        Assert.Equal((1, 0), wait.Take());
    }

    [Fact]
    public void PastTheLimitTheCallGivesThePictureItHas()
    {
        PictureWait.Limit = TimeSpan.Zero;
        (PictureQueue pictures, PictureWait wait, Picture shown) = Steady();

        Assert.False(wait.Await(pictures, 11, paused: false));
        Assert.Same(shown, pictures.Latest());
        Assert.Equal((0, 1), wait.Take());

        // the late picture comes with a later call, and is not waited for again
        pictures.Publish();
        PictureWait.Limit = s_long;
        Assert.Equal(0, wait.Due(11, pictures.Published, paused: false));
        Assert.NotSame(shown, pictures.Latest());
    }

    [Fact]
    public void WithoutAFlipInThePeriodThereIsNoWait()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        Assert.Equal(0, wait.Due(10, pictures.Published, paused: false));
        Assert.Equal(0, wait.Due(10, pictures.Published, paused: false));
    }

    [Fact]
    public void APictureAlreadyThereIsNotWaitedFor()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        pictures.Publish();
        Assert.Equal(0, wait.Due(11, pictures.Published, paused: false));
    }

    [Fact]
    public void APausedGameIsNotWaitedFor()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        Assert.Equal(0, wait.Due(11, pictures.Published, paused: true));
    }

    [Fact]
    public void EachFlipIsWaitedForUntilItsPicture()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        Assert.Equal(2, wait.Due(11, pictures.Published, paused: false));
        pictures.Publish();
        Assert.Equal(4, wait.Due(13, pictures.Published, paused: false)); // two flips in one call (a slower display)
    }

    [Fact]
    public void AfterTheLimitRanOutTwiceInARowTheWaitsRest()
    {
        PictureWait.Limit = TimeSpan.Zero;
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        long flips = 10;
        for (int miss = 0; miss < PictureWait.MissesBeforeRest; miss++)
        {
            Assert.False(wait.Await(pictures, ++flips, paused: false));
        }

        for (int call = 0; call < PictureWait.RestCalls; call++)
        {
            Assert.Equal(0, wait.Due(++flips, pictures.Published, paused: false));
        }

        Assert.NotEqual(0, wait.Due(++flips, pictures.Published, paused: false));
        Assert.Equal((0, PictureWait.MissesBeforeRest), wait.Take());
    }

    [Fact]
    public async Task APictureInTimeEndsTheMissesInARow()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        PictureWait.Limit = TimeSpan.Zero;
        Assert.False(wait.Await(pictures, 11, paused: false));
        PictureWait.Limit = s_long;
        Task gpu = PublishWhenWaited(pictures);
        Assert.True(wait.Await(pictures, 12, paused: false));
        await gpu;
        PictureWait.Limit = TimeSpan.Zero;
        Assert.False(wait.Await(pictures, 13, paused: false));
        Assert.NotEqual(0, wait.Due(14, pictures.Published, paused: false)); // one miss since the hit: no rest
    }

    [Fact]
    public void AStateThatPutsTheFlipsBackCountsAnew()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        Assert.Equal(0, wait.Due(3, pictures.Published, paused: false));
        Assert.Equal(2, wait.Due(4, pictures.Published, paused: false));
    }

    [Fact]
    public void AStateSavedOrLoadedForgetsThePicturesInFlight()
    {
        (PictureQueue pictures, PictureWait wait, _) = Steady();
        Assert.Equal(2, wait.Due(11, pictures.Published, paused: false));
        wait.Forget(500, pictures.Published); // the loaded state's flips, and the renderer that never finishes the old one
        Assert.Equal(0, wait.Due(500, pictures.Published, paused: false));
        Assert.Equal(2, wait.Due(501, pictures.Published, paused: false));
    }

    [Fact]
    public async Task TheGamesEndEndsTheWait()
    {
        PictureWait.Limit = s_long;
        (PictureQueue pictures, PictureWait wait, Picture shown) = Steady();
        var end = Task.Run(() =>
        {
            var hang = Stopwatch.StartNew();
            while (!pictures.HasWaiter)
            {
                Assert.True(hang.Elapsed < s_long, "nobody waited for the picture");
                Thread.Yield();
            }

            pictures.Stop();
        });

        Assert.False(wait.Await(pictures, 11, paused: false));
        await end;
        Assert.Same(shown, pictures.Latest());
        Assert.False(pictures.WaitFor(5, s_long)); // stopped: none waits again
    }
}
