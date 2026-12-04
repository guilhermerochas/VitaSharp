using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The compat kernel's callbacks: when they run, with what, and how the wait they interrupt goes on.</summary>
public sealed partial class CompatKernelTests
{
    /// <summary>A thread's beginning: it makes a callback, whose id goes to "callback id", and goes on with what follows.</summary>
    private static CompatPrxBuilder MakeCallback(CompatPrxBuilder program)
    {
        return CallWith(program, "sceKernelCreateCallback", A0, "name", "callback", 0x77).Address(T0, "callback id").Code(Sw(V0, T0, 0));
    }

    /// <summary>The callback: keeps its arguments, does <paramref name="body"/>, writes "c" and returns.</summary>
    private static CompatPrxBuilder Callback(CompatPrxBuilder program, int result, Action<CompatPrxBuilder>? body = null)
    {
        program.Label("callback").Code(Addiu(Sp, Sp, -16), Sw(Ra, Sp, 0)).Address(T0, "arguments").Code(Sw(A0, T0, 0), Sw(A1, T0, 4), Sw(A2, T0, 8));
        body?.Invoke(program);
        return Print(program, "text c", 1).Code(Lw(Ra, Sp, 0), Addiu(Sp, Sp, 16), RType(0x08, 0, Ra, 0), Addiu(V0, Zero, result))
            .Text("text c", "c").Data("arguments", new byte[12]).Data("callback id", new byte[4]);
    }

    private static CompatPrxBuilder CallCallback(CompatPrxBuilder program, string function, params object[] arguments)
    {
        program.Address(A0, "callback id").Code(Lw(A0, A0, 0));
        return CallWith(program, function, A1, arguments);
    }

    /// <summary>Every wait with callbacks: a notified callback of a worse thread waits for the core, runs once with the
    /// number of notifications and the last argument, and the wait goes on. A plain wait runs none.</summary>
    [Theory]
    [InlineData("Sema", "sceKernelWaitSemaCB", "cA")]
    [InlineData("Sema", "sceKernelWaitSema", "A")]
    [InlineData("EventFlag", "sceKernelWaitEventFlagCB", "cA")]
    [InlineData("EventFlag", "sceKernelWaitEventFlag", "A")]
    [InlineData("Mutex", "sceKernelLockMutexCB", "cA")]
    [InlineData("Mutex", "sceKernelLockMutex", "A")]
    [InlineData("Mbx", "sceKernelReceiveMbxCB", "cA")]
    [InlineData("Mbx", "sceKernelReceiveMbx", "A")]
    [InlineData("Fpl", "sceKernelAllocateFplCB", "cA")]
    [InlineData("Fpl", "sceKernelAllocateFpl", "A")]
    [InlineData("Vpl", "sceKernelAllocateVplCB", "cA")]
    [InlineData("Vpl", "sceKernelAllocateVpl", "A")]
    [InlineData("MsgPipe", "sceKernelReceiveMsgPipeCB", "cA")]
    [InlineData("MsgPipe", "sceKernelReceiveMsgPipe", "A")]
    [InlineData("MsgPipe", "sceKernelSendMsgPipeCB", "cA")]
    [InlineData("MsgPipe", "sceKernelSendMsgPipe", "A")]
    public void ACallbackRunsInsideAWait(string type, string wait, string expected)
    {
        (object[] create, object[] arguments) = type switch
        {
            "Sema" => (new object[] { 0, 0, 1, 0 }, new object[] { 1, 0 }),
            "EventFlag" => ([0, 0, 0], [1, 0, 0, 0]),
            "Mutex" => ([0, 1, 0], [1, 0]),
            "Mbx" => ([0, 0], ["out", 0]),
            "Fpl" => ([2, 0, 16, 1, 0], ["out", 0]),
            "MsgPipe" => ([2, 0, 0, 0], ["out", 1, 0, 0, 0]),
            _ => ([2, 0, 0x100, 0], new object[] { 0xD8, "out", 0 }),
        };
        CompatPrxBuilder program = WithObject("sceKernelCreate" + type, create);
        if (type is "Fpl" or "Vpl")
        {
            // nothing is left for the waiting thread
            CallObject(program, "sceKernelTryAllocate" + type, type == "Fpl" ? ["out"] : [0xD8, "out"]);
        }

        StartAndYield(program, "start", 0x30);
        Keep(CallCallback(program, "sceKernelNotifyCallback", 5));
        Keep(CallCallback(program, "sceKernelNotifyCallback", 6));
        Keep(CallCallback(program, "sceKernelGetCallbackCount"));
        Yield(program);
        Keep(CallCallback(program, "sceKernelGetCallbackCount"));
        Yield(Keep(CallObject(program, "sceKernelDelete" + type)));
        Waiter(MakeCallback(Callback(ExitGame(program), 0).Label("start")), "A", wait, arguments);

        uint[] results = RunSync(program, 5);

        bool ran = expected.Length == 2;
        Assert.Equal([0u, 0u, 2u, ran ? 0u : 2u, 0u], results);
        Assert.Equal(expected, Output);
        Assert.Equal(CompatKernelError.WaitDeleted, Word(program, "result A"));
        Assert.Equal(ran ? [2u, 6u, 0x77u] : [0u, 0u, 0u], new[] { 0, 1, 2 }.Select(i => Word(program, "arguments", i)));
    }

    /// <summary>The thread waits, sleep and delay, with a callback in the middle of each.</summary>
    [Theory]
    [InlineData("sceKernelSleepThreadCB", 1_000_000)]
    [InlineData("sceKernelSleepThreadCB", 777)]
    [InlineData("sceKernelDelayThreadCB", 1_000_000)]
    [InlineData("sceKernelDelayThreadCB", 777)]
    public void ACallbackRunsInAThreadsOwnWait(string wait, int slice)
    {
        CompatPrxBuilder program = new("sync");
        StartAndYield(program, "start", 0x18);
        CallCallback(program, "sceKernelNotifyCallback", 5);
        Print(program, "text m", 1).Code(Addu(A0, S0, Zero)).Call(Threads, "sceKernelWakeupThread").Set(A0, 60_000).Call(Threads, "sceKernelDelayThread");
        ExitGame(program).Text("text m", "m");
        MakeCallback(Callback(program, 0).Label("start")).Set(A0, 40_000).Call(Threads, wait);
        Print(program, "text A", 1).Call(Threads, "sceKernelExitThread").Text("text A", "A");

        RunSync(program, 0, slice);

        // a better thread's callback runs before the notifying call returns
        Assert.Equal(("cmA", 1u), (Output, Word(program, "arguments")));
    }

    /// <summary>A wait for a thread's end goes on after the callback, and answers the thread's exit status.</summary>
    [Fact]
    public void ACallbackRunsWhileWaitingForAThreadsEnd()
    {
        CompatPrxBuilder program = new("sync");
        StartAndYield(program, "start", 0x18);
        CallCallback(program, "sceKernelNotifyCallback", 5);
        Print(program, "text m", 1).Set(A0, 60_000).Call(Threads, "sceKernelDelayThread");
        ExitGame(program).Text("text m", "m");
        StartThread(MakeCallback(Callback(program, 0).Label("start")), "ending", 0x30).Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0)).Call(Threads, "sceKernelWaitThreadEndCB")
            .Address(T0, "result A").Code(Sw(V0, T0, 0));
        Print(program, "text A", 1).Call(Threads, "sceKernelExitThread").Text("text A", "A").Data("result A", new byte[4]);
        program.Label("ending").Set(A0, 20_000).Call(Threads, "sceKernelDelayThread").Code(Addiu(A0, Zero, 7)).Call(Threads, "sceKernelExitThread");

        RunSync(program, 0);

        Assert.Equal(("cmA", 7u), (Output, Word(program, "result A")));
    }

    /// <summary>What a callback does counts for the wait it interrupts: a semaphore it signals is taken, and the time it
    /// spends is part of the timeout.</summary>
    [Theory]
    [InlineData("sceKernelSignalSema", 0u)]
    [InlineData("sceKernelDelayThread", CompatKernelError.WaitTimeout)]
    public void AWaitGoesOnWithWhatTheCallbackDid(string inCallback, uint expected)
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateSema", 0, 0, 1, 0);
        StartAndYield(program, "start", 0x18);
        CallCallback(program, "sceKernelNotifyCallback", 0).Set(A0, 90_000).Call(Threads, "sceKernelDelayThread");
        Callback(ExitGame(program), 0, body => _ = inCallback == "sceKernelSignalSema"
            ? CallObject(body, inCallback, 1)
            : body.Set(A0, 50_000).Call(Threads, inCallback));
        Waiter(MakeCallback(program.Label("start")), "A", "sceKernelWaitSemaCB", 1, "long").Data("long", [0x40, 0x9C, 0, 0]);

        RunSync(program, 0);

        Assert.Equal(("cA", expected), (Output, Word(program, "result A")));
    }

    /// <summary>Asking for callbacks: 1 when some ran (the caller's registers stay), 0 without any; not from a callback. One
    /// that returns anything but 0 is gone; its errors.</summary>
    [Fact]
    public void ACheckRunsTheCallersOwnCallbacks()
    {
        CompatPrxBuilder program = MakeCallback(new CompatPrxBuilder("sync").Address(S1, "results"));
        Keep(program.Call(Threads, "sceKernelCheckCallback"));
        CallCallback(program, "sceKernelNotifyCallback", 3);
        Keep(CallCallback(program, "sceKernelReferCallbackStatus", "status"));
        Keep(program.Call(Threads, "sceKernelCheckCallback"));
        Keep(CallCallback(program, "sceKernelNotifyCallback", 3));
        Keep(CallWith(program, "sceKernelCreateCallback", A0, "name", "callback", 0));
        program.Address(T0, "callback id").Code(Sw(V0, T0, 0));
        Keep(CallCallback(program, "sceKernelNotifyCallback", 3));
        Keep(CallCallback(program, "sceKernelCancelCallback"));
        Keep(program.Call(Threads, "sceKernelCheckCallback"));
        Keep(CallCallback(program, "sceKernelDeleteCallback"));
        Keep(CallCallback(program, "sceKernelDeleteCallback"));
        Callback(ExitGame(program), 1, body => body.Call(Threads, "sceKernelCheckCallback").Address(T0, "out").Code(Sw(V0, T0, 0)));

        uint[] results = RunSync(program, 10);

        Assert.Equal([0u, 0u, 1u, CompatKernelError.UnknownCallbackId], results[..4]);
        Assert.Equal([0u, 0u, 0u, 0u, CompatKernelError.UnknownCallbackId], results[5..]);
        Assert.Equal(("c", CompatKernelError.IllegalContext), (Output, Word(program, "out")));
        Assert.Equal([56u, 0x77u, 1u, 3u], new[] { 0, 11, 12, 13 }.Select(i => Word(program, "status", i)));
    }

    /// <summary>The F8 names each object, whose it is and who waits for it, and the callbacks still to run.</summary>
    [Fact]
    public void TheF8ListsTheObjectsAndThePendingCallbacks()
    {
        CompatPrxBuilder program = WithObject("sceKernelCreateMutex", 0, 1, 0);
        StartAndYield(MakeCallback(program), "A", 0x30);
        CallCallback(program, "sceKernelNotifyCallback", 9).Call(Threads, "sceKernelSleepThread");
        Waiter(Callback(program, 0), "A", "sceKernelLockMutex", 1, 0).Text("name", "object").Data("object", new byte[4]).Data("results", []);

        Run(Load(program.Build()));

        IReadOnlyList<string> lines = _kernel.DiagnosticLines();
        Assert.Equal(CompatKernelState.Idle, _kernel.State);
        Assert.Contains($"compat kernel: object {Word(program, "object")} mutex object: owner root, waiting object", lines);
        Assert.Contains($"compat kernel: pending callback {Word(program, "callback id")} object: thread root, notified 1, argument 0x9", lines);
    }
}
