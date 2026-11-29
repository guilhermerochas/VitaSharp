using VitaSharp.Core.Media;

namespace VitaSharp.Tests;

/// <summary>
/// SceAvPlayer's picture and sample buffers are reused: the decoder thread rents them, the guest's GetVideoData /
/// GetAudioData copy them out and give them back. The decoder fills its queue in bursts (up to 12 pictures) after the
/// guest took several, so the free list must hold a queue's worth: capped at 4, the buffers given back between two
/// bursts were dropped and allocated again (Killzone: Mercenary's in-game video screens, ~7 KB per presented frame in
/// gameplay, 29/11/2026). A seek (jump, loop) hands the queued buffers back instead of dropping them.
/// </summary>
public sealed class MediaPlayerBufferTests
{
    private const int PictureBytes = 64 * 64 * 3 / 2;

    /// <summary>A player whose decoder thread is the test: it decodes (rents and queues) pictures on demand.</summary>
    private sealed class BurstPlayer : MediaPlayerBase
    {
        private long _nextUs;

        public BurstPlayer()
        {
            Width = 64;
            Height = 64;
            FrameRate = 30;
        }

        public override bool HasVideo => true;
        public override bool HasAudio => true;

        public int Queued
        {
            get
            {
                lock (SyncRoot)
                {
                    return VideoQueue.Count;
                }
            }
        }

        /// <summary>The decoder's burst: as many pictures as the queue has room for.</summary>
        public void DecodeBurst()
        {
            while (Queued < MaxVideoFrames)
            {
                Enqueue(new VideoFrame(RentBuffer(FreeNv12, PictureBytes), 64, 64, _nextUs));
                _nextUs += 33_333;
            }
        }

        public void DecodeOne()
        {
            Enqueue(new VideoFrame(RentBuffer(FreeNv12, PictureBytes), 64, 64, _nextUs));
            _nextUs += 33_333;
        }

        public void DecodeAudio(int chunks)
        {
            for (int i = 0; i < chunks; i++)
            {
                Enqueue(new AudioChunk(RentBuffer(FreeSamples, 1024), 2, 48000, _nextUs + i * 10_000));
            }
        }

        /// <summary>The decoder thread acting on a seek.</summary>
        public void TakeSeek()
        {
            lock (SyncRoot)
            {
                SeekRequestUs = -1;
                JumpTargetUs = -1;
            }
        }

        public override void Dispose()
        {
        }
    }

    [Fact]
    public void BuffersGivenBackBetweenTwoBurstsAreReused()
    {
        using var player = new BurstPlayer();
        player.DecodeBurst();
        long created = player.BufferBytesCreated;
        Assert.Equal(12L * PictureBytes, created);
        for (int round = 0; round < 5; round++)
        {
            // the guest takes the whole queue (a slow frame, or several GetVideoData calls), then the decoder refills it
            while (player.TakeNextVideo(long.MaxValue) is { } frame)
            {
                player.Recycle(frame);
            }

            player.DecodeBurst();
        }

        Assert.Equal(created, player.BufferBytesCreated);
    }

    [Fact]
    public void ASeekHandsTheQueuedBuffersBack()
    {
        using var player = new BurstPlayer();
        player.DecodeBurst();
        player.DecodeAudio(40);
        long created = player.BufferBytesCreated;
        player.Seek(0);
        player.TakeSeek();
        player.DecodeBurst();
        player.DecodeAudio(40);
        Assert.Equal(created, player.BufferBytesCreated);
    }

    [Fact]
    public void APictureDecodedBeforeASeekIsActedOnGoesBack()
    {
        using var player = new BurstPlayer();
        player.DecodeBurst();
        long created = player.BufferBytesCreated;
        while (player.TakeNextVideo(long.MaxValue) is { } frame)
        {
            player.Recycle(frame);
        }

        // the seek is pending (the decoder thread has not acted on it): what it delivers meanwhile is never shown
        player.Seek(0);
        for (int i = 0; i < 12; i++)
        {
            player.DecodeOne();
        }

        Assert.Equal(0, player.Queued);
        player.TakeSeek();
        player.DecodeBurst();
        Assert.Equal(created, player.BufferBytesCreated);
    }
}
