using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>A picture in XRGB8888, its rows back to back; starts as a black screen.</summary>
internal sealed unsafe class Picture
{
    /// <summary>The Vita's screen.</summary>
    public const int MaxWidth = 960, MaxHeight = 544;

    /// <summary>The largest internal resolution, times the screen's.</summary>
    public const int MaxScale = 4;

    private uint[] _pixels = GC.AllocateArray<uint>(MaxWidth * MaxHeight, pinned: true);

    /// <summary>The pixels before the picture grew: the frontend may still look at the picture it was given last.</summary>
    private uint[]? _outgrown;

    public int Width { get; private set; } = MaxWidth;

    public int Height { get; private set; } = MaxHeight;

    /// <summary>Counts the times it was drawn: the same number is the same image.</summary>
    public int Version { get; private set; }

    /// <summary>The first pixel, valid while the picture is referenced (the array never moves).</summary>
    public uint* Pixels => (uint*)Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);

    /// <summary>Gives the picture a size (at most <paramref name="scale"/> times the screen's) and returns its pixels to
    /// fill.</summary>
    public Span<uint> Resize(uint width, uint height, int scale = 1)
    {
        Version++;
        Width = (int)Math.Clamp(width, 1u, (uint)(MaxWidth * scale));
        Height = (int)Math.Clamp(height, 1u, (uint)(MaxHeight * scale));
        if (Width * Height > _pixels.Length)
        {
            _outgrown = _pixels;
            _pixels = GC.AllocateUninitializedArray<uint>(Width * Height, pinned: true);
        }

        return _pixels.AsSpan(0, Width * Height);
    }
}

/// <summary>
/// The newest picture on its way from the GPU worker to the frontend's thread. Three pictures take turns (being drawn,
/// newest, being shown), so neither side waits for the other and nothing is allocated per frame.
/// </summary>
internal sealed class PictureQueue
{
    private readonly object _lock = new();
    private Picture _newest = new();
    private Picture _shown = new();
    private bool _unseen;
    private DelayMeter _delay;
    private long _published;
    private bool _stopped;
    private int _waiters;

    /// <summary>Called on the GPU worker before a picture is published (tests hold the worker there).</summary>
    internal static Action<PictureQueue>? PublishingForTest { get; set; }

    /// <summary>The pictures published so far.</summary>
    public long Published
    {
        get
        {
            lock (_lock)
            {
                return _published;
            }
        }
    }

    /// <summary>The frontend's thread waits in <see cref="WaitFor"/> (tests).</summary>
    internal bool HasWaiter
    {
        get
        {
            lock (_lock)
            {
                return _waiters > 0;
            }
        }
    }

    /// <summary>A published picture the frontend has not taken yet (tests).</summary>
    internal bool HasUnseen
    {
        get
        {
            lock (_lock)
            {
                return _unseen;
            }
        }
    }

    /// <summary>The mean time a picture waited for the frontend, since the last call (ms).</summary>
    public double TakeDelay()
    {
        lock (_lock)
        {
            return _delay.Take();
        }
    }

    /// <summary>The picture the GPU worker draws next.</summary>
    public Picture Drawing { get; private set; } = new();

    /// <summary>GPU worker: <see cref="Drawing"/> is complete.</summary>
    public void Publish()
    {
        PublishingForTest?.Invoke(this);
        lock (_lock)
        {
            (Drawing, _newest) = (_newest, Drawing);
            _delay.Start();
            _unseen = true;
            _published++;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>Frontend's thread: waits until <paramref name="count"/> pictures were published, at most <paramref name="limit"/>.
    /// False: not in time, or the game ended (<see cref="Stop"/>). The queue's lock is the only one held, and it is let go
    /// while waiting.</summary>
    public bool WaitFor(long count, TimeSpan limit)
    {
        long deadline = Stopwatch.GetTimestamp() + (long)(limit.TotalSeconds * Stopwatch.Frequency);
        lock (_lock)
        {
            _waiters++;
            try
            {
                while (_published < count && !_stopped)
                {
                    long left = deadline - Stopwatch.GetTimestamp();
                    if (left <= 0)
                    {
                        return false;
                    }

                    Monitor.Wait(_lock, TimeSpan.FromSeconds(Math.Min((double)left / Stopwatch.Frequency, int.MaxValue / 1000.0)));
                }

                return _published >= count;
            }
            finally
            {
                _waiters--;
            }
        }
    }

    /// <summary>The game ended: no picture is waited for any more.</summary>
    public void Stop()
    {
        lock (_lock)
        {
            _stopped = true;
            Monitor.PulseAll(_lock);
        }
    }

    /// <summary>GPU worker: a whole XRGB8888 picture, its rows back to back; what is past the largest size the frontend was
    /// told (<see cref="RetroCore.AvInfo"/>) is cut off.</summary>
    public void Publish(ReadOnlySpan<uint> pixels, int width, int height)
    {
        Picture picture = Drawing;
        Span<uint> shown = picture.Resize((uint)width, (uint)height, RetroCore.LargestResolution);
        for (int y = 0; y < picture.Height; y++)
        {
            pixels.Slice(y * width, picture.Width).CopyTo(shown[(y * picture.Width)..]);
        }

        Publish();
    }

    /// <summary>Frontend's thread: the newest picture (the last one again when there is no new one); it stays as it is
    /// until the next call.</summary>
    public Picture Latest()
    {
        lock (_lock)
        {
            if (_unseen)
            {
                (_shown, _newest) = (_newest, _shown);
                _delay.End();
                _unseen = false;
            }

            return _shown;
        }
    }
}
