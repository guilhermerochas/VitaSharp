using VitaSharp.Core.Compat.Psp;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The compat kernel in the compat core's place: VitaSharp.Core's <c>CompatCoreRunner</c> runs it in slices, and
/// while every thread waits sleeps until the next event, which the kernel gives as one more timed block of the PSP-side
/// hardware. The title's module is started on the kernel before the core is.</summary>
public sealed class CompatKernelCore : ICompatCore, IPspTimedDevice
{
    private readonly CompatKernel _kernel;

    public CompatKernelCore(CompatKernel kernel)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        _kernel = kernel;
        kernel.HaltsWhenWaiting = true;
        kernel.Hardware.AddTimed(this);
    }

    public bool Halted => _kernel.Halted;

    public long NextEventNs => _kernel.WakeNs;

    /// <summary>The kernel has no boot code: the core goes on with the title's threads.</summary>
    public void Reset(uint pc)
    {
    }

    public int Run(int cycles)
    {
        return _kernel.Run(cycles);
    }

    /// <summary>The kernel reads the interrupt controller itself.</summary>
    public void RaiseInterrupt(int line)
    {
    }

    public void ClearInterrupt(int line)
    {
    }

    public void Stop()
    {
        _kernel.Stop();
    }

    /// <summary>The kernel catches up when it runs.</summary>
    public void Update()
    {
    }
}
