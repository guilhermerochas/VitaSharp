using VitaSharp.Core;
using VitaSharp.Core.Memory;

namespace VitaSharp.Tests;

/// <summary>
/// Gives back the guest memory a test system leaves. Guest memory is one per process and outlives every test: the
/// emulator frees what its processes allocated, but a call made from the test's own thread (no process) allocates for
/// the system (<see cref="GuestMemory.Block.Owner"/> 0) and nothing frees that. The blocks piled up until they covered the
/// fixed addresses of later tests. What existed before the scope stays (the blocks tests share), and so does what a
/// process that is still running owns. Systems can overlap (two consoles, one that ends during another), and a block does
/// not say which one asked for it: the last scope to end frees what all of them left. The "guest" collection is serial.
/// </summary>
internal sealed class GuestMemoryScope
{
    private static readonly HashSet<GuestMemory.Block> s_before = [];
    private static int s_open;
    private static bool s_threadLeft;
    private readonly GuestMemory _memory;
    private bool _ended;

    public GuestMemoryScope(GuestMemory memory)
    {
        _memory = memory;
        if (s_open++ == 0)
        {
            s_before.UnionWith(memory.Blocks());
        }
    }

    /// <summary>Ends the scope after <paramref name="system"/> was disposed. Its guest threads have left by then; if one
    /// still runs, the memory it may read stays.</summary>
    public void End(Emulator system)
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        s_threadLeft |= !system.Vita.Processes.All(process => process.Kernel.WaitAllThreadsExit(5000));
        if (--s_open > 0)
        {
            return;
        }

        if (!s_threadLeft)
        {
            FreeNewBlocks();
        }

        s_threadLeft = false;
        s_before.Clear();
    }

    private void FreeNewBlocks()
    {
        foreach (GuestMemory.Block block in _memory.Blocks())
        {
            if (block.Owner == 0 && !s_before.Contains(block))
            {
                using AddressSpace.Activation space = AddressSpace.Use(block.Space ?? _memory.Primary);
                _memory.Free(block.Address);
            }
        }
    }
}
