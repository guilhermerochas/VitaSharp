using VitaSharp.Core.Compat.Psp;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>The compat kernel in the compat core's place: VitaSharp.Core's <c>CompatCoreRunner</c> runs it in slices, and
/// while every thread waits sleeps until the next event, which the kernel gives as one more timed block of the PSP-side
/// hardware.</summary>
public sealed class CompatKernelCore : ICompatCore, IPspTimedDevice, ISnapshotState
{
    private readonly CompatKernel _kernel;
    private readonly bool _hasHost;

    /// <param name="kernel">The kernel.</param>
    /// <param name="hasHost">ScePspemu is on the other side and names the title; else the title's module is started on the
    /// kernel before the core is.</param>
    public CompatKernelCore(CompatKernel kernel, bool hasHost = false)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        _kernel = kernel;
        _hasHost = hasHost;
        kernel.HaltsWhenWaiting = true;
        kernel.Hardware.AddTimed(this);
    }

    public bool Halted => _kernel.Halted;

    /// <summary>The kernel it runs.</summary>
    public CompatKernel Kernel => _kernel;

    public long NextEventNs => _kernel.WakeNs;

    /// <summary>The kernel has no boot code: it meets ScePspemu, or the core goes on with the title's threads.</summary>
    public void Reset(uint pc)
    {
        if (_hasHost)
        {
            _kernel.ConnectToHost();
        }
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

    public void SaveState(SnapshotWriter w)
    {
        ((ISnapshotState)_kernel).SaveState(w);
    }

    public void LoadState(SnapshotReader r)
    {
        ((ISnapshotState)_kernel).LoadState(r);
    }

    /// <summary>The kernel catches up when it runs.</summary>
    public void Update()
    {
    }
}
