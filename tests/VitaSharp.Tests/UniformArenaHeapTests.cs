using System.Runtime.InteropServices;
using VitaSharp.Core.Gpu;

namespace VitaSharp.Tests;

/// <summary>
/// A renderer that starts (its uniform heap attached) gets heap chunks for the draws' uniforms, which it binds in
/// place, even when the arena's free list still holds managed chunks (an earlier renderer's heap chunks that its
/// Detach moved to managed memory, or chunks made before any heap): the free list was taken first and recycled them
/// forever, so every draw's uniforms were copied into the upload ring after a renderer restart.
/// </summary>
[Collection("guest")]
public sealed class UniformArenaHeapTests
{
    private sealed unsafe class NativeHeap : IUniformHeap, IDisposable
    {
        private readonly List<nint> _chunks = [];

        public nint Alloc(out int id)
        {
            id = _chunks.Count;
            nint memory = (nint)NativeMemory.AllocZeroed((nuint)UniformArena.ChunkSize);
            _chunks.Add(memory);
            return memory;
        }

        public void Dispose()
        {
            foreach (nint memory in _chunks)
            {
                NativeMemory.Free((void*)memory);
            }
        }
    }

    /// <summary>Rents and releases slices over <paramref name="chunks"/> chunks, so they are retired and freed.</summary>
    private static void Cycle(int chunks)
    {
        var rented = new List<UniformChunk>();
        for (int i = 0; i < chunks * 4 + 1; i++)
        {
            rented.Add(UniformArena.Rent(UniformArena.ChunkSize / 4, out _));
        }

        foreach (UniformChunk chunk in rented)
        {
            UniformArena.Release(chunk);
        }
    }

    /// <summary>A chunk a queued draw still holds when its renderer ends (Detach moves it to managed memory) and gives
    /// back only after the next renderer started is not recycled into the new renderer's draws: it was pushed on the
    /// free list after Attach had dropped the free managed ones, so the new renderer took it first and recycled it
    /// forever. The same happened with a chunk another thread (a test outside the guest collection) gave back then:
    /// ARendererThatStartsGetsHeapChunks failed once in a batch.</summary>
    [Fact]
    public void AChunkHeldAcrossARendererRestartIsNotRecycledIntoTheNextRenderer()
    {
        using var first = new NativeHeap();
        using var second = new NativeHeap();
        UniformArena.Attach(first, 16);
        UniformChunk held = UniformArena.Rent(64, out _);
        Assert.Same(first, held.Heap);
        UniformArena.Detach(first); // the renderer ends with a draw still queued: the chunk moves to managed memory
        Assert.Null(held.Heap);
        UniformArena.Attach(second, 16);
        try
        {
            UniformArena.Release(held); // the queued draw is done after the next renderer started
            for (int i = 0; i < 8; i++)
            {
                UniformChunk chunk = UniformArena.Rent(UniformArena.ChunkSize / 4, out _);
                Assert.Same(second, chunk.Heap);
                UniformArena.Release(chunk);
            }
        }
        finally
        {
            UniformArena.Detach(second);
        }
    }

    [Fact]
    public void ARendererThatStartsGetsHeapChunks()
    {
        using var first = new NativeHeap();
        using var second = new NativeHeap();
        UniformArena.Attach(first, 16);
        Cycle(4);
        UniformArena.Detach(first); // the first renderer ends: its free chunks move to managed memory
        Cycle(4);
        UniformArena.Attach(second, 16);
        try
        {
            for (int i = 0; i < 8; i++)
            {
                UniformChunk chunk = UniformArena.Rent(64, out _);
                Assert.Same(second, chunk.Heap);
                UniformArena.Release(chunk);
            }
        }
        finally
        {
            UniformArena.Detach(second);
        }
    }

    /// <summary>Waits (no host clock) until <paramref name="condition"/> holds.</summary>
    private static void SpinUntil(Func<bool> condition)
    {
        var spinWait = new SpinWait();
        while (!condition())
        {
            spinWait.SpinOnce();
        }
    }

    /// <summary>A renderer that ends (its heap detached, then freed) while a guest thread writes a draw's uniforms into
    /// one of its chunks: the Detach waits until the writer is out of its access scope, so the write lands before the
    /// contents move to managed memory and nothing touches the heap memory once it is freed. Before, the Detach copied
    /// the chunk and the renderer freed the memory under the writer (0xC0000005 in the copy, or a lost write).</summary>
    [Fact]
    public void ADetachWaitsForAThreadWritingIntoAHeapChunk()
    {
        using var heap = new NativeHeap();
        UniformArena.Attach(heap, 16);
        UniformChunk chunk = UniformArena.Rent(256, out int offset, clear: false);
        Assert.Same(heap, chunk.Heap);
        using var spanTaken = new ManualResetEventSlim();
        bool detached = false;
        bool detachedDuringTheWrite = false;
        var writer = new Thread(() =>
        {
            using (UniformArena.Access())
            {
                Span<byte> slice = chunk.Span.Slice(offset, 256);
                spanTaken.Set();
                SpinUntil(() => UniformArena.DetachPending || Volatile.Read(ref detached));
                // the detaching thread is in Detach now: give it every chance to finish before the write
                for (int i = 0; i < 2000 && !Volatile.Read(ref detached); i++)
                {
                    Thread.Yield();
                }

                detachedDuringTheWrite = Volatile.Read(ref detached);
                slice.Fill(0x5A);
            }
        });
        writer.Start();
        spanTaken.Wait();
        var detacher = new Thread(() =>
        {
            UniformArena.Detach(heap);
            Volatile.Write(ref detached, true);
        });
        detacher.Start();
        writer.Join();
        detacher.Join();
        Assert.False(detachedDuringTheWrite, "the Detach finished while a thread was writing into the heap chunk");
        Assert.Null(chunk.Heap);
        Assert.True(chunk.Span.Slice(offset, 256).ToArray().All(b => b == 0x5A), "the write was lost by the Detach");
        UniformArena.Release(chunk);
    }

    /// <summary>A scope that begins while a Detach is moving chunks waits for it and then sees the chunk in managed
    /// memory (a span taken then would point into memory freed right after).</summary>
    [Fact]
    public void AScopeThatBeginsDuringADetachSeesTheMovedChunk()
    {
        using var heap = new NativeHeap();
        UniformArena.Attach(heap, 16);
        UniformChunk chunk = UniformArena.Rent(64, out int offset, clear: false);
        using var holderIn = new ManualResetEventSlim();
        using var holderOut = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            using (UniformArena.Access())
            {
                holderIn.Set();
                holderOut.Wait();
            }
        });
        holder.Start();
        holderIn.Wait();
        var detacher = new Thread(() => UniformArena.Detach(heap));
        detacher.Start();
        SpinUntil(() => UniformArena.DetachPending);
        long waits = Interlocked.Read(ref UniformArena.AccessWaits);
        IUniformHeap? seenHeap = heap;
        var late = new Thread(() =>
        {
            using (UniformArena.Access())
            {
                seenHeap = chunk.Heap;
                chunk.Span.Slice(offset, 64).Fill(1);
            }
        });
        late.Start();
        SpinUntil(() => Interlocked.Read(ref UniformArena.AccessWaits) > waits || !late.IsAlive);
        holderOut.Set();
        holder.Join();
        late.Join();
        detacher.Join();
        Assert.Null(seenHeap);
        Assert.True(Interlocked.Read(ref UniformArena.AccessWaits) > waits, "the late scope did not wait for the Detach");
        UniformArena.Release(chunk);
    }

    /// <summary>Inside a scope a thread may nest scopes and rent more slices (the late uniform copy rents a split slot's
    /// slice while it writes the draw's chunk) while a Detach waits for it: neither waits for the Detach.</summary>
    [Fact]
    public void NestedScopesAndRentsDoNotWaitForAPendingDetach()
    {
        using var heap = new NativeHeap();
        UniformArena.Attach(heap, 16);
        Thread? detacher = null;
        using (UniformArena.Access())
        {
            detacher = new Thread(() => UniformArena.Detach(heap));
            detacher.Start();
            SpinUntil(() => UniformArena.DetachPending);
            using (UniformArena.Access())
            {
                UniformChunk chunk = UniformArena.Rent(64, out int offset, clear: false);
                chunk.Span.Slice(offset, 64).Clear();
                UniformArena.Release(chunk);
            }

            Assert.True(detacher.IsAlive, "the Detach finished while a scope was open");
        }

        detacher.Join();
    }

    /// <summary>A Detach from inside a scope would wait for itself: it is refused.</summary>
    [Fact]
    public void ADetachInsideAScopeIsRefused()
    {
        using var heap = new NativeHeap();
        UniformArena.Attach(heap, 16);
        try
        {
            using (UniformArena.Access())
            {
                Assert.Throws<InvalidOperationException>(() => UniformArena.Detach(heap));
            }
        }
        finally
        {
            UniformArena.Detach(heap);
        }
    }
}
