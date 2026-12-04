namespace VitaSharp.Core.Compat.Kernel;

/// <summary>sceCtrl: the pad's samples. Contracts from the open PSPSDK's headers, what pspautotests' ctrl recorded on a PSP and
/// PPSSPP's notes (studied for behaviour only).</summary>
internal static class ControllerLibrary
{
    /// <summary>Time, buttons, sticks, and a word of 0.</summary>
    public const uint SampleSize = 16;

    /// <summary>In the calls that name a port: the same, and words of 0 for what only other controllers have.</summary>
    public const uint PortSampleSize = 48;

    private const string Name = "sceCtrl";
    private const uint ShortestCycleUs = 5555;
    private const uint LongestCycleUs = 20_000;
    private const int LargestThreshold = 128;
    private const int NoThreshold = -1;

    /// <summary>The console's own controls; the ports after it are for controllers a driver adds.</summary>
    private const uint OwnPort = 0;
    private const uint LastPort = 2;

    /// <summary>The buttons a title may name, without HOLD.</summary>
    private const uint RapidFireButtons = 0x1F3F9;
    private const uint LongestRapidFire = 63;

    public static void Register(CompatLinker linker)
    {
        linker.AddHandler(Name, "sceCtrlSetSamplingCycle", SetCycle);
        linker.AddHandler(Name, "sceCtrlGetSamplingCycle", kernel => Give(kernel, kernel.PadCycleUs));
        linker.AddHandler(Name, "sceCtrlSetSamplingMode", SetMode);
        linker.AddHandler(Name, "sceCtrlGetSamplingMode", kernel => Give(kernel, kernel.PadHasSticks ? 1u : 0u));
        linker.AddHandler(Name, "sceCtrlReadBufferPositive", kernel => Read(kernel, port: false, negative: false));
        linker.AddHandler(Name, "sceCtrlReadBufferNegative", kernel => Read(kernel, port: false, negative: true));
        linker.AddHandler(Name, "sceCtrlPeekBufferPositive", kernel => Peek(kernel, port: false, negative: false));
        linker.AddHandler(Name, "sceCtrlPeekBufferNegative", kernel => Peek(kernel, port: false, negative: true));
        linker.AddHandler(Name, "sceCtrlReadBufferPositive2", kernel => Read(kernel, port: true, negative: false));
        linker.AddHandler(Name, "sceCtrlReadBufferNegative2", kernel => Read(kernel, port: true, negative: true));
        linker.AddHandler(Name, "sceCtrlPeekBufferPositive2", kernel => Peek(kernel, port: true, negative: false));
        linker.AddHandler(Name, "sceCtrlPeekBufferNegative2", kernel => Peek(kernel, port: true, negative: true));
        linker.AddHandler(Name, "sceCtrlSetRapidFire", SetRapidFire);
        linker.AddHandler(Name, "sceCtrlClearRapidFire", ClearRapidFire);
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

    /// <summary>(the port if the call names one, samples, how many fit): the ones not read yet, or the next one, which the
    /// thread waits for.</summary>
    private static uint Read(CompatKernel kernel, bool port, bool negative)
    {
        uint error = CheckBuffer(kernel, port, reads: true, out uint address, out uint wanted);
        error = error == CompatKernelError.Ok ? kernel.WaitError : error;
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        int count = Math.Min(kernel.UnreadPadSamples, (int)wanted);
        if (count == 0)
        {
            kernel.WaitForPadSample(address, negative, port);
            return CompatKernelError.Ok;
        }

        kernel.WritePadSamples(address, count, negative, port);
        kernel.TakeUnreadPadSamples();
        return (uint)count;
    }

    /// <summary>(the port if the call names one, samples, how many): the last ones, read or not.</summary>
    private static uint Peek(CompatKernel kernel, bool port, bool negative)
    {
        uint error = CheckBuffer(kernel, port, reads: false, out uint address, out uint wanted);
        if (error != CompatKernelError.Ok)
        {
            return error;
        }

        kernel.WritePadSamples(address, (int)wanted, negative, port);
        return wanted;
    }

    private static uint CheckBuffer(CompatKernel kernel, bool port, bool reads, out uint address, out uint count)
    {
        int first = port ? 1 : 0;
        address = kernel.Argument(first);
        count = kernel.Argument(first + 1);
        if (count > CompatKernel.PadSampleCount)
        {
            return CompatKernelError.InvalidSize;
        }

        uint portNumber = port ? kernel.Argument(0) : OwnPort;
        if (portNumber > LastPort)
        {
            return CompatKernelError.InvalidValue;
        }

        if (portNumber != OwnPort && reads)
        {
            return CompatKernelError.NotSupported;
        }

        if ((address & 3) != 0 || !CompatKernelMemory.IsUser(address, Math.Max(count, 1) * (port ? PortSampleSize : SampleSize)))
        {
            return CompatKernelError.PrivilegeRequired;
        }

        return portNumber == OwnPort ? CompatKernelError.Ok : CompatKernelError.NotSupported;
    }

    /// <summary>(slot, buttons looked at, the ones of them that start it, the ones it presses, samples before the first
    /// pause, samples pressed, samples of a pause)</summary>
    private static uint SetRapidFire(CompatKernel kernel)
    {
        byte slot = (byte)kernel.Argument(0);
        if (slot >= CompatKernel.RapidFireSlots)
        {
            return CompatKernelError.InvalidIndex;
        }

        CompatRapidFire wanted = new(kernel.Argument(1), kernel.Argument(2), kernel.Argument(3), (byte)kernel.Argument(4), (byte)kernel.Argument(5), (byte)kernel.Argument(6));
        if ((wanted.Delay | wanted.Pressed | wanted.Pause) is 0 or > (int)LongestRapidFire)
        {
            return CompatKernelError.InvalidValue;
        }

        if (((wanted.Mask | wanted.Trigger | wanted.Target) & ~RapidFireButtons) != 0)
        {
            return CompatKernelError.PrivilegeRequired;
        }

        kernel.SetRapidFire(slot, wanted);
        return CompatKernelError.Ok;
    }

    /// <summary>(slot)</summary>
    private static uint ClearRapidFire(CompatKernel kernel)
    {
        byte slot = (byte)kernel.Argument(0);
        if (slot >= CompatKernel.RapidFireSlots)
        {
            return CompatKernelError.InvalidIndex;
        }

        kernel.SetRapidFire(slot, default);
        return CompatKernelError.Ok;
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
