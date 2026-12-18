namespace VitaSharp.Core.Gpu;

/// <summary>
/// The width the game renders its main scene at (PERF scene viewport line): not measured yet.
/// </summary>
public sealed class SceneViewportStats
{
    /// <summary>One executed GPU command, on the worker, in command order.</summary>
    public void Observe(GpuCommand command)
    {
    }

    /// <summary>The window's line (null without a presented frame with draws) and the start of a new window.</summary>
    public string? Report() => null;
}
