using Silk.NET.Vulkan;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>Whether a new pipeline came from the title's driver cache, as the driver answers it.</summary>
internal enum DriverCacheAnswer
{
    /// <summary>The driver gave no answer (before Vulkan 1.3, or feedback it left invalid).</summary>
    Unknown,

    /// <summary>Found in the cache: nothing new to save.</summary>
    Hit,

    /// <summary>Compiled now.</summary>
    Miss,
}

/// <summary>Reads VkPipelineCreationFeedback.</summary>
internal static class DriverCacheAnswers
{
    /// <summary>The answer in the feedback's flags; every other bit is undefined without the valid bit.</summary>
    public static DriverCacheAnswer From(PipelineCreationFeedbackFlags flags)
    {
        if ((flags & PipelineCreationFeedbackFlags.ValidBit) == 0)
        {
            return DriverCacheAnswer.Unknown;
        }

        return (flags & PipelineCreationFeedbackFlags.ApplicationPipelineCacheHitBit) != 0 ? DriverCacheAnswer.Hit : DriverCacheAnswer.Miss;
    }
}
