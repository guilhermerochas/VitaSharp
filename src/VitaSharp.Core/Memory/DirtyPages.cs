using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Memory;

/// <summary>
/// Page-granular (4 KB) record of guest memory writes, so consumers (the renderer's texture cache) only re-read memory
/// that may have changed instead of hashing it every frame.
///
/// Producers set one byte per page in a 1 MB table that sits right below guest address 0 (inside the guest
/// reservation, so native code addresses it as <c>[guest base + (addr &gt;&gt; 12) - TableBytes]</c>):
/// <list type="bullet">
/// <item>CPU stores of every backend (interpreter and IL JIT through <c>Mem.W*</c>, the native x64 JIT inline after each
/// store, exclusive stores and SWP);</item>
/// <item>HLE writes: <see cref="GuestMemory.Write{T}"/>, <see cref="GuestMemory.Span(uint, int)"/> (writable spans are
/// marked conservatively when created), <see cref="GuestMemory.Ref{T}"/>, <see cref="Ptr{T}"/>, Copy/Fill/WriteCString,
/// block allocation and free;</item>
/// <item>GPU writebacks into guest memory (they go through writable spans).</item>
/// </list>
/// Producers mark AFTER the data store, and only when the byte is still clear (a load first keeps the cache line shared
/// between cores while a page stays dirty). Writable spans and references mark before the caller stores: see
/// DirtyPages.HandedOut.cs.
///
/// The single consumer (the GPU worker thread) calls <see cref="Sweep"/> to fold the table into per-page versions
/// and clear it, then asks <see cref="WrittenSince"/> whether a range changed after the sweep it last validated at.
/// A page found dirty in sweep N gets version N, and N also counts as "written" for anything validated after sweep N
/// (one sweep of grace): a store still sitting in another core's store buffer when its page was swept and cleared is
/// visible by the following sweep. A store can reach into the page after the one it marks (unaligned or 8/16-byte
/// stores at a page end), so the sweep gives the next page the same version.
/// </summary>
public static unsafe partial class DirtyPages
{
    public const int PageShift = 12;
    public const uint Pages = 1u << (32 - PageShift);
    public const ulong TableBytes = Pages;

    /// <summary>VITASHARP_TEXDIRTY: "0" = off (consumers re-check everything, as before), "verify" = consumers re-check
    /// everything and report changes the tracker missed, anything else = on.</summary>
    public static readonly string Mode = Environment.GetEnvironmentVariable(EnvVars.Texdirty) ?? "1";
    /// <summary>Producers mark pages (static readonly: the JIT drops the marking entirely when off).</summary>
    public static readonly bool Enabled = Mode != "0";
    /// <summary>Consumers re-check everything and compare (debug).</summary>
    public static readonly bool Verify = Mode == "verify";

    /// <summary>The byte table (one byte per guest page) of the calling thread's address space, right below guest
    /// address 0. Every address space has its own (<see cref="AddressSpace"/>); the sweep folds them all.</summary>
    public static byte* Table => GuestMemory.Base - TableBytes;

    private static readonly uint[] s_version = new uint[Pages];
    private static uint s_epoch;

    /// <summary>Number of sweeps so far: the stamp to remember for data validated now.</summary>
    public static uint Epoch => s_epoch;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mark(uint addr) => Mark(GuestMemory.Base, addr);

    /// <summary>Marks the page of <paramref name="addr"/> in the address space whose guest base is <paramref name="spaceBase"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mark(byte* spaceBase, uint addr)
    {
        if (!Enabled)
        {
            return;
        }

        byte* p = spaceBase - TableBytes + (addr >> PageShift);
        if (*p == 0)
        {
            *p = 1;
        }
    }

    public static void MarkRange(uint addr, uint length) => MarkRange(GuestMemory.Base, addr, length);

    /// <inheritdoc cref="Mark(byte*, uint)"/>
    public static void MarkRange(byte* spaceBase, uint addr, uint length)
    {
        if (!Enabled || length == 0 || spaceBase == null)
        {
            return;
        }

        byte* t = spaceBase - TableBytes;
        ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
        for (ulong p = addr >> PageShift; p <= last >> PageShift; p++)
        {
            if (t[p] == 0)
            {
                t[p] = 1;
            }
        }
    }

    /// <summary>
    /// Folds the tables of every address space into the page versions and clears them. Consumer thread only. Returns
    /// the new epoch: anything validated from now on is stamped with it. The versions are per guest address, whichever
    /// space was written: consumers caching data of several spaces at one address tell them apart by
    /// <see cref="AddressSpace.Id"/>.
    /// </summary>
    public static uint Sweep()
    {
        // the GPU worker sweeps, and a submitting guest thread at a scene's end (SceneGate.SweepEpoch)
        lock (s_sweepLock)
        {
            uint e = ++s_epoch;
            if (!Enabled || GuestMemory.Instance is not { } mem)
            {
                return e;
            }

            foreach (AddressSpace space in mem.Spaces)
            {
                SweepTable(space.Base - TableBytes, e);
            }

            FoldMirrors(mem.MirrorPages, e);
            return e;
        }
    }

    /// <summary>
    /// Folds the marks of [<paramref name="addr"/>, + <paramref name="length"/>) in the address space whose guest base
    /// is <paramref name="spaceBase"/> now, in an epoch of their own: the epoch advances by one and those pages (and the
    /// page after, as a sweep does) get it as their version, their marks cleared; returns it. The rest of the table is
    /// not swept: its marks get the next sweep's version, one later than before, which only makes a consumer re-check
    /// (a stamp taken from now on is this epoch, older than any of them). For a writer that just wrote the range itself
    /// (the renderer's writebacks): a write made there afterwards always gets a newer version than the fold's, also
    /// when the next sweep comes at once (the guest sweeps at a scene's end, before the GPU worker reaches the scene).
    /// </summary>
    public static uint FoldRange(byte* spaceBase, uint addr, uint length)
    {
        lock (s_sweepLock)
        {
            if (!Enabled || length == 0 || spaceBase == null)
            {
                return s_epoch;
            }

            uint version = ++s_epoch;

            byte* t = spaceBase - TableBytes;
            ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
            for (ulong p = addr >> PageShift; p <= last >> PageShift; p++)
            {
                t[p] = 0;
                s_version[p] = version;
            }

            if ((last >> PageShift) + 1 < Pages)
            {
                s_version[(last >> PageShift) + 1] = version;
            }

            if (GuestMemory.Instance is { } mem)
            {
                FoldMirrors(mem.MirrorPages, version);
            }

            return version;
        }
    }

    private static readonly object s_sweepLock = new();

    /// <summary>A mirror block is the same memory as its source (<see cref="GuestMemory.AllocMirror"/>): a page written
    /// through either address in this sweep is written at both.</summary>
    private static void FoldMirrors(ReadOnlySpan<(uint Mirror, uint Source, uint Pages)> mirrors, uint e)
    {
        foreach ((uint mirror, uint source, uint pages) in mirrors)
        {
            for (uint i = 0; i < pages; i++)
            {
                if (s_version[mirror + i] == e)
                {
                    s_version[source + i] = e;
                }
                else if (s_version[source + i] == e)
                {
                    s_version[mirror + i] = e;
                }
            }
        }
    }

    private static void SweepTable(byte* t, uint e)
    {
        fixed (uint* ver = s_version)
        {
            for (uint i = 0; i < Pages; i += 64)
            {
                Vector128<byte> v = Vector128.Load(t + i) | Vector128.Load(t + i + 16) | Vector128.Load(t + i + 32) | Vector128.Load(t + i + 48);
                if (v == Vector128<byte>.Zero)
                {
                    continue;
                }

                for (uint j = i; j < i + 64; j++)
                {
                    if (t[j] == 0)
                    {
                        continue;
                    }

                    t[j] = 0;
                    ver[j] = e;
                    if (j + 1 < Pages)
                    {
                        ver[j + 1] = e;
                    }
                }
            }
        }
    }

    /// <summary>True when a page of [addr, addr + length) is marked in the calling thread's table now (written since
    /// the last <see cref="Sweep"/>, which <see cref="WrittenSince"/> does not see yet).</summary>
    public static bool MarkedNow(uint addr, uint length)
    {
        if (!Enabled)
        {
            return true;
        }

        if (length == 0)
        {
            return false;
        }

        ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
        uint first = addr >> PageShift;
        return new ReadOnlySpan<byte>(Table + first, (int)((last >> PageShift) - first + 1)).IndexOfAnyExcept((byte)0) >= 0;
    }

    /// <summary>
    /// True when a page of [addr, addr + length) may have been written after the sweep <paramref name="stamp"/> was
    /// taken from (see the class remarks for the one-sweep grace). Always true when tracking is off.
    /// </summary>
    /// <summary>
    /// Like <see cref="WrittenSince"/>, but only the writes swept no later than sweep <paramref name="upto"/> count:
    /// the writes the guest made before a point it marked with a sweep (a scene's end), not the ones it made after
    /// while the GPU worker is still behind. <see cref="uint.MaxValue"/>: no bound (<see cref="WrittenSince"/>).
    /// </summary>
    public static bool WrittenBetween(uint addr, uint length, uint stamp, uint upto)
    {
        if (upto == uint.MaxValue)
        {
            return WrittenSince(addr, length, stamp);
        }

        if (!Enabled || stamp == 0)
        {
            return true;
        }

        if (length == 0 || upto < stamp)
        {
            return false;
        }

        ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
        int first = (int)(addr >> PageShift), count = (int)(last >> PageShift) - first + 1;
        return s_version.AsSpan(first, count).IndexOfAnyInRange(stamp, upto) >= 0;
    }

    public static bool WrittenSince(uint addr, uint length, uint stamp)
    {
        if (!Enabled)
        {
            return true;
        }

        if (length == 0)
        {
            return false;
        }

        ulong last = Math.Min((ulong)addr + length - 1, uint.MaxValue);
        int first = (int)(addr >> PageShift), count = (int)(last >> PageShift) - first + 1;
        // any version >= stamp, i.e. outside [0, stamp - 1]
        return stamp == 0 || s_version.AsSpan(first, count).IndexOfAnyExceptInRange(0u, stamp - 1) >= 0;
    }
}
