using VitaSharp.Core.Gxm;

namespace VitaSharp.Renderer.Vulkan;

/// <summary>
/// What the renderer keeps per guest program object goes with the program. The shaders resolved for a program's draws and
/// the combinations predicted when it was created are keyed by the object, and a program the game releases and creates
/// again is another object: every one was kept until the renderer ended, with its attributes and entries. The shader
/// modules and pipelines are keyed by content and stay, so an entry looked up again is made again without compiling.
/// </summary>
public sealed unsafe partial class VulkanRenderer
{
    /// <summary>Draw signatures kept (they hold the program object's hash, not the object): past this many the set
    /// starts again, and a signature seen again asks the prefetch for a pipeline that is already there.</summary>
    private const int MaxSeenDrawSignatures = 65536;

    private long _releasedProgramsSeen;
    private long _releasedEntriesDropped;

    /// <summary>GPU thread, every 256 presents: nothing to do (one read) unless the guest released a program since. A draw
    /// submitted before the release makes its entry again when it runs, and the next sweep after a release drops it.</summary>
    private void DropReleasedPrograms()
    {
        long released = GxmPatchedProgram.ReleasedCount;
        if (released == _releasedProgramsSeen)
        {
            return;
        }

        _releasedProgramsSeen = released;
        int before = HeldProgramEntries;
        foreach ((GxmVertexProgram Program, ulong Hints) key in _vsCache.Keys)
        {
            if (key.Program.Released)
            {
                _vsCache.Remove(key);
            }
        }

        foreach ((GxmFragmentProgram Program, ulong Hints) key in _fsCache.Keys)
        {
            if (key.Program.Released)
            {
                _fsCache.Remove(key);
            }
        }

        foreach (KeyValuePair<GxmFragmentProgram, GxmProgramInfo?> entry in _loadedFragmentPrograms)
        {
            if (entry.Key.Released)
            {
                _loadedFragmentPrograms.TryRemove(entry.Key, out _);
            }
        }

        foreach (KeyValuePair<(GxmFragmentProgram Program, KnownScene Scene), byte> entry in _queuedCombinations)
        {
            if (entry.Key.Program.Released)
            {
                _queuedCombinations.TryRemove(entry.Key, out _);
            }
        }

        ForgetReleased(_vsMemo);
        ForgetReleased(_fsMemo);
        if (_seenDrawSignatures.Count > MaxSeenDrawSignatures)
        {
            _seenDrawSignatures.Clear();
        }

        _releasedEntriesDropped += Math.Max(0, before - HeldProgramEntries);
    }

    private static void ForgetReleased(ShaderMemo[] memos)
    {
        foreach (ShaderMemo memo in memos)
        {
            if (memo.Program is GxmPatchedProgram { Released: true })
            {
                memo.Program = null;
                memo.Entry = null;
            }
        }
    }
}
