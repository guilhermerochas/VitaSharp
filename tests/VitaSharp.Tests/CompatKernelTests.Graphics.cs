using VitaSharp.Core.Compat.Ge;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>The GE's display lists: the queue, the stall address, the title's functions at a signal and at a list's end, and
/// the GE's state. The answers are the ones pspautotests' gpu/ge and gpu/signals recorded on a PSP.</summary>
public sealed partial class CompatKernelTests
{
    private const string Graphics = "sceGe_user";
    private const int S3 = 19;
    private const uint Ambient = 0x55000000;
    private const uint NewSdk = 0x06060010;
    private const uint FinishCommand = (uint)GeCommand.Finish << 24;
    private const uint EndCommand = (uint)GeCommand.End << 24;
    private const uint SignalCommand = (uint)GeCommand.Signal << 24;
    private const uint Drawn = 0;
    private const uint Drawing = 2;
    private const uint Stalled = 3;
    private const uint PausedList = 4;

    private static CompatPrxBuilder GraphicsProgram(uint sdk = NewSdk)
    {
        return CallLibrary(new CompatPrxBuilder("graphics").Address(S1, "results"), "SysMemUserForUser", "sceKernelSetCompiledSdkVersion", sdk);
    }

    private static byte[] Commands(params uint[] words)
    {
        return [.. words.SelectMany(BitConverter.GetBytes)];
    }

    /// <summary>enqueue(list, stall, functions, 0); the id stays in $s0.</summary>
    private static CompatPrxBuilder EnQueue(CompatPrxBuilder program, string list, object? stall = null, int functions = -1, string function = "sceGeListEnQueue")
    {
        return CallLibrary(program, Graphics, function, list, stall ?? 0, unchecked((uint)functions), 0).Code(Addu(S0, V0, Zero));
    }

    /// <summary>function($s0, argument)</summary>
    private static CompatPrxBuilder OnList(CompatPrxBuilder program, string function, object argument)
    {
        _ = argument is string label ? program.Address(A1, label) : program.Set(A1, Convert.ToUInt32(argument, null));
        return Keep(program.Code(Addu(A0, S0, Zero)).Call(Graphics, function));
    }

    private static CompatPrxBuilder KeepCall(CompatPrxBuilder program, string function, params object[] arguments)
    {
        return Keep(CallLibrary(program, Graphics, function, arguments));
    }

    /// <summary>The first set of functions: each adds its first argument to "log", the signal one with 0x10000 on top.</summary>
    private static CompatPrxBuilder WithFunctions(CompatPrxBuilder program)
    {
        return KeepCall(program, "sceGeSetCallback", "functions");
    }

    private static CompatPrxBuilder Functions(CompatPrxBuilder program, Action<CompatPrxBuilder>? finish = null)
    {
        Function(program, "signal", 0x10000, null);
        Function(program, "finish", 0, finish);
        return program.Data("log", new byte[32]).Label("functions").Pointer("signal").Code(0x77).Pointer("finish").Code(0x88);
    }

    private static void Function(CompatPrxBuilder program, string name, int mark, Action<CompatPrxBuilder>? body)
    {
        program.Label(name).Code(Addiu(Sp, Sp, -16), Sw(Ra, Sp, 0)).Address(T0, "log")
            .Code(Lw(T1, T0, 0), RType(0, T2, 0, T1, 2), Addu(T2, T2, T0), Addiu(T1, T1, 1), Sw(T1, T0, 0), Lui(T3, mark >> 16), Addu(T3, T3, A0), Sw(T3, T2, 4));
        body?.Invoke(program);
        program.Code(Lw(Ra, Sp, 0), Addiu(Sp, Sp, 16), RType(0x08, 0, Ra, 0), Nop);
    }

    /// <summary>The logged arguments.</summary>
    private uint[] Log(CompatPrxBuilder program)
    {
        return [.. Enumerable.Range(1, (int)Word(program, "log")).Select(i => Word(program, "log", i))];
    }

    /// <summary>A thread that waits for the drawing lets a ready one run meanwhile.</summary>
    [Theory]
    [InlineData("sceGeDrawSync", 1_000_000)]
    [InlineData("sceGeDrawSync", 777)]
    [InlineData("sceGeListSync", 1_000_000)]
    [InlineData("sceGeListSync", 777)]
    public void AThreadWaitsForTheGeWhileAnotherRuns(string sync, int slice)
    {
        CompatPrxBuilder program = GraphicsProgram();
        StartThread(program, "other", 0x30);
        EnQueue(program, "list");
        OnList(program, "sceGeListSync", 1);
        _ = sync == "sceGeDrawSync" ? KeepCall(program, sync, 0) : OnList(program, sync, 0);
        Print(program, "text e", 1);
        ExitGame(program).Label("other");
        Print(program, "text o", 1).Call(Threads, "sceKernelExitThread").Text("text e", "e").Text("text o", "o").Data("list", Commands(Ambient | 5, FinishCommand, EndCommand));

        Assert.Equal([Drawing, 0u], RunSync(program, 2, slice));
        Assert.Equal("oe", Output);
    }

    /// <summary>The GE waits at the stall address, and goes on when it moves; only a list it was not on can be taken back.</summary>
    [Fact]
    public void AListWaitsAtItsStallAddress()
    {
        CompatPrxBuilder program = GraphicsProgram();
        EnQueue(program, "list", "stall");
        program.Code(Addu(S3, S0, Zero));
        EnQueue(program, "other");
        OnList(program, "sceGeListDeQueue", 0);
        OnList(program, "sceGeListDeQueue", 0);
        program.Code(Addu(S0, S3, Zero));
        OnList(program, "sceGeListDeQueue", 0);
        OnList(program, "sceGeListSync", 1);
        KeepCall(program, "sceGeDrawSync", 1);
        KeepCall(program, "sceGeGetCmd", 0x55);
        OnList(program, "sceGeListUpdateStallAddr", "end");
        OnList(program, "sceGeListSync", 0);
        OnList(program, "sceGeListSync", 1);
        KeepCall(program, "sceGeGetCmd", 0x55);
        OnList(program, "sceGeListUpdateStallAddr", "end");
        ExitGame(program).Data("list", Commands(Ambient | 1)).Data("stall", Commands(Ambient | 2, FinishCommand, EndCommand)).Data("end", new byte[4]).Data("other", Commands(FinishCommand, EndCommand));

        Assert.Equal(
            [0u, CompatKernelError.InvalidId, CompatKernelError.Busy, Stalled, Stalled, Ambient | 1, 0u, 0u, Drawn, Ambient | 2, CompatKernelError.Already],
            RunSync(program, 11));
    }

    /// <summary>Lists run one after the other, each with its function; one put on the queue by a function runs after them.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    public void AListsFunctionPutsAnotherListOnTheQueue(int slice)
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "first", "first", 0);
        program.Code(Addu(S3, S0, Zero));
        EnQueue(program, "second", null, 0);
        OnList(program, "sceGeListSync", 1);
        program.Code(Addu(S0, S3, Zero));
        OnList(program, "sceGeListUpdateStallAddr", 0);
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeDrawSync", 1);
        Functions(ExitGame(program), finish: body =>
        {
            // the first time only
            body.Address(T0, "log").Code(Lw(T1, T0, 0), Addiu(T1, T1, -1), Bne(T1, Zero, 13), Nop);
            CallLibrary(body, Graphics, "sceGeListEnQueue", "third", 0, 0, 0).Code(Nop, Nop);
        });
        program.Data("first", Commands(FinishCommand | 1, EndCommand)).Data("second", Commands(FinishCommand | 2, EndCommand)).Data("third", Commands(FinishCommand | 3, EndCommand));

        uint[] results = RunSync(program, 5, slice);

        Assert.Equal([1u, 2u, 3u], Log(program));
        Assert.Equal([0u, 1u, 0u, 0u, Drawn], results);
    }

    /// <summary>At most 64 lists; the same list twice is an error for a title of a newer kit.</summary>
    [Theory]
    [InlineData(0u, 64u, CompatKernelError.OutOfMemory)]
    [InlineData(NewSdk, 1u, CompatKernelError.Busy)]
    public void AFullQueueRefusesLists(uint sdk, uint taken, uint error)
    {
        CompatPrxBuilder program = GraphicsProgram(sdk).Set(S3, 70).Set(S0, 0);
        uint loop = program.Size;
        CallLibrary(program, Graphics, "sceGeListEnQueue", "list", "list", 0xFFFFFFFF, 0).Code(RType(0x2A, T0, V0, Zero), Bne(T0, Zero, 2), Nop, Addiu(S0, S0, 1), Addiu(S3, S3, -1));
        program.Code(Bne(S3, Zero, ((int)loop - (int)program.Size - 4) / 4), Nop);
        Keep(program);
        Keep(program.Code(Addu(V0, S0, Zero)));
        ExitGame(program).Data("list", Commands(FinishCommand, EndCommand));

        Assert.Equal([error, taken], RunSync(program, 2));
    }

    /// <summary>What the console answers to wrong uses and to an empty queue.</summary>
    [Fact]
    public void WrongUsesAnswerTheConsolesErrors()
    {
        CompatPrxBuilder program = GraphicsProgram();
        KeepCall(program, "sceGeListEnQueue", 0x08804002, 0, 0, 0);
        KeepCall(program, "sceGeListEnQueue", 0x88000000, 0, 0, 0);
        KeepCall(program, "sceGeListUpdateStallAddr", 0, 0);
        KeepCall(program, "sceGeListDeQueue", 0);
        KeepCall(program, "sceGeListSync", 0, 0);
        KeepCall(program, "sceGeDrawSync", 2);
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeDrawSync", 1);
        KeepCall(program, "sceGeBreak", 0, 0);
        KeepCall(program, "sceGeBreak", 2, 0);
        KeepCall(program, "sceGeBreak", 0, 0x7FFFFFF0);
        KeepCall(program, "sceGeContinue");
        KeepCall(program, "sceGeUnsetCallback", 16);
        KeepCall(program, "sceGeGetCmd", 0x100);
        KeepCall(program, "sceGeGetMtx", 12, "list");
        KeepCall(program, "sceGeEdramSetAddrTranslation", 0);
        KeepCall(program, "sceGeEdramSetAddrTranslation", 0x200);
        KeepCall(program, "sceGeEdramSetAddrTranslation", 0xC00);
        ExitGame(program).Data("list", new byte[64]);

        Assert.Equal(
            [
                0x80000103u, 0x80000103u, 0x80000100u, 0x80000100u, 0x80000100u, 0x80000107u, 0u, 0u, 0x80000020u, 0x80000107u, 0x80000023u, 0u, 0x80000100u, 0x80000102u, 0x80000102u,
                0x400u, 0u, 0x800001FEu,
            ],
            RunSync(program, 18));
    }

    /// <summary>A signal's function runs before the list goes on; a pause waits for the title after the next FINISH, a
    /// synchronizing signal swallows it; software calls come back with the title's jumps.</summary>
    [Fact]
    public void SignalsCallTheTitleAndPauseTheList()
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "list", null, 0);
        OnList(program, "sceGeListSync", 1);
        program.Set(A0, 1000).Call(Threads, "sceKernelDelayThread");
        OnList(program, "sceGeListSync", 1);
        KeepCall(program, "sceGeGetCmd", 0x55);
        KeepCall(program, "sceGeContinue");
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        Functions(ExitGame(program));
        uint list = FirstModule + program.Size;
        uint routine = list + 60;
        program.Data("list", Commands(
            SignalCommand | 0x010000 | 7, EndCommand,
            SignalCommand | 0x080000, EndCommand, FinishCommand | 9, EndCommand,
            SignalCommand | 0x110000 | (routine >> 16), EndCommand | (routine & 0xFFFF),
            SignalCommand | 0x030000 | 8, EndCommand, Ambient | 3, FinishCommand | 6, EndCommand,
            FinishCommand | 5, EndCommand,
            Ambient | 2, SignalCommand | 0x120000, EndCommand));

        uint[] results = RunSync(program, 7);

        Assert.Equal([0x10007u, 0x10008u, 5u], Log(program));
        Assert.Equal([0u, Drawing, PausedList, Ambient | 3, 0u, 0u, Ambient | 3], results);
    }

    /// <summary>With interrupts held back nobody hears of a list's end; a list stopped by the title goes on where it was.</summary>
    [Fact]
    public void AStoppedListGoesOnAndEndsAreHeardWithInterrupts()
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        Keep(program.Call(Cpu, "sceKernelCpuSuspendIntr"));
        EnQueue(program, "list", null, 0);
        program.Set(T1, 100_000).Code(Addiu(T1, T1, -1), Bne(T1, Zero, -2), Nop).Address(T0, "log");
        Keep(program.Code(Lw(V0, T0, 0)));
        KeepCall(program, "sceGeDrawSync", 0);
        Keep(CallLibrary(program, Cpu, "sceKernelCpuResumeIntr", 1));
        program.Address(T0, "log");
        Keep(program.Code(Lw(V0, T0, 0)));

        EnQueue(program, "stopped", "stall", 0);
        Keep(program.Set(A0, 0).Set(A1, 0).Call(Graphics, "sceGeBreak").Code(RType(0x23, V0, V0, S0)));
        OnList(program, "sceGeListSync", 1);
        OnList(program, "sceGeListUpdateStallAddr", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        KeepCall(program, "sceGeContinue");
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        Functions(ExitGame(program)).Data("list", Commands(FinishCommand | 1, EndCommand)).Data("stopped", Commands(Ambient | 1)).Data("stall", Commands(Ambient | 2, FinishCommand | 2, EndCommand));

        uint[] results = RunSync(program, 13);

        Assert.Equal([0u, 1u, 0u, CompatKernelError.CannotWait, 0u, 1u, 0u, PausedList, 0u, Ambient | 1, 0u, 0u, Ambient | 2], results);
        Assert.Equal([1u, 2u], Log(program));
    }

    /// <summary>The GE's state in the title's memory and back, and a matrix's 24-bit numbers.</summary>
    [Fact]
    public void TheStateIsSavedAndRestored()
    {
        CompatPrxBuilder program = GraphicsProgram();
        EnQueue(program, "one");
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeSaveContext", "context");
        EnQueue(program, "two", "two end");
        KeepCall(program, "sceGeSaveContext", "context");
        KeepCall(program, "sceGeRestoreContext", "context");
        OnList(program, "sceGeListUpdateStallAddr", 0);
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        KeepCall(program, "sceGeRestoreContext", "context");
        KeepCall(program, "sceGeGetCmd", 0x55);
        KeepCall(program, "sceGeGetMtx", 8, "matrix");
        KeepWord(KeepWord(program, "matrix", 0), "matrix", 4);
        ExitGame(program).Data("context", new byte[512 * 4]).Data("matrix", new byte[48]);
        program.Data("one", Commands(Ambient | 1, 0x3A000000, 0x3B123456, 0x3B654321, FinishCommand, EndCommand));
        program.Data("two", Commands(Ambient | 2, 0x3A000000, 0x3B000001)).Data("two end", Commands(FinishCommand, EndCommand));

        Assert.Equal([0u, 0u, 0xFFFFFFFFu, CompatKernelError.Busy, 0u, 0u, Ambient | 2, 0u, Ambient | 1, 0u, 0x123456u, 0x654321u], RunSync(program, 12));
    }

    /// <summary>The F8 shows the lists on the queue and how the ended ones are.</summary>
    [Fact]
    public void TheF8ShowsTheDisplayLists()
    {
        CompatPrxBuilder program = GraphicsProgram();
        EnQueue(program, "done");
        OnList(program, "sceGeListSync", 0);
        EnQueue(program, "waits", "waits");
        EnQueue(program, "next");
        ExitGame(program).Data("done", Commands(FinishCommand, EndCommand)).Data("waits", Commands(FinishCommand, EndCommand)).Data("next", Commands(FinishCommand, EndCommand));

        RunSync(program, 1);

        uint waits = FirstModule + program.OffsetOf("waits");
        IReadOnlyList<string> lines = _kernel.DiagnosticLines();
        Assert.Contains($"compat kernel: GE stalled at 0x{waits:X8}, queue 0x35000001, 0x35000002", lines);
        Assert.Contains($"compat kernel: display list 0x35000000: Completed, at 0x{FirstModule + program.OffsetOf("done") + 8:X8}, stall 0x00000000, functions none", lines);
        Assert.Contains($"compat kernel: display list 0x35000001: Running, at 0x{waits:X8}, stall 0x{waits:X8}, functions none", lines);
        Assert.Contains($"compat kernel: display list 0x35000002: Queued, at 0x{FirstModule + program.OffsetOf("next"):X8}, stall 0x00000000, functions none", lines);
    }
}
