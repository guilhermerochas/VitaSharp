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
}
