using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A picture in memory: its address, the pixels from one line to the next and the pixel format.</summary>
internal readonly record struct CompatFrameBuffer(uint Address, uint Stride, uint Format);

/// <summary>The compat kernel's picture: the scan-out channel of the PSP-side hardware reads it.</summary>
public sealed partial class CompatKernel
{
    internal const uint ScreenWidth = 480;

    /// <summary>The picture the screen shows.</summary>
    internal CompatFrameBuffer ShownFrameBuffer { get; private set; }

    /// <summary>The picture from the next vertical blank on.</summary>
    internal CompatFrameBuffer NextFrameBuffer { get; private set; }

    internal void SetFrameBuffer(CompatFrameBuffer picture, bool atOnce)
    {
        NextFrameBuffer = picture;
        if (atOnce)
        {
            ApplyFrameBuffer();
        }
    }

    private void ApplyFrameBuffer()
    {
        if (ShownFrameBuffer == NextFrameBuffer)
        {
            return;
        }

        ShownFrameBuffer = NextFrameBuffer;
        PspLcdc scanOut = _hardware.Lcdc!;
        scanOut.Write32(0x00, ShownFrameBuffer.Address);
        scanOut.Write32(0x04, ShownFrameBuffer.Format);
        scanOut.Write32(0x08, ScreenWidth);
        scanOut.Write32(0x0C, ShownFrameBuffer.Stride);
        scanOut.Write32(0x10, ShownFrameBuffer.Address != 0 ? PspLcdc.ScanOutEnabled : 0);
    }
}
