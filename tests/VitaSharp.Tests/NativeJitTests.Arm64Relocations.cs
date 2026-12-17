using System.Buffers.Binary;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// The host addresses in ARM64 code are all named by the emitter (<see cref="Arm64Emitter.Relocations"/>), so the same
/// bytes can be written to disk and installed by another process. Nothing runs here: the code is compared.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private static Arm64Emitter.Runtime RelocationRuntime(ulong origin) => new()
    {
        Epilogue = origin + 0x100,
        Callout = origin + 0x2000,
        DispatchTable = origin + 0x10_0000,
        CodeBase = origin,
        PinnedCounters = true,
        NoBlockCounts = true,
        PatchLinks = true,
        TwoWayDispatch = true,
    };

    /// <summary>The block's code for one runtime and one set of link slots, and the emitter's relocations.</summary>
    private static (byte[] Code, CodeRelocation[] Relocations) EmitFor(Block block, Arm64Emitter.Runtime runtime, nint slots, bool keepRelocations = true)
    {
        IrBlock ir = NativeArm64Compiler.NewFrontend().Translate(block);
        IrPasses.DeadCode(ir);
        var emitter = new Arm64Emitter { KeepRelocations = keepRelocations };
        Assert.True(emitter.PrepareWithSlots(ir, runtime, (nint*)slots, 2));
        byte[] code = emitter.AssembleSpan().ToArray();
        return (code, [.. emitter.Relocations]);
    }

    private static Block RelocationBlock(string words)
    {
        uint address = CodeBase;
        foreach (string word in words.Split(','))
        {
            GuestMemory.Write(address, Convert.ToUInt32(word, 16));
            address += 4;
        }

        return BlockBuilder.Build(CodeBase, false);
    }

    /// <summary>
    /// Code made for one process and relocated to another is, byte by byte, the code the other process makes. Without a
    /// relocation for some address the copy keeps the old one and the last comparison fails: at run time it would jump
    /// to an address of a process that ended. Without the key, the code has the same bytes.
    /// </summary>
    [Theory]
    [InlineData("E3500000,0A000001")]                   // cmp r0,#0; beq: two static exits
    [InlineData("EB000010")]                            // bl: a call site, its landing and their two slots
    [InlineData("E12FFF1E")]                            // bx lr: the arena base of the dispatch table
    [InlineData("F2220411,E12FFF1E")]                   // vqshl.s32: a callout to the interpreter
    [InlineData("E1910F9F,E2800001,E1812F90,EAFFFFFE")] // ldrex, add, strex: the exclusive monitor's table
    public void Arm64CodeRelocatedToAnotherProcessIsTheCodeThatProcessMakes(string words)
    {
        EnsureGuestPages();
        Block block = RelocationBlock(words);
        Arm64Emitter.Runtime first = RelocationRuntime(0x7100_0000_0000);
        Arm64Emitter.Runtime second = RelocationRuntime(0x7222_3333_0000);
        nint firstSlots = unchecked((nint)0x7300_0000_0000);
        nint secondSlots = unchecked((nint)0x7444_5555_0000);
        (byte[] saved, CodeRelocation[] relocations) = EmitFor(block, first, firstSlots);
        (byte[] expected, CodeRelocation[] same) = EmitFor(block, second, secondSlots);
        Assert.Equal(EmitFor(block, first, firstSlots, keepRelocations: false).Code, saved);

        Assert.DoesNotContain(relocations, relocation => relocation.Kind == RelocationKind.Unknown);
        Assert.Equal(relocations, same); // they do not depend on the process
        Assert.Equal(expected.Length, saved.Length);
        Assert.NotEqual(expected, saved); // the case does hold a host address
        Assert.True(CodeRelocation.Clear(saved, relocations));
        Assert.True(CodeRelocation.Apply(saved, relocations, Arm64Emitter.HostAddressesOf(second, (nint*)secondSlots, 16)));
        Assert.Equal(expected, saved);
    }

    /// <summary>A table that is at one address for the whole process does not differ between the two runtimes above, so its
    /// relocation is asked for by name.</summary>
    [Fact]
    public void Arm64RelocationsNameTheExclusiveTable()
    {
        EnsureGuestPages();
        (_, CodeRelocation[] relocations) = EmitFor(RelocationBlock("E1910F9F,EAFFFFFE"), RelocationRuntime(0x7100_0000_0000), unchecked((nint)0x7300_0000_0000));
        Assert.Contains(relocations, relocation => relocation.Kind == RelocationKind.ExclusiveTable);
    }

    /// <summary>The assembler shares literals by value. A guest constant equal to a host address must keep its value when
    /// the address changes, whichever came first; without relocations they go on sharing one literal.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AGuestConstantEqualToAHostAddressIsNotRelocated(bool constantFirst)
    {
        const uint Value = 0x8123_4568;
        const ulong Elsewhere = 0x7222_3333_4000;
        byte[] code = Encode(keep: true, out CodeRelocation[] relocations);
        CodeRelocation relocation = Assert.Single(relocations);
        Assert.Equal(RelocationKind.Callout, relocation.Kind);
        Assert.True(CodeRelocation.Apply(code, relocations, new HostAddresses(1, Elsewhere, 1, 1, 8, 1)));
        int constant = constantFirst ? 0 : 1;
        Assert.Equal(Value, (uint)LiteralOf(code, constant));
        Assert.Equal(Elsewhere, LiteralOf(code, 1 - constant));

        Assert.Equal(code.Length - 8, Encode(keep: false, out CodeRelocation[] none).Length);
        Assert.Empty(none);

        byte[] Encode(bool keep, out CodeRelocation[] found)
        {
            var assembler = new Arm64Assembler { KeepRelocations = keep };
            if (constantFirst)
            {
                assembler.LdrLitW(0, Value);
            }

            assembler.LdrLit(16, Value, RelocationKind.Callout);
            if (!constantFirst)
            {
                assembler.LdrLitW(0, Value);
            }

            assembler.Ret(Arm64Assembler.LR);
            byte[] encoded = assembler.Finish();
            found = [.. assembler.Relocations];
            return encoded;
        }

        // the 64-bit word the load at this index reads
        static ulong LiteralOf(byte[] bytes, int index)
        {
            uint word = MemoryMarshal.Cast<byte, uint>(bytes)[index];
            int distance = (int)(word << 8) >> 13;
            return BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan((index + distance) * 4));
        }
    }

    /// <summary>An address the emitter did not name, or a slot the block does not have, refuses the whole code.</summary>
    [Fact]
    public void CodeWithAnAddressNobodyNamedIsNotUsed()
    {
        var assembler = new Arm64Assembler { KeepRelocations = true };
        assembler.LdrLit(16, 0x7100_0000_0000);
        byte[] code = assembler.Finish();
        var addresses = new HostAddresses(1, 1, 1, 1, 8, 2);
        Assert.False(CodeRelocation.Clear(code, CollectionsMarshal.AsSpan(assembler.Relocations)));
        Assert.False(CodeRelocation.Apply(code, CollectionsMarshal.AsSpan(assembler.Relocations), addresses));
        Assert.False(CodeRelocation.Apply(code, [new CodeRelocation(8, RelocationKind.Slot, 2)], addresses));
        Assert.False(CodeRelocation.Apply(code, [new CodeRelocation((uint)code.Length - 4, RelocationKind.Callout, 0)], addresses));
    }
}
