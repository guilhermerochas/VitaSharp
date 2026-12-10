using VitaSharp.Core.Cpu;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// <see cref="LoopReads"/>: the F8 busy-loop sample counts the guest loads of the sampled thread only, by address,
/// most read first, and gives the other threads their backends back when it ends.
/// </summary>
[Collection("guest")]
public sealed unsafe class LoopReadsTests(GuestMemoryFixture fixture)
{
    private const uint CodeBase = 0x0032_0000;
    private const uint DataBase = 0x0033_0000;

    private void Map()
    {
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "loop reads code");
        }

        if (fixture.Memory.FindBlock(DataBase) == null)
        {
            fixture.Memory.MapFixed(DataBase, 0x1000, "loop reads data");
        }

        uint[] program =
        [
            0xE3A03064, // 00 mov r3, #100
            0xE5901000, // 04 loop: ldr r1, [r0]
            0xE5942000, // 08 ldr r2, [r4]
            0xE5945000, // 0C ldr r5, [r4]
            0xE5D06004, // 10 ldrb r6, [r0, #4]
            0xE2533001, // 14 subs r3, r3, #1
            0x1AFFFFF9, // 18 bne loop
            0xEF000000, // 1C svc 0
        ];
        for (int i = 0; i < program.Length; i++)
        {
            GuestMemory.Write(CodeBase + (uint)(i * 4), program[i]);
        }
    }

    private static void Prepare(CpuState* s)
    {
        s->R[0] = DataBase + 0x10;
        s->R[4] = DataBase + 0x6C;
        s->R[15] = CodeBase;
        s->Thumb = 0;
    }

    [Fact]
    public void ASampleCountsTheLoopsReadsMostReadFirst()
    {
        Map();
        GuestMemory.Write(DataBase + 0x6C, 0u);
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("interp"));
            using var looping = new CpuCore(new BlockCache());
            using var other = new CpuCore(new BlockCache());
            LoopReads.Word[]? sample = null;
            Assert.True(LoopReads.Start(looping.State, words => sample = words, blocks: 1_000_000));
            Assert.False(LoopReads.Start(other.State, _ => { })); // one sample at a time
            Prepare(other.State);
            Assert.Equal(ExitReason.Svc, other.Run()); // another thread: not counted
            Prepare(looping.State);
            Assert.Equal(ExitReason.Svc, looping.Run());
            Assert.Null(sample);
            LoopReads.Stop();
            Assert.Null(CpuCore.BlockHook);
            Assert.NotNull(sample);
            Assert.Equal(
                [new LoopReads.Word(DataBase + 0x6C, 200), new LoopReads.Word(DataBase + 0x10, 100), new LoopReads.Word(DataBase + 0x14, 100)],
                sample);
            GuestMemory.Write(DataBase + 0x6C, 1u);
            string text = LoopReads.Describe(sample, address => GuestMemory.R32(address));
            Assert.StartsWith($"0x{DataBase + 0x6C:X8}=0x00000001 x200, 0x{DataBase + 0x10:X8}=", text);
        }
        finally
        {
            LoopReads.Stop();
            Jit.Select(oldMode);
        }
    }

    [Fact]
    public void ASampleEndsByItselfAfterItsBlocks()
    {
        Map();
        string oldMode = Jit.Mode;
        try
        {
            Assert.True(Jit.Select("interp"));
            using var looping = new CpuCore(new BlockCache());
            LoopReads.Word[]? sample = null;
            Assert.True(LoopReads.Start(looping.State, words => sample = words, blocks: 10));
            Prepare(looping.State);
            Assert.Equal(ExitReason.Svc, looping.Run());
            Assert.NotNull(sample);
            Assert.Null(CpuCore.BlockHook);
            Assert.Equal(DataBase + 0x6C, sample[0].Address);
            Assert.InRange(sample[0].Count, 2, 20); // two reads per loop block, about ten blocks
        }
        finally
        {
            LoopReads.Stop();
            Jit.Select(oldMode);
        }
    }

    /// <summary>A sample hooks only the sampled thread: every other thread keeps running its native code. The hook
    /// used to be global: while the watchdog sampled Jak and Daxter Collection's F3DPlaybackThread, every guest thread
    /// left its native code for the dispatcher (one hook call a block) for 2 s at a time. Counted: the native entries
    /// of the other thread, never the host clock.</summary>
    [NativeFact]
    public void ASampleLeavesTheOtherThreadsOnTheirNativeCode()
    {
        Map();
        string oldMode = Jit.Mode;
        using JitTestState.Scope jitOn = JitTestState.Enable();
        try
        {
            Assert.True(Jit.Select("native"), Jit.WhyUnavailable("native"));
            var cache = new BlockCache();
            foreach (uint pc in new[] { CodeBase, CodeBase + 4, CodeBase + 0x1C })
            {
                Block block = cache.Get(pc, false);
                Jit.Compile(block);
                Assert.True(block.NativeEntry != 0, $"0x{pc:X8} not compiled");
            }

            using var looping = new CpuCore(new BlockCache());
            using var other = new CpuCore(cache);
            LoopReads.Word[]? sample = null;
            Assert.True(LoopReads.Start(looping.State, words => sample = words, blocks: 1_000_000));
            Prepare(other.State);
            Assert.Equal(ExitReason.Svc, other.Run());
            Assert.True(other.NativeEntries > 0, "the other thread left its native code while a sample ran");
            Prepare(looping.State);
            Assert.Equal(ExitReason.Svc, looping.Run());
            LoopReads.Stop();
            Assert.NotNull(sample);
            Assert.Equal(200, sample[0].Count); // the sampled thread's reads only
        }
        finally
        {
            LoopReads.Stop();
            Jit.Select(oldMode);
        }
    }

    /// <summary>The words around the most-read ones (the record the loop polls: an operation's state at +0x68 and its
    /// "done" word at +0x6C, its slot and links before them): one window per word that is not inside an earlier
    /// window, from <see cref="LoopReads.AroundBefore"/> bytes before to <see cref="LoopReads.AroundAfter"/> after,
    /// unmapped words as dashes.</summary>
    [Fact]
    public void TheMostReadWordsComeWithTheRecordAroundThem()
    {
        LoopReads.Word[] words = [new(0x8100006C, 50), new(0x81000068, 40), new(0x81000004, 30), new(0x82000000, 20)];
        static uint? Read(uint address) => address >= 0x82000000 ? null : address & 0xFFFF;

        string text = LoopReads.DescribeAround(words, Read);

        var first = new System.Text.StringBuilder("; around 0x8100006C: 0x80FFFFFC:");
        for (uint address = 0x80FFFFFC; address < 0x8100007C; address += 4)
        {
            first.Append(System.Globalization.CultureInfo.InvariantCulture, $" {address & 0xFFFF:X8}");
        }

        var second = new System.Text.StringBuilder("; around 0x82000000: 0x81FFFF90:");
        for (uint address = 0x81FFFF90; address < 0x82000010; address += 4)
        {
            second.Append(address >= 0x82000000 ? " --------" : System.FormattableString.Invariant($" {address & 0xFFFF:X8}"));
        }

        // 0x81000068 and 0x81000004 fall inside the first window: the next one is 0x82000000
        Assert.Equal(first.ToString() + second, text);
        Assert.Equal("", LoopReads.DescribeAround([], Read));
    }
}
