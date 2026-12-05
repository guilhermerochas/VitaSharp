using VitaSharp.Core.Compat.Kernel;
using VitaSharp.Core.SaveState;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The asynchronous file calls. The answers are the ones pspautotests' io/async recorded on a PSP, with no SDK
/// version and with one above 2.06.</summary>
public partial class CompatKernelTests
{
    private const uint RefusingSdk = 0x06060010;
    private const uint ReadWrite = 3;
    private const uint QueuedPriority = 0x70;
    private const uint FastPriority = 0x10;
    private const uint FileBusy = 0x80020329;
    private const uint NoOperation = 0x8002032A;
    private const uint BadFile = 0x80020323;

    /// <summary>function(the file in $s0, arguments...): a number or the address of a label; the answer goes to "results".</summary>
    private static CompatPrxBuilder AsyncCall(CompatPrxBuilder program, string function, params object[] arguments)
    {
        program.Code(Addu(A0, S0, Zero));
        for (int i = 0; i < arguments.Length; i++)
        {
            _ = arguments[i] is string label ? program.Address(A1 + i, label) : program.Set(A1 + i, Convert.ToUInt32(arguments[i], null));
        }

        return Keep(program.Call(FileCalls, function));
    }

    /// <summary>The same for a call that takes the operation's result: its 64 bits follow the answer.</summary>
    private static CompatPrxBuilder TakeResult(CompatPrxBuilder program, string function, params object[] arguments)
    {
        return AsyncCall(program, function, [.. arguments, "taken"]).Address(T0, "taken")
            .Code(Lw(T1, T0, 0), Sw(T1, S1, 0), Lw(T1, T0, 4), Sw(T1, S1, 4), Addiu(S1, S1, 8));
    }

    /// <summary>A title of an SDK version with a file of 8 bytes open, whose operations have a priority.</summary>
    private CompatPrxBuilder WithFile(uint sdk = 0, uint priority = FastPriority, uint flags = ReadWrite)
    {
        _host.Files["/file"] = "abcdefgh"u8.ToArray();
        CompatPrxBuilder program = new("title");
        program.Set(A0, sdk).Call(MemoryCalls, "sceKernelSetCompiledSdkVersion606").Address(S1, "results");
        OpenFile(program, "path", flags);
        return AsyncCall(program, "sceIoChangeAsyncPriority", priority).Address(S1, "results");
    }

    private static CompatPrxBuilder WithData(CompatPrxBuilder program)
    {
        return program.Text("path", "ms0:/file").Data("buffer", new byte[16]).Data("taken", [.. Enumerable.Repeat((byte)0xFF, 8)]);
    }

    private void AssertAnswers(CompatPrxBuilder program, params uint[] expected)
    {
        Assert.Equal(expected.Select(answer => $"{answer:X8}"), RunTitle(WithData(program), expected.Length).Select(answer => $"{answer:X8}"));
        Assert.Equal(0, _host.OpenCount);
    }

    private static CompatPrxBuilder CloseAndExit(CompatPrxBuilder program)
    {
        return ExitGame(program.Code(Addu(A0, S0, Zero)).Call(FileCalls, "sceIoClose"));
    }

    /// <summary>Each call that takes a result takes it once; without an operation there is none to wait for.</summary>
    [Theory]
    [InlineData("sceIoWaitAsync")]
    [InlineData("sceIoWaitAsyncCB")]
    [InlineData("sceIoGetAsyncStat")]
    [InlineData("sceIoPollAsync")]
    public void AnAsynchronousResultIsTakenOnce(string take)
    {
        object[] mode = take == "sceIoGetAsyncStat" ? [0] : [];
        CompatPrxBuilder program = WithFile();
        AsyncCall(program, take, [.. mode, "taken"]);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        Yield(program);
        TakeResult(program, take, mode);
        AsyncCall(program, take, [.. mode, "taken"]);

        AssertAnswers(CloseAndExit(program), NoOperation, 0, 0, 5, 0, NoOperation);
        Assert.Equal("abcde", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("buffer")));
    }

    /// <summary>Reads, writes and both seeks, one after the other, move the same place; its 64 bits come out whole.</summary>
    [Fact]
    public void AsynchronousOperationsShareTheFilesPlace()
    {
        CompatPrxBuilder program = WithFile();
        TakeResult(AsyncCall(program, "sceIoReadAsync", "buffer", 2), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoLseek32Async", 1, 1), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoWriteAsync", "text", 2), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoLseekAsync", 0, 1, 0, 1), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoReadAsync", "buffer", 2), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoLseek32Async", 0xFFFFFFFF, 0), "sceIoWaitAsync");
        TakeResult(AsyncCall(program, "sceIoReadAsync", 0, 2), "sceIoWaitAsync");

        AssertAnswers(
            CloseAndExit(program).Text("text", "XY"),
            0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 2, 0, 0, 0, 6, 0, 0, 0, 2, 0, 0, 0, 0x80010016, 0xFFFFFFFF, 0, 0, 0x80010016, 0xFFFFFFFF);
        Assert.Equal("abcXYfgh"u8.ToArray(), _host.Files["/file"]);
    }

    /// <summary>One operation per file: whether it has not begun or nobody took its result, every other call is refused.</summary>
    [Theory]
    [InlineData(QueuedPriority)]
    [InlineData(FastPriority)]
    public void ABusyFileRefusesOtherCalls(uint priority)
    {
        CompatPrxBuilder program = WithFile(priority: priority);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        if (priority == FastPriority)
        {
            Yield(program);
        }

        AsyncCall(program, "sceIoRead", "buffer", 1);
        AsyncCall(program, "sceIoWrite", "buffer", 1);
        AsyncCall(program, "sceIoLseek32", 0, 0);
        AsyncCall(program, "sceIoReadAsync", "buffer", 1);
        AsyncCall(program, "sceIoWriteAsync", "buffer", 1);
        AsyncCall(program, "sceIoLseek32Async", 0, 0);
        AsyncCall(program, "sceIoCloseAsync");
        AsyncCall(program, "sceIoChangeAsyncPriority", QueuedPriority);
        TakeResult(program, "sceIoWaitAsync");

        AssertAnswers(CloseAndExit(program), 0, FileBusy, FileBusy, FileBusy, FileBusy, FileBusy, FileBusy, FileBusy, 0, 0, 5, 0);
    }

    /// <summary>An operation that has not begun is polled as "1".</summary>
    [Fact]
    public void AnOperationThatHasNotBegunIsStillBusy()
    {
        CompatPrxBuilder program = WithFile(priority: QueuedPriority);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        AsyncCall(program, "sceIoPollAsync", "taken");
        AsyncCall(program, "sceIoGetAsyncStat", 1, "taken");
        TakeResult(program, "sceIoWaitAsync");

        AssertAnswers(CloseAndExit(program), 0, 1, 1, 0, 5, 0);
    }

    /// <summary>A file opened asynchronously has its id at once; one that is not there has it until the error is taken.</summary>
    [Theory]
    [InlineData("ms0:/file", 3u, 0u, NoOperation, 5u, 0u)]
    [InlineData("ms0:/missing", 0x80010002u, 0xFFFFFFFFu, BadFile, BadFile, BadFile)]
    public void AFileOpensAsynchronously(string path, uint low, uint high, uint again, uint read, uint close)
    {
        _host.Files["/file"] = "abcdefgh"u8.ToArray();
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        PathCall(program, "sceIoOpenAsync", "name", ReadOnly, 0x1FF).Code(Addu(S0, V0, Zero));
        TakeResult(program, "sceIoWaitAsync");
        AsyncCall(program, "sceIoWaitAsync", "taken");
        AsyncCall(program, "sceIoRead", "buffer", 5);
        AsyncCall(program, "sceIoClose");

        AssertAnswers(ExitGame(program).Text("name", path), 3, 0, low, high, again, read, close);
    }

    /// <summary>A file closed asynchronously is there until the result is taken, or until it is closed again.</summary>
    [Theory]
    [InlineData(FastPriority, false)]
    [InlineData(FastPriority, true)]
    [InlineData(QueuedPriority, false)]
    [InlineData(QueuedPriority, true)]
    public void AFileClosesAsynchronously(uint priority, bool closesAgain)
    {
        CompatPrxBuilder program = WithFile(priority: priority);
        AsyncCall(program, "sceIoCloseAsync");
        if (priority == FastPriority)
        {
            Yield(program);
        }

        if (closesAgain)
        {
            AsyncCall(program, "sceIoClose");
            AsyncCall(program, "sceIoWaitAsync", "taken");
            AssertAnswers(ExitGame(program), 0, 0, BadFile);
            return;
        }

        TakeResult(program, "sceIoWaitAsync");
        AsyncCall(program, "sceIoWaitAsync", "taken");
        AsyncCall(program, "sceIoClose");
        AssertAnswers(ExitGame(program), 0, 0, 0, 0, BadFile, BadFile);
    }

    /// <summary>A close with an operation that has not begun or whose result waits: an old title loses it and whoever waits for
    /// it is told, a new one is refused.</summary>
    [Theory]
    [InlineData(0u, QueuedPriority)]
    [InlineData(0u, FastPriority)]
    [InlineData(RefusingSdk, QueuedPriority)]
    [InlineData(RefusingSdk, FastPriority)]
    public void AFileClosesWithAnOperationPending(uint sdk, uint priority)
    {
        CompatPrxBuilder program = WithFile(sdk, priority);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        if (priority == FastPriority)
        {
            Yield(program);
        }

        AsyncCall(program, "sceIoClose");
        if (sdk == 0)
        {
            AsyncCall(program, "sceIoPollAsync", "taken");
            AsyncCall(program, "sceIoClose");
            AssertAnswers(ExitGame(program), 0, 0, BadFile, BadFile);
            Assert.Equal(priority == FastPriority ? 'a' : 0u, Words(program, "buffer", 1)[0] & 0xFF);
            return;
        }

        TakeResult(program, "sceIoWaitAsync");
        AsyncCall(program, "sceIoClose");
        AssertAnswers(ExitGame(program), 0, FileBusy, 0, 5, 0, 0);
    }

    /// <summary>A thread that waits as an old title closes the file: with nothing begun it gets "deleted" and no result.</summary>
    [Fact]
    public void AWaiterIsToldOfTheClose()
    {
        CompatPrxBuilder program = WithFile(priority: QueuedPriority);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        StartThread(program, "waiter", 0x18).Code(Addiu(S0, Zero, 3));
        AsyncCall(program, "sceIoClose");
        ExitGame(Yield(program)).Text("name", "waiter").Data("waited", new byte[12]).Label("waiter").Address(S1, "waited").Code(Addiu(S0, Zero, 3));
        TakeResult(program, "sceIoWaitAsync").Call(Threads, "sceKernelExitThread");

        AssertAnswers(program, 0, 0);
        Assert.Equal([CompatKernelError.WaitDeleted, 0xFFFFFFFF, 0xFFFFFFFF], Words(program, "waited", 3));
    }

    /// <summary>ScePspemu has the read: the F8 says so, a save waits, an old title's close comes after the result, and a new
    /// one's is refused.</summary>
    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(RefusingSdk, FileBusy)]
    public void AnOperationUnderWayEndsBeforeTheClose(uint sdk, uint close)
    {
        CompatPrxBuilder program = WithFile(sdk);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        StartThread(program, "waiter", 0x18).Address(T0, "thread").Code(Sw(S0, T0, 0), Addiu(S0, Zero, 3));
        AsyncCall(program, "sceIoClose").Address(A0, "thread").Code(Lw(A0, A0, 0), Addiu(A1, Zero, 0)).Call(Threads, "sceKernelWaitThreadEnd");
        ExitGame(program).Text("name", "waiter").Data("waited", new byte[12]).Data("thread", new byte[4]).Data("results", new byte[8])
            .Label("waiter").Address(S1, "waited").Code(Addiu(S0, Zero, 3));
        TakeResult(program, "sceIoWaitAsync").Call(Threads, "sceKernelExitThread");
        _host.Files[TitleDirectory + "/EBOOT.PBP"] = WithData(program).Build();
        _host.SetTitle("ms0:" + TitleDirectory + "/EBOOT.PBP");
        _kernel.ConnectToHost();
        for (int i = 0; i < 100_000 && _host.Commands.Count(command => command == 0xC67) < 2; i++)
        {
            RunKernel(1);
        }

        _host.Answers = false;
        RunKernel(1_000_000);

        Assert.Equal(CompatKernelState.Running, _kernel.State);
        string lines = string.Join('\n', _kernel.DiagnosticLines());
        Assert.Contains("pending request Read ms0:/file: thread SceIofileAsync, since ", lines, StringComparison.Ordinal);
        Assert.Contains("file operation ms0:/file: owner none, Read of file 3 Running, waiting waiter", lines, StringComparison.Ordinal);
        Assert.Throws<SnapshotRetryException>(() => Save(_kernel));

        _host.Answers = true;
        _host.AnswerAll();
        RunKernel(1_000_000);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal([0u, close], Words(program, "results", 2));
        Assert.Equal([0u, 5u, 0u], Words(program, "waited", 3));
    }

    /// <summary>A state saved with an operation that has not begun, or whose result nobody took, goes on from there.</summary>
    [Theory]
    [InlineData(QueuedPriority, "Queued")]
    [InlineData(FastPriority, "Done")]
    public void APendingOperationIsSaved(uint priority, string expected)
    {
        CompatPrxBuilder program = WithFile(priority: priority);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5).Address(T0, "go").Code(Lw(T1, T0, 0), Beq(T1, Zero, -2), Nop);
        TakeResult(program, "sceIoWaitAsync");
        CloseAndExit(program).Data("go", new byte[4]).Data("results", new byte[16]);
        StartTitle(WithData(program).Build());
        Assert.Equal(CompatKernelState.Running, _kernel.State);
        Assert.Contains($"Read of file 3 {expected}, waiting none", string.Join('\n', _kernel.DiagnosticLines()), StringComparison.Ordinal);

        CompatKernel before = _kernel;
        LoadState(Save(_kernel));
        CompatStateComparer.AssertSame(before, _kernel);
        _core.Bus.Write32(_kernel.Modules[0].Address + program.OffsetOf("go"), 1);
        RunKernel(1_000_000);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal([0u, 0u, 5u, 0u], Words(program, "results", 4));
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>The callback runs on the thread that made it, in its next wait with callbacks: not for a result that is
    /// already there, and before one that is not.</summary>
    [Fact]
    public void AnOperationsEndNotifiesTheCallback()
    {
        CompatPrxBuilder program = MakeCallback(WithFile()).Address(A1, "callback id").Code(Lw(A1, A1, 0), Addu(A0, S0, Zero), Addiu(A2, Zero, 0x55));
        Keep(program.Call(FileCalls, "sceIoSetAsyncCallback"));
        AsyncCall(program, "sceIoReadAsync", "buffer", 1);
        TakeResult(Yield(program), "sceIoWaitAsyncCB");
        Keep(Print(program, "text m", 1).Call(Threads, "sceKernelCheckCallback"));
        AsyncCall(program, "sceIoReadAsync", "buffer", 1);
        TakeResult(program, "sceIoWaitAsyncCB");
        Print(program, "text m", 1);
        AsyncCall(program, "sceIoSetAsyncCallback", 0, 0);
        AsyncCall(program, "sceIoSetAsyncCallback", 0x12345, 0);
        Callback(CloseAndExit(program).Text("text m", "m").Text("name", "callback"), 0);

        AssertAnswers(program, 0, 0, 0, 1, 0, 1, 0, 0, 1, 0, 0x800200D2, 0x800200D2);
        Assert.Equal("mccm", Output);
        Assert.Equal([1u, 0x55u, 0x77u], Words(program, "arguments", 3));
    }

    /// <summary>With the dispatch suspended a result that is there is taken, and nothing waits for one that is not. The first
    /// operation of a file starts its thread, which ends the suspension.</summary>
    [Theory]
    [InlineData(FastPriority, "sceIoWaitAsync", 0u)]
    [InlineData(FastPriority, "sceIoPollAsync", 0u)]
    [InlineData(QueuedPriority, "sceIoWaitAsync", 0x800201A7u)]
    [InlineData(QueuedPriority, "sceIoWaitAsyncCB", 0x800201A7u)]
    [InlineData(QueuedPriority, "sceIoPollAsync", 1u)]
    public void AResultIsTakenWithoutDispatch(uint priority, string take, uint expected)
    {
        CompatPrxBuilder program = WithFile(priority: priority);
        Keep(program.Call(Threads, "sceKernelSuspendDispatchThread"));
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        Keep(program.Call(Threads, "sceKernelSuspendDispatchThread"));
        program.Set(A0, 1).Call(Threads, "sceKernelResumeDispatchThread");
        if (priority == FastPriority)
        {
            Yield(program);
        }

        program.Call(Threads, "sceKernelSuspendDispatchThread");
        AsyncCall(program, take, "taken");
        AsyncCall(program, "sceIoClose").Set(A0, 1).Call(Threads, "sceKernelResumeDispatchThread");

        AssertAnswers(CloseAndExit(program), 1, 0, 1, expected, 0x800201A7);
    }

    /// <summary>An interrupt handler gets nothing, and the result stays.</summary>
    [Theory]
    [InlineData("sceIoPollAsync")]
    [InlineData("sceIoWaitAsync")]
    [InlineData("sceIoClose")]
    [InlineData("sceIoReadAsync")]
    public void AnInterruptHandlerTakesNoResult(string function)
    {
        CompatPrxBuilder program = WithFile(RefusingSdk);
        AsyncCall(program, "sceIoReadAsync", "buffer", 5);
        program.Set(A0, 1000).Address(A1, "handler").Set(A2, 0).Call(Threads, "sceKernelSetAlarm").Set(A0, 5000).Call(Threads, "sceKernelDelayThread");
        TakeResult(program, "sceIoWaitAsync");
        CloseAndExit(program).Label("handler").Code(Addiu(Sp, Sp, -16), Sw(Ra, Sp, 0), Addiu(A0, Zero, 3)).Address(A1, "taken").Set(A2, 1).Call(FileCalls, function)
            .Address(T0, "handled").Code(Sw(V0, T0, 0), Lw(Ra, Sp, 0), Addiu(Sp, Sp, 16), RType(0x08, 0, Ra, 0), Addiu(V0, Zero, 0)).Data("handled", new byte[4]);

        AssertAnswers(program, 0, 0, 5, 0);
        Assert.Equal(CompatKernelError.IllegalContext, Words(program, "handled", 1)[0]);
    }

    /// <summary>Only an operation of a better priority runs while the asking thread keeps the core. Without one of its own it
    /// has the priority of the file's first asking thread, or from SDK 4.02 on of each.</summary>
    [Theory]
    [InlineData(0u, 0xFFFFFFFFu, 0x30, 1u)]
    [InlineData(0u, 0xFFFFFFFFu, 0x40, 0u)]
    [InlineData(RefusingSdk, 0xFFFFFFFFu, 0x40, 1u)]
    [InlineData(0u, 0x40u, 0x38, 1u)]
    [InlineData(0u, 0x40u, 0x48, 0u)]
    [InlineData(RefusingSdk, 0x40u, 0x48, 0u)]
    public void AnOperationRunsAtItsPriority(uint sdk, uint priority, int second, uint expected)
    {
        CompatPrxBuilder program = WithFile(sdk, priority);
        foreach (int worker in new[] { 0x30, second })
        {
            StartThread(program, "worker", worker).Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0)).Call(Threads, "sceKernelWaitThreadEnd");
            program.Code(Addiu(S0, Zero, 3));
            TakeResult(program, "sceIoWaitAsync").Address(S1, "results");
        }

        CloseAndExit(program).Text("name", "worker").Data("polled", new byte[4]).Data("results", new byte[12])
            .Label("worker").Code(Addiu(A0, Zero, 3)).Address(A1, "buffer").Set(A2, 1).Call(FileCalls, "sceIoReadAsync")
            .Set(T0, 1_000_000).Code(Addiu(T0, T0, -1), Beq(T0, Zero, 2), Nop, Beq(Zero, Zero, -4), Nop)
            .Code(Addiu(A0, Zero, 3)).Address(A1, "worker taken").Call(FileCalls, "sceIoPollAsync").Address(T0, "polled").Code(Sw(V0, T0, 0))
            .Code(Addiu(A0, Zero, 3)).Address(A1, "buffer").Set(A2, 1).Call(FileCalls, "sceIoReadAsync").Call(Threads, "sceKernelExitThread")
            .Data("worker taken", new byte[8]);
        StartTitle(WithData(program).Build(), 100_000_000);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal(expected, Words(program, "polled", 1)[0]);
    }

    /// <summary>What each call answers to what is none.</summary>
    [Fact]
    public void AWrongUseOfTheAsynchronousCallsAnswersAsAPsp()
    {
        CompatPrxBuilder program = WithFile(RefusingSdk, flags: ReadOnly);
        PathCall(program, "sceIoOpenAsync", "bad device", ReadOnly);
        AsyncCall(program, "sceIoWriteAsync", "buffer", 1);
        AsyncCall(program, "sceIoReadAsync", 0x88000000, 1);
        AsyncCall(program, "sceIoLseek32Async", 0, 3);
        AsyncCall(program, "sceIoCancel");
        AsyncCall(program, "sceIoWaitAsync", 0);
        AsyncCall(program, "sceIoPollAsync", 0x88000000);
        foreach (uint priority in new[] { 0xFFFFFFFE, 0u, 7u, 8u, 119u, 120u, 0xFFFFFFFF })
        {
            AsyncCall(program, "sceIoChangeAsyncPriority", priority);
        }

        CloseAndExit(program).Text("bad device", "nodev0:/file");
        AssertAnswers(
            program,
            0x80020321, BadFile, 0x800200D3, 0x80020324, 0x80020325, 0x800200D3, 0x800200D3,
            0x80020193, 0x80020193, 0x80020193, 0, 0, 0x80020193, 0);
    }

    /// <summary>No file, no operation.</summary>
    [Theory]
    [InlineData("sceIoWaitAsync")]
    [InlineData("sceIoPollAsync")]
    [InlineData("sceIoReadAsync")]
    [InlineData("sceIoCloseAsync")]
    [InlineData("sceIoCancel")]
    [InlineData("sceIoChangeAsyncPriority")]
    public void AnAsynchronousCallNeedsAFile(string function)
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        foreach (int file in new[] { -2, 20, 64 })
        {
            program.Code(Addiu(S0, Zero, file));
            AsyncCall(program, function, function == "sceIoChangeAsyncPriority" ? 0x20 : "taken", 0);
        }

        AssertAnswers(ExitGame(program), BadFile, BadFile, BadFile);
    }

    /// <summary>The status goes to ScePspemu whole, with the fields to change.</summary>
    [Fact]
    public void ATitleChangesAFilesStatus()
    {
        _host.Files["/file"] = [];
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        Keep(program.Address(A0, "path").Address(A1, "status").Set(A2, 5).Call(FileCalls, "sceIoChstat"));
        Keep(program.Address(A0, "missing").Address(A1, "status").Set(A2, 5).Call(FileCalls, "sceIoChstat"));
        Keep(program.Address(A0, "path").Set(A1, 0).Set(A2, 5).Call(FileCalls, "sceIoChstat"));
        ExitGame(program).Text("missing", "ms0:/missing").Data("status", [0x6D, 0x21, .. new byte[0x55], 0x77]);

        AssertAnswers(program, 0, 0x80010002, 0x800200D3);
        (string path, byte[] status, uint fields) = Assert.Single(_host.ChangedStatuses);
        Assert.Equal(("/file", 0x58, 0x6D, 0x77, 5u), (path, status.Length, status[0], status[^1], fields));
    }
}
