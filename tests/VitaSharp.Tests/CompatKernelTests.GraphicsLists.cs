using VitaSharp.Core.Compat.Ge;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>Display lists the GE is long on, calls across a break, the signals for addresses, and the CLUT in a saved state.
/// Contracts from uofw's ge.c and PPSSPP's docs/sceGe.md.</summary>
public partial class CompatKernelTests
{
    /// <summary>Memory no module is in.</summary>
    private const uint FreeMemory = 0x08900000;

    private const uint RamBase = ((uint)GeCommand.Base << 24) | 0x080000;
    private const uint ReturnCommand = (uint)GeCommand.Return << 24;

    private static uint To(int command, uint address)
    {
        return ((uint)command << 24) | (address & 0x00FFFFFF);
    }

    /// <summary>A list of more commands than the GE runs at once ends, also when its FINISH and END are apart.</summary>
    [Theory]
    [InlineData(GeEngine.CommandBudget - 1, 1_000_000)]
    [InlineData(GeEngine.CommandBudget + 1000, 1_000_000)]
    [InlineData(GeEngine.CommandBudget + 1000, 77_777)]
    public void AListOfMillionsOfCommandsEnds(int finish, int slice)
    {
        _host.Write32(FreeMemory + ((uint)finish * 4), FinishCommand | 5);
        _host.Write32(FreeMemory + ((uint)finish * 4) + 4, EndCommand);
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        CallLibrary(program, Graphics, "sceGeListEnQueue", FreeMemory, 0, 0, 0).Code(Addu(S0, V0, Zero));
        OnList(program, "sceGeListSync", 1);
        KeepCall(program, "sceGeDrawSync", 0);
        OnList(program, "sceGeListSync", 0);
        Functions(ExitGame(program));

        Assert.Equal([0u, Drawing, 0u, 0u], RunSync(program, 4, slice));
        Assert.Equal([5u], Log(program));
    }

    /// <summary>A list that jumps to itself goes on while the title's threads run, can be stopped, and ends when the title takes
    /// the jump away.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListThatLoopsWaitsForTheTitle(bool breaks)
    {
        CompatPrxBuilder program = GraphicsProgram();
        EnQueue(program, "list");
        program.Set(A0, 30_000).Call(Threads, "sceKernelDelayThread");
        OnList(program, "sceGeListSync", 1);
        if (breaks)
        {
            Keep(program.Set(A0, 0).Set(A1, 0).Call(Graphics, "sceGeBreak").Code(RType(0x23, V0, V0, S0)));
            OnList(program, "sceGeListSync", 1);
        }

        program.Address(T0, "jump").Code(Sw(Zero, T0, 0));
        if (breaks)
        {
            KeepCall(program, "sceGeContinue");
        }

        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        ExitGame(program);
        uint jump = FirstModule + program.Size + 8;
        program.Data("list", Commands(RamBase, Ambient | 1)).Data("jump", Commands(To(GeCommand.Jump, jump), Ambient | 2, FinishCommand, EndCommand));

        uint[] expected = breaks ? [Drawing, 0u, PausedList, 0u, 0u, Ambient | 2] : [Drawing, 0u, Ambient | 2];
        Assert.Equal(expected, RunSync(program, expected.Length));
    }

    /// <summary>A list stopped two plain calls deep comes back from both, though another list made calls meanwhile.</summary>
    [Fact]
    public void AStoppedListKeepsItsCalls()
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "list", "stall", 0);
        program.Code(Addu(S3, S0, Zero));
        KeepCall(program, "sceGeBreak", 0, 0);
        EnQueue(program, "other", null, 0, "sceGeListEnQueueHead");
        program.Code(Addu(S0, S3, Zero));
        OnList(program, "sceGeListUpdateStallAddr", 0);
        KeepCall(program, "sceGeContinue");
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        Functions(ExitGame(program));
        uint list = FirstModule + program.Size;
        program.Data("list", Commands(
            RamBase, To(GeCommand.Call, list + 20), Ambient | 3, FinishCommand | 1, EndCommand,
            To(GeCommand.Call, list + 28), ReturnCommand,
            Ambient | 1)).Data("stall", Commands(Ambient | 2, ReturnCommand));
        program.Data("other", Commands(RamBase, To(GeCommand.Call, list + 56), FinishCommand | 2, EndCommand, ReturnCommand));

        Assert.Equal([0u, 0x35000000u, 0u, 0u, 0u, Ambient | 3], RunSync(program, 6));
        Assert.Equal([2u, 1u], Log(program));
    }

    /// <summary>A routine a signal calls has two plain calls of its own, however deep its caller is.</summary>
    [Fact]
    public void ASignalsRoutineHasItsOwnCalls()
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "list", null, 0);
        KeepCall(program, "sceGeDrawSync", 0);
        KeepCall(program, "sceGeGetCmd", 0x55);
        Functions(ExitGame(program));
        uint list = FirstModule + program.Size;
        uint routine = list + 36;
        program.Data("list", Commands(
            RamBase, To(GeCommand.Call, list + 16), FinishCommand | 4, EndCommand,
            To(GeCommand.Call, list + 24), ReturnCommand,
            SignalCommand | 0x110000 | (routine >> 16), EndCommand | (routine & 0xFFFF), ReturnCommand,
            To(GeCommand.Call, routine + 12), SignalCommand | 0x120000, EndCommand,
            To(GeCommand.Call, routine + 20), ReturnCommand,
            Ambient | 6, ReturnCommand));

        Assert.Equal([0u, 0u, Ambient | 6], RunSync(program, 3));
        Assert.Equal([4u], Log(program));
    }

    /// <summary>A list that ends inside its calls, or by an error there, leaves the next one all of its own.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListThatEndsInItsCallsLeavesTheNextOneItsOwn(bool fails)
    {
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "first", null, 0);
        EnQueue(program, "second", null, 0);
        KeepCall(program, "sceGeDrawSync", 0);
        Functions(ExitGame(program));
        uint list = FirstModule + program.Size;
        program.Data("first", Commands(RamBase, To(GeCommand.Call, list + 8), To(GeCommand.Call, list + 12), fails ? To(GeCommand.Call, list) : FinishCommand | 1, EndCommand));
        program.Data("second", Commands(RamBase, To(GeCommand.Call, list + 36), FinishCommand | 2, EndCommand, ReturnCommand));

        Assert.Equal([0u, 0u], RunSync(program, 2));
        Assert.Equal(fails ? [2u] : [1u, 2u], Log(program));
    }

    /// <summary>A texture's or the CLUT's address from the signal's place or the origin: the commands that set it stay in the
    /// list, which draws the same without the signal from then on.</summary>
    [Theory]
    [InlineData(0x20u, GeCommand.TextureAddress0, GeCommand.TextureBufferWidth0, 4u, 0x40u)]
    [InlineData(0x27u, GeCommand.TextureAddress0 + 7, GeCommand.TextureBufferWidth0 + 7, 4u, 0x40u)]
    [InlineData(0x28u, GeCommand.TextureAddress0, GeCommand.TextureBufferWidth0, 0u, 0x40u)]
    [InlineData(0x2Fu, GeCommand.TextureAddress0 + 7, GeCommand.TextureBufferWidth0 + 7, 0u, 0x40u)]
    [InlineData(0x30u, GeCommand.ClutAddress, GeCommand.ClutAddressUpper, 4u, 0u)]
    [InlineData(0x38u, GeCommand.ClutAddress, GeCommand.ClutAddressUpper, 0u, 0u)]
    public void ASignalSetsARelativeAddress(uint signal, int first, int second, uint from, uint width)
    {
        const uint Offset = 0x00010020;
        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        for (int i = 0; i < 2; i++)
        {
            EnQueue(program, "list", null, 0);
            KeepCall(program, "sceGeDrawSync", 0);
            KeepCall(program, "sceGeGetCmd", first);
            KeepCall(program, "sceGeGetCmd", second);
        }

        Functions(ExitGame(program));
        uint address = FirstModule + program.Size + from + Offset;
        program.Data("list", Commands(
            (uint)GeCommand.Origin << 24,
            SignalCommand | (signal << 16) | (Offset >> 16), EndCommand | 0x400000 | (Offset & 0xFFFF),
            FinishCommand | 3, EndCommand));

        uint low = To(first, address);
        uint high = ((uint)second << 24) | 0x080000 | width;
        Assert.Equal([0u, 0u, low, high, 0u, low, high], RunSync(program, 7));
        Assert.Equal([3u, 3u], Log(program));
        Assert.Equal((low, high), (Word(program, "list", 1), Word(program, "list", 2)));
    }

    /// <summary>The saved state brings the CLUT back by loading it again, from what its memory has by then; a list with a state
    /// of its own leaves the CLUT it found.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSavedStateBringsTheClutBack(bool byTheList)
    {
        for (uint i = 0; i < 8; i++)
        {
            _host.Write32(FreeMemory + (i * 4), 0x11110000 + i);
            _host.Write32(FreeMemory + 0x100 + (i * 4), 0x22220000 + i);
        }

        CompatPrxBuilder program = WithFunctions(GraphicsProgram());
        EnQueue(program, "one", null, 0);
        KeepCall(program, "sceGeDrawSync", 0);
        if (!byTheList)
        {
            KeepCall(program, "sceGeSaveContext", "context");
        }

        KeepCall(program, "sceGeListEnQueue", "two", 0, 0, byTheList ? "arguments" : (object)0);
        KeepCall(program, "sceGeDrawSync", 0);
        if (!byTheList)
        {
            program.Set(T0, FreeMemory).Set(T1, 0x33330000).Code(Sw(T1, T0, 4));
            KeepCall(program, "sceGeRestoreContext", "context");
        }

        Functions(ExitGame(program)).Data("context", new byte[512 * 4]).Label("arguments").Code(8).Pointer("context");
        program.Data("one", Commands(To(GeCommand.ClutAddress, FreeMemory), To(GeCommand.ClutAddressUpper, 0x080000), To(GeCommand.LoadClut, 1), FinishCommand | 1, EndCommand));
        program.Data("two", Commands(To(GeCommand.ClutAddress, FreeMemory + 0x100), To(GeCommand.ClutAddressUpper, 0x080000), To(GeCommand.LoadClut, 1), FinishCommand | 2, EndCommand));

        RunSync(program, 6);

        Assert.Equal([1u, 2u], Log(program));
        Assert.Equal([0x11110000u, byTheList ? 0x11110001u : 0x33330000u, 0x11110002u], _kernel.Hardware.Ge!.Clut[..3].ToArray());
    }

    /// <summary>The F8 shows a signal the kernel did not take yet, and a list the title stopped.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheF8ShowsAPendingSignalAndABreak(bool breaks)
    {
        CompatPrxBuilder program = GraphicsProgram();
        program.Call(Cpu, "sceKernelCpuSuspendIntr");
        EnQueue(program, "list");
        if (breaks)
        {
            KeepCall(program, "sceGeBreak", 0, 0);
        }

        ExitGame(program).Data("list", Commands(SignalCommand | 0x080000, EndCommand, FinishCommand, EndCommand));

        RunSync(program, 1);

        uint list = FirstModule + program.OffsetOf("list");
        string expected = breaks
            ? $"compat kernel: display list 0x35000000: Paused, at 0x{list:X8}, stall 0x00000000, functions none, until sceGeContinue"
            : $"compat kernel: GE stopped at 0x{list + 8:X8}, queue 0x35000000, signal 0x08 pending";
        Assert.Contains(expected, _kernel.DiagnosticLines());
    }
}
