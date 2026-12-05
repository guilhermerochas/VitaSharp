using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.Compat.Psp;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat kernel's interrupts: the vertical blank, alarms and timers, when their handlers run and what they may
/// do, and the time the core spends halted.</summary>
public partial class CompatKernelTests
{
    private const string Interrupts = "InterruptManager";
    private const string Cpu = "Kernel_Library";
    private const string Display = "sceDisplay";
    private const int T4 = 12;

    /// <summary>The first vertical blank starts after 272 lines of 525 pixels at 9 MHz, the next ones 286 lines later.</summary>
    private const long FirstVblankUs = 15_867;
    private const long FrameUs = 16_683;

    private static CompatPrxBuilder CallLibrary(CompatPrxBuilder program, string library, string function, params object[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            _ = arguments[i] is string label ? program.Address(A0 + i, label) : program.Set(A0 + i, Convert.ToUInt32(arguments[i], null));
        }

        return program.Call(library, function);
    }

    /// <summary>register(vblank, 3, handler, 0x77) and enable it.</summary>
    private static CompatPrxBuilder WithVblankHandler(CompatPrxBuilder program)
    {
        Keep(CallLibrary(program, Interrupts, "sceKernelRegisterSubIntrHandler", 30, 3, "handler", 0x77));
        return Keep(CallLibrary(program, Interrupts, "sceKernelEnableSubIntr", 30, 3));
    }

    /// <summary>The handler: keeps its arguments, counts, does <paramref name="body"/> and answers <paramref name="result"/>.</summary>
    private static CompatPrxBuilder Handler(CompatPrxBuilder program, int result, Action<CompatPrxBuilder>? body = null)
    {
        program.Label("handler").Code(Addiu(Sp, Sp, -16), Sw(Ra, Sp, 0)).Address(T0, "arguments").Code(Sw(A0, T0, 0), Sw(A1, T0, 4), Sw(A2, T0, 8), Sw(A3, T0, 12))
            .Address(T0, "count").Code(Lw(T1, T0, 0), Addiu(T1, T1, 1), Sw(T1, T0, 0));
        body?.Invoke(program);
        return program.Code(Lw(Ra, Sp, 0), Addiu(Sp, Sp, 16), RType(0x08, 0, Ra, 0), Addiu(V0, Zero, result)).Data("arguments", new byte[16]).Data("count", new byte[4]);
    }

    /// <summary>A handler runs at each vertical blank with its number and argument, whatever the thread does: it waits, or it
    /// is busy and gets every register back.</summary>
    [Theory]
    [InlineData(false, 1_000_000)]
    [InlineData(false, 777)]
    [InlineData(true, 1_000_000)]
    [InlineData(true, 777)]
    [InlineData(true, 1)]
    public void AHandlerRunsAtEachVblank(bool busy, int slice)
    {
        CompatPrxBuilder program = WithVblankHandler(new CompatPrxBuilder("sync").Address(S1, "results"));
        if (busy)
        {
            // until the handler ran twice, with a value in each register the handler uses
            program.Set(A0, 0x1234).Set(T1, 0x5678).Address(T2, "count").Code(Lw(T3, T2, 0), Addiu(T4, Zero, 2), Beq(T3, T4, 3), Nop, Beq(Zero, Zero, -5), Nop)
                .Code(Sw(A0, S1, 0), Sw(T1, S1, 4));
        }
        else
        {
            program.Set(A0, 40_000).Call(Threads, "sceKernelDelayThread").Code(Sw(Zero, S1, 0), Sw(Zero, S1, 4));
        }

        Handler(ExitGame(program), 0);

        uint[] results = RunSync(program, 4, slice);

        Assert.Equal([0u, 0u], results[..2]);
        Assert.Equal(busy ? [0x1234u, 0x5678u] : [0u, 0u], results[2..]);
        Assert.Equal((2u, 3u, 0x77u), (Word(program, "count"), Word(program, "arguments"), Word(program, "arguments", 1)));
        Assert.InRange(_kernel.TimeUs, busy ? FirstVblankUs + FrameUs : 40_010, busy ? FirstVblankUs + FrameUs + 5 : 40_030);
    }

    /// <summary>A thread waits for the start of the next vertical blank, or of a later one; inside the blank the plain wait
    /// answers 1 at once. The count goes up with each.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void AThreadWaitsForTheVblank(int slice)
    {
        CompatPrxBuilder program = new CompatPrxBuilder("sync").Address(S1, "results");
        Keep(program.Call(Display, "sceDisplayGetVcount"));
        Keep(program.Call(Display, "sceDisplayWaitVblankStart"));
        Keep(program.Call(Threads, "sceKernelGetSystemTimeLow"));
        Keep(program.Call(Display, "sceDisplayIsVblank"));
        Keep(program.Call(Display, "sceDisplayWaitVblank"));
        Keep(CallLibrary(program, Display, "sceDisplayWaitVblankStartMulti", 2));
        Keep(program.Call(Threads, "sceKernelGetSystemTimeLow"));
        Keep(program.Call(Display, "sceDisplayGetVcount"));
        Keep(CallLibrary(program, Display, "sceDisplayWaitVblankStartMulti", 0));
        ExitGame(program);

        uint[] results = RunSync(program, 9, slice);

        Assert.Equal((0u, 0u, 1u, 1u, 0u, 3u, CompatKernelError.InvalidValue), (results[0], results[1], results[3], results[4], results[5], results[7], results[8]));
        Assert.InRange(results[2], FirstVblankUs, FirstVblankUs + 2);
        Assert.InRange(results[6], FirstVblankUs + (2 * FrameUs), FirstVblankUs + (2 * FrameUs) + 3);
    }

    /// <summary>What a handler does reaches the threads once it returned, the better one first; a wait, also one that would
    /// not have to, and leaving are refused in it.</summary>
    [Fact]
    public void AHandlerWakesThreadsButNeverWaits()
    {
        CompatPrxBuilder program = WithVblankHandler(WithObject("sceKernelCreateSema", 0, 0, 4, 0));
        StartAndYield(program, "A", 0x30);
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread");
        Handler(ExitGame(program), 0, body =>
        {
            CallObject(body, "sceKernelSignalSema", 2);
            CallObject(body, "sceKernelWaitSema", 1, 0).Address(T0, "refused").Code(Sw(V0, T0, 0)).Set(A0, 1000);
            body.Call(Threads, "sceKernelDelayThread").Address(T0, "refused").Code(Sw(V0, T0, 4));
            body.Call(Threads, "sceKernelExitThread").Address(T0, "refused").Code(Sw(V0, T0, 8));
            Print(body, "text h", 1).Address(T0, "refused").Code(Sw(V0, T0, 12));
        }).Text("text h", "h").Data("refused", new byte[16]);
        Waiter(program, "A", "sceKernelWaitSema", 1, 0);

        RunSync(program, 2);

        Assert.Equal("A", Output);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(CompatKernelError.IllegalContext, Word(program, "refused", i)));
    }

    /// <summary>With interrupts or the other threads held back nobody takes the core and no wait is possible; what came
    /// meanwhile runs when they are let go.</summary>
    [Theory]
    [InlineData(Cpu, "sceKernelCpuSuspendIntr", "sceKernelCpuResumeIntr", 0u)]
    [InlineData(Threads, "sceKernelSuspendDispatchThread", "sceKernelResumeDispatchThread", 2u)]
    public void AThreadHoldsTheOthersBack(string library, string suspend, string resume, uint ranMeanwhile)
    {
        CompatPrxBuilder program = WithVblankHandler(new CompatPrxBuilder("sync").Address(S1, "results"));
        StartThread(program, "better", 0x10);
        Keep(program.Call(library, suspend));
        Keep(program.Call(library, suspend));

        // busy past the vertical blank and the better thread's wake-up
        program.Set(T1, 3_000_000).Code(Addiu(T1, T1, -1), Beq(T1, Zero, 3), Nop, Beq(Zero, Zero, -4), Nop).Address(T0, "count");
        Keep(program.Code(Lw(V0, T0, 0)));
        Keep(program.Set(A0, 1000).Call(Threads, "sceKernelDelayThread"));
        Print(program, "text m", 1);
        Keep(CallLibrary(program, library, resume, 1));
        program.Address(T0, "count");
        Keep(program.Code(Lw(V0, T0, 0)));
        Print(program, "text e", 1);
        Handler(ExitGame(program), 0).Text("text m", "m").Text("text e", "e");
        program.Label("better").Set(A0, 5000).Call(Threads, "sceKernelDelayThread");
        Print(program, "text b", 1).Call(Threads, "sceKernelExitThread").Text("text b", "b");

        uint[] results = RunSync(program, 8);

        Assert.Equal([0u, 0u, 1u, 0u, ranMeanwhile, CompatKernelError.CannotWait, 0u], results[..7]);
        Assert.True(results[7] >= 1);
        Assert.Equal("mbe", Output);
    }

    /// <summary>An alarm runs after its time and again after what it returns; the status, the cancelled one and a released
    /// vertical blank handler.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void AnAlarmRunsAgainAfterWhatItReturns(int slice)
    {
        CompatPrxBuilder program = new CompatPrxBuilder("sync").Address(S1, "results");
        CallLibrary(program, Threads, "sceKernelSetAlarm", 10_000, "handler", 0x55).Code(Addu(S0, V0, Zero));
        program.Set(A0, 35_000).Call(Threads, "sceKernelDelayThread").Address(T0, "count");
        Keep(program.Code(Lw(V0, T0, 0)));
        Keep(program.Code(Addu(A0, S0, Zero)).Address(A1, "status").Set(T0, 20).Code(Sw(T0, A1, 0)).Call(Threads, "sceKernelReferAlarmStatus"));
        Keep(program.Code(Addu(A0, S0, Zero)).Call(Threads, "sceKernelCancelAlarm"));
        Keep(program.Code(Addu(A0, S0, Zero)).Call(Threads, "sceKernelCancelAlarm"));
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread").Address(T0, "count");
        Keep(program.Code(Lw(V0, T0, 0)));
        Handler(ExitGame(program), 10_000);

        uint[] results = RunSync(program, 5, slice);

        Assert.Equal([3u, 0u, 0u, CompatKernelError.UnknownAlarmId, 3u], results);
        Assert.Equal((20u, 0x55u, 0x55u), (Word(program, "status"), Word(program, "status", 4), Word(program, "arguments")));
        Assert.InRange(Word(program, "status", 1), 40_000u, 40_010u);
    }

    /// <summary>A timer counts only while it runs, can be set, and calls its function at one of its times with both times; a
    /// handler cannot stop its own timer, and one that answers 0 is not called again.</summary>
    [Fact]
    public void ATimerCallsItsFunctionAtItsTime()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateVTimer", 0);
        Keep(CallObject(program, "sceKernelSetVTimerHandler", "when", "handler", 0x99));
        program.Set(A0, 20_000).Call(Threads, "sceKernelDelayThread").Address(T0, "count");
        Keep(program.Code(Lw(V0, T0, 0)));
        Keep(CallObject(program, "sceKernelStartVTimer"));
        Keep(CallObject(program, "sceKernelStartVTimer"));
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread");
        Keep(CallObject(program, "sceKernelStopVTimer"));
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread");
        Keep(CallObject(program, "sceKernelGetVTimerTimeWide"));
        Keep(CallObject(program, "sceKernelDeleteVTimer"));
        Keep(CallObject(program, "sceKernelStopVTimer"));
        Handler(ExitGame(program), 0, body =>
        {
            body.Code(Lw(T1, A1, 0), Lw(T2, A2, 0)).Address(T0, "times").Code(Sw(T1, T0, 0), Sw(T2, T0, 4));
            CallObject(body, "sceKernelStopVTimer").Address(T0, "times").Code(Sw(V0, T0, 8));
        }).Data("times", new byte[12]).Data("when", [0x10, 0x27, 0, 0, 0, 0, 0, 0]);

        uint[] results = RunSync(program, 8);

        Assert.Equal([0u, 0u, 0u, 1u, 1u], results[..5]);
        Assert.InRange(results[5], 30_010u, 30_020u);
        Assert.Equal([0u, CompatKernelError.UnknownTimerId], results[6..]);
        Assert.Equal((1u, 10_000u, 0x99u, CompatKernelError.IllegalTimerId), (Word(program, "count"), Word(program, "times"), Word(program, "arguments", 3), Word(program, "times", 2)));
        Assert.InRange(Word(program, "times", 1), 10_000u, 10_005u);
    }

    /// <summary>The errors of the sub-interrupt calls.</summary>
    [Fact]
    public void SubInterruptErrors()
    {
        CompatPrxBuilder program = WithVblankHandler(new CompatPrxBuilder("sync").Address(S1, "results"));
        Keep(CallLibrary(program, Interrupts, "sceKernelRegisterSubIntrHandler", 30, 3, "handler", 0));
        Keep(CallLibrary(program, Interrupts, "sceKernelRegisterSubIntrHandler", 30, 16, "handler", 0));
        Keep(CallLibrary(program, Interrupts, "sceKernelRegisterSubIntrHandler", 99, 0, "handler", 0));
        Keep(CallLibrary(program, Interrupts, "sceKernelRegisterSubIntrHandler", 1, 0, "handler", 0));
        Keep(CallLibrary(program, Interrupts, "sceKernelReleaseSubIntrHandler", 30, 3));
        Keep(CallLibrary(program, Interrupts, "sceKernelReleaseSubIntrHandler", 30, 3));
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread");
        Handler(ExitGame(program), 0);

        uint[] results = RunSync(program, 8);

        Assert.Equal(
            [0u, 0u, CompatKernelError.FoundHandler, CompatKernelError.IllegalInterrupt, CompatKernelError.IllegalInterrupt, CompatKernelError.HandlerNotFound, 0u, CompatKernelError.HandlerNotFound],
            results);
        Assert.Equal(0u, Word(program, "count"));
    }

    /// <summary>The title's own halt lasts until the next interrupt, not for ever.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void AHaltEndsWithTheNextInterrupt(int slice)
    {
        const uint Halt = 0x70000000;
        CompatPrxBuilder program = new CompatPrxBuilder("sync").Address(S1, "results").Code(Halt);
        Keep(program.Call(Threads, "sceKernelGetSystemTimeLow"));
        Keep(program.Call(Display, "sceDisplayGetVcount"));
        ExitGame(program);

        uint[] results = RunSync(program, 2, slice);

        Assert.InRange(results[0], FirstVblankUs, FirstVblankUs + 2);
        Assert.Equal(1u, results[1]);
    }

    /// <summary>A callback that waits with callbacks lets another one run inside it, and both waits go on after.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void ACallbackRunsInsideACallback(int slice)
    {
        CompatPrxBuilder program = new("sync");
        StartAndYield(program, "start", 0x18);
        CallCallback(program, "sceKernelNotifyCallback", 5);
        Print(program, "text m", 1).Address(A0, "inner id").Code(Lw(A0, A0, 0), Addiu(A1, Zero, 6)).Call(Threads, "sceKernelNotifyCallback").Set(A0, 60_000).Call(Threads, "sceKernelDelayThread");
        ExitGame(program).Text("text m", "m");

        // the outer callback waits 10 ms with callbacks; the inner one runs in that wait
        Callback(program, 0, body => Print(body, "text o", 1).Set(A0, 10_000).Call(Threads, "sceKernelDelayThreadCB")).Text("text o", "o");
        program.Label("inner").Code(Addiu(Sp, Sp, -16), Sw(Ra, Sp, 0)).Address(T0, "inner argument").Code(Sw(A1, T0, 0));
        Print(program, "text i", 1).Code(Lw(Ra, Sp, 0), Addiu(Sp, Sp, 16), RType(0x08, 0, Ra, 0), Addiu(V0, Zero, 0)).Text("text i", "i").Data("inner argument", new byte[4]).Data("inner id", new byte[4]);
        MakeCallback(program.Label("start"));
        CallWith(program, "sceKernelCreateCallback", A0, "name", "inner", 0).Address(T0, "inner id").Code(Sw(V0, T0, 0)).Set(A0, 40_000).Call(Threads, "sceKernelDelayThreadCB");
        Print(program, "text A", 1).Call(Threads, "sceKernelExitThread").Text("text A", "A");

        RunSync(program, 0, slice);

        Assert.Equal(("omicA", 6u), (Output, Word(program, "inner argument")));
    }

    /// <summary>The next frame's picture is on the screen from the vertical blank on, an immediate one at once; the errors.</summary>
    [Fact]
    public void ThePictureChangesAtTheVblank()
    {
        CompatPrxBuilder program = new CompatPrxBuilder("sync").Address(S1, "results");
        Keep(CallLibrary(program, Display, "sceDisplaySetMode", 0, 480, 272));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44000000, 512, 3, 1));
        Keep(CallLibrary(program, Display, "sceDisplayGetFrameBuf", "status", "out", "timeout", 0).Address(T0, "status").Code(Lw(V0, T0, 0)));
        program.Call(Display, "sceDisplayWaitVblankStart");
        Keep(CallLibrary(program, Display, "sceDisplayGetFrameBuf", "status", "out", "timeout", 0).Address(T0, "status").Code(Lw(V0, T0, 0)));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44088000, 512, 3, 0));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44000000, 512, 1, 0));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44000008, 512, 3, 1));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44000000, 500, 3, 1));
        Keep(CallLibrary(program, Display, "sceDisplaySetFrameBuf", 0x44000000, 512, 4, 1));
        ExitGame(program);

        uint[] results = RunSync(program, 9);

        Assert.Equal(
            [0u, 0u, 0u, 0x44000000u, 0u, CompatKernelError.InvalidMode, CompatKernelError.InvalidPointer, CompatKernelError.InvalidSize, CompatKernelError.InvalidFormat],
            results);
        PspLcdc scanOut = _kernel.Hardware.Lcdc!;
        Assert.Equal((0x04088000u, 512u, 480u, 3u, true), (scanOut.FramebufferAddress, scanOut.Stride, scanOut.Width, scanOut.PixelFormat, scanOut.ScanningOut));
    }

    /// <summary>The F8 names the handlers, what is still to run and the last vertical blank.</summary>
    [Fact]
    public void TheF8ListsTheInterrupts()
    {
        CompatPrxBuilder program = WithVblankHandler(new CompatPrxBuilder("sync").Address(S1, "results"));
        CallLibrary(program, Threads, "sceKernelSetAlarm", 90_000, "handler", 0).Set(A0, 20_000).Call(Threads, "sceKernelDelayThread").Call(Cpu, "sceKernelCpuSuspendIntr");
        program.Set(T1, 4_000_000).Code(Addiu(T1, T1, -1), Beq(T1, Zero, 3), Nop, Beq(Zero, Zero, -4), Nop);
        Handler(ExitGame(program), 0);

        RunSync(program, 2);

        IReadOnlyList<string> lines = _kernel.DiagnosticLines();
        uint handler = FirstModule + program.OffsetOf("handler");
        Assert.Contains("compat kernel: interrupts suspended, running none, pending interrupt 30/3", lines);
        Assert.Contains(lines, line => line.StartsWith("compat kernel: last vblank: number 4, at 65", StringComparison.Ordinal));
        Assert.Contains($"compat kernel: interrupt 30/3: handler 0x{handler:X8}, enabled, calls 1", lines);
        Assert.Contains(lines, line => line.StartsWith("compat kernel: alarm ", StringComparison.Ordinal) && line.Contains($"handler 0x{handler:X8}, due 90", StringComparison.Ordinal));
    }
}
