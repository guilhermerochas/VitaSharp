namespace VitaSharp.Renderer.Vulkan;

/// <summary>F8 capture: the z/w range of the vertices of the measured draws (not wired yet).</summary>
public sealed partial class VulkanRenderer
{
    /// <summary>The last "[clip-zw]" line (tests).</summary>
    internal string? LastClipZwLine { get; private set; }

    /// <summary>Draws that ran the position range variant of their vertex shader (tests).</summary>
    internal long ClipZwDrawsMeasured { get; private set; }

    /// <summary>Logs the window's "[clip-zw]" line.</summary>
    internal void FlushClipZw()
    {
    }
}
