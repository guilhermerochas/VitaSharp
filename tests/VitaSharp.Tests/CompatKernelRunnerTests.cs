using VitaSharp.Core.Compat;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat core's kernel on the core's own guest thread (<see cref="CompatCoreRunner"/>).</summary>
[Collection("guest")]
public sealed class CompatKernelRunnerTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int ClockMhz = 333;

    private readonly HleHarness _harness = new(fixture, "compatkernel");

    public void Dispose()
    {
        _harness.Dispose();
    }

    /// <summary>The title's waits, for the second vertical blank (32.55 ms) and then 3 ms, take the core's time; meanwhile
    /// the core is halted and runs nothing.</summary>
    [Fact]
    public void TheCoreHaltsWhileTheTitleWaits()
    {
        AllegrexCore core = new(new CompatRamBus());
        CompatKernel kernel = new(core, ClockMhz);
        CompatPrxBuilder program = new CompatPrxBuilder("waits").Set(A0, 2).Call("sceDisplay", "sceDisplayWaitVblankStartMulti")
            .Set(A0, 3000).Call("ThreadManForUser", "sceKernelDelayThread").Call("ThreadManForUser", "sceKernelGetSystemTimeLow")
            .Address(T0, "time").Code(Sw(V0, T0, 0)).Call("LoadExecForUser", "sceKernelExitGame").Data("time", new byte[4]);
        uint uid = kernel.LoadModule(program.Build());
        kernel.StartModule(uid, "umd0:/EBOOT.BIN\0"u8);
        CompatCoreRunner runner = new(_harness.Emu, new CompatKernelCore(kernel), AllegrexCore.InterruptControllerLine, ClockMhz, kernel.Hardware);

        runner.Start(0);
        bool ended = runner.WaitUntil(() => kernel.State == CompatKernelState.Exited, 10_000_000, () => false);
        runner.Stop();

        Assert.True(ended, $"{kernel.State} {kernel.Failure} {runner.Failure}");
        uint time = core.Bus.Read32(kernel.Modules.Single().Address + program.OffsetOf("time"));
        Assert.True(time >= 32_550 + 3010, $"{time} us");
        Assert.InRange(runner.Cycles, 10, 10_000);

        // the waits passed on the core's clock, halted: the kernel did not skip them
        Assert.True(runner.CoreTimeUs >= 32_550 + 3010, $"{runner.CoreTimeUs} us");
    }
}
