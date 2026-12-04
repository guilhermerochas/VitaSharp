using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

// SceUlobjDbg, which libfiber 3.74 exports to libult (read in the module, study only): puts the process's fibers and libult's
// objects in the table the kernel reads (DebugPerf.UlobjKernel.cs). libfiber asks for the table when it starts, with 0x3FFC
// words; here the first object does. A free word holds the index of the next one times 8 and the header's +8 the first.
public sealed partial class DebugPerf
{
    /// <summary>The index of an object that got no word.</summary>
    internal const uint UlobjNoIndex = 0x1FFFFFFF;

    const uint LibfiberTableSize = 0x3FFC;
    const int ULOBJDBG_ERR_NULL = unchecked((int)0x8001000E), ULOBJDBG_ERR_FULL = unchecked((int)0x8001000C),
        ULOBJDBG_ERR_INVALID = unchecked((int)0x80010016);

    [SnapshotIgnore]
    readonly Lock _userObjects = new();

    /// <summary>The XOR key of word <paramref name="index"/> of a fiber's name (the eight words in libfiber's order).</summary>
    internal static uint UlobjNameKey(int index) => s_ulobjContextKeys[(index + 2) & 7];

    /// <summary>SceUlobjDbg_D7F0F610's work: <paramref name="kind"/> 0 a fiber or ulthread, 1 a runtime, 2 a synchronization
    /// object.</summary>
    internal int AddUserObject(uint address, uint kind, out uint index)
    {
        index = UlobjNoIndex;
        if ((kind & ~3u) != 0 || (address & 7) != 0)
        {
            return ULOBJDBG_ERR_INVALID;
        }

        lock (_userObjects)
        {
            if (!_ulobjStarted && UlobjCreateTable(LibfiberTableSize, UlobjMaxRevision) != 0)
            {
                return ULOBJDBG_ERR_FULL;
            }

            uint free = GuestMemory.R32(_ulobjTable + 8);
            if (free >= _ulobjTableSize)
            {
                return ULOBJDBG_ERR_FULL;
            }

            uint word = _ulobjTable + UlobjTableHeader + free * 4;
            GuestMemory.W32(_ulobjTable + 8, GuestMemory.R32(word) >> 3);
            GuestMemory.W32(word, address | kind | 4);
            index = free;
            return 0;
        }
    }

    /// <summary>SceUlobjDbg_F9C0F5DA's work: frees the word.</summary>
    internal int RemoveUserObject(uint index)
    {
        lock (_userObjects)
        {
            if (!_ulobjStarted || index >= _ulobjTableSize)
            {
                return ULOBJDBG_ERR_INVALID;
            }

            GuestMemory.W32(_ulobjTable + UlobjTableHeader + index * 4, GuestMemory.R32(_ulobjTable + 8) << 3);
            GuestMemory.W32(_ulobjTable + 8, index);
            return 0;
        }
    }

    /// <summary>SceUlobjDbg_D7F0F610(object, kind, uint *index).</summary>
    [Hle]
    int SceUlobjDbg_D7F0F610(uint address, uint kind, uint index)
    {
        if (index == 0)
        {
            return ULOBJDBG_ERR_NULL;
        }

        int result = AddUserObject(address, kind, out uint word);
        if (result != ULOBJDBG_ERR_INVALID)
        {
            GuestMemory.W32(index, word);
        }

        return result;
    }

    /// <summary>SceUlobjDbg_F9C0F5DA(index).</summary>
    [Hle]
    int SceUlobjDbg_F9C0F5DA(uint index) => RemoveUserObject(index);
}
