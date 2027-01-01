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

    /// <summary>
    /// A thread that ends with its lease open (a save state loaded in the middle of a scene makes the guest's host
    /// threads again, a session ends, a deferred list records on a thread that never ends a scene) does not keep its
    /// chunk: once the worker released the slices, the chunk is recycled when the arena next retires a chunk. Before,
    /// its unused tickets held the chunk forever (the renderer heap has 48; after ~48 loads the uniforms fell back to
    /// the upload ring).
    /// </summary>
    [Fact]
    public void AThreadThatEndsWithItsLeaseOpenDoesNotKeepItsChunk()
    {
        UniformArena.EndLease();
        UniformChunk? leased = null;
        var thread = new Thread(() => leased = UniformArena.RentLeased(SliceBytes, out _)) { IsBackground = true };
        thread.Start();
        thread.Join(); // ends without EndLease
        UniformArena.Release(leased!); // the worker executed its draw
        bool recycled = false;
        for (int i = 0; i < 400 && !recycled; i++)
        {
            UniformChunk chunk = UniformArena.Rent(UniformArena.ChunkSize / 4, out _);
            recycled = chunk == leased;
            UniformArena.Release(chunk);
        }

        Assert.True(recycled, "the chunk of a thread that ended with its lease open was never recycled");
    }

    /// <summary>
    /// Two threads lease runs of the same chunk one after the other; the first ends its lease: it may give back only a
    /// tail no one rented past, so a third lease never reaches the second thread's slices. (Without the "no one rented
    /// past" check the first lease's end gave the second's run back: memory of queued draws handed out again.) The
    /// order is fixed by events, no host clock.
    /// </summary>
    [Fact]
    public void TheEndOfALeaseNeverGivesBackAnotherThreadsRun()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            UniformArena.EndLease();
            var first = new LeaseThread();
            var second = new LeaseThread();
            try
            {
                Held a = first.Rent(SliceBytes);
                var secondSlices = new List<Held>();
                for (int i = 0; i < 4; i++)
                {
                    secondSlices.Add(second.Rent(SliceBytes));
                }

                if (secondSlices[0].Chunk != a.Chunk)
                {
                    first.Release(a);
                    secondSlices.ForEach(second.Release);
                    continue; // the second lease began a new chunk: try again inside one
                }

                first.EndLease();
                var later = new List<UniformChunk>();
                for (int i = 0; i < UniformArena.LeaseBytes / SliceBytes; i++)
                {
                    UniformChunk chunk = UniformArena.RentLeased(SliceBytes, out int offset);
                    later.Add(chunk);
                    AssertApart(secondSlices, chunk, offset, SliceBytes);
                    AssertApart([a], chunk, offset, SliceBytes);
                }

                UniformArena.EndLease();
                later.ForEach(UniformArena.Release);
                UniformArena.Release(a.Chunk);
                secondSlices.ForEach(s => UniformArena.Release(s.Chunk));
                return;
            }
            finally
            {
                first.Dispose();
                second.Dispose();
            }
        }

        Assert.Fail("the two leases never shared a chunk");
    }

    /// <summary>A lease mixed with plain rents on the same thread (the split slots of Killzone rent per slot): every slice
    /// is apart, and the lease's end does not give back the run a plain rent took after it.</summary>
    [Fact]
    public void ALeaseAndPlainRentsOnOneThreadStayApart()
    {
        UniformArena.EndLease();
        var held = new List<Held>();
        for (int i = 0; i < 6; i++)
        {
            UniformChunk leased = UniformArena.RentLeased(SliceBytes, out int leasedOffset);
            AssertApart(held, leased, leasedOffset, SliceBytes);
            held.Add(new Held(leased, leasedOffset, SliceBytes, 0));
            UniformChunk plain = UniformArena.Rent(SliceBytes, out int plainOffset, clear: false);
            AssertApart(held, plain, plainOffset, SliceBytes);
            held.Add(new Held(plain, plainOffset, SliceBytes, 0));
        }

        UniformArena.EndLease();
        for (int i = 0; i < 2 * UniformArena.LeaseBytes / SliceBytes; i++)
        {
            UniformChunk chunk = UniformArena.RentLeased(SliceBytes, out int offset);
            AssertApart(held, chunk, offset, SliceBytes);
            held.Add(new Held(chunk, offset, SliceBytes, 0));
        }

        UniformArena.EndLease();
        held.ForEach(s => UniformArena.Release(s.Chunk));
    }

    /// <summary>PERF uniforms says how many leases are open and the tickets they hold (a count that keeps growing is a
    /// thread that holds a chunk).</summary>
    [Fact]
    public void ThePerfLineSaysTheOpenLeasesAndTheirTickets()
    {
        Assert.Equal("; leases open 2, tickets held 300", UniformArena.FormatLeases(2, 300));
    }

    /// <summary>A thread that rents and ends leases when the test asks (its lease is its own).</summary>
    private sealed class LeaseThread : IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new();
        private readonly Thread _thread;

        public LeaseThread()
        {
            _thread = new Thread(() =>
            {
                foreach (Action action in _work.GetConsumingEnumerable())
                {
                    action();
                }

                UniformArena.EndLease();
            })
            { IsBackground = true };
            _thread.Start();
        }

        private void Run(Action action)
        {
            using var done = new ManualResetEventSlim(false);
            _work.Add(() =>
            {
                action();
                done.Set();
            });
            done.Wait();
        }

        public Held Rent(int length)
        {
            Held slice = default;
            Run(() =>
            {
                UniformChunk chunk = UniformArena.RentLeased(length, out int offset);
                slice = new Held(chunk, offset, length, 0);
            });
            return slice;
        }

        public void EndLease() => Run(UniformArena.EndLease);

        public void Release(Held slice) => UniformArena.Release(slice.Chunk);

        public void Dispose()
        {
            _work.CompleteAdding();
            _thread.Join();
            _work.Dispose();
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
