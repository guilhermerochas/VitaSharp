using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat kernel's semaphores and event flags: who gets them and in which order, timeouts, cancel and
/// delete, and each call's errors.</summary>
public sealed partial class CompatKernelTests
{
    private const uint ByPriority = 0x100;
    private const uint Multiple = 0x200;
    private const uint Any = 1;
    private const uint ClearAll = 0x10;
    private const uint ClearBits = 0x20;

    /// <summary>function(the object, arguments...): a number, or the address of a label.</summary>
    private static CompatPrxBuilder CallObject(CompatPrxBuilder program, string function, params object[] arguments)
    {
        program.Address(A0, "object").Code(Lw(A0, A0, 0));
        return CallWith(program, function, A1, arguments);
    }

    private static CompatPrxBuilder CallWith(CompatPrxBuilder program, string function, int firstRegister, params object[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            _ = arguments[i] is string label ? program.Address(firstRegister + i, label) : program.Set(firstRegister + i, Convert.ToUInt32(arguments[i], null));
        }

        return program.Call(Threads, function);
    }

    /// <summary>The program with the object a function creates; results go to the words of "results" with <see cref="Keep"/>.</summary>
    private static CompatPrxBuilder WithObject(string function, params object[] arguments)
    {
        CompatPrxBuilder program = new("sync");
        return CallWith(program, function, A0, ["name", .. arguments]).Address(T0, "object").Code(Sw(V0, T0, 0)).Address(S1, "results");
    }

    /// <summary>Starts a worse thread and lets it run until it waits.</summary>
    private static CompatPrxBuilder StartAndYield(CompatPrxBuilder program, string entry, int priority)
    {
        return Yield(StartThread(program, entry, priority));
    }

    private static CompatPrxBuilder Yield(CompatPrxBuilder program)
    {
        return program.Set(A0, 1000).Call(Threads, "sceKernelDelayThread");
    }

    /// <summary>A thread that waits for the object, keeps the result in "result name" and writes its name.</summary>
    private static CompatPrxBuilder Waiter(CompatPrxBuilder program, string name, string function, params object[] arguments)
    {
        CallObject(program.Label(name), function, arguments).Address(T0, "result " + name).Code(Sw(V0, T0, 0));
        return Print(program, "text " + name, 1).Call(Threads, "sceKernelExitThread").Text("text " + name, name).Data("result " + name, new byte[4]);
    }

    /// <summary>Runs the program in slices of core time; "results" is read back.</summary>
    private uint[] RunSync(CompatPrxBuilder program, int results, int slice = 1_000_000)
    {
        CompatModule module = Load(program.Text("name", "object").Data("object", new byte[4]).Data("results", new byte[results * 4]).Data("out", [0xEE, 0, 0, 0]).Data("timeout", [100, 0, 0, 0]).Data("status", [4, .. new byte[63]]).Build());
        Run(module, 0);
        for (int cycles = 0; cycles < 100_000_000 && _kernel.State == CompatKernelState.Running; cycles += slice)
        {
            _kernel.Run(slice);
        }

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        return [.. Enumerable.Range(0, results).Select(i => Word(program, "results", i))];
    }

    private uint Word(CompatPrxBuilder program, string label, int index = 0)
    {
        return _core.Bus.Read32(FirstModule + program.OffsetOf(label) + (uint)(index * 4));
    }

    /// <summary>A semaphore goes to the first that came, or to the best priority, one for each signal.</summary>
    [Theory]
    [InlineData(0u, 1_000_000, "AB")]
    [InlineData(0u, 777, "AB")]
    [InlineData(ByPriority, 1_000_000, "BA")]
    [InlineData(ByPriority, 777, "BA")]
    public void ASemaphoreGoesToItsFirstWaiter(uint attributes, int slice, string expected)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", attributes, 0, 2, 0);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x28);
        Yield(Keep(CallObject(program, "sceKernelSignalSema", 1)));
        Yield(Keep(CallObject(program, "sceKernelSignalSema", 1)));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelWaitSema", 1, 0), "B", "sceKernelWaitSemaCB", 1, 0);

        Assert.Equal([0u, 0u], RunSync(program, 2, slice));
        Assert.Equal(expected, Output);
    }

    /// <summary>One that wants more than there is does not hold the others back at a signal, but nobody new goes past it;
    /// when it gives up, the one behind it has its turn.</summary>
    [Fact]
    public void AGreedyWaiterDoesNotBlockTheOthers()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 1, 5, 0);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x30);
        Keep(CallObject(program, "sceKernelPollSema", 1));
        Yield(CallObject(program, "sceKernelSignalSema", 1));
        Print(program, "text C", 1).Set(A0, 50_000).Call(Threads, "sceKernelDelayThread");
        Keep(CallObject(program, "sceKernelPollSema", 1));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelWaitSema", 3, "long"), "B", "sceKernelWaitSema", 1, 0).Text("text C", "C").Data("long", [0x40, 0x9C, 0, 0]);

        Assert.Equal([CompatKernelError.SemaphoreZero, 0u], RunSync(program, 2));
        Assert.Equal("BCA", Output);
        Assert.Equal((CompatKernelError.WaitTimeout, 0u, 0u), (Word(program, "result A"), Word(program, "result B"), Word(program, "long")));
    }

    /// <summary>With the first in the queue gone by its timeout, the one behind it gets what was there all along.</summary>
    [Fact]
    public void AWaiterThatGivesUpLetsTheNextOneIn()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 1, 5, 0);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x30).Set(A0, 50_000).Call(Threads, "sceKernelDelayThread");
        Waiter(Waiter(ExitGame(program), "A", "sceKernelWaitSema", 3, "long"), "B", "sceKernelWaitSema", 1, 0).Data("long", [0x40, 0x9C, 0, 0]);

        RunSync(program, 0);

        Assert.Equal("AB", Output);
        Assert.Equal((CompatKernelError.WaitTimeout, 0u), (Word(program, "result A"), Word(program, "result B")));
    }

    /// <summary>Cancel and delete wake whoever waits, each with its own result.</summary>
    [Fact]
    public void ACancelledOrDeletedSemaphoreWakesItsWaiters()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 0, 5, 0);
        StartAndYield(program, "A", 0x30);
        Keep(CallObject(program, "sceKernelReferSemaStatus", "status"));
        Yield(Keep(CallObject(program, "sceKernelCancelSema", 2, "out")));
        Keep(CallObject(program, "sceKernelPollSema", 2));
        StartAndYield(program, "B", 0x30);
        Yield(Keep(CallObject(program, "sceKernelDeleteSema")));
        Keep(CallObject(program, "sceKernelDeleteSema"));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelWaitSema", 1, 0), "B", "sceKernelWaitSema", 1, 0);

        Assert.Equal([0u, 0u, 0u, 0u, CompatKernelError.UnknownSemaphoreId], RunSync(program, 5));
        Assert.Equal((CompatKernelError.WaitCancelled, CompatKernelError.WaitDeleted, 1u), (Word(program, "result A"), Word(program, "result B"), Word(program, "out")));
        Assert.Equal("object", _kernel.Memory.ReadText(FirstModule + program.OffsetOf("status") + 4));
        Assert.Equal([56u, 0u, 0u, 0u, 5u, 1u], new[] { 0, 9, 10, 11, 12, 13 }.Select(i => Word(program, "status", i)));
    }

    /// <summary>The semaphore calls' errors.</summary>
    [Fact]
    public void SemaphoreCallsAnswerTheConsolesErrors()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 1, 2, 0);
        Keep(CallWith(program, "sceKernelCreateSema", A0, "name", 0x200, 0, 1, 0));
        Keep(CallWith(program, "sceKernelCreateSema", A0, 0, 0, 0, 1, 0));
        Keep(CallWith(program, "sceKernelWaitSema", A0, 9999, 1, 0));
        Keep(CallObject(program, "sceKernelWaitSema", 0, 0));
        Keep(CallObject(program, "sceKernelWaitSema", 3, 0));
        Keep(CallObject(program, "sceKernelSignalSema", 2));
        Keep(CallObject(program, "sceKernelCancelSema", 3, 0));
        Keep(CallObject(program, "sceKernelWaitSema", 2, "timeout"));
        Keep(CallObject(program, "sceKernelWaitSema", 1, 0));
        ExitGame(program);

        Assert.Equal(
            [
                CompatKernelError.IllegalAttributes, CompatKernelError.Error, CompatKernelError.UnknownSemaphoreId, CompatKernelError.IllegalCount, CompatKernelError.IllegalCount,
                CompatKernelError.SemaphoreOverflow, CompatKernelError.IllegalCount, CompatKernelError.WaitTimeout, 0,
            ],
            RunSync(program, 9));
        Assert.Equal(0u, Word(program, "timeout"));
    }

    /// <summary>An event flag wakes the thread whose bits are there, all of them or any, gives it the pattern as it was and
    /// clears what its mode says.</summary>
    [Theory]
    [InlineData(0u, 0x1u, "", 0xEEu, 0x1u)]
    [InlineData(0u, 0x7u, "A", 0x7u, 0x7u)]
    [InlineData(ClearBits, 0x7u, "A", 0x7u, 0x4u)]
    [InlineData(ClearAll, 0x7u, "A", 0x7u, 0x0u)]
    [InlineData(Any, 0x5u, "A", 0x5u, 0x5u)]
    [InlineData(Any | ClearBits, 0x5u, "A", 0x5u, 0x4u)]
    [InlineData(Any, 0x4u, "", 0xEEu, 0x4u)]
    public void AnEventFlagWakesWhoWantsItsBits(uint mode, uint set, string expected, uint pattern, uint left)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateEventFlag", 0, 0, 0);
        StartAndYield(program, "A", 0x30);
        Yield(CallObject(program, "sceKernelSetEventFlag", set));
        CallObject(program, "sceKernelReferEventFlagStatus", "status");
        Waiter(ExitGame(program), "A", "sceKernelWaitEventFlag", 3, mode, "out", 0);

        RunSync(program, 0);

        Assert.Equal((expected, pattern, left), (Output, Word(program, "out"), Word(program, "status", 11)));
        Assert.Equal((52u, expected.Length == 0 ? 1u : 0u), (Word(program, "status"), Word(program, "status", 12)));
    }

    /// <summary>Two threads on one flag: only with the attribute, and the first's clear takes the bits from the second.</summary>
    [Theory]
    [InlineData(0u, "BA", CompatKernelError.EventFlagMultipleWait)]
    [InlineData(Multiple, "AB", CompatKernelError.WaitDeleted)]
    public void AnEventFlagTakesOneWaiterUnlessItSaysMore(uint attributes, string expected, uint second)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateEventFlag", attributes, 0, 0);
        StartAndYield(StartAndYield(program, "A", 0x30), "B", 0x30);
        Yield(CallObject(program, "sceKernelSetEventFlag", 1));
        Yield(Keep(CallObject(program, "sceKernelDeleteEventFlag")));
        Keep(CallObject(program, "sceKernelSetEventFlag", 1));
        Waiter(Waiter(ExitGame(program), "A", "sceKernelWaitEventFlag", 1, ClearAll, 0, 0), "B", "sceKernelWaitEventFlagCB", 1, 0, 0, 0);

        Assert.Equal([0u, CompatKernelError.UnknownEventFlagId], RunSync(program, 2));
        Assert.Equal((expected, 0u, second), (Output, Word(program, "result A"), Word(program, "result B")));
    }

    /// <summary>The event flag calls' errors, a timeout (the pattern still comes out), clear and cancel.</summary>
    [Fact]
    public void EventFlagCallsAnswerTheConsolesErrors()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateEventFlag", 0, 6, 0);
        Keep(CallWith(program, "sceKernelCreateEventFlag", A0, "name", 0x100, 0, 0));
        Keep(CallWith(program, "sceKernelPollEventFlag", A0, 9999, 1, 0, 0));
        Keep(CallObject(program, "sceKernelPollEventFlag", 0, 0, 0));
        Keep(CallObject(program, "sceKernelPollEventFlag", 1, 0x40, 0));
        Keep(CallObject(program, "sceKernelPollEventFlag", 1, ClearAll | ClearBits, 0));
        Keep(CallObject(program, "sceKernelPollEventFlag", 1, 0, "results end"));
        Keep(CallObject(program, "sceKernelPollEventFlag", 2, 0, 0));
        Keep(CallObject(program, "sceKernelWaitEventFlag", 1, 0, "out", "timeout"));
        Keep(CallObject(program, "sceKernelClearEventFlag", 4));
        Keep(CallObject(program, "sceKernelPollEventFlag", 2, 0, 0));
        StartAndYield(program, "A", 0x30);
        Yield(Keep(CallObject(program, "sceKernelCancelEventFlag", 8, "timeout")));
        Keep(CallObject(program, "sceKernelPollEventFlag", 8, 0, 0));
        Waiter(ExitGame(program), "A", "sceKernelWaitEventFlag", 1, 0, 0, 0).Data("results end", new byte[4]);

        Assert.Equal(
            [
                CompatKernelError.IllegalAttributes, CompatKernelError.UnknownEventFlagId, CompatKernelError.EventFlagIllegalPattern, CompatKernelError.IllegalMode,
                CompatKernelError.IllegalMode, CompatKernelError.EventFlagCondition, 0, CompatKernelError.WaitTimeout, 0, CompatKernelError.EventFlagCondition, 0, 0,
            ],
            RunSync(program, 12));
        Assert.Equal((6u, 6u, 1u, CompatKernelError.WaitCancelled), (Word(program, "results end"), Word(program, "out"), Word(program, "timeout"), Word(program, "result A")));
    }

    /// <summary>A title that stopped for good says in the F8 what each thread waits for.</summary>
    [Fact]
    public void AnIdleTitleSaysWhatItWaitsFor()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 0, 1, 0);
        CallObject(program, "sceKernelWaitSema", 1, 0).Text("name", "object").Data("object", new byte[4]).Data("results", []);
        CompatModule module = Load(program.Build());

        Run(module);

        Assert.Equal(CompatKernelState.Idle, _kernel.State);
        Assert.Contains($"compat kernel: idle threads: root Semaphore {Word(program, "object")}", _kernel.DiagnosticLines());
    }
}
