using System.Globalization;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// np_basic.suprx 3.74's init and its friend and block lists (study of its code): one "initialised" byte that
/// sceNpBasicInit and the system's init (NID_999CC1E9) set after opening the NP service's client, and sceNpBasicTerm
/// clears; a second init is 0x80551D05, a call without it 0x80551D04 (before any argument is looked at). The counts
/// refuse a NULL count, the entries a NULL entries or retrieved, a zero num or a start past 99 (0x80551D02); then the
/// service is asked (requests 0x90007/0x90008 for the friends, an SceNpId of 0x24 bytes per entry). The emulated
/// service has no friends and nothing blocked: both lists are empty, as before.
/// </summary>
public sealed partial class NpSocial
{
    const uint BASIC_LAST_START = 99;

    /// <summary>Set when a save state of a build that did not keep the "initialised" byte is loaded: the game may have
    /// initialised the library before it, so the lists answer without the check, as that build did, until the game
    /// calls sceNpBasicInit or sceNpBasicTerm again.</summary>
    [SnapshotMissing(true)]
    bool _basicInitUnknown;

    /// <summary>The list calls the capture reports: how many, and the last one that failed (F8, context.txt).</summary>
    [SnapshotMissing]
    int _basicListRequests;

    [SnapshotMissing]
    int _basicLastListError;

    [SnapshotMissing]
    string? _basicLastListErrorCall;

    bool BasicInitialized => _basicSystemInitialized || _basicInitUnknown;

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicInit(uint opt)
    {
        if (_basicSystemInitialized)
        {
            return BASIC_SYSTEM_ALREADY;
        }

        _basicSystemInitialized = true;
        _basicInitUnknown = false;
        return 0;
    }

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicTerm()
    {
        if (!BasicInitialized)
        {
            return BASIC_SYSTEM_NOT_INITIALIZED;
        }

        _basicSystemInitialized = false;
        _basicInitUnknown = false;
        return 0;
    }

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicGetFriendListEntryCount(Ptr<uint> count) => ListCount("sceNpBasicGetFriendListEntryCount", count);

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicGetFriendListEntries(uint start, uint entries, uint num, Ptr<uint> retrieved) =>
        ListEntries("sceNpBasicGetFriendListEntries", start, entries, num, retrieved);

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicGetBlockListEntryCount(Ptr<uint> count) => ListCount("sceNpBasicGetBlockListEntryCount", count);

    [Hle(Cost = HleCost.ServiceCall)]
    int sceNpBasicGetBlockListEntries(uint start, uint entries, uint num, Ptr<uint> retrieved) =>
        ListEntries("sceNpBasicGetBlockListEntries", start, entries, num, retrieved);

    /// <summary>A list's entry count: the emulated service's lists are empty.</summary>
    int ListCount(string call, Ptr<uint> count)
    {
        int result = !BasicInitialized ? BASIC_SYSTEM_NOT_INITIALIZED
            : count.IsNull ? BASIC_INVALID_ARGUMENT
            : 0;
        if (result == 0)
        {
            count.Value = 0;
        }

        return ListAnswered(call, result);
    }

    /// <summary>A list's entries from <paramref name="start"/>: none, the lists are empty.</summary>
    int ListEntries(string call, uint start, uint entries, uint num, Ptr<uint> retrieved)
    {
        int result = !BasicInitialized ? BASIC_SYSTEM_NOT_INITIALIZED
            : entries == 0 || num == 0 || retrieved.IsNull || start > BASIC_LAST_START ? BASIC_INVALID_ARGUMENT
            : 0;
        if (result == 0)
        {
            retrieved.Value = 0;
        }

        return ListAnswered(call, result);
    }

    int ListAnswered(string call, int result)
    {
        _basicListRequests++;
        if (result < 0)
        {
            _basicLastListError = result;
            _basicLastListErrorCall = call;
        }

        return result;
    }

    /// <summary>The capture's (F8, context.txt) SceNpBasic line: whether the library is initialised, how many list
    /// calls the program made and the last error they got.</summary>
    internal string BasicCaptureLine()
    {
        string state = _basicSystemInitialized ? "initialized"
            : _basicInitUnknown ? "initialized before the loaded state (not kept by its build)"
            : "not initialized";
        string line = string.Create(CultureInfo.InvariantCulture, $"np basic: {state}, list requests {_basicListRequests}");
        if (_basicLastListErrorCall is { } call)
        {
            line += string.Create(CultureInfo.InvariantCulture, $", last list error 0x{_basicLastListError:X8} ({call})");
        }

        return line;
    }

    /// <summary>The line for <paramref name="emu"/>'s program, if it has the SceNpBasic module.</summary>
    internal static string? BasicCaptureLine(Emulator emu) =>
        emu.Hle.Modules.OfType<NpSocial>().FirstOrDefault()?.BasicCaptureLine();
}
