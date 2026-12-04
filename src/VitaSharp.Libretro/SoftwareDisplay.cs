using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Memory;

namespace VitaSharp.Libretro;

/// <summary>
/// The display engine alone: shows the framebuffers the CPU draws (homebrew, text consoles). It renders no GXM scene and
/// composes neither the shell's overlay nor a placed framebuffer: that is the Vulkan renderer's
/// (docs/notes/libretro.md, the next slices).
/// </summary>
internal sealed class SoftwareDisplay(PictureQueue pictures) : IGpuBackend
{
    private readonly DisplayScanout _scanout = new();

    public int IdleWakeMs => _scanout.Armed ? DisplayScanout.MillisecondsToNextVblank() : 50;

    public void Execute(GpuCommand command)
    {
        if (command is PresentCommand present)
        {
            Show(present.Frame);
        }
    }

    /// <summary>A framebuffer the program changed without another flip is on the panel at the next vblank.</summary>
    public void Idle()
    {
        if (_scanout.Due(VBlank.Count))
        {
            Show(_scanout.Frame);
            Interlocked.Increment(ref DisplayScanout.Frames);
        }
    }

    public void Dispose()
    {
    }

    private void Show(DisplayFrame frame)
    {
        Picture picture = pictures.Drawing;
        int bytes = DisplayScanout.Bytes(frame);
        if (bytes == 0 || !GuestMemory.IsMapped(frame.Address) || !GuestMemory.IsMapped(frame.Address + (uint)bytes - 1))
        {
            // no framebuffer, or the display is off: a black screen
            _scanout.Disarm();
            picture.Resize(Picture.MaxWidth, Picture.MaxHeight).Clear();
        }
        else
        {
            _scanout.Shown(frame, VBlank.Count);
            Span<uint> pixels = picture.Resize(frame.Width, frame.Height);
            Convert(frame, GuestMemory.ReadSpan(frame.Address, bytes), pixels, picture.Width);
        }

        pictures.Publish();
    }

    /// <summary>The framebuffer's pixels as XRGB8888 rows of <paramref name="width"/> pixels.</summary>
    internal static void Convert(DisplayFrame frame, ReadOnlySpan<byte> memory, Span<uint> pixels, int width)
    {
        int rowBytes = (int)frame.Pitch * frame.BytesPerPixel;
        for (int y = 0; y * width < pixels.Length; y++)
        {
            ReadOnlySpan<byte> source = memory.Slice(y * rowBytes, width * frame.BytesPerPixel);
            Span<uint> row = pixels.Slice(y * width, width);
            switch (frame.Format)
            {
                case DisplayPixelFormat.A1B5G5R5:
                    ConvertA1B5G5R5(MemoryMarshal.Cast<byte, ushort>(source), row);
                    break;
                case DisplayPixelFormat.A2B10G10R10:
                    ConvertA2B10G10R10(MemoryMarshal.Cast<byte, uint>(source), row);
                    break;
                default:
                    ConvertA8B8G8R8(MemoryMarshal.Cast<byte, uint>(source), row);
                    break;
            }
        }
    }

    private static void ConvertA8B8G8R8(ReadOnlySpan<uint> source, Span<uint> row)
    {
        for (int x = 0; x < row.Length; x++)
        {
            uint pixel = source[x];
            row[x] = ((pixel & 0xFF) << 16) | (pixel & 0xFF00) | ((pixel >> 16) & 0xFF);
        }
    }

    /// <summary>The top 8 of each component's 10 bits.</summary>
    private static void ConvertA2B10G10R10(ReadOnlySpan<uint> source, Span<uint> row)
    {
        for (int x = 0; x < row.Length; x++)
        {
            uint pixel = source[x];
            row[x] = (((pixel >> 2) & 0xFF) << 16) | (((pixel >> 12) & 0xFF) << 8) | ((pixel >> 22) & 0xFF);
        }
    }

    /// <summary>Each 5-bit component widened as the display does (the top bits repeated).</summary>
    private static void ConvertA1B5G5R5(ReadOnlySpan<ushort> source, Span<uint> row)
    {
        for (int x = 0; x < row.Length; x++)
        {
            uint pixel = source[x];
            row[x] = (Widen(pixel & 0x1F) << 16) | (Widen((pixel >> 5) & 0x1F) << 8) | Widen((pixel >> 10) & 0x1F);
        }
    }

    private static uint Widen(uint fiveBits) => (fiveBits << 3) | (fiveBits >> 2);
}
