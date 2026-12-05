using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>sceIoDevctl, sceIoIoctl, the PSP firmware's files and the standard files. The answers are the ones pspautotests'
/// mstick and io/fatmsdevctl recorded on a PSP, or uOFW's file manager's. <see cref="CompatTestHost"/> refuses the commands
/// that stop ScePspemu.</summary>
public partial class CompatKernelTests
{
    private const uint NoPermission = 0x800200D1;
    private const uint NotMarked = 0xEEEEEEEE;

    /// <summary>sceIoDevctl("device", command, "in", its size, "answer", its size).</summary>
    private static CompatPrxBuilder ControlDevice(CompatPrxBuilder program, uint command, object input, object inputSize, object output, object outputSize)
    {
        return Keep(CallLibrary(program, FileCalls, "sceIoDevctl", "device", command, input, inputSize, output, outputSize));
    }

    private static CompatPrxBuilder WithDevice(CompatPrxBuilder program, string device)
    {
        return program.Text("device", device).Data("in", new byte[4]).Data("answer", [.. Enumerable.Repeat((byte)0xEE, 24)]);
    }

    /// <summary>The memory stick's own answers: it is in, assigned and can be written; a short answer is an error.</summary>
    [Theory]
    [InlineData("mscmhc0:", 0x02025801u, 4, 0u, 4u)]
    [InlineData("ms0:", 0x02025801u, 4, 0u, 4u)]
    [InlineData("ms0:", 0x02025806u, 4, 0u, 1u)]
    [InlineData("MEMSTICK:", 0x02025806u, 8, 0u, 1u)]
    [InlineData("mscmhc0:", 0x02025806u, 3, 0x80220081u, NotMarked)]
    [InlineData("fatms0:", 0x02425823u, 4, 0u, 1u)]
    [InlineData("fatms0:", 0x02425823u, 0, 0u, 1u)]
    [InlineData("fatms0:", 0x02425824u, 4, 0u, 0u)]
    [InlineData("fatms0:", 0x02425824u, 0, 0x80010016u, NotMarked)]
    public void TheMemoryStickAnswers(string device, uint command, int size, uint expected, uint answer)
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        ControlDevice(program, command, 0, 0, "answer", size);
        WithDevice(ExitGame(program), device);

        Assert.Equal([expected], RunTitle(program, 1));
        Assert.Equal([answer], Words(program, "answer", 1));
        Assert.DoesNotContain(0xC60u, _host.Commands);
    }

    /// <summary>The free space is ScePspemu's answer, at the address the title's pointer leads to.</summary>
    [Fact]
    public void TheFreeSpaceComesFromScePspemu()
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        program.Address(T0, "answer").Address(T1, "in").Code(Sw(T0, T1, 0));
        ControlDevice(program, 0x02425818, "in", 4, 0, 0);
        ControlDevice(program, 0x02425818, "in", 3, 0, 0);
        ControlDevice(program, 0x02425818, 0, 0, 0, 0);
        program.Address(T1, "in").Code(Sw(Zero, T1, 0));
        ControlDevice(program, 0x02425818, "in", 4, 0, 0);
        WithDevice(ExitGame(program), "ms0:");

        Assert.Equal([0u, 0x80010016u, 0x80010016u, 0x80010016u], RunTitle(program, 4));
        Assert.Equal([0x1000u, 0x1001u, 0x1002u, 0x1003u, 0x1004u, NotMarked], Words(program, "answer", 6));
        Assert.Single(_host.Commands, 0xC60u);
    }

    /// <summary>A command or device nothing answers has the console's error, and the F8 says which one.</summary>
    [Theory]
    [InlineData("ms0:", 0x02425999u, 0x80020325u)]
    [InlineData("fatms0:", 0x02025806u, 0x80020325u)]
    [InlineData("flash0:", 0x02425818u, 0x80020325u)]
    [InlineData("nothing0:", 0x02425818u, 0x80020321u)]
    public void AnUnknownDeviceCommandIsRefusedAndNamed(string device, uint command, uint expected)
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        ControlDevice(program, command, "in", 4, "answer", 8);
        ControlDevice(program, command, "in", 4, "answer", 8);
        WithDevice(ExitGame(program), device);

        Assert.Equal([expected, expected], RunTitle(program, 2));
        Assert.Single(_kernel.DiagnosticLines(), $"compat kernel: control refused: {device} 0x{command:X8}, input 4 bytes, output 8 bytes: 0x{expected:X8}");
        Assert.DoesNotContain(0xC60u, _host.Commands);
    }

    /// <summary>Kernel addresses and the kernel's own commands never reach a driver.</summary>
    [Fact]
    public void ATitleCannotReachTheKernelThroughADevice()
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        ControlDevice(program, 0x02025806, 0, 0, 0x88000000, 4);
        ControlDevice(program, 0x02025806, 0x88000000, 4, "answer", 4);
        ControlDevice(program, 0x02025806, 0, 0, "answer", uint.MaxValue);
        ControlDevice(program, 0x0240D81E, 0, 0, 0, 0);
        WithDevice(ExitGame(program), "ms0:");

        Assert.Equal([0x800200D3u, 0x800200D3u, 0x800200D3u, NoPermission], RunTitle(program, 4));
        Assert.Equal([NotMarked], Words(program, "answer", 1));
    }

    /// <summary>A callback for the stick is told at once that it is in; it is taken off once.</summary>
    [Theory]
    [InlineData("ms0:", 0x02015804u, 0x02015805u)]
    [InlineData("fatms0:", 0x02415821u, 0x02415822u)]
    public void AStickCallbackRunsWhenItIsRegistered(string device, uint register, uint unregister)
    {
        CompatPrxBuilder program = MakeCallback(new CompatPrxBuilder("title").Address(S1, "results"));
        ControlDevice(program, register, "callback id", 4, 0, 0);
        Keep(program.Call(Threads, "sceKernelCheckCallback"));
        Keep(program.Call(Threads, "sceKernelCheckCallback"));
        ControlDevice(program, unregister, "callback id", 4, 0, 0);
        ControlDevice(program, unregister, "callback id", 4, 0, 0);
        ControlDevice(program, register, "in", 4, 0, 0);
        WithDevice(Callback(ExitGame(program), 0), device).Text("name", "stick");

        Assert.Equal([0u, 1u, 0u, 0u, 0x80010016u, 0x80010016u], RunTitle(program, 6));
        Assert.Equal([1u, 1u, 0x77u], Words(program, "arguments", 3));
    }

    /// <summary>A directory gives only the names that fit the first pattern it got.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADirectoryIsFiltered(bool asynchronous)
    {
        foreach (string name in (string[])["a.txt", "b.bin", "c.TXT"])
        {
            _host.Files[TitleDirectory + "/" + name] = [];
        }

        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        PathCall(program, "sceIoDopen", "path").Code(Addu(S0, V0, Zero));
        program.Address(T0, "pattern").Address(T1, "in").Code(Sw(T0, T1, 0));
        foreach (int size in (int[])[4, 4, 2])
        {
            _ = asynchronous
                ? TakeResult(AsyncCall(program, "sceIoIoctlAsync", 0x02415050, "in", size, 0, 0), "sceIoWaitAsync")
                : AsyncCall(program, "sceIoIoctl", 0x02415050, "in", size, 0, 0);
        }

        for (int i = 0; i < 3; i++)
        {
            FileCall(program, "sceIoDread", "entry", 0);
        }

        FileCall(program, "sceIoDclose", "entry", 0);
        WithDevice(ExitGame(program), "ms0:").Text("path", "ms0:" + TitleDirectory).Text("pattern", "*.txt")
            .Data("entry", new byte[0x160]).Data("taken", new byte[8]);

        uint[] expected = asynchronous
            ? [3, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x80010016, 0xFFFFFFFF, 1, 1, 0, 0]
            : [3, 0, 0, 0x80010016, 1, 1, 0, 0];
        Assert.Equal(expected, RunTitle(program, expected.Length));
        Assert.Single(_host.Commands, 0xC6Fu);
    }

    /// <summary>A command the file's driver does not have, called both ways, and a file that is not there.</summary>
    [Fact]
    public void AnUnknownFileCommandIsRefusedAndNamed()
    {
        CompatPrxBuilder program = WithFile();
        AsyncCall(program, "sceIoIoctl", 0x04100001, "buffer", 16, 0, 0);
        AsyncCall(program, "sceIoIoctl", 0x02415050, "buffer", 4, 0, 0);
        TakeResult(AsyncCall(program, "sceIoIoctlAsync", 0x04100002, "buffer", 16, 0, 0), "sceIoWaitAsync");
        AsyncCall(program, "sceIoIoctl", 0x04108001, "buffer", 16, 0, 0);
        AsyncCall(program, "sceIoIoctlAsync", 1, 0x88000000, 16, 0, 0);
        AsyncCall(program, "sceIoReadAsync", "buffer", 1);
        AsyncCall(program, "sceIoIoctl", 1, 0, 0, 0, 0);
        TakeResult(program, "sceIoWaitAsync");
        Keep(CallLibrary(program, FileCalls, "sceIoIoctl", 40, 1, 0, 0, 0, 0));
        Keep(CallLibrary(program, FileCalls, "sceIoIoctlAsync", 40, 1, 0, 0, 0, 0));

        AssertAnswers(
            CloseAndExit(program),
            0x8001B000, 0x8001B000, 0, 0, 0x8001B000, 0xFFFFFFFF, NoPermission, 0x800200D3, 0, FileBusy, 0, 1, 0, BadFile, BadFile);
        Assert.Contains("compat kernel: control refused: ms0: 0x04100002, input 16 bytes, output 0 bytes: 0x8001B000", _kernel.DiagnosticLines());
        Assert.DoesNotContain(0xC6Fu, _host.Commands);
    }

    /// <summary>The PSP firmware's files come from ScePspemu's other server, by the names it knows; the title's go on from
    /// the first one.</summary>
    [Theory]
    [InlineData("flash0:/kd/module.prx", "flash0:/kd")]
    [InlineData("FLASH0:kd/module.prx", "flash0:kd/")]
    public void ATitleReadsThePspFirmwaresFiles(string path, string directory)
    {
        _host.Files["flash0:/kd/module.prx"] = "firmware"u8.ToArray();
        _host.Directories.Add("flash0:/kd");
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        OpenFile(program, "path", ReadOnly);
        FileCall(program, "sceIoRead", "buffer", 16);
        FileCall(program, "sceIoClose", "buffer", 0);
        PathCall(program, "sceIoDopen", "directory").Code(Addu(S0, V0, Zero));
        FileCall(program, "sceIoDread", "entry", 0);
        FileCall(program, "sceIoDclose", "entry", 0);
        PathCall(program, "sceIoOpen", "missing", ReadOnly);
        Keep(CallLibrary(program, FileCalls, "sceIoRename", "path", "own"));
        ExitGame(program).Text("path", path).Text("directory", directory).Text("missing", "flash0:/kd/none.prx").Text("own", "ms0:/module.prx")
            .Data("buffer", new byte[17]).Data("entry", new byte[0x160]);

        Assert.Equal([3u, 8u, 0u, 3u, 1u, 0u, 0x80010002u, 0x80020322u], RunTitle(program, 8));
        Assert.Equal("firmware", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("buffer")));
        Assert.Equal("module.prx", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("entry") + 0x58));
        Assert.Equal([4u, 4u, 4u, 4u, 4u, 4u, 4u], _host.Channels.TakeLast(7));
        Assert.DoesNotContain(4u, _host.Channels.SkipLast(7));
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>The standard output takes asynchronous writes; their result belongs to the kernel, so the file stays busy.</summary>
    [Fact]
    public void TheStandardFilesTakeAsynchronousCalls()
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        Keep(CallLibrary(program, FileCalls, "sceIoRead", 1, "taken", 4));
        Keep(CallLibrary(program, FileCalls, "sceIoWrite", 0, "taken", 4));
        Keep(CallLibrary(program, FileCalls, "sceIoRead", 0, "taken", 4));
        Keep(CallLibrary(program, FileCalls, "sceIoWriteAsync", 1, "text", 2));
        Keep(CallLibrary(program, FileCalls, "sceIoWaitAsync", 1, "taken"));
        Keep(CallLibrary(program, FileCalls, "sceIoWrite", 1, "text", 2));
        Keep(CallLibrary(program, FileCalls, "sceIoWrite", 2, "text", 1));
        Keep(CallLibrary(program, FileCalls, "sceIoReadAsync", 0, "taken", 4));
        Keep(CallLibrary(program, FileCalls, "sceIoWaitAsync", 0, "taken"));
        Yield(program);
        ExitGame(program).Text("text", "ok").Data("taken", new byte[8]);

        Assert.Equal([NoPermission, NoPermission, 0u, 0u, NoPermission, FileBusy, 1u, 0u, 0u], RunTitle(program, 9));
        Assert.Equal(["k", "o", "o"], Output.Select(letter => letter.ToString()).Order());
        Assert.All(_host.Channels, channel => Assert.Equal(3u, channel));
    }

    /// <summary>A thread that is made lets the others run again, and one that starts unless it is better.</summary>
    [Fact]
    public void ANewThreadEndsTheSuspendedDispatch()
    {
        CompatPrxBuilder program = new("sync");
        foreach ((string thread, int priority) in (ReadOnlySpan<(string, int)>)[("worse", 0x40), ("better", 0x10)])
        {
            CallWith(program, "sceKernelCreateThread", A0, "name", "thread", priority, 0x1000, 0, 0).Address(T0, thread).Code(Sw(V0, T0, 0));
        }

        Keep(program.Address(S1, "results").Call(Threads, "sceKernelSuspendDispatchThread"));
        CallWith(program, "sceKernelCreateThread", A0, "name", "thread", 0x40, 0x1000, 0, 0);
        Keep(program.Call(Threads, "sceKernelSuspendDispatchThread"));
        foreach (string thread in (string[])["worse", "better"])
        {
            program.Address(A0, thread).Code(Lw(A0, A0, 0)).Set(A1, 0).Set(A2, 0).Call(Threads, "sceKernelStartThread");
            Keep(program.Call(Threads, "sceKernelSuspendDispatchThread"));
        }

        ExitGame(program).Data("worse", new byte[4]).Data("better", new byte[4]);
        program.Label("thread").Call(Threads, "sceKernelExitThread");

        Assert.Equal([1u, 1u, 1u, 0u], RunSync(program, 4));
    }
}
