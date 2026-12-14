using VitaSharp.Core.Gpu;
using VitaSharp.Core.Gxm;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>How much of a colour surface's own memory the CPU wrote after the GPU last wrote it.</summary>
public enum CpuSurfaceWrite
{
    None,
    /// <summary>Some of its whole pages.</summary>
    Part,
    /// <summary>Every whole page it owns.</summary>
    Whole,
}

/// <summary>
/// Colour surfaces whose memory the CPU rewrote after the GPU wrote it (fila 0++g). On the Vita the GPU has no surface
/// cache: a scene's tiles load what the memory holds when the scene begins, so a game that fills a surface's memory by
/// the CPU (a video frame, a loading screen, software-drawn UI, or simply a new surface allocated over memory an older
/// one used) renders over that content. The renderer keeps each surface as an image, and loaded memory only when the
/// image was created: a surface reused at the same address (same size and format, or a new size seeded from the older
/// one's pixels) kept the older rendering over what the CPU wrote since. The TestGame's swizzle cases found it: a
/// 64x48 ABGR surface created where the render-to-texture case's 64x64 surface had been returned all 2,816 words
/// outside its rectangle as that older rendering.
///
/// The dirty pages tell the CPU's writes apart from the renderer's own writebacks (which mark the pages too) by folding
/// each writeback's marks as soon as it lands, before the frame's signals release the guest
/// (<see cref="NoteWritebackFolded"/>): a mark or a later version there is a write made after it. Only the pages wholly inside
/// the surface count, not the first one (the first and last pages are shared with whatever lies next to it, and a
/// write near a page's end marks the following page: <see cref="OverwrittenSinceRendered"/>). A surface without a
/// whole page of its own is never reloaded. The surface is reloaded from memory when every page it owns was written,
/// or when some were and the rest of memory already holds its pixels (written back); a partial write into a surface
/// whose pixels are only on the GPU keeps them (loading memory would bring back stale pixels around the write) and is
/// counted in the F8 targets.txt. Vita3K (renderer/src/vulkan/surface_cache.cpp) protects the surface's pages and only
/// stops sampling a dirty surface as a texture; it does not reload it either, the memory-mapped mode reads memory
/// directly as the console does.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>[start, end) of the pages wholly inside [<paramref name="address"/>, + <paramref name="bytes"/>) past
    /// the first one; empty (end &lt;= start) when there is none.</summary>
    public static (ulong Start, ulong End) OwnedPages(uint address, ulong bytes)
    {
        const ulong Page = 1UL << DirtyPages.PageShift;
        ulong start = (address + Page - 1 & ~(Page - 1)) + Page;
        ulong end = address + bytes & ~(Page - 1);
        return (start, end);
    }

    /// <summary>The F8 targets.txt note of a surface the CPU wrote after the GPU: how many of its scenes started from
    /// that memory (reloaded) and how many partial writes over GPU-only pixels were kept; empty when the CPU never
    /// did.</summary>
    public static string CpuWriteNote(int reloads, int kept) =>
        reloads == 0 && kept == 0 ? "" : $" (memory written by the CPU after the GPU: reloaded {reloads}x, kept {kept}x)";

    /// <summary>The CPU-write counts of every colour surface at <paramref name="address"/>, summed (tests; read with the
    /// GPU queue idle).</summary>
    internal (int Reloads, int Kept) CpuWriteCounts(uint address)
    {
        int reloads = 0;
        int kept = 0;
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            if (rt.Address == address)
            {
                reloads += rt.CpuReloads;
                kept += rt.CpuWritesKept;
            }
        }

        return (reloads, kept);
    }

    /// <summary>The first dirty-page epoch whose writes are the CPU's and newer than the surface's last scene: past
    /// that scene's begin stamp and past the sweep that folded the latest writeback into its memory.</summary>
    public static uint CpuWriteStamp(uint memStamp, uint writebackEpoch) => Math.Max(memStamp, writebackEpoch + 1);

    /// <summary>Whether a scene beginning on the surface loads memory instead of the surface's pixels.</summary>
    public static bool CpuWriteReplaces(CpuSurfaceWrite write, bool pixelsInMemory) =>
        write == CpuSurfaceWrite.Whole || (write == CpuSurfaceWrite.Part && pixelsInMemory);

    /// <summary>How much of the surface's own pages the CPU wrote after its last scene and writeback.</summary>
    private CpuSurfaceWrite CpuWroteSurface(RenderTarget rt)
    {
        if (!DirtyPages.Enabled || rt.MemStamp == 0 || rt.Address == 0)
        {
            return CpuSurfaceWrite.None;
        }

        int bpp = Formats.ColorBytesPerPixel(rt.ColorFormat);
        if (bpp <= 0)
        {
            return CpuSurfaceWrite.None;
        }

        (ulong start, ulong end) = OwnedPages(rt.Address, (ulong)rt.Stride * (uint)bpp * rt.Height);
        return CpuWrotePages(rt, start, end);
    }

    /// <summary>How many of the pages [<paramref name="start"/>, <paramref name="end"/>) the CPU wrote after the surface's
    /// last scene and writeback.</summary>
    private static CpuSurfaceWrite CpuWrotePages(RenderTarget rt, ulong start, ulong end)
    {
        if (end <= start || end > uint.MaxValue)
        {
            return CpuSurfaceWrite.None;
        }

        // no sweep here: one now would fold the CPU's marks into the version of the writeback's fold
        uint stamp = CpuWriteStamp(rt.MemStamp, rt.WritebackEpoch);
        if (!PagesWritten((uint)start, (uint)(end - start), stamp, rt.MemStamp))
        {
            return CpuSurfaceWrite.None;
        }

        const uint Page = 1u << DirtyPages.PageShift;
        for (ulong page = start; page < end; page += Page)
        {
            if (!PagesWritten((uint)page, Page, stamp, rt.MemStamp))
            {
                return CpuSurfaceWrite.Part;
            }
        }

        return CpuSurfaceWrite.Whole;
    }

    /// <summary>Whether a texture inside a surface reads memory instead of the surface's pixels after the CPU wrote
    /// there. Memory must hold the surface's pixels too, so nothing the GPU drew is lost. The writeback stores rows, which
    /// is what a linear texture reads; a tiled or swizzled one reads memory only when the CPU wrote all of it.</summary>
    public static bool TextureReadsCpuWrite(CpuSurfaceWrite write, bool pixelsInMemory, bool linear) =>
        pixelsInMemory && (write == CpuSurfaceWrite.Whole || (write == CpuSurfaceWrite.Part && linear));

    /// <summary>
    /// The CPU wrote the memory a texture reads inside a written-back surface after that writeback landed: a render target
    /// was freed and its memory holds a texture now. <see cref="OverwrittenSinceRendered"/> cannot tell these writes from
    /// the writeback's own page marks; the epoch of the writeback's fold can. While a writeback of the range is still on
    /// its way the surface's pixels are used: it would land over the CPU's bytes.
    /// </summary>
    private bool CpuRewroteTexture(RenderTarget rt, uint addr, ulong bytes, bool linear)
    {
        if (!DirtyPages.Enabled || !rt.WrittenBack || rt.MemStamp == 0 || rt.MemVersion != rt.Version)
        {
            return false;
        }

        ulong surfaceEnd = rt.Address + (ulong)rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height;
        uint first = Math.Max(addr, rt.Address);
        ulong last = Math.Min(addr + bytes, surfaceEnd);
        if (last <= first)
        {
            return false;
        }

        (ulong start, ulong end) = OwnedPages(first, last - first);
        if (!TextureReadsCpuWrite(CpuWrotePages(rt, start, end), pixelsInMemory: true, linear) || PendingWritebackFrame(first, last) != null)
        {
            return false;
        }

        TexturesReadOverTargets++;
        if (!rt.CpuTextureNoted)
        {
            rt.CpuTextureNoted = true;
            Log.Info($"[gpu] texture 0x{addr:X8} lies in render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} fmt 0x{rt.ColorFormat:X8}, whose memory the CPU wrote after the GPU did: read from memory");
        }

        return true;
    }

    /// <summary>Texture units read from memory because the CPU wrote over the surface they lie in (tests).</summary>
    internal long TexturesReadOverTargets { get; private set; }

    /// <summary>Written in a version from <paramref name="stamp"/> on, up to the bound of the scene being processed
    /// (<see cref="GpuQueue.ReadBound"/>); without a bound, also the marks the next sweep will fold, when that sweep's
    /// version is past the scene's begin (<paramref name="memStamp"/>): a writeback's fold clears its pages' marks, so
    /// a mark there is a later write.</summary>
    private static bool PagesWritten(uint addr, uint length, uint stamp, uint memStamp)
    {
        uint bound = GpuQueue.ReadBound;
        if (DirtyPages.WrittenBetween(addr, length, stamp, bound))
        {
            return true;
        }

        return bound == uint.MaxValue && DirtyPages.Epoch + 1 >= memStamp && DirtyPages.MarkedNow(addr, length);
    }

    /// <summary>The CPU's writes since the GPU's replace the surface's pixels (<see cref="CpuWriteReplaces"/>); a
    /// partial write kept over GPU-only pixels is counted when <paramref name="countKept"/>.</summary>
    private bool CpuWriteReplacesPixels(RenderTarget rt, bool countKept)
    {
        CpuSurfaceWrite write = CpuWroteSurface(rt);
        if (write == CpuSurfaceWrite.None)
        {
            return false;
        }

        bool replaces = CpuWriteReplaces(write, rt.MemVersion == rt.Version);
        if (!replaces && countKept)
        {
            rt.CpuWritesKept++;
        }

        if (_loggedCpuWrittenTargets.Add((rt.Address, rt.Width, rt.Height, replaces)))
        {
            Log.Info($"[gpu] render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} fmt 0x{rt.ColorFormat:X8}: the CPU wrote {(write == CpuSurfaceWrite.Whole ? "all" : "part")} of its memory after the GPU did; " +
                (replaces ? "the next scene loads the memory" : "its pixels are only on the GPU, kept"));
        }

        return replaces;
    }

    private readonly HashSet<(uint, uint, uint, bool)> _loggedCpuWrittenTargets = new();

    /// <summary>A scene begins on a surface the renderer already holds: what the CPU wrote into its memory since is
    /// what the tiles load.</summary>
    private void ReloadIfCpuWritten(RenderTarget rt)
    {
        if (!CpuWriteReplacesPixels(rt, countKept: true))
        {
            return;
        }

        rt.CpuReloads++;
        if (TracingScenes || s_traceVis)
        {
            TraceLine($"[scene] render target 0x{rt.Address:X8} {rt.Width}x{rt.Height} reloaded from memory: the CPU wrote it after the GPU (present={_presentCount})");
        }

        UploadSurfaceFromGuest(rt);
    }

    /// <summary>
    /// Folds the page marks a writeback just left, before the frame's signals release the guest
    /// (<see cref="DirtyPages.FoldRange"/>: an epoch of their own, nothing else swept), and stamps every
    /// surface over that memory with the version (<see cref="RenderTarget.WritebackEpoch"/>): a mark the CPU leaves
    /// there afterwards is a newer write. Called with the writeback's address space active.
    /// </summary>
    private void NoteWritebackFolded(RtWriteback writeback)
    {
        if (!DirtyPages.Enabled)
        {
            return;
        }

        ulong start = writeback.Address;
        ulong end = start + (ulong)writeback.GuestStride * writeback.Rows;
        if (end <= start || end > uint.MaxValue)
        {
            return;
        }

        uint version = DirtyPages.FoldRange(GuestMemory.Base, writeback.Address, (uint)(end - start));
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            ulong rtEnd = rt.Address + (ulong)rt.Stride * (uint)Formats.ColorBytesPerPixel(rt.ColorFormat) * rt.Height;
            if (rt.Address < end && start < rtEnd)
            {
                rt.WritebackEpoch = version;
            }
        }

        NoteStencilWriteback(start, end, version);
    }
}
