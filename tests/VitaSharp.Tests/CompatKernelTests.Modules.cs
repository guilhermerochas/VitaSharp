using System.Buffers.Binary;
using VitaSharp.Core.Compat.Allegrex;
using VitaSharp.Core.Compat.Kernel;
using static VitaSharp.Tests.AllegrexAsm;

namespace VitaSharp.Tests;

/// <summary>Program files of the compat kernel: the PBP container, packed relocations, variables that go from module to
/// module, and the title's own calls to load, start, stop and unload modules.</summary>
public sealed partial class CompatKernelTests
{
    private const string ModuleCalls = "ModuleMgrForUser";
    private const string TestLibrary = "TestLibrary";
    private const int T3 = 11;

    private static uint ReturnTo(int register)
    {
        return RType(0x08, 0, register, 0);
    }

    /// <summary>A module with every kind of relocation, far apart enough for the packed form's long distances.</summary>
    private static CompatPrxBuilder EveryRelocation(bool packed)
    {
        CompatPrxBuilder program = new("packed") { Packed = packed };
        Print(program, "text", 5).Address(T0, "far").Pointer("far").Call(Threads, "sceKernelGetThreadId");
        return ExitGame(program).Text("text", "hello").Data("padding", new byte[0x19000]).Data("far", [1, 2, 3, 4]).Pointer("text");
    }

    /// <summary>The packed relocations leave the same module as the plain table, and it runs.</summary>
    [Fact]
    public void APackedModuleIsTheSameAsAPlainOne()
    {
        CompatKernelTests plain = new();
        CompatModule expected = plain.Load(EveryRelocation(packed: false).Build());

        CompatModule module = Load(EveryRelocation(packed: true).Build());

        Assert.Equal((expected.Address, expected.Size, expected.RelocationCount), (module.Address, module.Size, module.RelocationCount));
        for (uint i = 0; i < module.Size; i += 4)
        {
            // the stubs hold the same system calls: both kernels have the same table
            Assert.Equal(plain._core.Bus.Read32(expected.Address + i), _core.Bus.Read32(module.Address + i));
        }
    }

    /// <summary>A packed module runs.</summary>
    [Fact]
    public void APackedModuleRuns()
    {
        Run(ExitGame(Print(new CompatPrxBuilder("packed") { Packed = true }, "text", 5)).Text("text", "hello"));

        Assert.Equal(("hello", CompatKernelState.Exited), (Output, _kernel.State));
    }

    /// <summary>The rest of the packed format: a place in the command's bits, jumps that become j and jal, a word for the
    /// distance, and a low half two HI16 share (only when they follow one another).</summary>
    [Fact]
    public void PackedRelocationsShareALowHalf()
    {
        // flags: 1 place, 2 relocate, 3 with a low half behind, 4 with the same one, 5 the offset in a word;
        // types: 1 HI16, 2 LO16, 3 j, 4 jal
        byte[] stream =
        [
            0, 0, 3, 3, 6, 0x00, 0x01, 0x11, 0x09, 0x05, 5, 4, 5, 6, 7,
            0x81, 0x00, // place 8
            0x13, 0x02, 0x00, 0x90, // +4, HI16, low half 0x9000
            0x14, 0x02, // +4, HI16, the same
            0x22, 0x02, // +4, LO16
            0x14, 0x02, // +4, HI16, the one before is not a HI16: none
            0x35, 0x00, 0x00, 0x01, 0x00, 0x00, // 0x100, j
            0x42, 0xFE, // -4, jal
            0x00, // padding
        ];

        var elf = CompatElfFile.Read(new CompatPrxBuilder("stream") { PackedStream = stream }.Code(Nop).Build());

        Assert.Equal(CompatElfProblem.None, elf.Problem);
        Assert.Equal(
            [
                new CompatRelocation(12, CompatRelocationType.High16, 0, 0, 0x9000),
                new CompatRelocation(16, CompatRelocationType.High16, 0, 0, 0x9000),
                new CompatRelocation(20, CompatRelocationType.Low16, 0, 0),
                new CompatRelocation(24, CompatRelocationType.High16, 0, 0, 0),
                new CompatRelocation(0x100, CompatRelocationType.JumpTo, 0, 0),
                new CompatRelocation(0xFC, CompatRelocationType.JumpAndLinkTo, 0, 0),
            ],
            elf.Relocations);
        Assert.Equal(0x0A200040u, CompatRelocation.Apply(CompatRelocationType.JumpTo, 0x0C000040, 0x08800000, null));
        Assert.Equal(0x0E200040u, CompatRelocation.Apply(CompatRelocationType.JumpAndLinkTo, 0x08000040, 0x08800000, null));
        Assert.Null(CompatRelocation.Apply(CompatRelocationType.High16, 0x3C080000, 0x08800000, null));
    }

    /// <summary>Packed relocations that are cut, use a kind that is not there or name a place outside the module: the
    /// console's error, no memory taken.</summary>
    [Theory]
    [InlineData("0000")]
    [InlineData("00000808")] // the fields do not fit in a command
    [InlineData("0000030309")] // the flags' table is cut
    [InlineData("00000303020102020700")] // flag 7 of 2
    [InlineData("00000303020102027100")] // type 7 of 2
    [InlineData("00000303020102091100")] // an unknown type
    [InlineData("00000303020702021100")] // an unknown distance
    [InlineData("00000303021902021100")] // an unknown low half
    [InlineData("000003030205020211000000")] // the distance's word is cut
    [InlineData("0000030302050202110000000001")] // outside the module
    [InlineData("00000303020102021180")] // before the module
    [InlineData("00000303020102021900")] // against a segment that is not loaded
    public void BadPackedRelocationsAreRefused(string stream)
    {
        uint free = _kernel.UserPartition.FreeBytes;

        Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule(new CompatPrxBuilder("bad") { PackedStream = Convert.FromHexString(stream) }.Code(Nop).Build()));

        Assert.Equal(free, _kernel.UserPartition.FreeBytes);
        Assert.Empty(_kernel.Modules);
    }

    /// <summary>An EBOOT.PBP runs the module inside it, and the F8 says which file it was.</summary>
    [Fact]
    public void AProgramInAPbpRuns()
    {
        Run(Load(CompatPrxBuilder.Pbp(ExitGame(Print(new CompatPrxBuilder("homebrew"), "text", 5)).Text("text", "hello").Build())));

        Assert.Equal(("hello", CompatKernelState.Exited), (Output, _kernel.State));
        Assert.Contains(_kernel.DiagnosticLines(), line => line.StartsWith("compat kernel: module homebrew: file Pbp, Started, ", StringComparison.Ordinal));
    }

    /// <summary>A PBP cut anywhere, with its parts out of order, without a module or with an encrypted one.</summary>
    [Fact]
    public void ABadPbpIsRefused()
    {
        uint free = _kernel.UserPartition.FreeBytes;
        byte[] good = CompatPrxBuilder.Pbp(new CompatPrxBuilder("good").Code(Nop).Build());
        byte[] swapped = [.. good];
        BinaryPrimitives.WriteUInt32LittleEndian(swapped.AsSpan(8 + (6 * 4)), (uint)good.Length);
        byte[] inHeader = [.. good];
        BinaryPrimitives.WriteUInt32LittleEndian(inHeader.AsSpan(8 + (6 * 4)), 4);
        byte[] huge = [.. good];
        BinaryPrimitives.WriteUInt32LittleEndian(huge.AsSpan(8 + (7 * 4)), 0xFFFFFFF0);

        foreach (byte[] bad in (byte[][])[good[..4], good[..0x27], good[..0x40], good[..^5], swapped, inHeader, huge, CompatPrxBuilder.Pbp([])])
        {
            Assert.Equal(CompatKernelError.IllegalObject, _kernel.LoadModule(bad));
        }

        byte[] encrypted = CompatPrxBuilder.Pbp([.. "~PSP"u8, .. new byte[0x150]]);
        Assert.Equal(CompatKernelError.UnsupportedPrxType, _kernel.LoadModule(encrypted));
        Assert.Equal(free, _kernel.UserPartition.FreeBytes);
        Assert.Contains($"compat kernel: last file refused: Pbp file of {encrypted.Length} bytes, Encrypted, 0x80020148", _kernel.DiagnosticLines());
        Assert.False(CompatKernelError.IsError(_kernel.LoadModule(good)));
    }

    /// <summary>Another module's variable: its address is in the user's code (both halves, the low one negative or not) and
    /// data, whichever module loads first; without it the places stay as the file has them, and the F8 names it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AModuleUsesAnothersVariable(bool exporterFirst)
    {
        byte[] library = new CompatPrxBuilder("library").Data("padding", new byte[0x7F00]).Label("function").Code(ReturnTo(Ra), Addiu(V0, Zero, 1)).Data("value", new byte[0x300])
            .Export(TestLibrary, "testFunction", "function").ExportVariable(TestLibrary, "testValue", "value").Build();
        CompatPrxBuilder program = new("user");
        program.Address(T3, "results")
            .VariableAddress(T0, TestLibrary, "testValue").Code(Sw(T0, T3, 0))
            .VariableAddress(T0, TestLibrary, "testValue", 0x12345).Code(Sw(T0, T3, 4));
        ExitGame(program.Call(TestLibrary, "testFunction")).Data("results", new byte[8]).Label("pointer").VariablePointer(TestLibrary, "testValue", 0x200);
        byte[] file = program.Build();
        CompatModule? exporter = exporterFirst ? Load(library) : null;
        CompatModule user = Load(file);
        if (exporter == null)
        {
            Assert.Contains(
                $"compat kernel: no exporter: variable TestLibrary NID 0x{CompatLinker.NidOf("testValue"):X8} (module user), places 5",
                _kernel.DiagnosticLines());
            Assert.Equal(0x200u, _core.Bus.Read32(user.Address + program.OffsetOf("pointer")));
            exporter = Load(library);
        }

        Assert.Empty(_kernel.UnlinkedVariables);
        Run(user);

        uint results = user.Address + program.OffsetOf("results");
        uint value = exporter.Address + 0x7F08;
        Assert.Equal(value, _core.Bus.Read32(results));
        Assert.Equal(value + 0x12345, _core.Bus.Read32(results + 4));
        Assert.Equal(value + 0x200, _core.Bus.Read32(user.Address + program.OffsetOf("pointer")));
    }

    /// <summary>A variable's table that leaves the memory refuses the module.</summary>
    [Fact]
    public void ABadVariableTableIsRefused()
    {
        CompatPrxBuilder program = new("bad");
        program.VariablePointer(TestLibrary, "testValue");
        byte[] file = program.Build();
        uint table = 0x100 + program.OffsetOf(CompatPrxBuilder.VariableTableLabel(TestLibrary, CompatLinker.NidOf("testValue")));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)table), 0x10000000);

        Assert.Equal(CompatKernelError.IllegalLibrary, _kernel.LoadModule(file));
        Assert.Empty(_kernel.UnlinkedVariables);
    }

    /// <summary>The module's own thread parameters: at priority 0x50 the program gives the core away to the thread of 0x40
    /// it starts; at the default 0x20 it does not.</summary>
    [Theory]
    [InlineData(0x50, "1m")]
    [InlineData(0, "m")]
    public void AModuleSaysHowItsThreadIsMade(int priority, string expected)
    {
        CompatPrxBuilder program = new("parameters");
        StartThread(program, "worker", 0x40);
        ExitGame(Print(program, "main", 1)).Label("worker");
        Print(program, "one", 1).Call(Threads, "sceKernelExitThread").Text("name", "worker").Text("one", "1").Text("main", "m")
            .Label("thread").Code(3, (uint)priority, 0x2000, 0).ExportOwn("module_start_thread_parameter", "thread", variable: true);

        Run(program);

        Assert.Equal(expected, Output);
    }

    /// <summary>A module the title loads: its start writes its argument, its stop a "b"; it exports a function.</summary>
    private static byte[] Plugin(int startResult, int stopResult)
    {
        CompatPrxBuilder plugin = new("plugin");
        plugin.Label("start").Code(Addu(S0, Ra, Zero), Addu(A2, A0, Zero), Addiu(A0, Zero, 1)).Call("IoFileMgrForUser", "sceIoWrite")
            .Code(ReturnTo(S0), Addiu(V0, Zero, startResult)).Label("stop").Code(Addu(S0, Ra, Zero));
        Print(plugin, "bye", 1).Code(ReturnTo(S0), Addiu(V0, Zero, stopResult)).Text("bye", "b")
            .Label("answer").Code(ReturnTo(Ra), Addiu(V0, Zero, 42));
        return plugin.Export(TestLibrary, "testAnswer", "answer").ExportOwn("module_start", "start").ExportOwn("module_stop", "stop").Build();
    }

    /// <summary>A call's result goes to the next word of "results".</summary>
    private static CompatPrxBuilder Keep(CompatPrxBuilder program)
    {
        return program.Code(Sw(V0, S1, 0), Addiu(S1, S1, 4));
    }

    private static CompatPrxBuilder LoadPlugin(CompatPrxBuilder program)
    {
        Keep(program.Address(S1, "results").Address(A0, "path").Code(Addiu(A1, Zero, 0), Addiu(A2, Zero, 0)).Call(ModuleCalls, "sceKernelLoadModule"));
        return program.Code(Addu(S0, V0, Zero));
    }

    private static CompatPrxBuilder StartPlugin(CompatPrxBuilder program)
    {
        return Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 2)).Address(A2, "argument").Address(A3, "status").Code(Addiu(T0, Zero, 0)).Call(ModuleCalls, "sceKernelStartModule"));
    }

    /// <summary>function(module, 0, 0, status, 0)</summary>
    private static CompatPrxBuilder CallPlugin(CompatPrxBuilder program, string function)
    {
        return Keep(program.Code(Addu(A0, S0, Zero), Addiu(A1, Zero, 0), Addiu(A2, Zero, 0)).Address(A3, "status").Code(Addiu(T0, Zero, 0)).Call(ModuleCalls, function));
    }

    private uint[] RunWithPlugin(CompatPrxBuilder program, byte[] plugin, int results)
    {
        _kernel.ReadFile = path => path == "ms0:/plugin.prx" ? plugin : null;
        ExitGame(program).Text("path", "ms0:/plugin.prx").Text("argument", "ab").Data("results", new byte[results * 4]).Data("status", [9, 9, 9, 9]);
        CompatModule module = Load(program.Build());
        Run(module);
        Assert.Equal(CompatKernelState.Exited, _kernel.State);
        uint address = module.Address + program.OffsetOf("results");
        return [.. Enumerable.Range(0, results).Select(i => _core.Bus.Read32(address + (uint)(i * 4)))];
    }

    /// <summary>The title's whole use of a module: load, start with an argument, call it, stop, unload (then its function is
    /// not there any more and its memory is free), with the errors of each step out of turn.</summary>
    [Fact]
    public void ATitleLoadsAndUnloadsAModule()
    {
        CompatPrxBuilder program = new("title");
        CallPlugin(LoadPlugin(program), "sceKernelStopModule");
        CallPlugin(StartPlugin(program), "sceKernelUnloadModule");
        Keep(StartPlugin(program).Call(TestLibrary, "testAnswer"));
        CallPlugin(program, "sceKernelStopModule");
        CallPlugin(program, "sceKernelStopModule");
        CallPlugin(program, "sceKernelUnloadModule");
        CallPlugin(program, "sceKernelUnloadModule");
        Keep(program.Call(TestLibrary, "testAnswer"));

        uint[] results = RunWithPlugin(program, Plugin(0, 0), 11);

        uint plugin = results[0];
        Assert.False(CompatKernelError.IsError(plugin));
        Assert.Equal(
            [
                plugin, CompatKernelError.NotStarted, plugin, CompatKernelError.NotRemovable, CompatKernelError.Error, 42,
                CompatKernelError.Ok, CompatKernelError.AlreadyStopped, plugin, CompatKernelError.UnknownModule, CompatKernelError.LibraryNotYetLinked,
            ],
            results);
        Assert.Equal("abb", Output);
        CompatModule title = Assert.Single(_kernel.Modules);
        Assert.Equal("title", title.Name);
        Assert.Equal(CompatLinker.NidOf("testAnswer"), Assert.Single(_kernel.UnhandledFunctions).Nid);

        // only the title and its thread's stack are left: the next module goes right after it
        Assert.InRange(Load(new CompatPrxBuilder("next").Code(Nop).Build()).Address, title.Address + title.Size, title.Address + title.Size + 0xFF);
    }

    /// <summary>What module_start returns decides: 0 the module stays, 1 it goes without an error, else it goes and the
    /// caller gets the result (a negative one as the console's "illegal argument").</summary>
    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 1)]
    [InlineData(5, 1)]
    [InlineData(-3, 1)]
    public void TheStartResultDecidesIfAModuleStays(int startResult, int modules)
    {
        CompatPrxBuilder program = new("title");
        StartPlugin(LoadPlugin(program));

        uint[] results = RunWithPlugin(program, Plugin(startResult, 0), 2);

        uint status = startResult < 0 ? CompatKernelError.IllegalArgument : (uint)startResult;
        uint expected = startResult switch
        {
            0 => results[0],
            1 => 0,
            _ => status,
        };
        Assert.Equal((expected, modules), (results[1], _kernel.Modules.Count));
        Assert.Equal(status, _core.Bus.Read32(_kernel.Modules[0].Address + program.OffsetOf("status")));
    }

    /// <summary>A module_stop that is not 0 keeps the module started.</summary>
    [Theory]
    [InlineData(1, CompatKernelError.CannotStop)]
    [InlineData(5, 5u)]
    public void AModuleMayRefuseToStop(int stopResult, uint expected)
    {
        CompatPrxBuilder program = new("title");
        CallPlugin(StartPlugin(LoadPlugin(program)), "sceKernelStopModule");

        Assert.Equal(expected, RunWithPlugin(program, Plugin(0, stopResult), 3)[2]);
        Assert.Equal(CompatModuleStatus.Started, _kernel.Modules.Single(module => module.Name == "plugin").Status);
    }

    /// <summary>A module that stops and unloads itself ends the thread that asked; with a module_stop that refuses, the
    /// thread goes on with the error.</summary>
    [Theory]
    [InlineData(false, 0, "", 1)]
    [InlineData(true, 0, "b", 1)]
    [InlineData(true, 1, "bx", 2)]
    public void AModuleUnloadsItself(bool hasStop, int stopResult, string expected, int modules)
    {
        // module_start leaves a thread that unloads the module once the title's thread waits
        CompatPrxBuilder plugin = new("plugin");
        plugin.Label("start").Code(Addu(S1, Ra, Zero));
        StartThread(plugin, "worker", 0x30).Code(ReturnTo(S1), Addiu(V0, Zero, 0)).Label("worker").Code(Addiu(A0, Zero, 3), Addiu(A1, Zero, 0), Addiu(A2, Zero, 0))
            .Call(ModuleCalls, "sceKernelSelfStopUnloadModule");
        Print(plugin, "after", 1).Call(Threads, "sceKernelExitThread").Label("stop").Code(Addu(S0, Ra, Zero));
        Print(plugin, "bye", 1).Code(ReturnTo(S0), Addiu(V0, Zero, stopResult)).Text("bye", "b").Text("after", "x").Text("name", "worker").ExportOwn("module_start", "start");
        if (hasStop)
        {
            plugin.ExportOwn("module_stop", "stop");
        }

        CompatPrxBuilder program = new("title");
        StartPlugin(LoadPlugin(program)).Set(A0, 10_000).Call(Threads, "sceKernelDelayThread");

        RunWithPlugin(program, plugin.Build(), 2);

        Assert.Equal((expected, modules), (Output, _kernel.Modules.Count));
    }

    /// <summary>The questions about modules, and a file that is not there.</summary>
    [Fact]
    public void ATitleAsksAboutModules()
    {
        CompatPrxBuilder program = new("title");
        LoadPlugin(program);
        Keep(program.Call(ModuleCalls, "sceKernelGetModuleId"));
        Keep(program.Address(A0, "path").Call(ModuleCalls, "sceKernelGetModuleIdByAddress"));
        Keep(program.Code(Addiu(A0, Zero, 0)).Call(ModuleCalls, "sceKernelGetModuleIdByAddress"));
        Keep(program.Address(A0, "ids").Code(Addiu(A1, Zero, 5)).Address(A2, "count").Call(ModuleCalls, "sceKernelGetModuleIdList"));
        Keep(program.Code(Addu(A0, S0, Zero)).Address(A1, "info").Call(ModuleCalls, "sceKernelQueryModuleInfo"));
        Keep(program.Address(A0, "argument").Code(Addiu(A1, Zero, 0), Addiu(A2, Zero, 0)).Call(ModuleCalls, "sceKernelLoadModule"));
        ExitGame(program).Data("ids", new byte[8]).Data("count", new byte[4]).Data("info", [0x60, .. new byte[0x5F]]);

        uint[] results = RunWithPlugin(program, Plugin(0, 0), 7);

        CompatModule title = _kernel.Modules[0];
        CompatModule plugin = _kernel.Modules[1];
        Assert.Equal([(uint)plugin.Uid, (uint)title.Uid, (uint)title.Uid, CompatKernelError.UnknownModule, 0, 0, CompatKernelError.FileNotFound], results);
        uint ids = title.Address + program.OffsetOf("ids");
        Assert.Equal(((uint)title.Uid, (uint)plugin.Uid, 2u), (_core.Bus.Read32(ids), _core.Bus.Read32(ids + 4), _core.Bus.Read32(ids + 8)));
        uint info = title.Address + program.OffsetOf("info");
        Assert.Equal((1u, plugin.Address, plugin.Size), (_core.Bus.Read32(info + 4), _core.Bus.Read32(info + 8), _core.Bus.Read32(info + 24)));
        Assert.Equal((plugin.Entry, plugin.Address, plugin.Size), (_core.Bus.Read32(info + 40), _core.Bus.Read32(info + 48), _core.Bus.Read32(info + 52) + _core.Bus.Read32(info + 60)));
        Assert.Equal("plugin", _kernel.Memory.ReadText(info + 68));
    }
}
