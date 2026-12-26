namespace VitaSharp.Renderer.Vulkan;

/// <summary>The shaders of games this process translated: loading work, for the detector of a game that waits for input and
/// the phone's start screen.</summary>
public static class TranslatedShaders
{
    private static long s_count;

    /// <summary>Shaders the translator wrote in this process (the ones from a shader pack do not count).</summary>
    public static long Count => Interlocked.Read(ref s_count);

    internal static void Add() => Interlocked.Increment(ref s_count);
}
