using System.Text;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>ScePspemu on the other side (<see cref="CompatTestHost"/>): the handshake, the requests and the title's files.
/// The error codes are the ones pspautotests' io/file recorded on a PSP.</summary>
public sealed partial class CompatKernelTests
{
    private const string FileCalls = "IoFileMgrForUser";
    private const string TitleDirectory = "/PSP/GAME/TEST";
    private const uint ReadOnly = 1;
    private const uint WriteCreate = 0x202;

    /// <summary>ScePspemu names the program and serves it: the kernel reads it and it runs.</summary>
    private void StartTitle(byte[] program, int cycles = 10_000_000)
    {
        _host.Files[TitleDirectory + "/EBOOT.PBP"] = program;
        _host.Directories.Add(TitleDirectory);
        _host.SetTitle("ms0:" + TitleDirectory + "/EBOOT.PBP");
        _kernel.ConnectToHost();
        _kernel.Run(cycles);
    }

    /// <summary>The same with a program that ends by itself; returns the <paramref name="results"/> words it kept.</summary>
    private uint[] RunTitle(CompatPrxBuilder program, int results)
    {
        program.Data("results", new byte[results * 4]);
        StartTitle(program.Build());
        Assert.True(_kernel.State == CompatKernelState.Exited, $"{_kernel.State} {_kernel.Failure}");
        return Words(program, "results", results);
    }

    private uint[] Words(CompatPrxBuilder program, string label, int count)
    {
        uint address = _kernel.Modules[0].Address + program.OffsetOf(label);
        return [.. Enumerable.Range(0, count).Select(i => _core.Bus.Read32(address + (uint)(i * 4)))];
    }

    /// <summary>A call with a path first; its result goes to "results".</summary>
    private static CompatPrxBuilder PathCall(CompatPrxBuilder program, string function, string path, uint second = 0, uint third = 0)
    {
        return Keep(program.Address(A0, path).Set(A1, second).Set(A2, third).Call(FileCalls, function));
    }

    /// <summary>A call with the open file in $s0 first.</summary>
    private static CompatPrxBuilder FileCall(CompatPrxBuilder program, string function, string buffer, int size)
    {
        return Keep(program.Code(Addu(A0, S0, Zero)).Address(A1, buffer).Code(Addiu(A2, Zero, size)).Call(FileCalls, function));
    }

    private static CompatPrxBuilder OpenFile(CompatPrxBuilder program, string path, uint flags)
    {
        return PathCall(program, "sceIoOpen", path, flags, 0x1FF).Code(Addu(S0, V0, Zero));
    }

    /// <summary>1, seen, 3; then the program of the path ScePspemu left is read, closed and run with its path.</summary>
    [Fact]
    public void TheKernelMeetsScePspemuAndRunsItsTitle()
    {
        CompatPrxBuilder program = new("title");
        program.Code(Addu(A2, A0, Zero), Addiu(A0, Zero, 1)).Call(FileCalls, "sceIoWrite");
        ExitGame(program).Data("padding", new byte[0x12000]);

        StartTitle(program.Build());

        Assert.Equal([1u, 2u, 3u], _host.Handshake);
        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal("ms0:" + TitleDirectory + "/EBOOT.PBP\0", Output);

        // more than one read for this size, the last one empty
        Assert.Equal([0xC67u, 0xC5Eu, 0xC5Eu, 0xC5Eu, 0xC6Bu], _host.Commands);
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>No request goes out before SceCompat saw the kernel.</summary>
    [Fact]
    public void TheKernelWaitsForTheHandshake()
    {
        _host.Shakes = false;
        StartTitle(ExitGame(new CompatPrxBuilder("title")).Build());
        Assert.Equal(CompatKernelState.Running, _kernel.State);
        Assert.Empty(_host.Commands);
        Assert.Contains(_kernel.DiagnosticLines(), line => line.StartsWith("compat kernel: ScePspemu: handshake Ready, title ms0:", StringComparison.Ordinal));

        _host.Shake();
        _kernel.Run(1_000_000);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
    }

    /// <summary>A program that cannot be read or is encrypted: the kernel says which and why, and stops.</summary>
    [Theory]
    [InlineData(null, "0x80010002")]
    [InlineData("~PSP", "0x80020148")]
    public void ATitleThatCannotStartSaysWhy(string? content, string error)
    {
        _host.SetTitle("ms0:/EBOOT.PBP");
        if (content != null)
        {
            _host.Files["/EBOOT.PBP"] = [.. Encoding.ASCII.GetBytes(content), .. new byte[0x150]];
        }

        _kernel.ConnectToHost();
        _kernel.Run(1000);

        Assert.Equal((CompatKernelState.Failed, $"title ms0:/EBOOT.PBP not started: {error}"), (_kernel.State, _kernel.Failure));
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>Open, read to the end, close, by every way to name the file.</summary>
    [Theory]
    [InlineData("data.txt")]
    [InlineData("/PSP/GAME/TEST/data.txt")]
    [InlineData("ms0:/PSP/GAME/TEST/data.txt")]
    [InlineData("fatms0:/PSP/GAME/TEST/data.txt")]
    public void ATitleReadsAFile(string path)
    {
        _host.Files[TitleDirectory + "/data.txt"] = "abcdefgh"u8.ToArray();
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        OpenFile(program, "path", ReadOnly);
        FileCall(program, "sceIoRead", "buffer", 5);
        FileCall(program, "sceIoRead", "rest", 100);
        FileCall(program, "sceIoRead", "rest", 100);
        FileCall(program, "sceIoClose", "rest", 0);
        FileCall(program, "sceIoClose", "rest", 0);
        ExitGame(program).Text("path", path).Data("buffer", new byte[8]).Data("rest", new byte[100]);

        Assert.Equal([3u, 5u, 3u, 0u, 0u, CompatKernelError.BadFileDescriptor], RunTitle(program, 6));
        Assert.Equal("abcde", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("buffer")));
        Assert.Equal("fgh", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("rest")));
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>What a PSP answers to a file's wrong uses (pspautotests io/file): nothing there, another device, the wrong
    /// way open, no buffer, the kernel's memory, a negative size, a place that is none.</summary>
    [Fact]
    public void AWrongUseOfAFileAnswersAsAPsp()
    {
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        PathCall(program, "sceIoOpen", "missing", ReadOnly);
        PathCall(program, "sceIoRemove", "badDevice");
        Keep(program.Set(A0, 9999).Call(FileCalls, "sceIoClose"));
        OpenFile(program, "new", WriteCreate);
        FileCall(program, "sceIoWrite", "new", 4);
        FileCall(program, "sceIoRead", "buffer", 4);
        FileCall(program, "sceIoWrite", "new", 0);
        foreach ((uint address, uint size) in new[] { (0u, 0u), (0u, 16u), (0x88000000u, 16u), (FirstModule, 0xFFFFFFFFu) })
        {
            Keep(program.Code(Addu(A0, S0, Zero)).Set(A1, address).Set(A2, size).Call(FileCalls, "sceIoWrite"));
        }

        Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0), Addiu(A2, Zero, 3)).Call(FileCalls, "sceIoLseek32"));
        ExitGame(program).Text("missing", "nofile").Text("badDevice", "nodev0:/file").Text("new", "new.txt").Data("buffer", new byte[4]);

        Assert.Equal(
            [
                0x80010002, 0x80020321, 0x80020323, 3u, 4u, 0x80020323, 0u,
                0x80010016, 0x80010016, 0x800200D3, 0x800200D3, 0x80020324,
            ],
            RunTitle(program, 12));
        Assert.Equal("new."u8.ToArray(), _host.Files[TitleDirectory + "/new.txt"]);
    }

    /// <summary>Places are 64 bits, errors too (pspautotests io/file, "Seeking").</summary>
    [Fact]
    public void AFilesPlaceIs64Bits()
    {
        _host.Files["/text"] = new byte[36];
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        OpenFile(program, "path", ReadOnly);
        foreach ((long offset, int origin) in new[] { (-10L, 2), (-10L, 1), (-10L, 0), (0x80000000L, 0), (0L, 3) })
        {
            program.Code(Addu(A0, S0, Zero)).Set(A2, (uint)offset).Set(A3, (uint)(offset >> 32)).Code(Addiu(T0, Zero, origin)).Call(FileCalls, "sceIoLseek");
            program.Code(Sw(V0, S1, 0), Sw(3, S1, 4), Addiu(S1, S1, 8));
        }

        ExitGame(program).Text("path", "ms0:/text");

        Assert.Equal(
            [3u, 0x1Au, 0u, 0x10u, 0u, 0x80010016u, 0xFFFFFFFFu, 0x80000000u, 0u, 0x80020324u, 0xFFFFFFFFu],
            RunTitle(program, 11));
    }

    /// <summary>Directories: made, entered (a missing one is not), listed; a status is 64 bytes, the rest is the title's.</summary>
    [Fact]
    public void ATitleUsesDirectories()
    {
        _host.Files[TitleDirectory + "/sub/a.txt"] = new byte[7];
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        PathCall(program, "sceIoMkdir", "sub", 0x1FF);
        PathCall(program, "sceIoChdir", "missing");
        PathCall(program, "sceIoChdir", "dots");
        Keep(program.Address(A0, "file").Address(A1, "status").Call(FileCalls, "sceIoGetstat"));
        Keep(program.Address(A0, "here").Call(FileCalls, "sceIoDopen")).Code(Addu(S0, V0, Zero));
        FileCall(program, "sceIoDread", "entry", 0);
        FileCall(program, "sceIoDread", "entry", 0);
        FileCall(program, "sceIoRead", "entry", 4);
        FileCall(program, "sceIoDclose", "entry", 0);
        FileCall(program, "sceIoDread", "entry", 0);
        PathCall(program, "sceIoRename", "file", 0);
        ExitGame(program).Text("sub", "sub").Text("missing", "missing").Text("dots", ".././TEST/sub").Text("file", "a.txt").Text("here", "/PSP/GAME/TEST/sub")
            .Data("status", [.. Enumerable.Repeat((byte)0xCC, 0x58)]).Data("entry", new byte[0x160]);

        Assert.Equal([0u, 0x80010002u, 0u, 0u, 3u, 1u, 0u, 0x80020323u, 0u, 0x80020323u, 0x800200D3u], RunTitle(program, 11));
        uint[] status = Words(program, "status", 22);
        Assert.Equal([0x21FFu, 0x20u, 7u, 0u], status[..4]);
        Assert.Equal((0u, 0xCCCCCCCCu, 0xCCCCCCCCu), (status[15], status[16], status[21]));
        Assert.Equal("a.txt", _kernel.Memory.ReadText(_kernel.Modules[0].Address + program.OffsetOf("entry") + 0x58));
        Assert.Equal(0, _host.OpenCount);
    }

    /// <summary>A module read from an open file: from where the file is, which stays open.</summary>
    [Fact]
    public void ATitleLoadsAModuleFromAnOpenFile()
    {
        _host.Files["/pack"] = [.. new byte[16], .. new CompatPrxBuilder("packed").Code(Nop).Build()];
        CompatPrxBuilder program = new CompatPrxBuilder("title").Address(S1, "results");
        OpenFile(program, "path", ReadOnly);
        FileCall(program, "sceIoRead", "buffer", 16);
        Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0), Addiu(A2, Zero, 0)).Call(ModuleCalls, "sceKernelLoadModuleByID"));
        FileCall(program, "sceIoClose", "buffer", 0);
        Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0), Addiu(A2, Zero, 0)).Call(ModuleCalls, "sceKernelLoadModuleByID"));
        ExitGame(program).Text("path", "ms0:/pack").Data("buffer", new byte[16]);

        uint[] results = RunTitle(program, 5);

        Assert.Equal("packed", _kernel.Modules[1].Name);
        Assert.Equal([3u, 16u, (uint)_kernel.Modules[1].Uid, 0u, 0x80020323u], results);
    }

    /// <summary>Two threads wait for their files, others run meanwhile, and each gets its own answer, whichever comes
    /// first. The F8 says what waits and what is open, by the title's paths.</summary>
    [Fact]
    public void EachThreadGetsItsOwnAnswer()
    {
        _host.Files["/one"] = "1"u8.ToArray();
        _host.Files["/two"] = "22"u8.ToArray();
        CompatPrxBuilder program = new("title");
        OpenFile(program.Address(S1, "results"), "one", ReadOnly);
        OpenFile(program, "two", ReadOnly);
        StartThread(program, "worker", 0x18).Code(Addiu(S0, Zero, 3));
        FileCall(program, "sceIoRead", "buffer", 4);
        program.Set(A0, 1000).Call(Threads, "sceKernelDelayThread");
        ExitGame(program).Label("worker").Address(S1, "workerResult").Code(Addiu(S0, Zero, 4));
        FileCall(program, "sceIoRead", "workerBuffer", 4).Call(Threads, "sceKernelExitDeleteThread")
            .Text("name", "worker").Text("one", "ms0:/one").Text("two", "ms0:/two")
            .Data("buffer", new byte[4]).Data("workerBuffer", new byte[4]).Data("workerResult", new byte[4]).Data("results", new byte[12]);
        _host.Files[TitleDirectory + "/EBOOT.PBP"] = program.Build();
        _host.Directories.Add(TitleDirectory);
        _host.SetTitle("ms0:" + TitleDirectory + "/EBOOT.PBP");
        _kernel.ConnectToHost();
        for (int i = 0; i < 100_000 && _host.Commands.Count(command => command == 0xC67) < 3; i++)
        {
            _kernel.Run(1);
        }

        _host.Answers = false;
        _kernel.Run(1_000_000);

        Assert.Equal(CompatKernelState.Running, _kernel.State);
        IReadOnlyList<string> lines = _kernel.DiagnosticLines();
        Assert.Contains(lines, line => line.StartsWith("compat kernel: pending request Read ms0:/one: thread root, since ", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("compat kernel: pending request Read ms0:/two: thread worker, since ", StringComparison.Ordinal));
        Assert.Contains("compat kernel: open file 4: ms0:/two, flags 0x1", lines);

        _host.AnswerAll();
        _kernel.Run(1_000_000);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal([3u, 4u, 1u], Words(program, "results", 3));
        Assert.Equal([2u], Words(program, "workerResult", 1));
    }

    /// <summary>ScePspemu's virtual interrupts are taken, so it may ring the next one.</summary>
    [Fact]
    public void VirtualInterruptsAreTaken()
    {
        _host.Answers = false;
        StartTitle(ExitGame(new CompatPrxBuilder("title")).Build());
        _host.RingVirtual(10);
        Assert.False(_host.VirtualTaken(10));

        _kernel.Run(1000);

        Assert.True(_host.VirtualTaken(10));
        Assert.Equal(CompatKernelState.Running, _kernel.State);
    }
}
