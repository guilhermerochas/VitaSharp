namespace VitaSharp.Core.Compat.Kernel;

/// <summary>sceCtrl: the pad's samples. Contracts from the open PSPSDK's headers, what pspautotests' ctrl recorded on a PSP and
/// PPSSPP's notes (studied for behaviour only).</summary>
internal static class ControllerLibrary
{
    /// <summary>Time, buttons, sticks, and a word of 0.</summary>
    public const uint SampleSize = 16;

    private const string Name = "sceCtrl";
    private const uint ShortestCycleUs = 5555;
    private const uint LongestCycleUs = 20_000;
    private const int LargestThreshold = 128;
    private const int NoThreshold = -1;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceCtrlSetSamplingCycle", SetCycle);
        linker.AddHandler(Name, "sceCtrlGetSamplingCycle", kernel => Give(kernel, kernel.PadCycleUs));
        linker.AddHandler(Name, "sceCtrlSetSamplingMode", SetMode);
        linker.AddHandler(Name, "sceCtrlGetSamplingMode", kernel => Give(kernel, kernel.PadHasSticks ? 1u : 0u));
        linker.AddHandler(Name, "sceCtrlReadBufferPositive", kernel => Read(kernel, negative: false));
        linker.AddHandler(Name, "sceCtrlReadBufferNegative", kernel => Read(kernel, negative: true));
        linker.AddHandler(Name, "sceCtrlPeekBufferPositive", kernel => Peek(kernel, negative: false));
        linker.AddHandler(Name, "sceCtrlPeekBufferNegative", kernel => Peek(kernel, negative: true));
        linker.AddHandler(Name, "sceCtrlReadLatch", kernel => GetLatch(kernel, reset: true));
        linker.AddHandler(Name, "sceCtrlPeekLatch", kernel => GetLatch(kernel, reset: false));
        linker.AddHandler(Name, "sceCtrlSetIdleCancelThreshold", SetIdleThreshold);
        linker.AddHandler(Name, "sceCtrlGetIdleCancelThreshold", GetIdleThreshold);
    }

    /// <summary>(microseconds; 0: the vertical blank): the cycle before.</summary>
    private static uint SetCycle(CompatKernel kernel)
    {
        uint wanted = kernel.Argument(0);
        if (wanted != 0 && wanted is < ShortestCycleUs or > LongestCycleUs)
        {
            return CompatKernelError.InvalidValue;
        }

        uint before = kernel.PadCycleUs;
        kernel.SetPadCycle(wanted);
        return before;
    }

    /// <summary>(0 buttons only, 1 the sticks too): the mode before.</summary>
    private static uint SetMode(CompatKernel kernel)
    {
        if (kernel.Argument(0) > 1)
        {
            return CompatKernelError.InvalidMode;
        }

        uint before = kernel.PadHasSticks ? 1u : 0u;
        kernel.PadHasSticks = kernel.Argument(0) != 0;
        return before;
    }

    private static uint Give(CompatKernel kernel, uint value)
    {
        kernel.Memory.TryWrite32(kernel.Argument(0), value);
        return CompatKernelError.Ok;
    }

    /// <summary>(samples, how many fit): the ones not read yet, or the next one, which the thread waits for.</summary>
    private static uint Read(CompatKernel kernel, bool negative)
    {
        uint error = CheckBuffer(kernel);
        error = error == CompatKernelError.Ok ? kernel.WaitError : error;
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        int count = Math.Min(kernel.UnreadPadSamples, (int)kernel.Argument(1));
        if (count == 0)
        {
            kernel.WaitForPadSample(kernel.Argument(0), negative);
            return CompatKernelError.Ok;
        }

        kernel.WritePadSamples(kernel.Argument(0), count, negative);
        kernel.TakeUnreadPadSamples();
        return (uint)count;
    }

    /// <summary>(samples, how many): the last ones, read or not.</summary>
    private static uint Peek(CompatKernel kernel, bool negative)
    {
        uint error = CheckBuffer(kernel);
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        kernel.WritePadSamples(kernel.Argument(0), (int)kernel.Argument(1), negative);
        return kernel.Argument(1);
    }

    private static uint CheckBuffer(CompatKernel kernel)
    {
        uint count = kernel.Argument(1);
        if (count > CompatKernel.PadSampleCount)
        {
            return CompatKernelError.InvalidSize;
        }

        bool usable = (kernel.Argument(0) & 3) == 0 && CompatKernelMemory.IsUser(kernel.Argument(0), Math.Max(count, 1) * SampleSize);
        return usable ? CompatKernelError.Ok : CompatKernelError.PrivilegeRequired;
    }

    /// <summary>(went down, went up, were down, were up): the samples it covers.</summary>
    private static uint GetLatch(CompatKernel kernel, bool reset)
    {
        CompatPadLatch latch = kernel.PadLatch;
        uint address = kernel.Argument(0);
        kernel.Memory.TryWrite32(address, latch.Made);
        kernel.Memory.TryWrite32(address + 4, latch.Broken);
        kernel.Memory.TryWrite32(address + 8, latch.Pressed);
        kernel.Memory.TryWrite32(address + 12, latch.Released);
        if (reset)
        {
            kernel.PadLatch = default;
        }

        return latch.Samples;
    }

    /// <summary>(stick moves that keep the console awake, ones that end its idle state): -1 none.</summary>
    private static uint SetIdleThreshold(CompatKernel kernel)
    {
        int reset = (int)kernel.Argument(0);
        int back = (int)kernel.Argument(1);
        if (reset is < NoThreshold or > LargestThreshold || back is < NoThreshold or > LargestThreshold)
        {
            return CompatKernelError.InvalidValue;
        }

        kernel.PadIdleThresholds = (reset, back);
        return CompatKernelError.Ok;
    }

    private static uint GetIdleThreshold(CompatKernel kernel)
    {
        uint resetAddress = kernel.Argument(0);
        uint backAddress = kernel.Argument(1);
        if ((resetAddress != 0 && !CompatKernelMemory.IsUser(resetAddress, 4)) || (backAddress != 0 && !CompatKernelMemory.IsUser(backAddress, 4)))
        {
            return CompatKernelError.PrivilegeRequired;
        }

        kernel.Memory.TryWrite32(resetAddress, (uint)kernel.PadIdleThresholds.Reset);
        kernel.Memory.TryWrite32(backAddress, (uint)kernel.PadIdleThresholds.Back);
        return CompatKernelError.Ok;
    }
}
