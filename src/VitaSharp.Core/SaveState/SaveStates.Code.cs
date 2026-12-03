using VitaSharp.Core.Memory;

namespace VitaSharp.Core.SaveState;

public static partial class SaveStates
{
    /// <summary>
    /// Puts the memory blocks of a state that hold one of <paramref name="addresses"/> into <paramref name="memory"/>, and
    /// nothing else of the state: what a tool needs to read the game's code. Only the memory of the state's first process
    /// and what every process shares. Returns how many blocks it loaded.
    /// </summary>
    public static int LoadMemoryAt(Stream state, GuestMemory memory, IReadOnlyCollection<uint> addresses)
    {
        using var reader = new SaveStateReader(state);
        Dictionary<uint, GuestMemory.Block> wanted = [];
        int loaded = 0;
        while (reader.Next(out string name, out _))
        {
            if (name == BlocksSection)
            {
                foreach (GuestMemory.Block b in GuestMemory.ReadBlockTable(new SnapshotReader(reader.ReadAll())))
                {
                    if (addresses.Any(address => address - b.Address < b.Size))
                    {
                        wanted[b.Address] = b;
                    }
                }

                continue;
            }

            bool wordPages = name.StartsWith(WordPagesMemPrefix, StringComparison.Ordinal);
            if ((!wordPages && !name.StartsWith(MemPrefix, StringComparison.Ordinal)) || name.Contains('@', StringComparison.Ordinal))
            {
                continue;
            }

            uint start = Convert.ToUInt32(name[(wordPages ? WordPagesMemPrefix : MemPrefix).Length..], 16);
            if (!wanted.TryGetValue(start, out GuestMemory.Block? saved))
            {
                continue;
            }

            if (memory.TryAllocAt(saved.Address, saved.Size, saved.Name) == 0 && !memory.MapFixed(saved.Address, saved.Size, saved.Name))
            {
                throw new SnapshotException($"memory block 0x{saved.Address:X8} of the state does not fit in the guest memory");
            }

            memory.RestoreContents(memory.FindBlock(saved.Address)!, reader.ReadAll(), wordPages);
            loaded++;
        }

        return loaded;
    }
}
