using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Core.SaveState;

public static partial class SaveStates
{
    /// <summary>The Wi-Fi driver's callback slots (<see cref="WlanState.SaveSlots"/>), since 19/12/2026.</summary>
    private const string WlanSection = "wlan";

    /// <summary>
    /// Puts the state's Wi-Fi callback slots back, once its processes and kernel objects are in place. A state of a build
    /// before the section has them in each process's module; one without those fields either had no slot taken, so both are
    /// free. A slot of a process the state does not have is left free, as the driver frees it when the process ends.
    /// </summary>
    private static void LoadWlanSlots(Emulator emu, int processCount, Dictionary<string, byte[]> sections,
        IReadOnlyDictionary<string, SnapshotLayout> layouts, bool positional)
    {
        List<(int Pid, int Callback)> slots;
        if (sections.TryGetValue(WlanSection, out byte[]? data))
        {
            slots = WlanState.ReadSlots(new SnapshotReader(data));
        }
        else
        {
            slots = [];
            for (int index = 0; index < processCount; index++)
            {
                string name = ProcessPrefix(index) + ModulePrefix + nameof(SystemServicesVsh);
                // the positional format is older than the fields
                if (!positional && sections.TryGetValue(name, out byte[]? module))
                {
                    slots.AddRange(ModuleWlanSlots(module, layouts));
                }
            }
        }

        emu.Vita.Wlan.RestoreSlots(slots.Where(slot => emu.Vita.ByPid(slot.Pid) != null));
    }

    /// <summary>The slots taken in the fields <c>_wlanCallbackOwner</c> (process id + 1, 0 = free) and
    /// <c>_wlanCallbackUid</c> the module of a process had in builds before <see cref="WlanSection"/>.</summary>
    private static List<(int Pid, int Callback)> ModuleWlanSlots(byte[] module, IReadOnlyDictionary<string, SnapshotLayout> layouts)
    {
        int[] owners = [];
        int[] callbacks = [];
        var reader = new SnapshotReader(module) { Layouts = layouts };
        foreach (string field in reader.SavedFields(typeof(SystemServicesVsh).FullName!, []))
        {
            SnapshotReader value = reader.FieldReader();
            if (field == "_wlanCallbackOwner")
            {
                owners = value.ReadArray<int>() ?? [];
            }
            else if (field == "_wlanCallbackUid")
            {
                callbacks = value.ReadArray<int>() ?? [];
            }
        }

        var slots = new List<(int Pid, int Callback)>();
        for (int slot = 0; slot < Math.Min(owners.Length, callbacks.Length); slot++)
        {
            if (owners[slot] != 0)
            {
                slots.Add((owners[slot] - 1, callbacks[slot]));
            }
        }

        return slots;
    }
}
