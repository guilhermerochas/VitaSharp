namespace VitaSharp.Core.Gpu;

/// <summary>
/// GPU-visible memory the renderer lends the <see cref="UniformArena"/> for its chunks, so the backend binds the uniform
/// data where the guest side wrote it instead of copying every draw's blocks into its upload ring.
/// </summary>
public interface IUniformHeap
{
    /// <summary>Memory for a <see cref="UniformArena.ChunkSize"/> chunk and its id, or 0 when the heap is full. Called
    /// under the arena lock, from any thread.</summary>
    nint Alloc(out int id);
}

/// <summary>A block of uniform memory shared by many queued draws (see <see cref="UniformArena"/>).</summary>
public sealed unsafe class UniformChunk
{
    private byte[]? _data;
    private volatile nint _ptr;
    public readonly int Size;
    /// <summary>The heap whose memory this chunk is (null: managed memory) and the chunk's id in it.</summary>
    public IUniformHeap? Heap { get; private set; }
    public readonly int HeapId;
    /// <summary>Owned by the backend's worker thread (e.g. the frame that last took a reference).</summary>
    public long BackendTag = -1;
    /// <summary>Owned by the backend's worker thread: its cached "release this chunk" action, made once per chunk (a
    /// chunk is recycled, not freed), so holding it for a frame allocates nothing.</summary>
    public Action? BackendRelease;
    /// <summary>How many times the chunk was handed out again: with an offset, names one block of bytes.</summary>
    public int Generation { get; internal set; }
    internal int _used, _outstanding;
    internal bool _retired, _dedicated;
    /// <summary>On the free stack (guards against a second recycle: see UniformArena.Release).</summary>
    internal bool _inFree;
    /// <summary>The heap attach this chunk was made under (<see cref="UniformArena"/>): a managed chunk from before
    /// the current renderer's heap is not recycled.</summary>
    internal int _attachGeneration;

    internal UniformChunk(int size)
    {
        _data = new byte[size];
        Size = size;
        _written = new ulong[WrittenWords(size)];
    }
    internal UniformChunk(nint ptr, int size, IUniformHeap heap, int id)
    {
        _ptr = ptr;
        Size = size;
        Heap = heap;
        HeapId = id;
        _written = new ulong[WrittenWords(size)];
        Span.Clear(); // heap memory comes uninitialised: the zero invariant below starts here
    }

    // With UniformArena.ZeroOnRecycle (VITASHARP_UB_ZERO=recycle; by default the renter writes every byte instead):
    // A chunk the arena hands out is all zero except what was written into it since, and is zero again when it is
    // recycled: a draw's uniform slice must read zero where no buffer is copied, and clearing every slice whole (8 KB
    // per unknown-size buffer, most of it never written) was most of the guest thread's cost per draw (F1 2011 races,
    // ~1,200 draws a frame). Writers mark what they wrote, in 256-byte granules; a recycled chunk clears only those.
    private const int GranuleShift = 8;
    private readonly ulong[] _written;
    private static int WrittenWords(int size) => (((size + (1 << GranuleShift) - 1) >> GranuleShift) + 63) / 64;

    /// <summary>Marks <paramref name="length"/> bytes at <paramref name="offset"/> (chunk offset) as written: they are
    /// cleared when the chunk is recycled. Any thread.</summary>
    public void MarkWritten(int offset, int length)
    {
        if (length <= 0 || !UniformArena.ZeroOnRecycle)
        {
            return;
        }

        int g0 = offset >> GranuleShift, g1 = (offset + length - 1) >> GranuleShift;
        for (int w = g0 >> 6; w <= g1 >> 6; w++)
        {
            int lo = w == g0 >> 6 ? g0 & 63 : 0, hi = w == g1 >> 6 ? g1 & 63 : 63;
            ulong bits = (hi == 63 ? ulong.MaxValue : (1UL << (hi + 1)) - 1) & ~((1UL << lo) - 1);
            if ((Volatile.Read(ref _written[w]) & bits) != bits)
            {
                Interlocked.Or(ref _written[w], bits);
            }
        }
    }

    /// <summary>Clears the granules written since the chunk was handed out (no reader or writer is left).</summary>
    internal void ClearWritten()
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        Span<byte> span = Span;
        for (int w = 0; w < _written.Length; w++)
        {
            ulong bits = _written[w];
            if (bits == 0)
            {
                continue;
            }

            _written[w] = 0;
            for (int b = 0; b < 64;)
            {
                if ((bits >> b) == 0)
                {
                    break;
                }

                b += System.Numerics.BitOperations.TrailingZeroCount(bits >> b); // the next written granule
                int e = b;
                while (e < 64 && ((bits >> e) & 1) != 0)
                {
                    e++; // and the run of written ones from it
                }

                int start = ((w << 6) + b) << GranuleShift, end = Math.Min(((w << 6) + e) << GranuleShift, Size);
                if (start < end)
                {
                    span[start..end].Clear();
                    UniformArena.ClearedBytes += end - start;
                }
                b = e;
            }
        }
        UniformArena.ClearTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
    }

    public Span<byte> Span => _ptr is var p and not 0 ? new Span<byte>((void*)p, Size) : _data;

    /// <summary>The heap goes away: the contents move to managed memory (the arena lock is held).</summary>
    internal void Detach()
    {
        _data = Span.ToArray();
        Heap = null;
        _ptr = 0;
    }
}

/// <summary>
/// Uniform data of queued draws, carved sequentially out of 1 MB chunks. Each draw holds a slice from submission until
/// the GPU worker executed it (<see cref="DrawCommand.ReleaseUniforms"/>); a chunk that is full and has no outstanding
/// slices is reused, so steady-state draws allocate nothing and memory follows the amount of queued work. Slices are
/// counted per chunk, so release order does not matter (several guest threads may submit draws). With a renderer's
/// <see cref="IUniformHeap"/> attached, chunks are GPU-visible memory: the renderer keeps a reference
/// (<see cref="AddRef"/>) on the chunks a recorded frame reads until the GPU finished it.
/// </summary>
public static class UniformArena
{
    public const int ChunkSize = 1 << 20;
    /// <summary>VITASHARP_UB_ZERO=recycle (A/B): the old invariant, a chunk is zero except what was written since it was
    /// handed out and the written granules are cleared when it is recycled. Default: no clearing; whoever rents a slice
    /// writes every byte the backend binds (Gxm.WriteSlot zeroes what a slot does not copy). Killzone cleared ~6.5 MB a
    /// frame on recycle (0.9 ms of the PC's GPU worker) for ~0.3 MB of slot tails.</summary>
    public static readonly bool ZeroOnRecycle = Environment.GetEnvironmentVariable(Util.EnvVars.UbZero) == "recycle";
    /// <summary>Statistics (PERF uniforms, under the arena lock): bytes zeroed when chunks were recycled, and the time.</summary>
    public static long ClearedBytes, ClearTicks;
    /// <summary>Statistics (PERF uniforms, under the arena lock): managed chunks made (new memory, large object heap)
    /// and their bytes, dedicated ones included; the arena's chunks are otherwise recycled.</summary>
    public static long NewManagedChunks, NewManagedChunkBytes;
    // spare managed chunks kept after a burst of queued work (64 MB). Counted apart from the heap's chunks: with the
    // 48 heap chunks on the same stack the old bound of 16 kept none, so a game past the heap (Jak 1's title screen,
    // ~27 MB of uniforms a frame) allocated a new 1 MB array per chunk, ~20 MB a frame and a gen 2 GC almost every frame
    private const int MaxFreeChunks = 64;
    private static int s_freeManaged;
    private static readonly object s_lock = new();
    private static readonly Stack<UniformChunk> s_free = new();
    private static readonly List<UniformChunk> s_heapChunks = new();
    private static UniformChunk? s_current;
    private static IUniformHeap? s_heap;
    /// <summary>Counts <see cref="Attach"/> calls (under the lock); see <see cref="UniformChunk._attachGeneration"/>.</summary>
    private static int s_attachGeneration;

    /// <summary>Alignment of every slice (a power of two, at least 16): the renderer's dynamic offset alignment.</summary>
    public static int Alignment { get; private set; } = 16;

    public static int Align(int bytes) => (bytes + Alignment - 1) & ~(Alignment - 1);

    public static void Attach(IUniformHeap heap, int alignment)
    {
        lock (s_lock)
        {
            s_heap = heap;
            s_attachGeneration++;
            Alignment = Math.Max(16, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)alignment));
            if (s_current != null)
            {
                Retire(s_current);
                s_current = null;
            }

            DropFreeManagedChunks();
        }
    }

    /// <summary>A heap was attached: the free managed chunks (an earlier renderer's heap chunks moved to managed memory
    /// by <see cref="Detach"/>, or chunks made before any heap) are dropped. <see cref="NewChunk"/> takes free chunks
    /// first, so they were recycled forever and the new renderer copied every draw's uniforms into its upload ring
    /// instead of binding them in place.</summary>
    private static void DropFreeManagedChunks()
    {
        if (s_freeManaged == 0)
        {
            return;
        }

        UniformChunk[] chunks = s_free.ToArray(); // top first; Attach is rare (a renderer starts)
        s_free.Clear();
        for (int i = chunks.Length - 1; i >= 0; i--)
        {
            if (chunks[i].Heap != null)
            {
                s_free.Push(chunks[i]);
            }
            else
            {
                chunks[i]._inFree = false;
            }
        }

        s_freeManaged = 0;
    }

    /// <summary>The heap is destroyed: its chunks, free or still held by queued draws, move to managed memory. Waits
    /// until no thread is inside an <see cref="Access"/> scope (one that took a chunk's <see cref="UniformChunk.Span"/>
    /// before the move would write or read the heap memory the caller frees right after: the access violations of a
    /// guest thread writing a draw's uniforms, or of another renderer's GPU worker copying them, while a renderer was
    /// disposed). The caller must not be inside a scope itself.</summary>
    public static void Detach(IUniformHeap heap)
    {
        lock (s_detachLock)
        {
            if (s_access is { Depth: > 0 })
            {
                throw new InvalidOperationException("UniformArena.Detach inside an access scope would wait for itself");
            }

            lock (s_lock)
            {
                if (s_heap == heap)
                {
                    s_heap = null;
                }
            }

            Volatile.Write(ref s_detaching, true);
            Interlocked.MemoryBarrierProcessWide(); // pairs with the store in Access: either the scope is seen, or it sees the flag
            try
            {
                WaitForAccessScopes();
                lock (s_lock)
                {
                    foreach (UniformChunk uniformChunk in s_heapChunks)
                    {
                        if (uniformChunk.Heap == heap)
                        {
                            uniformChunk.Detach();
                        }
                    }

                    s_heapChunks.RemoveAll(c => c.Heap == null);
                    s_freeManaged = s_free.Count(c => c.Heap == null);
                }
            }
            finally
            {
                Volatile.Write(ref s_detaching, false);
            }
        }
    }

    /// <summary>A thread's <see cref="Access"/> nesting depth (registered once per thread, read by <see cref="Detach"/>).</summary>
    private sealed class AccessSlot(Thread owner)
    {
        public readonly Thread Owner = owner;
        public int Depth;
    }

    [ThreadStatic]
    private static AccessSlot? s_access;
    private static readonly List<AccessSlot> s_accessSlots = new();
    private static readonly object s_detachLock = new();
    private static bool s_detaching;

    /// <summary>Statistics (tests): how many times a scope waited for a <see cref="Detach"/> before it began.</summary>
    public static long AccessWaits;

    /// <summary>
    /// A scope in which the calling thread may take <see cref="UniformChunk.Span"/> of any chunk and read or write it:
    /// a heap chunk's span points into a renderer's GPU-visible memory, which <see cref="Detach"/> moves to managed
    /// memory and its renderer frees right after, so no span may be taken before the scope or kept after it. Scopes
    /// nest; the outermost one waits while a <see cref="Detach"/> is moving chunks. Inside a scope nothing may wait for
    /// another thread (a GPU queue slot, a fence, the backend lock): a <see cref="Detach"/> waits for the scope. Cost:
    /// one plain store on a per-thread word for the outermost scope (the rare <see cref="Detach"/> pays a
    /// process-wide memory barrier instead).
    /// </summary>
    public static AccessScope Access()
    {
        AccessSlot slot = s_access ?? RegisterAccessSlot();
        if (slot.Depth > 0)
        {
            slot.Depth++;
            return new AccessScope(slot);
        }

        while (true)
        {
            // no fence here (one per draw): Detach's process-wide barrier makes this store visible before it reads the
            // depths, or this read see its flag (the asymmetric Dekker of FlushProcessWriteBuffers, as the CLR's own
            // thread suspension and RCU-style readers do)
            Volatile.Write(ref slot.Depth, 1);
            if (!Volatile.Read(ref s_detaching))
            {
                return new AccessScope(slot);
            }

            Volatile.Write(ref slot.Depth, 0);
            Interlocked.Increment(ref AccessWaits);
            var spinWait = new SpinWait();
            while (Volatile.Read(ref s_detaching))
            {
                spinWait.SpinOnce();
            }
        }
    }

    /// <summary>Ends an <see cref="Access"/> scope (dispose it with <c>using</c>).</summary>
    public readonly ref struct AccessScope
    {
        private readonly AccessSlot _slot;

        internal AccessScope(object slot)
        {
            _slot = (AccessSlot)slot;
        }

        public void Dispose()
        {
            // release: the scope's reads and writes of heap memory happen before Detach sees the depth drop
            Volatile.Write(ref _slot.Depth, _slot.Depth - 1);
        }
    }

    /// <summary>True while a <see cref="Detach"/> waits for the access scopes or moves the chunks.</summary>
    public static bool DetachPending => Volatile.Read(ref s_detaching);

    private static AccessSlot RegisterAccessSlot()
    {
        var slot = new AccessSlot(Thread.CurrentThread);
        lock (s_accessSlots)
        {
            s_accessSlots.RemoveAll(s => !s.Owner.IsAlive);
            s_accessSlots.Add(slot);
        }

        s_access = slot;
        return slot;
    }

    /// <summary>Waits until every thread is out of its <see cref="Access"/> scopes (<see cref="s_detaching"/> is set,
    /// so no new outermost scope begins). The registry lock is not held while waiting: a thread registering its first
    /// scope then would block the waiter's own progress; a slot registered after the snapshot sees the flag.</summary>
    private static void WaitForAccessScopes()
    {
        AccessSlot[] slots;
        lock (s_accessSlots)
        {
            slots = s_accessSlots.ToArray();
        }

        foreach (AccessSlot slot in slots)
        {
            var spinWait = new SpinWait();
            while (Volatile.Read(ref slot.Depth) != 0)
            {
                spinWait.SpinOnce();
            }
        }
    }

    /// <summary>A slice of <paramref name="bytes"/> bytes at <paramref name="offset"/> in the returned chunk. The caller
    /// writes every byte of it that a reader uses: its contents are whatever an earlier slice left, unless
    /// <see cref="ZeroOnRecycle"/>, where it is zero-filled and <paramref name="clear"/> false means the caller marks
    /// what it writes (<see cref="UniformChunk.MarkWritten"/>), true that the whole slice counts as written.</summary>
    public static UniformChunk Rent(int bytes, out int offset, bool clear = true)
    {
        UniformChunk uniformChunk;
        lock (s_lock)
        {
            CountRentLock();
            if (bytes > ChunkSize / 4)
            {
                // unusually large block: a chunk of its own, dropped once released
                uniformChunk = new UniformChunk(bytes) { _outstanding = 1, _dedicated = true, _retired = true };
                NewManagedChunks++;
                NewManagedChunkBytes += bytes;
                offset = 0;
                return uniformChunk;
            }
            uniformChunk = CurrentWithRoom(bytes);
            offset = Align(uniformChunk._used);
            uniformChunk._used = offset + bytes;
            Interlocked.Increment(ref uniformChunk._outstanding);
        }
        if (clear)
        {
            uniformChunk.MarkWritten(offset, bytes); // zero already; the caller may write any of it
        }

        return uniformChunk;
    }

    /// <summary>Bytes a renting thread takes from the arena at once for its draws (<see cref="RentLeased"/>).</summary>
    public const int LeaseBytes = 64 * 1024;
    /// <summary>Slices a lease hands out at most (each holds the chunk until the GPU worker released it).</summary>
    public const int LeaseTickets = 256;

    /// <summary>Statistics (PERF draw body): times a renting thread took the arena lock (<see cref="Rent"/>,
    /// <see cref="RentLeased"/>, <see cref="EndLease"/>).</summary>
    public static long RentLocks => Volatile.Read(ref s_rentLocks);
    private static long s_rentLocks;
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic]
    private static long t_rentLocks;

    /// <summary>The arena locks the calling thread took (tests: other threads rent at the same time).</summary>
    public static long RentLocksOnThisThread => t_rentLocks;

    /// <summary>Under the lock.</summary>
    private static void CountRentLock()
    {
        s_rentLocks++;
        t_rentLocks++;
    }

    /// <summary>The current chunk with room for <paramref name="bytes"/> more (a full one is retired). Under the lock.</summary>
    private static UniformChunk CurrentWithRoom(int bytes)
    {
        UniformChunk? uniformChunk = s_current;
        if (uniformChunk == null || Align(uniformChunk._used) + bytes > uniformChunk.Size)
        {
            if (uniformChunk != null)
            {
                Retire(uniformChunk);
                EndLeasesOfEndedThreads(); // once per chunk: their tickets may be what holds the retired chunks
            }

            uniformChunk = s_current = NewChunk();
            uniformChunk._retired = false;
            uniformChunk._used = 0;
        }

        return uniformChunk;
    }

    /// <summary>
    /// A run of one chunk that a thread carves its draws' slices out of without the lock (<see cref="RentLeased"/>).
    /// Taking it adds <see cref="LeaseTickets"/> to the chunk's outstanding count at once; each slice uses a ticket, and
    /// the GPU worker's <see cref="Release"/> of the slice gives it back as before. The unused tickets (and the unused
    /// tail, when no one rented after it) go back when the lease ends, so a chunk is still recycled only when no ticket,
    /// slice or reference is left: no slice is handed out again before the worker released it. Owned by one thread.
    /// </summary>
    private sealed class Lease(Thread owner)
    {
        public readonly Thread Owner = owner;
        public UniformChunk? Chunk;
        public int Next, End, Tickets, AttachGeneration, Generation;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006", Justification = "[ThreadStatic]: t_camelCase; .editorconfig cannot select the attribute")]
    [ThreadStatic]
    private static Lease? t_lease;

    /// <summary>Every thread's lease (under the lock): the lease of a thread that ended without <see cref="EndLease"/>
    /// (a save state load makes the guest's host threads again, a session ends) is ended by the arena when it next
    /// retires a chunk, so its unused tickets do not hold the chunk forever.</summary>
    private static readonly List<Lease> s_leases = new();

    /// <summary>
    /// A draw's uniform slice (<see cref="Rent"/> with <c>clear: false</c>) for a thread that submits many draws: served
    /// from the thread's lease, with no lock, interlocked operation or fence, one arena lock per lease
    /// (<see cref="LeaseBytes"/> or <see cref="LeaseTickets"/> slices) instead of one per draw. The thread ends the lease
    /// with <see cref="EndLease"/> when its scene ends. Dolphin's and Ryujinx's stream buffers do the same: the
    /// producer bumps a private pointer inside a region it reserved once, and the region is reused only after the
    /// consumer's fence passed it (here: the chunk's count, given back per draw by the worker).
    /// </summary>
    public static UniformChunk RentLeased(int bytes, out int offset)
    {
        Lease? lease = t_lease;
        if (lease is { Chunk: { } uniformChunk, Tickets: > 0 } && lease.AttachGeneration == Volatile.Read(ref s_attachGeneration))
        {
            int start = Align(lease.Next);
            if (start + bytes <= lease.End)
            {
                lease.Next = start + bytes;
                lease.Tickets--;
                offset = start;
                return uniformChunk;
            }
        }

        return RentNewLease(bytes, out offset);
    }

    private static UniformChunk RentNewLease(int bytes, out int offset)
    {
        Lease? lease = t_lease;
        if (bytes >= LeaseBytes)
        {
            EndLease(); // a large block: a slice of its own, as before
            return Rent(bytes, out offset, clear: false);
        }

        lock (s_lock)
        {
            CountRentLock();
            if (lease == null)
            {
                t_lease = lease = new Lease(Thread.CurrentThread);
                s_leases.Add(lease);
            }

            EndLeaseLocked(lease);
            UniformChunk uniformChunk = CurrentWithRoom(bytes);
            int start = Align(uniformChunk._used);
            int end = Math.Min(start + LeaseBytes, uniformChunk.Size);
            uniformChunk._used = end;
            Interlocked.Add(ref uniformChunk._outstanding, LeaseTickets);
            lease.Chunk = uniformChunk;
            lease.Next = start + bytes;
            lease.End = end;
            lease.Tickets = LeaseTickets - 1;
            lease.AttachGeneration = s_attachGeneration;
            lease.Generation = uniformChunk.Generation;
            offset = start;
            return uniformChunk;
        }
    }

    /// <summary>The calling thread's lease ends (its scene ended): the unused tickets, and the unused tail of the run
    /// when it is still the end of the current chunk, go back to the arena.</summary>
    /// <summary>Ends the leases of threads that ended without <see cref="EndLease"/> and forgets them. Under the lock;
    /// an ended thread no longer touches its lease.</summary>
    private static void EndLeasesOfEndedThreads()
    {
        for (int i = s_leases.Count - 1; i >= 0; i--)
        {
            Lease lease = s_leases[i];
            if (lease.Owner.IsAlive)
            {
                continue;
            }

            EndLeaseLocked(lease);
            s_leases.RemoveAt(i);
            Interlocked.Increment(ref s_leasesOfEndedThreads);
        }
    }

    private static long s_leasesOfEndedThreads;

    /// <summary>The PERF uniforms part: the open leases and the tickets they hold (a count that keeps growing is a
    /// thread that holds a chunk), and the leases the arena ended for threads that ended with one open.</summary>
    public static string LeasesText()
    {
        int open = 0;
        long tickets = 0;
        lock (s_lock)
        {
            foreach (Lease lease in s_leases)
            {
                if (lease.Chunk != null)
                {
                    open++;
                    tickets += Volatile.Read(ref lease.Tickets);
                }
            }
        }

        return FormatLeases(open, tickets) + $" (ended for ended threads {Interlocked.Read(ref s_leasesOfEndedThreads)})";
    }

    /// <summary>The PERF uniforms part for <paramref name="open"/> leases holding <paramref name="tickets"/> tickets.</summary>
    public static string FormatLeases(int open, long tickets) => $"; leases open {open}, tickets held {tickets}";

    public static void EndLease()
    {
        Lease? lease = t_lease;
        if (lease?.Chunk == null)
        {
            return;
        }

        lock (s_lock)
        {
            CountRentLock();
            EndLeaseLocked(lease);
        }
    }

    /// <summary>Under the lock.</summary>
    private static void EndLeaseLocked(Lease lease)
    {
        if (lease.Chunk is not { } uniformChunk)
        {
            return;
        }

        int unused = lease.Tickets;
        // with a ticket left the chunk cannot have been recycled: the same chunk, and no one rented past the lease
        if (unused > 0 && uniformChunk == s_current && uniformChunk.Generation == lease.Generation && uniformChunk._used == lease.End)
        {
            uniformChunk._used = lease.Next;
        }

        lease.Chunk = null;
        lease.Tickets = 0;
        if (unused > 0 && Interlocked.Add(ref uniformChunk._outstanding, -unused) == 0 && Volatile.Read(ref uniformChunk._retired))
        {
            Recycle(uniformChunk);
        }
    }

    private static UniformChunk NewChunk()
    {
        if (s_free.Count > 0)
        {
            UniformChunk uniformChunk = s_free.Pop();
            uniformChunk._inFree = false;
            uniformChunk.Generation++;
            if (uniformChunk.Heap == null)
            {
                s_freeManaged--;
            }

            return uniformChunk;
        }
        if (s_heap is { } h && h.Alloc(out int id) is var p and not 0)
        {
            var hc = new UniformChunk(p, ChunkSize, h, id) { _attachGeneration = s_attachGeneration };
            s_heapChunks.Add(hc);
            return hc;
        }
        NewManagedChunks++;
        NewManagedChunkBytes += ChunkSize;
        return new UniformChunk(ChunkSize) { _attachGeneration = s_attachGeneration };
    }

    /// <summary>One more reference on the chunk (a recorded frame that reads it); given back with <see cref="Release"/>.</summary>
    public static void AddRef(UniformChunk uniformChunk)
    {
        Interlocked.Increment(ref uniformChunk._outstanding); // the chunk is live (held by the caller): no recycle can race this
    }

    /// <summary>The GPU worker releases a slice per executed draw: only the release that frees a retired chunk takes the
    /// lock (the guest thread holds it in <see cref="Rent"/> for every draw). Recycling always happens under the lock,
    /// after checking again that the chunk is retired, unreferenced and not already free.</summary>
    public static void Release(UniformChunk uniformChunk)
    {
        if (Interlocked.Decrement(ref uniformChunk._outstanding) != 0 || uniformChunk._dedicated || !Volatile.Read(ref uniformChunk._retired))
        {
            return;
        }

        lock (s_lock)
        {
            if (Volatile.Read(ref uniformChunk._outstanding) == 0 && uniformChunk._retired)
            {
                Recycle(uniformChunk);
            }
        }
    }

    /// <summary>A full chunk is no longer rented from (under the lock): free now, or by its last <see cref="Release"/>.</summary>
    private static void Retire(UniformChunk uniformChunk)
    {
        Volatile.Write(ref uniformChunk._retired, true);
        Interlocked.MemoryBarrier(); // pairs with the full fence of Release's decrement: one of the two sees the other
        if (Volatile.Read(ref uniformChunk._outstanding) == 0)
        {
            Recycle(uniformChunk);
        }
    }

    private static void Recycle(UniformChunk uniformChunk)
    {
        if (uniformChunk._inFree)
        {
            return;
        }

        if (ZeroOnRecycle)
        {
            uniformChunk.ClearWritten();
        }
        // heap chunks are bounded by the heap and always kept; managed ones up to MaxFreeChunks
        if (uniformChunk.Heap != null)
        {
            uniformChunk._inFree = true;
            s_free.Push(uniformChunk);
        }
        else if (s_heap != null && uniformChunk._attachGeneration != s_attachGeneration)
        {
            // a managed chunk from before this heap: an earlier renderer's heap chunk that a queued draw still held
            // when its Detach moved it to managed memory, or one made before any heap. Kept, it was recycled forever
            // like the free ones Attach drops, and the new renderer copied every draw's uniforms into its upload ring
        }
        else if (s_freeManaged < MaxFreeChunks)
        {
            uniformChunk._inFree = true;
            s_free.Push(uniformChunk);
            s_freeManaged++;
        }
    }
}
