using VitaSharp.Core.Cpu;

namespace VitaSharp.Tests;

/// <summary>
/// The code cache's block table (<see cref="BlockTable"/>): lookups by start and mode, one entry per key, removal of a
/// given block only, tombstones that keep probe chains whole, growth, and lock-free lookups while another thread adds
/// and removes blocks (the JIT workers and the precompilation insert while guest threads look up).
/// </summary>
public sealed class BlockTableTests
{
    private static Block NewBlock(uint start, bool thumb) => new() { Start = start, End = start + 4, Thumb = thumb };

    [Fact]
    public void FindsABlockByStartAndModeAndKeepsTheFirstOneAdded()
    {
        var table = new BlockTable();
        Block arm = NewBlock(0x81000000, false);
        Block thumb = NewBlock(0x81000000, true);
        Assert.Same(arm, table.GetOrAdd(arm));
        Assert.Same(thumb, table.GetOrAdd(thumb));
        Assert.Same(arm, table.GetOrAdd(NewBlock(0x81000000, false)));
        Assert.Equal(2, table.Count);

        Assert.True(table.TryGetValue(0x81000000, false, out Block? found));
        Assert.Same(arm, found);
        Assert.True(table.TryGetValue(0x81000000, true, out found));
        Assert.Same(thumb, found);
        Assert.False(table.TryGetValue(0x81000004, false, out found));
        Assert.Null(found);
    }

    [Fact]
    public void RemovesOnlyTheGivenBlockAndKeepsTheOthersOfItsProbeChainReachable()
    {
        var table = new BlockTable();
        var blocks = new List<Block>();
        for (uint i = 0; i < 3000; i++)
        {
            // starts 32 bytes apart: the low bits repeat, the table must spread them
            Block block = NewBlock(0x81000000 + 32 * i, (i & 1) != 0);
            blocks.Add(block);
            table.GetOrAdd(block);
        }

        Assert.False(table.TryRemove(NewBlock(blocks[10].Start, blocks[10].Thumb))); // another block, same key
        for (int i = 0; i < blocks.Count; i += 2)
        {
            Assert.True(table.TryRemove(blocks[i]));
            Assert.False(table.TryRemove(blocks[i]));
        }

        Assert.Equal(1500, table.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            bool present = table.TryGetValue(blocks[i].Start, blocks[i].Thumb, out Block? found);
            Assert.Equal(i % 2 == 1, present);
            Assert.Same(i % 2 == 1 ? blocks[i] : null, found);
        }

        // a removed key takes a new block (a tombstone slot is reused)
        Block again = NewBlock(blocks[0].Start, blocks[0].Thumb);
        Assert.Same(again, table.GetOrAdd(again));
        Assert.Equal(1501, table.Count);

        int walked = 0;
        foreach (Block block in table)
        {
            Assert.True(table.TryGetValue(block.Start, block.Thumb, out Block? same) && ReferenceEquals(same, block));
            walked++;
        }

        Assert.Equal(1501, walked);
        Assert.Equal(1501, table.Snapshot().Length);
        table.Clear();
        Assert.Equal(0, table.Count);
        Assert.False(table.TryGetValue(again.Start, again.Thumb, out _));
    }

    [Fact]
    public void ChurnOfAddsAndRemovesDoesNotGrowTheTableWithoutBound()
    {
        var table = new BlockTable();
        for (uint round = 0; round < 50_000; round++)
        {
            Block block = NewBlock(0x82000000 + 4 * round, false);
            table.GetOrAdd(block);
            Assert.True(table.TryRemove(block));
        }

        Assert.Equal(0, table.Count);
        Assert.Empty(table.Snapshot());
        Assert.False(table.TryGetValue(0x82000000, false, out _));
    }

    /// <summary>Guest threads look up while the precompilation adds and removes: a block that stays in the table is
    /// always found, whatever resizes happen meanwhile, and a lookup of a key never added finds nothing.</summary>
    [Fact]
    public void LookupsWhileAnotherThreadAddsRemovesAndGrowsAlwaysFindTheBlocksThatStay()
    {
        for (int run = 0; run < 50; run++)
        {
            var table = new BlockTable();
            var stay = new Block[256];
            for (int i = 0; i < stay.Length; i++)
            {
                stay[i] = NewBlock(0x81000000 + 16 * (uint)i, false);
                table.GetOrAdd(stay[i]);
            }

            using var start = new Barrier(4);
            int writerDone = 0;
            int failures = 0;
            var readers = new Thread[3];
            for (int r = 0; r < readers.Length; r++)
            {
                readers[r] = new Thread(() =>
                {
                    start.SignalAndWait();
                    int passes = 0;
                    while (Volatile.Read(ref writerDone) == 0 || passes < 2)
                    {
                        foreach (Block block in stay)
                        {
                            if (!table.TryGetValue(block.Start, block.Thumb, out Block? found) || !ReferenceEquals(found, block))
                            {
                                Interlocked.Increment(ref failures);
                            }
                        }

                        if (table.TryGetValue(0x90000000, true, out _))
                        {
                            Interlocked.Increment(ref failures);
                        }

                        passes++;
                    }
                });
                readers[r].Start();
            }

            start.SignalAndWait();
            var churn = new List<Block>();
            for (uint i = 0; i < 6000; i++)
            {
                Block block = NewBlock(0x84000000 + 8 * i, true);
                table.GetOrAdd(block);
                churn.Add(block);
                if (i % 3 == 0)
                {
                    table.TryRemove(churn[(int)(i / 2)]);
                }
            }

            Volatile.Write(ref writerDone, 1);
            foreach (Thread reader in readers)
            {
                reader.Join();
            }

            Assert.Equal(0, failures);
        }
    }
}
