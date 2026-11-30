using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A crash in generated code says whether the crashing block's guest code is still what it was translated from
/// ("block clean|dirty", Box64's dirty block): the decoder hashes the bytes it reads (<see cref="Block.GuestCode"/>) and
/// the reporter hashes the bytes in memory at the crash (<see cref="NativeCrashRecord.GuestCodeOf"/>). Both must agree
/// on untouched code of every kind, or every block would read "dirty": A32, T16, T32 (first halfword first in memory),
/// and Thumb VFP/NEON, whose <see cref="DecodedInst.Raw"/> the decoder rewrites into the ARM form (so a hash of the
/// decoded instructions would not be the bytes').
/// </summary>
[Collection("guest")]
public sealed class NativeCrashBlockCodeTests(GuestMemoryFixture fixture)
{
    private static uint MemoryCode(Block block)
    {
        int length = NativeCrashRecord.GuestCodeLength(block.GuestCode);
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = GuestMemory.Read<byte>(block.Start + (uint)i);
        }

        return NativeCrashRecord.GuestCodeOf(bytes);
    }

    [Fact]
    public void TheHashOfADecodedBlockIsTheHashOfItsBytesInMemory()
    {
        uint code = fixture.Memory.Alloc(0x1000, "crash block code");
        GuestMemory.W32(code + 0x000, 0xE3A00001); // A32: mov r0, #1
        GuestMemory.W32(code + 0x004, 0xE0801000); //      add r1, r0, r0
        GuestMemory.W32(code + 0x008, 0xE12FFF1E); //      bx lr
        ushort[] thumb =
        [
            0x2001,         // T16: movs r0, #1
            0xF04F, 0x0102, // T32: mov.w r1, #2
            0xEE30, 0x0A20, // T32 VFP: vadd.f32 s0, s0, s1
            0xEF20, 0x0800, // T32 NEON: vadd.i32 d0, d0, d0
            0xF920, 0x078F, // T32 NEON load: vld1.32 {d0}, [r0]
            0x4770,         // T16: bx lr
        ];
        for (int i = 0; i < thumb.Length; i++)
        {
            GuestMemory.Write<ushort>(code + 0x100 + (uint)i * 2, thumb[i]);
        }

        Block arm = BlockBuilder.Build(code, thumb: false);
        Assert.Equal(12, NativeCrashRecord.GuestCodeLength(arm.GuestCode));
        Assert.Equal(MemoryCode(arm), arm.GuestCode);

        Block mixed = BlockBuilder.Build(code + 0x100, thumb: true);
        Assert.Equal(6, mixed.Insts.Length);
        Assert.Equal((int)(mixed.End - mixed.Start), NativeCrashRecord.GuestCodeLength(mixed.GuestCode));
        Assert.Equal(20, NativeCrashRecord.GuestCodeLength(mixed.GuestCode));
        Assert.Equal(MemoryCode(mixed), mixed.GuestCode);
        // why the decoder hashes the bytes it reads: the NEON load's decoded form is not its Thumb encoding
        Assert.NotEqual(0xF920078Fu, mixed.Insts[4].Raw);

        // the guest rewrites one byte and nothing invalidates the block: dirty; the untouched ARM block stays clean
        GuestMemory.Write<byte>(code + 0x100, 0x02);
        uint now = MemoryCode(mixed);
        Assert.NotEqual(mixed.GuestCode, now);
        Assert.Equal($", block dirty (guest code hash 0x{mixed.GuestCode >> 16:X4} at compile, 0x{now >> 16:X4} now: the guest code changed without the block being invalidated)",
            NativeCrashRecord.FormatBlockCode(mixed.GuestCode, now));
        Assert.Equal(", block clean", NativeCrashRecord.FormatBlockCode(arm.GuestCode, MemoryCode(arm)));

        // a short-vector expansion is the same guest bytes
        Assert.Equal(mixed.GuestCode, BlockBuilder.ForVectorMode(mixed, 0x0001_0000).GuestCode);
        fixture.Memory.Free(code);
    }
}
