using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu.Native;

namespace VitaSharp.Tests;

/// <summary>
/// The executed parts of ARM64 blocks go next to each other in the code arena and their cold paths apart
/// (<see cref="ExecutableMemory.TryPlaceSplit"/>), and every branch and literal between the two parts still reaches.
/// </summary>
public sealed unsafe class HotCodePlacementTests
{
    private const int W0 = 0, W1 = 1, Iterations = 600;

    /// <summary>A block of the usual shape: <paramref name="work"/> instructions, branches of every form into the cold
    /// part, literals, and a cold part that returns into the executed one.</summary>
    private static byte[] Block(int work, out int hotBytes, out int instructionBytes)
    {
        var assembler = new Arm64Assembler();
        int cold = assembler.NewLabel();
        int cold2 = assembler.NewLabel();
        int back = assembler.NewLabel();
        assembler.LdrLit(W0, 0x1122334455667788);
        assembler.LdrLitQ(2, 0x0102030405060708, 0x1112131415161718);
        assembler.Adr(W1, back);
        assembler.Cbz(W0, cold);
        assembler.Tbnz(W0, 5, cold2);
        assembler.BCond(Arm64Assembler.Cond.NE, cold);
        assembler.Bind(back);
        for (int i = 0; i < work; i++)
        {
            assembler.AddImm(W0, W0, 1);
        }

        assembler.Cbnz(W0, back);
        assembler.B(cold2);
        hotBytes = assembler.Count * 4;
        assembler.Bind(cold);
        assembler.LdrLit(W1, 0x99AABBCCDDEEFF00);
        assembler.B(back);
        assembler.Bind(cold2);
        for (int i = 0; i < 60; i++)
        {
            assembler.AddImm(W1, W1, 1);
        }

        assembler.Ret(Arm64Assembler.LR);
        instructionBytes = assembler.Count * 4;
        return assembler.Finish();
    }

    /// <summary>The address a PC-relative instruction reaches, or null.</summary>
    private static long? Target(uint word, long at)
    {
        if ((word & 0x7C000000) == 0x14000000)
        {
            return at + ((int)(word << 6) >> 6) * 4L;
        }

        if ((word & 0x7E000000) == 0x36000000)
        {
            return at + ((int)(word << 13) >> 18) * 4L;
        }

        bool words19 = (word & 0xFF000010) == 0x54000000 || (word & 0x7E000000) == 0x34000000
            || (word & 0x3B000000) == 0x18000000 || (word & 0x9F000000) == 0x10000000;
        return words19 ? at + ((int)(word << 8) >> 13) * 4L : null;
    }

    [Fact]
    public void BranchesLiteralsAndAddressesReachTheSameCodeFromBothParts()
    {
        if (ExecutableMemory.UnsupportedReason != null)
        {
            return; // no native code arena on this host (the IL backend runs)
        }

        using var arena = new ExecutableMemory();
        byte[] code = Block(20, out int hotBytes, out int instructionBytes);
        for (int n = 0; n < 200; n++) // over several chunks: every distance between the parts
        {
            Assert.True(arena.TryPlaceSplit(code, hotBytes, instructionBytes, out byte* hot, out byte* cold));
            byte* PlaceOf(long offset) => offset < hotBytes ? hot + offset : cold + (offset - hotBytes);
            ReadOnlySpan<uint> original = MemoryMarshal.Cast<byte, uint>(code);
            for (int at = 0; at < code.Length; at += 4)
            {
                uint placed = *(uint*)PlaceOf(at);
                if (at < instructionBytes && Target(original[at / 4], at) is { } target)
                {
                    Assert.Equal((long)PlaceOf(target), Target(placed, (long)PlaceOf(at)));
                }
                else
                {
                    Assert.Equal(original[at / 4], placed);
                }
            }

            Assert.Equal(instructionBytes % 16, (int)((long)PlaceOf(instructionBytes) & 15)); // 128-bit literals keep their alignment
        }
    }

    /// <summary>An ADR and a branch back from the cold part across the two parts, and literals whose words look like
    /// branches: only instructions are corrected.</summary>
    [Fact]
    public void AnAddressAcrossThePartsFollowsItAndLiteralsThatLookLikeBranchesStay()
    {
        if (ExecutableMemory.UnsupportedReason != null)
        {
            return; // no native code arena on this host (the IL backend runs)
        }

        const ulong Branches = 0x17FF_FFF0_B5FF_FF00; // CBNZ and B, both backwards
        var assembler = new Arm64Assembler();
        int start = assembler.NewLabel();
        int cold = assembler.NewLabel();
        assembler.Bind(start);
        assembler.LdrLit(W0, Branches);
        assembler.Adr(W1, cold);
        assembler.B(cold);
        int hotBytes = assembler.Count * 4;
        assembler.Bind(cold);
        assembler.Cbz(W0, start);
        assembler.Ret(Arm64Assembler.LR);
        int instructionBytes = assembler.Count * 4;
        byte[] code = assembler.Finish();

        using var arena = new ExecutableMemory();
        Assert.True(arena.TryPlaceSplit(code, hotBytes, instructionBytes, out byte* hot, out byte* coldPart));
        Assert.Equal((long)coldPart, Target(*(uint*)(hot + 4), (long)(hot + 4)));
        Assert.Equal((long)coldPart, Target(*(uint*)(hot + 8), (long)(hot + 8)));
        Assert.Equal((long)hot, Target(*(uint*)coldPart, (long)coldPart));
        long literal = Target(*(uint*)hot, (long)hot)!.Value;
        Assert.InRange(literal, (long)coldPart + 8, (long)coldPart + code.Length - hotBytes - 8);
        Assert.Equal(Branches, *(ulong*)literal);
    }

    [Fact]
    public void TheExecutedPartsShareCacheLinesAndPages()
    {
        if (ExecutableMemory.UnsupportedReason != null)
        {
            return; // no native code arena on this host (the IL backend runs)
        }

        using var arena = new ExecutableMemory();
        var lines = new HashSet<long>();
        int[] sets = new int[256];
        var pages = new HashSet<long>();
        var ranges = new List<(long Start, long End)>();
        long executed = 0;
        for (int i = 0; i < Iterations; i++)
        {
            byte[] code = Block(i % 40, out int hotBytes, out int instructionBytes);
            Assert.True(arena.TryPlaceSplit(code, hotBytes, instructionBytes, out byte* hot, out byte* cold));
            executed += hotBytes;
            ranges.Add(((long)hot, (long)hot + hotBytes));
            ranges.Add(((long)cold, (long)cold + code.Length - hotBytes));
            for (long at = (long)hot; at < (long)hot + hotBytes; at += 4)
            {
                if (lines.Add(at >> 6))
                {
                    sets[(at >> 6) & 255]++;
                }

                pages.Add(at >> 12);
            }
        }

        ranges.Sort();
        for (int i = 1; i < ranges.Count; i++)
        {
            Assert.True(ranges[i].Start >= ranges[i - 1].End, "two parts overlap");
        }

        double perLine = executed / (double)lines.Count;
        Assert.True(perLine > 54, $"{perLine:F1} executed bytes per 64-byte line");
        Assert.True(pages.Count * 4096 < 2 * executed, $"{pages.Count} pages for {executed} executed bytes");
        Assert.True(sets.Max() <= 3 * Math.Max(1, lines.Count / 256), $"{sets.Max()} lines on one cache set, {lines.Count} lines");
    }

    [Fact]
    public void ABlockTooLongForAChunkIsLeftToTheCaller()
    {
        if (ExecutableMemory.UnsupportedReason != null)
        {
            return; // no native code arena on this host (the IL backend runs)
        }

        using var arena = new ExecutableMemory();
        byte[] code = Block(4000, out int hotBytes, out int instructionBytes);
        int used = arena.Used;
        Assert.False(arena.TryPlaceSplit(code, hotBytes, instructionBytes, out _, out _));
        Assert.Equal(used, arena.Used);
    }
}
