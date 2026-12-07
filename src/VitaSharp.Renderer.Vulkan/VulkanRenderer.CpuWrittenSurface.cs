using VitaSharp.Core.Memory;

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
/// Colour surfaces whose memory the CPU rewrote after the GPU wrote it. Not handled yet (the behaviour before the fix):
/// the surface keeps its image, nothing is counted or noted.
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

    /// <summary>The F8 targets.txt note of a surface the CPU wrote after the GPU. Not written yet: empty.</summary>
    public static string CpuWriteNote(int reloads, int kept) => "";

    /// <summary>The CPU-write counts of every colour surface at <paramref name="address"/>. Not counted yet: zero.</summary>
    internal (int Reloads, int Kept) CpuWriteCounts(uint address) => (0, 0);

    /// <summary>The first dirty-page epoch whose writes are the CPU's. Writebacks are not folded yet: the scene's stamp.</summary>
    public static uint CpuWriteStamp(uint memStamp, uint writebackEpoch) => memStamp;

    /// <summary>Whether a scene beginning on the surface loads memory instead of the surface's pixels. Never yet.</summary>
    public static bool CpuWriteReplaces(CpuSurfaceWrite write, bool pixelsInMemory) => false;
}
