using System.Text;
using VitaSharp.Core.Firmware;
using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Loader;
using VitaSharp.Core.Loader.Self;
using VitaSharp.Core.Memory;
using Xunit;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The memory of a .psp2dmp is what the request's mask asks for (SceCoredump 3.74, 0x8100e3c8): 0x1EF0 the memory blocks, any
/// other the threads' stacks, the modules' exception tables and the memory the crashed thread points at. Before, every dump
/// had all of the process's memory.
/// </summary>
[Collection("guest")]
public sealed class CoredumpMemoryTests(GuestMemoryFixture fixture) : IDisposable
{
    private const uint Blocks = 0x1EF0, Stacks = 0xF;

    private readonly HleHarness _harness = new(fixture, "coredumpmem");

    public void Dispose() => _harness.Dispose();

    private VshBridge Bridge => _harness.Module<VshBridge>();

    /// <summary>Dumps the process with the request's first words; the core file.</summary>
    private byte[] Dump(params uint[] words)
    {
        string folder = Path.Combine(_harness.Root, "cores-memory");
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }

        Bridge.CoredumpDirectory = folder;
        uint request = _harness.Alloc(0x40);
        for (int i = 0; i < words.Length; i++)
        {
            GuestMemory.W32(request + (uint)i * 4, words[i]);
        }

        Assert.Equal(0, Call(Bridge, "ksceCoredump_A7D214A7", 0, 0u, _harness.Alloc(0x10), request));
        Bridge.WaitForCoredumps();
        return File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "psp2core-*.psp2dmp")));
    }

    /// <summary>The PT_LOAD segments: address, size and where the file has them.</summary>
    private static List<(uint Address, uint Size, int Offset)> Segments(byte[] core)
    {
        List<(uint Address, uint Size, int Offset)> segments = [];
        for (int i = 1; i < BitConverter.ToUInt16(core, 0x2C); i++)
        {
            int header = 0x34 + i * 0x20;
            Assert.Equal(1u, BitConverter.ToUInt32(core, header));
            segments.Add((BitConverter.ToUInt32(core, header + 8), BitConverter.ToUInt32(core, header + 0x10), (int)BitConverter.ToUInt32(core, header + 4)));
        }

        return segments;
    }

    private static byte[] Note(byte[] core, uint type) => Assert.Single(VshBridge.ReadCoreNotes(core), n => n.Type == type).Descriptor;

    /// <summary>The size SUMMARY_INFO gives a type.</summary>
    private static uint SummarySize(byte[] core, uint type)
    {
        byte[] summary = Note(core, 0x102E);
        int entry = Enumerable.Range(0, 50).Single(i => BitConverter.ToUInt32(summary, 12 + i * 12) == type);
        return BitConverter.ToUInt32(summary, 16 + entry * 12);
    }

    private GuestThread Thread(string name) => _harness.Emu.Kernel.CreateThread(name, 0x81000000, 0x10000100, 0x4000, 0, 0);

    private void AssertAllBlocks(byte[] core)
    {
        byte[] blocks = Note(core, 0x1007);
        List<(uint Address, uint Size)> listed = Enumerable.Range(0, BitConverter.ToInt32(blocks, 4))
            .Select(i => (BitConverter.ToUInt32(blocks, 8 + i * 0x48 + 0x2C), BitConverter.ToUInt32(blocks, 8 + i * 0x48 + 0x30))).ToList();
        Assert.Equal(listed, Segments(core).Select(s => (s.Address, s.Size)));
        Assert.Equal((uint)listed.Sum(b => b.Size), SummarySize(core, 0x4003));
        Assert.Equal(0u, SummarySize(core, 0x4002));
    }

    [Fact]
    public void TheFullMaskTakesEveryBlock()
    {
        uint data = _harness.Alloc(0x3000);
        GuestMemory.WriteCString(data + 0x1234, "in the heap");
        byte[] core = Dump(0x14, Blocks);
        AssertAllBlocks(core);
        (uint address, uint size, int offset) = Segments(core).Single(s => data - s.Address < s.Size);
        Assert.True(size >= 0x3000);
        Assert.Equal("in the heap", Encoding.ASCII.GetString(core, offset + (int)(data - address) + 0x1234, 11));
    }

    /// <summary>The same memory for an application and a system program; a request without a mask takes the default.</summary>
    [Theory]
    [InlineData(false, 4u, 0u)]
    [InlineData(false, 0x14u, 0u)]
    [InlineData(false, 0x14u, Stacks)]
    [InlineData(false, 0x14u, 1u)]
    [InlineData(true, 0x14u, Stacks)]
    public void AnotherMaskTakesTheStacks(bool systemProgram, uint size, uint mask)
    {
        if (systemProgram)
        {
            _harness.Emu.Access = ProgramAccess.Of(0, fromSystemSoftware: true, retailApplication: false);
        }

        uint data = _harness.Alloc(0x3000);
        GuestThread first = Thread("first");
        GuestThread second = Thread("second");
        GuestMemory.W32(second.StackAddr + 0x3F00, 0x600DF00D);
        byte[] core = Dump(size, mask);
        List<(uint Address, uint Size, int Offset)> segments = Segments(core);
        Assert.Contains(segments, s => (s.Address, s.Size) == (first.StackAddr, first.StackSize));
        (uint Address, uint Size, int Offset) stack = segments.Single(s => s.Address == second.StackAddr);
        Assert.Equal(0x600DF00Du, BitConverter.ToUInt32(core, stack.Offset + 0x3F00));
        Assert.DoesNotContain(segments, s => data - s.Address < s.Size);
        Assert.Equal((uint)segments.Sum(s => s.Size), SummarySize(core, 0x4002));
        Assert.Equal(0u, SummarySize(core, 0x4003));
        Assert.True(BitConverter.ToInt32(Note(core, 0x1007), 4) > 0); // the notes do not look at the mask
    }

    /// <summary>/CONFIG/COREDUMP/dump_level 1 makes the full mask the default; a request too short to carry one stays.</summary>
    [Fact]
    public void TheRegistryChoosesTheDefaultMask()
    {
        Thread("thread");
        var registry = Registry.For(_harness.Emu.Options.FsRoot);
        registry.Define("/CONFIG/COREDUMP/dump_level", Registry.KeyType.Int, 4);
        Assert.NotEqual(0u, SummarySize(Dump(0x14, 0), 0x4002)); // level 0
        Assert.True(registry.SetInt("/CONFIG/COREDUMP", "dump_level", 1));
        AssertAllBlocks(Dump(0x14, 0));
        Assert.NotEqual(0u, SummarySize(Dump(4), 0x4002));
        Assert.NotEqual(0u, SummarySize(Dump(0x14, Stacks), 0x4002));
    }

    /// <summary>A module's exception index and tables, in whole pages: one segment when they share a page.</summary>
    [Fact]
    public void TheModulesExceptionTables()
    {
        uint image = _harness.Alloc(0x10000);
        var apart = new LoadedModule { Uid = 0x7001, Name = "apart", ExidxTop = image + 0x10, ExidxEnd = image + 0x20, ExtabTop = image + 0x3010, ExtabEnd = image + 0x4010 };
        var together = new LoadedModule { Uid = 0x7002, Name = "together", ExidxTop = image + 0x8010, ExidxEnd = image + 0x9020, ExtabTop = image + 0x9020, ExtabEnd = image + 0xA010 };
        var none = new LoadedModule { Uid = 0x7003, Name = "none" };
        foreach (LoadedModule module in new[] { apart, together, none })
        {
            _harness.Emu.Kernel.Modules[module.Uid] = module;
        }

        IEnumerable<(uint, uint)> segments = Segments(Dump(0x14, Stacks)).Where(s => s.Address - image < 0x10000).Select(s => (s.Address - image, s.Size));
        Assert.Equal([(0u, 0x1000u), (0x3000u, 0x2000u), (0x8000u, 0x3000u)], segments);
    }

    /// <summary>The crashed thread's registers and the top of its stack: 0x2000 bytes around each address, inside its block,
    /// joined when they touch. The other threads' registers are not followed.</summary>
    [Fact]
    public unsafe void TheMemoryTheCrashedThreadPointsAt()
    {
        uint data = _harness.Alloc(0x40000);
        GuestThread crashed = Thread("crashed");
        GuestThread other = Thread("other");
        crashed.Core.State->R[0] = data + 0x10010;
        crashed.Core.State->R[1] = data + 0x11FF0;
        crashed.Core.State->R[2] = 0x10; // not an address
        crashed.Core.State->R[13] = crashed.StackAddr + 0x3000;
        GuestMemory.W32(crashed.StackAddr + 0x3010, data + 0x20000);
        GuestMemory.W32(crashed.StackAddr + 0x3200, data + 0x28000); // past the 0x200 bytes
        other.Core.State->R[0] = data + 0x30000;
        Assert.DoesNotContain(Segments(Dump(0x14, Stacks)), s => s.Address - data < 0x40000);

        uint information = _harness.Alloc(0x128);
        GuestMemory.W32(information, 0x128);
        GuestMemory.W32(information + 4, (uint)crashed.Uid);
        GuestMemory.W32(information + 8, (uint)_harness.Emu.Pid);
        Assert.Equal(0, Call(Bridge, "ksceCoredump_EF20949F", information));
        IEnumerable<(uint, uint)> segments = Segments(Dump(0x14, Stacks)).Where(s => s.Address - data < 0x40000).Select(s => (s.Address - data, s.Size));
        Assert.Equal([(0xF000u, 0x4000u), (0x1F000u, 0x2000u)], segments);
    }
}
