using System.Runtime.InteropServices;

namespace VitaSharp.Libretro;

/// <summary>A picture in XRGB8888, its rows back to back; starts as a black screen.</summary>
internal sealed unsafe class Picture
{
    public const int MaxWidth = 960, MaxHeight = 544;

    private readonly uint[] _pixels = GC.AllocateArray<uint>(MaxWidth * MaxHeight, pinned: true);

    public int Width { get; private set; } = MaxWidth;

    public int Height { get; private set; } = MaxHeight;

    /// <summary>The first pixel, valid while the picture is referenced (the array never moves).</summary>
    public uint* Pixels => (uint*)Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);

    /// <summary>Gives the picture a size (at most the screen's) and returns its pixels to fill.</summary>
    public Span<uint> Resize(uint width, uint height)
    {
        Width = (int)Math.Clamp(width, 1u, MaxWidth);
        Height = (int)Math.Clamp(height, 1u, MaxHeight);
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

    /// <summary>The picture the GPU worker draws next.</summary>
    public Picture Drawing { get; private set; } = new();

    /// <summary>GPU worker: <see cref="Drawing"/> is complete.</summary>
    public void Publish()
    {
        lock (_lock)
        {
            (Drawing, _newest) = (_newest, Drawing);
            _unseen = true;
        }
    }

    /// <summary>GPU worker: a whole XRGB8888 picture, its rows back to back; what is past the screen's size is cut
    /// off.</summary>
    public void Publish(ReadOnlySpan<uint> pixels, int width, int height)
    {
        Picture picture = Drawing;
        Span<uint> shown = picture.Resize((uint)width, (uint)height);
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
                _unseen = false;
            }

            return _shown;
        }
    }
}
