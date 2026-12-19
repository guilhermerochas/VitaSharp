using VitaSharp.Core.Firmware;
using VitaSharp.Core.Memory;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// NID_28CF3F83 of np_matching2.suprx 3.74 (decompiled, study only): the system apps hand the library a 4-byte
/// option word, which it keeps with a flag that it was set (its bit 0 changes how the library's request path
/// answers; sceNpMatching2Init then also moves the signaling port to 9307). NID_B096B7A9 and NID_40585786 set and
/// read the library's signaling port (9305 until set, and again after sceNpMatching2Term).
/// </summary>
public sealed partial class NpMatching2
{
    const int ERR_NULL_OPTION = unchecked((int)0x80550C0A);
    const int ERR_NULL_PORT = unchecked((int)0x80550E15);

    /// <summary>The signaling port np_matching2 starts with (0x2459).</summary>
    const ushort DefaultSignalingPort = 9305;

    /// <summary>The signaling port sceNpMatching2Init sets when the option word of NID_28CF3F83 has bit 0 (0x245B).</summary>
    const ushort InternalOptionSignalingPort = 9307;

    /// <summary>The signaling port sceNpMatching2Init sets for the titles the module itself lists (0x2756).</summary>
    const ushort ListedTitleSignalingPort = 10070;

    /// <summary>The library np_matching2.suprx exports, whose module holds the list of titles.</summary>
    const string FirmwareLibrary = "SceNpMatching2";

    /// <summary>The signaling port NID_B096B7A9 set.</summary>
    [SnapshotMissing] // states of builds before it: the call did not exist, so the port was the default
    ushort _signalingPort = DefaultSignalingPort;

    /// <summary>The option word NID_28CF3F83 was given, and whether it was.</summary>
    [SnapshotMissing] // states of builds before it: the call did not exist, so it was never set
    uint _internalOption;

    [SnapshotMissing]
    bool _internalOptionSet;

    internal (uint Option, bool Set) InternalOption() => (_internalOption, _internalOptionSet);

    /// <summary>
    /// The signaling port sceNpMatching2Init leaves (and why, for the log). np_matching2.suprx 3.74 (study only): after
    /// the library context is made, an option word with bit 0 (NID_28CF3F83) sets 9307; then, starting signaling, it reads
    /// the process's title ID (sceAppMgrAppParamGetString 12) and sets 10070 (0x2756) when it matches (strncmp, 9
    /// characters) one of the title literals in the module, so that port wins over 9307. The list is the installed
    /// module's own data (<see cref="FirmwareModuleData.TitleIds"/>): the HLE keeps none, and without the firmware module
    /// no title is listed. Comparing title IDs is allowed here: the firmware decides by them (fixed data of the module).
    /// </summary>
    (ushort Port, string Reason) SignalingPortAtInit()
    {
        ushort port = _signalingPort;
        string reason = "unchanged";
        if (_internalOptionSet && (_internalOption & 1) != 0)
        {
            port = InternalOptionSignalingPort;
            reason = $"option word 0x{_internalOption:X} has bit 0";
        }

        // a module made outside an emulator (tests of the library alone) has no process: no title and no firmware
        if (Emu is null)
        {
            return (port, reason);
        }

        string title = ProcessTitleId();
        if (title.Length is > 0 and <= FirmwareModuleData.TitleIdLength
            && FirmwareModuleData.TitleIds(Emu.Options.FsRoot, FirmwareLibrary, Emu.Options.Model).Contains(title, StringComparer.Ordinal))
        {
            port = ListedTitleSignalingPort;
            reason = $"title {title} is listed in the firmware module";
        }

        return (port, reason);
    }

    /// <summary>The title ID sceAppMgrAppParamGetString(0, 12) gives this process: param.sfo's TITLE_ID, else the
    /// title the emulator runs.</summary>
    string ProcessTitleId()
    {
        if (Emu.ParamSfo?.Values.TryGetValue("TITLE_ID", out object? value) == true && value is string sfoTitle)
        {
            return sfoTitle;
        }

        return Emu.TitleId;
    }

    /// <summary>NID_28CF3F83(const uint32_t *option): keeps the word; 0x80550C0A for NULL.</summary>
    [Hle(Nid = 0x28CF3F83, Library = "SceNpMatching2")]
    int NID_28CF3F83(uint option)
    {
        if (option == 0)
        {
            return ERR_NULL_OPTION;
        }

        _internalOption = GuestMemory.R32(option);
        _internalOptionSet = true;
        return 0;
    }

    /// <summary>NID_B096B7A9(uint16_t port): sets the signaling port; 0.</summary>
    [Hle(Nid = 0xB096B7A9, Library = "SceNpMatching2")]
    int NID_B096B7A9(uint port)
    {
        lock (_lock)
        {
            _signalingPort = (ushort)port;
        }

        return 0;
    }

    /// <summary>NID_40585786(uint16_t *port): the signaling port; 0x80550E15 for NULL.</summary>
    [Hle(Nid = 0x40585786, Library = "SceNpMatching2")]
    int NID_40585786(Ptr<ushort> port)
    {
        if (port.IsNull)
        {
            return ERR_NULL_PORT;
        }

        lock (_lock)
        {
            port.Value = _signalingPort;
        }

        return 0;
    }
}
