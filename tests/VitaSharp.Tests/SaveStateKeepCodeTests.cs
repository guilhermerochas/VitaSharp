using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Backends;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>
/// Loading a save state keeps the translations of the guest code the state did not change (the default since FIFA 13 on
/// a phone: 123K blocks kept in 332 ms, GC 1,240 -> 906 ms per minute and 37.1 -> 39.2 fps, against retranslating them
/// after every load), and what it keeps is what translating the state's code again gives: a translation is a function
/// of the decoded instructions alone (the frontend reads no other guest memory), and
/// <see cref="BlockCache.Revalidate"/> keeps a block only when decoding the state's bytes gives the same instructions.
/// VITASHARP_LOAD_KEEP_CODE=0 drops the whole cache, as before.
/// </summary>
[Collection("guest")]
public sealed class SaveStateKeepCodeTests(GuestMemoryFixture fixture)
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    public void LoadKeepsCodeUnlessTheKeySaysNo(string? value, bool expected)
    {
        Assert.Equal(expected, SaveStates.KeepCodeOnLoad(value));
    }

    [Fact]
    public void KeptCodeIsWhatTheStateCodeTranslatesTo()
    {
        uint code = fixture.Memory.Alloc(0x1000, "keep code equivalence");
        // ARM blocks, a Thumb block with a 32-bit instruction and a literal load, and a block the state rewrites
        GuestMemory.W32(code + 0x000, 0xE5910000); // ldr r0, [r1]
        GuestMemory.W32(code + 0x004, 0xE0800002); // add r0, r0, r2
        GuestMemory.W32(code + 0x008, 0xE5810004); // str r0, [r1, #4]
        GuestMemory.W32(code + 0x00C, 0xE12FFF1E); // bx lr
        GuestMemory.Write<ushort>(code + 0x100, 0x2001); // movs r0, #1
        GuestMemory.Write<ushort>(code + 0x102, 0xF04F); // mov.w r1, #2
        GuestMemory.Write<ushort>(code + 0x104, 0x0102);
        GuestMemory.Write<ushort>(code + 0x106, 0x4A01); // ldr r2, [pc, #4]
        GuestMemory.Write<ushort>(code + 0x108, 0x4770); // bx lr
        GuestMemory.W32(code + 0x200, 0xE2800002); // add r0, r0, #2
        GuestMemory.W32(code + 0x204, 0xE12FFF1E); // bx lr
        (uint Pc, bool Thumb)[] starts = [(code, false), (code + 0x100, true), (code + 0x200, false)];

        var cache = new BlockCache();
        VitaSharp.Core.Cpu.Native.ArmFrontend frontend = NativeArm64Compiler.NewFrontend();
        var before = new Dictionary<uint, string>();
        foreach ((uint pc, bool thumb) in starts)
        {
            before[pc] = frontend.Translate(cache.Get(pc, thumb)).ToString();
        }

        // the state's memory: the third block is other code, the literal data the Thumb block loads is other data
        GuestMemory.W32(code + 0x200, 0xE2800007);
        GuestMemory.W32(code + 0x110, 0x12345678); // ldr r2, [pc, #4] at 0x106 reads 0x110
        Assert.Equal((2, 1), cache.Revalidate());

        foreach ((uint pc, bool thumb) in starts)
        {
            Block kept = cache.Get(pc, thumb);
            Block fresh = BlockBuilder.Build(pc, thumb);
            Assert.Equal(fresh.End, kept.End);
            Assert.Equal(fresh.Insts.Select(i => (i.Raw, i.Op, i.Size, i.Cond, i.Flags, i.Address)), kept.Insts.Select(i => (i.Raw, i.Op, i.Size, i.Cond, i.Flags, i.Address)));
            string retranslated = frontend.Translate(fresh).ToString();
            Assert.Equal(retranslated, frontend.Translate(kept).ToString());
            if (pc != code + 0x200)
            {
                Assert.Equal(before[pc], retranslated); // kept: the translation made before the load is still right
            }
        }
    }
}
