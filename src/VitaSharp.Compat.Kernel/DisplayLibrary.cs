using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>sceDisplay: the vertical blank and the picture's framebuffer. Contracts from the open PSPSDK's headers and
/// PPSSPP's measured notes (studied for behaviour only).</summary>
internal static class DisplayLibrary
{
    private const string Name = "sceDisplay";
    private const uint Height = 272;
    private const uint Lines = (uint)PspDisplayController.LinesPerFrame;

    /// <summary>The lines the vertical blank takes, and the ones of the synchronizing signal in it (about 600 and 730 us after
    /// its start on a PSP).</summary>
    private const uint VblankLines = 13;
    private const uint FirstVsyncLine = 10;
    private const float FramesPerSecond = PspDisplayController.PixelClockMhz * 1_000_000f / (PspDisplayController.PixelsPerLine * PspDisplayController.LinesPerFrame);
    private const uint AtOnce = 0;
    private const uint AtNextFrame = 1;
    private const uint FormatCount = 4;
    private const uint VideoStart = 0x04000000;
    private const uint VideoEnd = 0x04800000;
    private const uint SpaceMask = 0x1FFFFFFF;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceDisplayWaitVblank", kernel => WaitVblank(kernel, callbacks: false));
        linker.AddHandler(Name, "sceDisplayWaitVblankCB", kernel => WaitVblank(kernel, callbacks: true));
        linker.AddHandler(Name, "sceDisplayWaitVblankStart", kernel => kernel.WaitForVblank(1, callbacks: false));
        linker.AddHandler(Name, "sceDisplayWaitVblankStartCB", kernel => kernel.WaitForVblank(1, callbacks: true));
        linker.AddHandler(Name, "sceDisplayWaitVblankStartMulti", kernel => WaitSeveral(kernel, callbacks: false));
        linker.AddHandler(Name, "sceDisplayWaitVblankStartMultiCB", kernel => WaitSeveral(kernel, callbacks: true));
        linker.AddHandler(Name, "sceDisplayGetVcount", GetVcount);
        linker.AddHandler(Name, "sceDisplayIsVblank", kernel => IsVblank(kernel) ? 1u : 0u);
        linker.AddHandler(Name, "sceDisplayIsVsync", kernel => GetHcount(kernel) is >= FirstVsyncLine and < VblankLines ? 1u : 0u);
        linker.AddHandler(Name, "sceDisplayGetFramePerSec", kernel => kernel.FloatResult(FramesPerSecond));
        linker.AddHandler(Name, "sceDisplayGetCurrentHcount", GetHcount);
        linker.AddHandler(Name, "sceDisplayGetAccumulatedHcount", kernel => GetHcount(kernel) + ((uint)kernel.Vblanks * Lines));
        linker.AddHandler(Name, "sceDisplayIsForeground", kernel => kernel.ShownFrameBuffer.Address != 0 ? 1u : 0u);
        linker.AddHandler(Name, "sceDisplaySetMode", SetMode);
        linker.AddHandler(Name, "sceDisplayGetMode", GetMode);
        linker.AddHandler(Name, "sceDisplaySetFrameBuf", SetFrameBuffer);
        linker.AddHandler(Name, "sceDisplayGetFrameBuf", GetFrameBuffer);
    }

    /// <summary>1, without a wait, inside the vertical blank.</summary>
    private static uint WaitVblank(CompatKernel kernel, bool callbacks)
    {
        return IsVblank(kernel) ? 1 : kernel.WaitForVblank(1, callbacks);
    }

    /// <summary>(vertical blanks)</summary>
    private static uint WaitSeveral(CompatKernel kernel, bool callbacks)
    {
        return (int)kernel.Argument(0) <= 0 ? CompatKernelError.InvalidValue : kernel.WaitForVblank(kernel.Argument(0), callbacks);
    }

    private static uint GetVcount(CompatKernel kernel)
    {
        kernel.CatchUp();
        return (uint)kernel.Vblanks;
    }

    /// <summary>The lines since the vertical blank started.</summary>
    private static uint GetHcount(CompatKernel kernel)
    {
        return (GetLine(kernel) + Lines - (uint)PspDisplayController.VblankLine) % Lines;
    }

    /// <summary>The line being scanned.</summary>
    private static uint GetLine(CompatKernel kernel)
    {
        kernel.CatchUp();
        return kernel.Hardware.Display!.Read32(4);
    }

    private static bool IsVblank(CompatKernel kernel)
    {
        return GetHcount(kernel) < VblankLines;
    }

    /// <summary>(mode, width, height): waits for the vertical blank, where it may.</summary>
    private static uint SetMode(CompatKernel kernel)
    {
        if (kernel.Argument(0) != 0)
        {
            return CompatKernelError.InvalidMode;
        }

        if (kernel.Argument(1) != CompatKernel.ScreenWidth || kernel.Argument(2) != Height)
        {
            return CompatKernelError.InvalidSize;
        }

        return kernel.WaitError != CompatKernelError.Ok ? CompatKernelError.Ok : kernel.WaitForVblank(1, callbacks: false);
    }

    /// <summary>(mode, width, height)</summary>
    private static uint GetMode(CompatKernel kernel)
    {
        kernel.Memory.TryWrite32(kernel.Argument(0), 0);
        kernel.Memory.TryWrite32(kernel.Argument(1), CompatKernel.ScreenWidth);
        kernel.Memory.TryWrite32(kernel.Argument(2), Height);
        return CompatKernelError.Ok;
    }

    /// <summary>(address, stride in pixels, format, when)</summary>
    private static uint SetFrameBuffer(CompatKernel kernel)
    {
        CompatFrameBuffer wanted = new(kernel.Argument(0), kernel.Argument(1), kernel.Argument(2));
        uint when = kernel.Argument(3);
        if (when is not AtOnce and not AtNextFrame)
        {
            return CompatKernelError.InvalidMode;
        }

        if (wanted.Address != 0 && ((wanted.Address & 0xF) != 0 || !IsPictureMemory(wanted.Address)))
        {
            return CompatKernelError.InvalidPointer;
        }

        if ((wanted.Stride & 0x3F) != 0 || (wanted.Stride == 0 && wanted.Address != 0))
        {
            return CompatKernelError.InvalidSize;
        }

        if (wanted.Format >= FormatCount)
        {
            return CompatKernelError.InvalidFormat;
        }

        // at once only the address may change
        if (when == AtOnce && (wanted.Stride, wanted.Format) != (kernel.NextFrameBuffer.Stride, kernel.NextFrameBuffer.Format))
        {
            return CompatKernelError.InvalidMode;
        }

        kernel.SetFrameBuffer(wanted, when == AtOnce);
        return CompatKernelError.Ok;
    }

    /// <summary>(address, stride, format, which: the shown one or the next frame's)</summary>
    private static uint GetFrameBuffer(CompatKernel kernel)
    {
        CompatFrameBuffer asked = kernel.Argument(3) == AtNextFrame ? kernel.NextFrameBuffer : kernel.ShownFrameBuffer;
        kernel.Memory.TryWrite32(kernel.Argument(0), asked.Address);
        kernel.Memory.TryWrite32(kernel.Argument(1), asked.Stride);
        kernel.Memory.TryWrite32(kernel.Argument(2), asked.Format);
        return CompatKernelError.Ok;
    }

    private static bool IsPictureMemory(uint address)
    {
        return CompatKernelMemory.IsUser(address, 4) || (address & SpaceMask) is >= VideoStart and < VideoEnd;
    }
}
