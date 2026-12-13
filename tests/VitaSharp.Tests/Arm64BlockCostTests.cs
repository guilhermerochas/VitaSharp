using VitaSharp.Core.Capture;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Tests;

/// <summary>The ARM64 cost of a capture's hot blocks (<c>vitasharp-perf arm64-blocks</c>): the count of a known block,
/// the sampling that says which blocks are hot, and the whole path from a capture's files to the table.</summary>
[Collection("guest")]
public sealed unsafe class Arm64BlockCostTests(GuestMemoryFixture fixture)
{
    private const uint CodeBase = 0x0012_0000;

    /// <summary>ldr r3, [r0]; str r3, [r1]; b .</summary>
    private static readonly uint[] s_copyWord = [0xE5903000, 0xE5813000, 0xEAFFFFFE];

    /// <summary>add r3, r3, #1; b next; add r4, r4, #1; b next; subs r2, r2, #1; bne first; svc.</summary>
    private static readonly uint[] s_loop = [0xE2833001, 0xEAFFFFFF, 0xE2844001, 0xEAFFFFFF, 0xE2522001, 0x1AFFFFF9, 0xEF000000];

    private void MapCode(uint[] words)
    {
        if (fixture.Memory.FindBlock(CodeBase) == null)
        {
            fixture.Memory.MapFixed(CodeBase, 0x1000, "block cost code");
        }

        GuestMemory.Span(CodeBase, 0x1000).Clear();
        words.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(GuestMemory.Span(CodeBase, words.Length * 4));
    }

    [Fact]
    public void AKnownBlockHasTheExpectedCount()
    {
        MapCode(s_copyWord);
        bool was = Arm64Emitter.StaticRegs;
        try
        {
            Arm64Emitter.StaticRegs = false; // the default code, whatever VITASHARP_JIT_SRA says
            Arm64BlockCost cost = Arm64BlockCost.Of(BlockBuilder.Build(CodeBase, false))!.Value;
            // ldr r0, ldr, str r3, ldr r1, str; the store's dirty-page mark: lsr, ldrb, cbz; the exit: adds, b.ge, b
            Assert.Equal(new Arm64BlockCost(3, cost.GuestCycles, GuestMemory: 2, State: 3, Bookkeeping: 2, Branches: 3, Simd: 0, Other: 1, Callouts: 0), cost);
            Assert.Equal(11, cost.Instructions);

            // with static registers (the device's code under the key) r0, r1 and r3 are host registers: no state access
            Arm64Emitter.StaticRegs = true;
            Arm64BlockCost fixedRegs = Arm64BlockCost.Of(BlockBuilder.Build(CodeBase, false))!.Value;
            Assert.Equal(cost with { State = 0 }, fixedRegs);
        }
        finally
        {
            Arm64Emitter.StaticRegs = was;
        }
    }

    [Fact]
    public void TheBlocksOfALoopAreSampledByHowOftenTheyRun()
    {
        MapCode(s_loop);
        using var core = new CpuCore(new BlockCache());
        bool was = HotBlockSamples.Enabled;
        HotBlockSamples.Begin();
        try
        {
            for (int run = 0; run < 2; run++) // interpreted, then compiled where the host has a backend
            {
                CpuState* s = core.State;
                s->R[2] = 2_000_000;
                s->R[15] = CodeBase;
                s->Cpsr = 0x10;
                Assert.Equal(ExitReason.Svc, core.Run());
                Assert.Equal(0u, s->R[2]);
                Jit.WaitIdle(TimeSpan.FromSeconds(60));
            }
        }
        finally
        {
            HotBlockSamples.Enabled = was;
        }

        var counts = core.HotBlocks.Counts().ToDictionary(c => c.Pc, c => c.Count);
        Assert.True(counts.Count >= 3, $"{counts.Count} blocks sampled");
        int first = counts[CodeBase], second = counts[CodeBase + 8], third = counts[CodeBase + 16];
        Assert.True(first >= HotBlockSamples.BurstBlocks, $"{first} executions sampled");
        // each block runs once per iteration
        Assert.InRange(second, first * 9 / 10, first * 11 / 10 + 1);
        Assert.InRange(third, first * 9 / 10, first * 11 / 10 + 1);

        HotBlockSamples.Begin();
        HotBlockSamples.Enabled = was;
        Assert.Empty(core.HotBlocks.Counts()); // the next recording starts again
    }

    /// <summary>A capture folder with hot_blocks.tsv and the state that holds the code; then the same without the
    /// samples (an older build): the blocks HLE calls return to. The guest memory is the process's, and the tests before
    /// this one leave blocks in it, so the state's block goes to a page that is free now, wherever that is.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACaptureGivesTheTableOfItsBlocks(bool usedBefore)
    {
        const uint OftenUsed = 0x9F00_0000; // where the blocks of a long run of the suite reach
        uint left = usedBefore ? fixture.Memory.TryAllocAt(OftenUsed, GuestMemory.PageSize, "left by another test") : 0;
        try
        {
            CheckCaptureTable(FreePage());
        }
        finally
        {
            if (left != 0)
            {
                fixture.Memory.Free(left);
            }
        }
    }

    /// <summary>The address of a page no block uses (the "guest" collection is serial: it stays free).</summary>
    private uint FreePage()
    {
        uint address = fixture.Memory.Alloc(GuestMemory.PageSize, "free page");
        fixture.Memory.Free(address);
        return address;
    }

    private void CheckCaptureTable(uint address)
    {
        byte[] code = new byte[GuestMemory.PageSize];
        s_copyWord.SelectMany(BitConverter.GetBytes).ToArray().CopyTo(code, 0);
        string folder = Directory.CreateTempSubdirectory("vitasharp-blockcost-").FullName;
        try
        {
            using (FileStream file = File.Create(Path.Combine(folder, "state_start.vss")))
            using (var writer = new SaveStateWriter(file, new SaveStateHeader { FormatVersion = SaveStateFile.FormatVersion, TitleId = "TEST00001" }))
            {
                var table = new SnapshotWriter();
                GuestMemory.WriteBlockTable(table, [new GuestMemory.Block(address, GuestMemory.PageSize, "module", MemoryRegion.User, 0)]);
                writer.Section("memory.blocks", table);
                writer.Section($"mem:{address:X8}", [1, .. code]); // the bitmap of non-zero pages, then the pages
            }

            File.WriteAllLines(Path.Combine(folder, HotBlockSamples.FileName), ["# thread\taddress\tmode\texecutions", $"render\t0x{address:X8}\tA\t250"]);
            string report = CaptureBlockCosts.Report(folder, fixture.Memory, 10);
            Assert.Contains($"{address:X8} A  render", report, StringComparison.Ordinal);
            Assert.Contains("1 blocks measured", report, StringComparison.Ordinal);
            fixture.Memory.Free(address);

            File.Delete(Path.Combine(folder, HotBlockSamples.FileName));
            File.WriteAllLines(Path.Combine(folder, HleCallTrace.FileName),
            [
                "# guestUs\tthread\tfunction\tlibrary\tr0\tr1\tr2\tr3\tresult\tlr",
                $"1\tmain\tf\tl\t0x0\t0x0\t0x0\t0x0\t0x00000000\t0x{address:X8}",
                $"2\tmain\tf\tl\t0x0\t0x0\t0x0\t0x0\t-\t0x{address:X8}",
            ]);
            report = CaptureBlockCosts.Report(folder, fixture.Memory, 10);
            Assert.Contains("The hot loops are NOT here", report, StringComparison.Ordinal);
            Assert.Contains($"{address:X8} A  main ", report, StringComparison.Ordinal);
        }
        finally
        {
            fixture.Memory.Free(address);
            Directory.Delete(folder, true);
        }
    }
}
