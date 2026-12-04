using System.Globalization;
using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A picture in memory: its address, the pixels from one line to the next and the pixel format.</summary>
internal readonly record struct CompatFrameBuffer(uint Address, uint Stride, uint Format);

/// <summary>The compat kernel's picture: the scan-out channel of the PSP-side hardware reads it.</summary>
public sealed partial class CompatKernel
{
    internal const uint ScreenWidth = 480;

    /// <summary>What the scan-out channel reads.</summary>
    private CompatFrameBuffer _scannedFrameBuffer;

    /// <summary>The picture the screen shows, as the title asks for it.</summary>
    internal CompatFrameBuffer ShownFrameBuffer { get; private set; }

    /// <summary>The picture from the next vertical blank on.</summary>
    internal CompatFrameBuffer NextFrameBuffer { get; private set; }

    /// <summary>A picture is still to go to the screen.</summary>
    private bool PictureWaits => _scannedFrameBuffer != NextFrameBuffer;

    /// <summary>The address waits for the vertical blank unless it is wanted at once; a new stride or format counts for the
    /// shown picture from now on, though the scan-out channel gets it with the address.</summary>
    internal void SetFrameBuffer(CompatFrameBuffer picture, bool atOnce)
    {
        lock (_tablesLock)
        {
            NextFrameBuffer = picture;
            ShownFrameBuffer = picture with { Address = ShownFrameBuffer.Address };
        }

        if (atOnce)
        {
            ApplyFrameBuffer();
        }
    }

    private void ApplyFrameBuffer()
    {
        if (!PictureWaits)
        {
            return;
        }

        lock (_tablesLock)
        {
            ShownFrameBuffer = NextFrameBuffer;
            _scannedFrameBuffer = NextFrameBuffer;
        }

        PspLcdc scanOut = _hardware.Lcdc!;
        scanOut.Write32(0x00, ShownFrameBuffer.Address);
        scanOut.Write32(0x04, ShownFrameBuffer.Format);
        scanOut.Write32(0x08, ScreenWidth);
        scanOut.Write32(0x0C, ShownFrameBuffer.Stride);
        scanOut.Write32(0x10, ShownFrameBuffer.Address != 0 ? PspLcdc.ScanOutEnabled : 0);
    }

    private void AddPictureLine(List<string> lines)
    {
        lock (_tablesLock)
        {
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"compat kernel: framebuffer 0x{_scannedFrameBuffer.Address:X8}, format {_scannedFrameBuffer.Format}, stride {_scannedFrameBuffer.Stride}, next 0x{NextFrameBuffer.Address:X8}, format {NextFrameBuffer.Format}, stride {NextFrameBuffer.Stride}"));
        }
    }
}
