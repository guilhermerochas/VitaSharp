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
    /// <summary>A sweep after a new release: the next sweep runs once more even with no new release, for the entries a draw
    /// submitted before the release made again after the first one.</summary>
    private bool _releasedSweepPending;

    /// <summary>GPU thread, every 256 presents. The draw-signature set restarts past its limit whether or not a program
    /// was released (a game that never releases one still meets new signatures). The rest is one read unless the guest
    /// released a program since the last sweep, or the sweep before was the first after a release: a draw submitted before
    /// the release makes its entry again when it runs, and that second sweep drops it.</summary>
    private void DropReleasedPrograms()
    {
        if (_seenDrawSignatures.Count > MaxSeenDrawSignatures)
        {
            _seenDrawSignatures.Clear();
        }

        long released = GxmPatchedProgram.ReleasedCount;
        if (released == _releasedProgramsSeen && !_releasedSweepPending)
        {
            return;
        }

        _releasedSweepPending = released != _releasedProgramsSeen;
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

        foreach (KeyValuePair<ulong, GxmVertexProgram[]> entry in _loadedVertexPrograms)
        {
            if (Array.Exists(entry.Value, IsReleased))
            {
                ForgetReleasedVertexPrograms(entry.Key, entry.Value);
            }
        }

        ForgetReleased(_vsMemo);
        ForgetReleased(_fsMemo);
        _releasedEntriesDropped += Math.Max(0, before - HeldProgramEntries);
    }

    /// <summary>What each collection keyed by a guest program object holds, and the draw signatures (tests).</summary>
    internal readonly record struct ProgramEntryCounts(int VertexShaders, int FragmentShaders, int LoadedFragmentPrograms, int QueuedCombinations, int LoadedVertexPrograms, int DrawSignatures);

    /// <summary>Tests: what each collection keyed by a guest program object holds, and the draw signatures.</summary>
    internal ProgramEntryCounts ProgramEntriesForTests
    {
        get
        {
            int loadedVertexPrograms = 0;
            foreach (KeyValuePair<ulong, GxmVertexProgram[]> entry in _loadedVertexPrograms)
            {
                loadedVertexPrograms += entry.Value.Length;
            }

            return new ProgramEntryCounts(_vsCache.Count, _fsCache.Count, _loadedFragmentPrograms.Count, _queuedCombinations.Count, loadedVertexPrograms, _seenDrawSignatures.Count);
        }
    }

    /// <summary>Tests: runs the sweep of every 256 presents now (GPU thread idle).</summary>
    internal void DropReleasedProgramsForTests() => DropReleasedPrograms();

    /// <summary>Tests: what a draw submitted before its program's release leaves when it runs after the sweep.</summary>
    internal void KeepFragmentProgramForTests(GxmFragmentProgram fragmentProgram) => _loadedFragmentPrograms.TryAdd(fragmentProgram, null);

    /// <summary>Tests: adds draw signatures as many draws of different state would.</summary>
    internal void AddDrawSignaturesForTests(int count)
    {
        for (int i = 0; i < count; i++)
        {
            _seenDrawSignatures.TryAdd(0x8000_0000_0000_0000ul | (uint)i, 0);
        }
    }

    private static bool IsReleased(GxmVertexProgram vertexProgram) => vertexProgram.Released;

    /// <summary>Takes the released objects out of a program's list (the program-load thread may have replaced the list
    /// meanwhile: then the newer list is left as it is, and the next sweep looks at it).</summary>
    private void ForgetReleasedVertexPrograms(ulong programHash, GxmVertexProgram[] list)
    {
        GxmVertexProgram[] kept = Array.FindAll(list, vertexProgram => !vertexProgram.Released);
        if (kept.Length == 0)
        {
            _loadedVertexPrograms.TryRemove(new KeyValuePair<ulong, GxmVertexProgram[]>(programHash, list));
            return;
        }

        _loadedVertexPrograms.TryUpdate(programHash, kept, list);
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
