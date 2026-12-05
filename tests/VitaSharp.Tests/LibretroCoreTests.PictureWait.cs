using System.Diagnostics;
using VitaSharp.Libretro;

namespace VitaSharp.Tests;

/// <summary>retro_run waits a moment for the picture of the period's flip (<see cref="PictureWait"/>): a picture that the GPU
/// worker finishes while the call waits goes out in that very call, not one call later.</summary>
public sealed unsafe partial class LibretroCoreTests
{
    /// <summary>The pixels the frontend got last (0: the call repeated the picture it has).</summary>
    private static nint s_lastPixels;

    [Fact]
    public void APictureFinishedWhileRetroRunWaitsGoesOutInThatCall()
    {
        string eboot = InstallTitle();
        Call("retro_init");
        Assert.True(LoadGame(eboot), string.Join('\n', s_log));
        TimeSpan limit = PictureWait.Limit;
        nint heldPixels = 0;
        int released = 0; // 1: by the frontend's wait, 2: the hold gave up
        try
        {
            // the limit only ends a test that fails: the result never depends on the host's clock
            PictureWait.Limit = TimeSpan.FromSeconds(30);
            RunUntil(SyntheticTitle.Idle);

            // the GPU worker is held with the next picture until the frontend's thread waits for it
            int armed = 1;
            PictureQueue.PublishingForTest = queue =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 0)
                {
                    return;
                }

                Volatile.Write(ref heldPixels, (nint)queue.Drawing.Pixels);
                var hold = Stopwatch.StartNew();
                while (!queue.HasWaiter && hold.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Thread.Yield();
                }

                Volatile.Write(ref released, queue.HasWaiter ? 1 : 2);
            };

            // the pictures the frontend got before the call that waits, and in it
            nint sentBefore = s_lastPixels;
            nint sentLast = s_lastPixels;
            var hang = Stopwatch.StartNew();
            do
            {
                if (s_lastPixels != 0)
                {
                    sentBefore = s_lastPixels;
                }

                Call("retro_run");
                sentLast = s_lastPixels;
                Assert.True(hang.Elapsed < TimeSpan.FromMinutes(1), string.Join('\n', s_log));
            }
            while (Volatile.Read(ref released) == 0);

            Assert.Equal(1, released); // without the wait no call waits, and the picture goes out a call later
            Assert.NotEqual(0, heldPixels);

            // a new picture in that very call: the one held, or a newer one when the guest flipped again before the call took
            // it; never the one before, nor a repeat (null)
            Assert.NotEqual(0, sentLast);
            Assert.NotEqual(sentBefore, sentLast);
        }
        finally
        {
            PictureQueue.PublishingForTest = null;
            PictureWait.Limit = limit;
            Call("retro_unload_game");
        }
    }
}
