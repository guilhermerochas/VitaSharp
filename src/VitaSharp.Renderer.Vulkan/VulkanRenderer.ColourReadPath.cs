namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// Which path each programmable-blending draw read the surface colour through, counted per render target (F8
/// targets.txt, <see cref="ColourReadPathOf"/>). On the Vita a fragment reads what the earlier primitives of the same
/// draw wrote; on the host that holds only through
/// <list type="bullet">
/// <item>interlock: the colour as a storage image inside a fragment-shader interlock critical section
/// (VulkanRenderer.Interlock.cs);</item>
/// <item>order: rasterization-order attachment access, or the draw split into pieces with a barrier in between
/// (VulkanRenderer.SingleFetch.cs, the multisampled input fetch and copy paths);</item>
/// </list>
/// else it is undefined: a copy of the colour taken before the draw (every primitive reads the old colour), or an
/// input attachment read without order between the draw's own primitives (either, per pixel and per run).
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>The colour-read path of one programmable-blending draw.</summary>
    internal enum ColourReadPath
    {
        Interlock,
        Order,
        UndefinedCopy,
        UndefinedUnordered,
    }

    /// <summary>The F8 name of each path (targets.txt, <see cref="ColourReadPathOf"/>).</summary>
    internal static string ColourReadPathName(ColourReadPath path) => path switch
    {
        ColourReadPath.Interlock => "interlock",
        ColourReadPath.Order => "order",
        ColourReadPath.UndefinedCopy => "undefined (copy before the draw)",
        _ => "undefined (input attachment without order)",
    };

    /// <summary>Counts a programmable-blending draw's colour-read path on the scene's render target.</summary>
    private void NoteColourRead(ColourReadPath path)
    {
        if (_renderTarget is { } rt)
        {
            rt.ColourReads ??= new int[4];
            rt.ColourReads[(int)path]++;
        }
    }

    /// <summary>The path of a multisampled or one-sample programmable-blending draw from what the draw decided.</summary>
    /// <param name="interlock">the draw renders through pixel interlock</param>
    /// <param name="ordered">its reads are ordered otherwise: rasterization-order access or pieces with barriers</param>
    /// <param name="inputAttachment">it reads the colour as an input attachment (else from a copy)</param>
    internal static ColourReadPath ClassifyColourRead(bool interlock, bool ordered, bool inputAttachment) =>
        interlock ? ColourReadPath.Interlock
        : ordered ? ColourReadPath.Order
        : inputAttachment ? ColourReadPath.UndefinedUnordered
        : ColourReadPath.UndefinedCopy;

    /// <summary>The colour-read paths counted in <paramref name="counts"/> (indexed by <see cref="ColourReadPath"/>): the
    /// path's name alone when every draw took one path, else "name count" for each, comma-separated; null without any.</summary>
    internal static string? ColourReadSummary(int[]? counts)
    {
        if (counts == null)
        {
            return null;
        }

        int kinds = 0;
        int only = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] != 0)
            {
                kinds++;
                only = i;
            }
        }

        if (kinds == 0)
        {
            return null;
        }

        if (kinds == 1)
        {
            return ColourReadPathName((ColourReadPath)only);
        }

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < counts.Length; i++)
        {
            if (counts[i] == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(", ");
            }

            sb.Append(ColourReadPathName((ColourReadPath)i)).Append(' ').Append(counts[i]);
        }

        return sb.ToString();
    }

    /// <summary>The F8 targets.txt note of a surface's colour-read paths; empty when no draw read its colour.</summary>
    internal static string ColourReadNote(int[]? counts) =>
        ColourReadSummary(counts) is { } summary ? $" (colour read in the draw: {summary})" : "";

    /// <summary>The colour-read paths of the draws into every colour surface at <paramref name="address"/> (tests; read
    /// with the GPU queue idle), or null when none read the colour.</summary>
    internal string? ColourReadPathOf(uint address)
    {
        int[]? sum = null;
        foreach (RenderTarget rt in _renderTargets.Values)
        {
            if (rt.Address != address || rt.ColourReads == null)
            {
                continue;
            }

            sum ??= new int[4];
            for (int i = 0; i < sum.Length; i++)
            {
                sum[i] += rt.ColourReads[i];
            }
        }

        return ColourReadSummary(sum);
    }
}
