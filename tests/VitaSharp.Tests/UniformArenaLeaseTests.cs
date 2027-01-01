using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// The draws of a game thread take their uniform slices from a lease of the arena (<see cref="UniformArena.RentLeased"/>):
/// one arena lock per lease or scene, not one per draw (the FIFA 13 match, ~840 draws a frame, paid a global lock, an
/// interlocked count and a fenced scope for every draw on the phone). A slice is still never handed out again before
/// the GPU worker released it: the order and visibility between the game thread and the worker do not change.
/// </summary>
[Collection("guest")]
public sealed class UniformArenaLeaseTests
{
    private const int SliceBytes = 512;

    /// <summary>A held slice: its chunk, its range, and the byte written into it.</summary>
    private readonly record struct Held(UniformChunk Chunk, int Offset, int Length, byte Mark);

    /// <summary>The slices of a lease (a scene's draws) cost one arena lock, and the scene's end one more; before, every
    /// draw took the lock.</summary>
    [Fact]
    public void TheDrawsOfALeaseTakeOneArenaLock()
    {
        const int Draws = 64; // 32 KB: inside one lease
        UniformArena.EndLease();
        var rented = new List<UniformChunk>();
        long before = UniformArena.RentLocksOnThisThread;
        for (int i = 0; i < Draws; i++)
        {
            rented.Add(UniformArena.RentLeased(SliceBytes, out _));
        }

        long draws = UniformArena.RentLocksOnThisThread - before;
        UniformArena.EndLease();
        long withEnd = UniformArena.RentLocksOnThisThread - before;
        foreach (UniformChunk chunk in rented)
        {
            UniformArena.Release(chunk);
        }

        Assert.Equal(1, draws);
        Assert.Equal(2, withEnd);
    }

    /// <summary>Neighbour: the slices of one lease are apart and aligned, and a second lease (after the scene ended)
    /// never overlaps a slice of the first that the worker still holds.</summary>
    [Fact]
    public void SlicesOfLeasesNeverOverlapAHeldSlice()
    {
        UniformArena.EndLease();
        var held = new List<Held>();
        for (int i = 0; i < 40; i++)
        {
            UniformChunk chunk = UniformArena.RentLeased(SliceBytes + i, out int offset);
            Assert.Equal(0, offset % UniformArena.Alignment);
            AssertApart(held, chunk, offset, SliceBytes + i);
            held.Add(new Held(chunk, offset, SliceBytes + i, 0));
        }

        UniformArena.EndLease(); // the scene ended: the unused rest of the lease goes back
        // a few chunks' worth of later draws, each executed right away, while the first scene's stay queued
        for (int i = 0; i < 3 * UniformArena.ChunkSize / SliceBytes; i++)
        {
            UniformChunk chunk = UniformArena.RentLeased(SliceBytes, out int offset);
            AssertApart(held, chunk, offset, SliceBytes);
            UniformArena.Release(chunk);
            if (i % 100 == 99)
            {
                UniformArena.EndLease();
            }
        }

        UniformArena.EndLease();
        foreach (Held slice in held)
        {
            UniformArena.Release(slice.Chunk);
        }
    }

    /// <summary>
    /// The game thread rents and writes slices while the worker releases the previous batch at the same time, with
    /// scene ends (lease ends) in between; the two threads meet at a barrier each round, so each round forces the
    /// worker's releases to race the game thread's rents and lease ends. No slice may be handed out while the worker
    /// still holds it, and the worker reads what the game thread wrote. No host clock decides anything.
    /// </summary>
    [Fact]
    public void ADrawNeverGetsMemoryTheWorkerStillHolds()
    {
        const int Rounds = 400, PerRound = 48;
        UniformArena.EndLease();
        var sync = new object();
        var held = new List<Held>();
        var handed = new Held[PerRound];
        var next = new Held[PerRound];
        using var barrier = new Barrier(2);
        int overlaps = 0, corrupted = 0;
        Exception? workerError = null;

        var worker = new Thread(() =>
        {
            try
            {
                for (int round = 0; round < Rounds; round++)
                {
                    barrier.SignalAndWait(); // the game thread handed a batch over
                    foreach (Held slice in handed)
                    {
                        using (UniformArena.Access())
                        {
                            Span<byte> bytes = slice.Chunk.Span.Slice(slice.Offset, slice.Length);
                            if (bytes.IndexOfAnyExcept(slice.Mark) >= 0)
                            {
                                Interlocked.Increment(ref corrupted);
                            }
                        }

                        lock (sync)
                        {
                            held.Remove(slice); // before the release: only then may the memory come back
                        }

                        UniformArena.Release(slice.Chunk);
                    }

                    barrier.SignalAndWait(); // both halves of the round are done
                }
            }
            catch (Exception e)
            {
                workerError = e;
                barrier.RemoveParticipant();
            }
        })
        { IsBackground = true, Name = "test GPU worker" };

        Rent(next, 0);
        worker.Start();
        for (int round = 0; round < Rounds; round++)
        {
            next.CopyTo(handed, 0);
            barrier.SignalAndWait(); // the worker starts releasing the handed batch...
            if (round % 3 == 0)
            {
                UniformArena.EndLease(); // ...while a scene ends here
            }

            Rent(next, round + 1); // ...and the next batch is rented
            barrier.SignalAndWait();
        }

        worker.Join();
        UniformArena.EndLease();
        foreach (Held slice in next)
        {
            UniformArena.Release(slice.Chunk);
        }

        Assert.Null(workerError);
        Assert.Equal(0, overlaps);
        Assert.Equal(0, corrupted);

        void Rent(Held[] batch, int round)
        {
            for (int i = 0; i < batch.Length; i++)
            {
                int length = 256 + ((round * 7 + i * 13) % 5) * 512; // up to 2.3 KB, leases of several sizes
                byte mark = (byte)(1 + (round + i) % 250);
                UniformChunk chunk = UniformArena.RentLeased(length, out int offset);
                using (UniformArena.Access())
                {
                    chunk.Span.Slice(offset, length).Fill(mark);
                }

                var slice = new Held(chunk, offset, length, mark);
                lock (sync)
                {
                    if (Overlaps(held, chunk, offset, length))
                    {
                        overlaps++;
                    }

                    held.Add(slice);
                }

                batch[i] = slice;
            }
        }
    }

    private static bool Overlaps(List<Held> held, UniformChunk chunk, int offset, int length)
    {
        foreach (Held slice in held)
        {
            if (slice.Chunk == chunk && offset < slice.Offset + slice.Length && slice.Offset < offset + length)
            {
                return true;
            }
        }

        return false;
    }

    private static void AssertApart(List<Held> held, UniformChunk chunk, int offset, int length) =>
        Assert.False(Overlaps(held, chunk, offset, length), $"slice at {offset} (+{length}) overlaps a held slice");
}
