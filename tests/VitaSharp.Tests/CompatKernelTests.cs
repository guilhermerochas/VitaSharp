using System.Text;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>
/// The compat core's kernel in C# (docs/notes/psp-compat.md "Reimplemented kernel"): modules built here in memory run on
/// the Allegrex and call it. One test per contract: load, relocation, imports by NID, system calls, threads, unknown NID.
/// </summary>
public sealed partial class CompatKernelTests
{
    private const string Threads = "ThreadManForUser";
    private const string MemoryCalls = "SysMemUserForUser";
    private const int S0 = 16;
    private const int S1 = 17;

    /// <summary>The first free address of the user partition (the console's usersystemlib is below).</summary>
    private const uint FirstModule = 0x08804000;

    private readonly CompatTestHost _host = new();
    private readonly AllegrexCore _core;
    private readonly MemoryStream _output = new();
    private readonly CompatKernel _kernel;

    public CompatKernelTests()
    {
        _core = new AllegrexCore(_host);
        _kernel = new CompatKernel(_core, 333) { StandardOutput = _output };
    }

    private string Output => Encoding.ASCII.GetString(_output.ToArray());

    private CompatModule Load(byte[] file)
    {
        uint uid = _kernel.LoadModule(file);
        Assert.False(CompatKernelError.IsError(uid), $"0x{uid:X8}");
        return _kernel.Modules.Single(module => module.Uid == (int)uid);
    }

    private void Run(CompatPrxBuilder program, int cycles = 10_000_000)
    {
        Run(Load(program.Build()), cycles);
    }

    private void Run(CompatModule module, int cycles = 10_000_000)
    {
        uint thread = _kernel.StartModule((uint)module.Uid, "umd0:/EBOOT.BIN\0"u8);
        Assert.False(CompatKernelError.IsError(thread), $"0x{thread:X8}");
        _kernel.Run(cycles);
    }

    /// <summary>write(1, label, length)</summary>
    private static CompatPrxBuilder Print(CompatPrxBuilder program, string label, int length)
    {
        return program.Code(Addiu(A0, Zero, 1)).Address(A1, label).Code(Addiu(A2, Zero, length)).Call("IoFileMgrForUser", "sceIoWrite");
    }

    /// <summary>thread = create(name, entry, priority, 4 KB); start(thread, 0, 0); the id stays in $s0.</summary>
    private static CompatPrxBuilder StartThread(CompatPrxBuilder program, string entry, int priority)
    {
        return program.Address(A0, "name").Address(A1, entry).Code(Addiu(A2, Zero, priority), Addiu(A3, Zero, 0x1000), Addiu(T0, Zero, 0), Addiu(T1, Zero, 0))
            .Call(Threads, "sceKernelCreateThread").Code(Addu(S0, V0, Zero), Addu(A0, V0, Zero), Addiu(A1, Zero, 0), Addiu(A2, Zero, 0))
            .Call(Threads, "sceKernelStartThread");
    }

    private static CompatPrxBuilder ExitGame(CompatPrxBuilder program)
    {
        return program.Call("LoadExecForUser", "sceKernelExitGame");
    }

    [Fact]
    public void AModuleIsLoadedAtTheLowestUserAddress()
    {
        CompatPrxBuilder program = new("hello") { ZeroedSize = 0x80 };
        program.Code(Nop).Text("text", "data");
        byte[] file = program.Build();
        for (uint i = 0; i < 0x1000; i += 4)
        {
            _core.Bus.Write32(FirstModule + i, 0xFFFFFFFF);
        }

        CompatModule module = Load(file);

        Assert.Equal(("hello", FirstModule, FirstModule), (module.Name, module.Address, module.Entry));
        Assert.Equal("data", _kernel.Memory.ReadText(FirstModule + program.OffsetOf("text")));
        Assert.Equal(program.Size + 0x80, module.Size);
        for (uint i = 0; i < 0x80; i += 4)
        {
            Assert.Equal(0u, _core.Bus.Read32(FirstModule + program.Size + i));
        }

        // the next one goes after it
        Assert.True(Load(new CompatPrxBuilder("second").Code(Nop).Build()).Address >= FirstModule + module.Size);
    }

    /// <summary>What is not a module of the Allegrex is refused with the console's error, an encrypted one too, and no
    /// memory stays taken.</summary>
    [Fact]
    public void AFileThatIsNotAPlainModuleIsRefused()
    {
        uint free = _kernel.UserPartition.FreeBytes;
        byte[] good = new CompatPrxBuilder("good").Code(Nop).Build();
        byte[] arm = [.. good];
        arm[0x12] = 40;
        byte[] badTable = [.. good];
        badTable[0x40]++; // the module info's place: not aligned

        Assert.Equal(CompatKernelError.UnsupportedPrxType, _kernel.LoadModule([.. "~PSP"u8, .. new byte[0x150]]));
        Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule([]));
        Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule(arm));
        Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule(good.AsSpan(0, 0x110)));
        Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule(badTable));
        Assert.Equal(free, _kernel.UserPartition.FreeBytes);
        Assert.Empty(_kernel.Modules);
    }

    /// <summary>Pointers, jumps and the two halves of an address move with the module; a low half of 0x8000 or more is
    /// negative, so its high half is one more.</summary>
    [Fact]
    public void AddressesMoveWithTheModule()
    {
        CompatPrxBuilder program = new("moved");
        program.Address(T0, "far").Pointer("far").Call(Threads, "sceKernelGetThreadId").Data("padding", new byte[0x7000]).Data("far", [1, 2, 3, 4]);
        uint far = FirstModule + program.OffsetOf("far");
        Assert.True((far & 0xFFFF) >= 0x8000);

        Load(program.Build());

        uint stub = FirstModule + program.OffsetOf(CompatPrxBuilder.StubLabel(Threads, CompatLinker.NidOf("sceKernelGetThreadId")));
        Assert.Equal(Lui(T0, (int)((far >> 16) + 1)), _core.Bus.Read32(FirstModule));
        Assert.Equal(Addiu(T0, T0, (int)(far & 0xFFFF)), _core.Bus.Read32(FirstModule + 4));
        Assert.Equal(far, _core.Bus.Read32(FirstModule + 8));
        Assert.Equal(0x0C000000 | (stub >> 2), _core.Bus.Read32(FirstModule + 12));
    }

    /// <summary>A NID is the name's SHA-1 (values of the open PSPSDK) and an import stub becomes a system call.</summary>
    [Fact]
    public void ImportsAreLinkedByNid()
    {
        Assert.Equal(0x446D8DE6u, CompatLinker.NidOf("sceKernelCreateThread"));
        Assert.Equal(0xF475845Du, CompatLinker.NidOf("sceKernelStartThread"));
        Assert.Equal(0xCEADEB47u, CompatLinker.NidOf("sceKernelDelayThread"));
        Assert.Equal(0x237DBD4Fu, CompatLinker.NidOf("sceKernelAllocPartitionMemory"));
        Assert.Equal(0x42EC03ACu, CompatLinker.NidOf("sceIoWrite"));
        Assert.Equal(0x05572A5Fu, CompatLinker.NidOf("sceKernelExitGame"));
        Assert.Equal(CompatModuleLoader.ModuleStartNid, CompatLinker.NidOf("module_start"));

        CompatPrxBuilder program = new("imports");
        program.Call(Threads, 0x446D8DE6).Call(Threads, 0xCEADEB47);
        Load(program.Build());

        uint create = FirstModule + program.OffsetOf(CompatPrxBuilder.StubLabel(Threads, 0x446D8DE6));
        uint delay = FirstModule + program.OffsetOf(CompatPrxBuilder.StubLabel(Threads, 0xCEADEB47));
        Assert.Equal(0x03E00008u, _core.Bus.Read32(create));
        Assert.Equal(0x0Cu, _core.Bus.Read32(create + 4) & 0xFC00003F);
        Assert.NotEqual(_core.Bus.Read32(create + 4), _core.Bus.Read32(delay + 4));
        Assert.Empty(_kernel.UnhandledFunctions);
    }

    /// <summary>A function another module exports is called there, whichever of the two is loaded first.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AModuleCallsAnothersExport(bool exporterFirst)
    {
        byte[] library = new CompatPrxBuilder("library").Label("answer").Code(RType(0x08, 0, Ra, 0), Addiu(V0, Zero, 42))
            .Export("TestLibrary", "testAnswer", "answer").Build();
        CompatPrxBuilder program = new("caller");
        ExitGame(program.Call("TestLibrary", "testAnswer").Address(T0, "result").Code(Sw(V0, T0, 0))).Data("result", new byte[4]);
        if (exporterFirst)
        {
            Load(library);
        }

        CompatModule caller = Load(program.Build());
        if (!exporterFirst)
        {
            Assert.Single(_kernel.UnhandledFunctions);
            Load(library);
        }

        Run(caller);

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.Equal(42u, _core.Bus.Read32(caller.Address + program.OffsetOf("result")));
        Assert.Empty(_kernel.UnhandledFunctions);
    }

    /// <summary>System calls take $a0..$a3 and $t0, answer in $v0 and go back to the caller: the memory calls and the
    /// standard output, with their errors.</summary>
    [Fact]
    public void SystemCallsAnswerTheCaller()
    {
        uint free = _kernel.UserPartition.FreeBytes;
        CompatPrxBuilder program = new("calls");
        program.Address(S1, "results");
        program.Code(Addiu(A0, Zero, 2)).Address(A1, "text").Code(Addiu(A2, Zero, 3)).Set(A3, 0x1001).Set(T0, 0x10000)
            .Call(MemoryCalls, "sceKernelAllocPartitionMemory").Code(Addu(S0, V0, Zero), Addu(A0, V0, Zero))
            .Call(MemoryCalls, "sceKernelGetBlockHeadAddr").Code(Sw(V0, S1, 0), Addu(A0, S0, Zero))
            .Call(MemoryCalls, "sceKernelFreePartitionMemory").Code(Sw(V0, S1, 4), Addu(A0, S0, Zero))
            .Call(MemoryCalls, "sceKernelFreePartitionMemory").Code(Sw(V0, S1, 8));
        Print(program, "text", 5).Code(Sw(V0, S1, 12), Addiu(A0, Zero, 9)).Call("IoFileMgrForUser", "sceIoWrite").Code(Sw(V0, S1, 16));
        ExitGame(program).Text("text", "hello").Data("results", new byte[20]);
        CompatModule module = Load(program.Build());

        Run(module);

        uint results = module.Address + program.OffsetOf("results");
        uint block = _core.Bus.Read32(results);
        Assert.Equal((0u, true), (block & 0xFFFF, CompatKernelMemory.IsUser(block, 0x1001)));
        Assert.Equal(CompatKernelError.Ok, _core.Bus.Read32(results + 4));
        Assert.Equal(CompatKernelError.UnknownUid, _core.Bus.Read32(results + 8));
        Assert.Equal(5u, _core.Bus.Read32(results + 12));
        Assert.Equal(CompatKernelError.BadFileDescriptor, _core.Bus.Read32(results + 16));
        Assert.Equal("hello", Output);
        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.True(_kernel.UserPartition.FreeBytes < free);
    }

    /// <summary>The whole first slice: a module creates, starts and waits for a better thread that writes, sleeps and
    /// returns; the sleeping time is the kernel's own.</summary>
    [Fact]
    public void AThreadRunsSleepsAndEnds()
    {
        CompatPrxBuilder program = new("threads");
        StartThread(program, "worker", 0x18);
        Print(program, "main", 2).Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0)).Call(Threads, "sceKernelWaitThreadEnd")
            .Address(T0, "status").Code(Sw(V0, T0, 0), Addu(A0, S0, Zero)).Call(Threads, "sceKernelDeleteThread");
        ExitGame(Print(program, "end", 2)).Label("worker").Code(Addu(S0, Ra, Zero));
        Print(program, "one", 2).Set(A0, 100_000).Call(Threads, "sceKernelDelayThread");
        Print(program, "two", 2).Code(RType(0x08, 0, S0, 0), Addiu(V0, Zero, 7))
            .Text("name", "worker").Text("one", "1 ").Text("two", "2 ").Text("main", "m ").Text("end", "e ").Data("status", new byte[4]);
        CompatModule module = Load(program.Build());

        Run(module);

        Assert.Equal("1 m 2 e ", Output);
        Assert.Equal(7u, _core.Bus.Read32(module.Address + program.OffsetOf("status")));
        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        Assert.InRange(_kernel.TimeUs, 100_010, 100_400);
    }

    /// <summary>A sleeping thread of a better priority takes the core from a busy one when its time comes, not at the
    /// busy one's next call (it makes none), and the busy one goes on with its registers.</summary>
    [Theory]
    [InlineData(1_000_000)]
    [InlineData(777)]
    [InlineData(1)]
    public void AWokenThreadTakesTheCoreFromABusyOne(int slice)
    {
        CompatPrxBuilder program = new("preemption");
        StartThread(program, "worker", 0x18);

        // counts with a branch every two instructions until the worker sets the flag
        program.Address(T0, "flag").Code(Addiu(T2, Zero, 0), Lw(T1, T0, 0), Addiu(T2, T2, 1), Beq(T1, Zero, -3), Addiu(T2, T2, 1)).Address(T0, "count").Code(Sw(T2, T0, 0));
        ExitGame(program).Label("worker").Code(Addiu(A0, Zero, 1000)).Call(Threads, "sceKernelDelayThread")
            .Address(T0, "flag").Code(Addiu(T1, Zero, 1), Sw(T1, T0, 0), Addiu(T2, Zero, 0)).Call(Threads, "sceKernelExitDeleteThread")
            .Text("name", "worker").Data("flag", new byte[4]).Data("count", new byte[4]);
        CompatModule module = Load(program.Build());
        Run(module, 0);
        for (int cycles = 0; cycles < 1_000_000 && _kernel.State == CompatKernelState.Running; cycles += slice)
        {
            _kernel.Run(slice);
        }

        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        uint count = _core.Bus.Read32(module.Address + program.OffsetOf("count"));

        // 1010 us at 333 MHz, two of each four instructions count
        Assert.InRange(count, 167_900u, 168_400u);
    }

    /// <summary>With every thread asleep for good the kernel is idle, and says so instead of running on.</summary>
    [Fact]
    public void NoThreadLeftToRunIsIdle()
    {
        Run(new CompatPrxBuilder("asleep").Call(Threads, "sceKernelSleepThread"));

        Assert.Equal(CompatKernelState.Idle, _kernel.State);
        Assert.Equal(0, _kernel.Run(1000));
    }

    /// <summary>A NID nothing answers: the console's error for the caller, which goes on, one log line with the module
    /// and the NID however many calls, and the F8's line.</summary>
    [Fact]
    public void AnUnknownNidAnswersTheConsolesError()
    {
        CompatKernelTests rig = this;
        uint result = 0;
        List<string> warnings = LogCapture.Warnings(() =>
        {
            // the capture may run this again: each time its own kernel
            rig = new CompatKernelTests();
            CompatPrxBuilder program = new("unknown");
            program.Call("TestMissing", 0x12345678).Address(T0, "result").Code(Sw(V0, T0, 0)).Call("TestMissing", 0x12345678);
            ExitGame(program).Data("result", new byte[4]);
            CompatModule module = rig.Load(program.Build());
            rig.Run(module);
            result = rig._core.Bus.Read32(module.Address + program.OffsetOf("result"));
        });

        Assert.Equal(0x8002013Au, result);
        Assert.Equal(CompatKernelState.Exited, rig._kernel.State);
        Assert.Contains(warnings, line => line.Contains("no handler: module unknown called TestMissing NID 0x12345678", StringComparison.Ordinal));
        IReadOnlyList<string> lines = rig._kernel.DiagnosticLines();
        Assert.StartsWith("compat kernel: reimplemented (C#), state Exited, modules unknown at 0x08804000", lines[0], StringComparison.Ordinal);
        Assert.Equal("compat kernel: no handler: TestMissing NID 0x12345678 (module unknown), calls 2", Assert.Single(lines, line => line.Contains("no handler: ", StringComparison.Ordinal)));
    }

    /// <summary>An exception of the title's code stops it with the reason and the place.</summary>
    [Fact]
    public void AnExceptionStopsTheTitle()
    {
        Run(new CompatPrxBuilder("crash").Code(Addiu(T0, Zero, 2), Lw(T1, T0, 0)));

        Assert.Equal(CompatKernelState.Failed, _kernel.State);
        Assert.Equal("AddressErrorLoad at 0x08804004 in thread root", _kernel.Failure);
    }
}
