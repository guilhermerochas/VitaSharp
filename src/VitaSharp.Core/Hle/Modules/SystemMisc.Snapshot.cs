using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Hle.Modules;

[GenerateSnapshot]
public sealed partial class SystemMisc
{
    /// <summary>The power callbacks this process registered: the system's registry (<see cref="Kernel.PowerCallbacks"/>)
    /// takes them back with a loaded state. A shell brought up from a state lost them, and with them its POWER and PS
    /// buttons.</summary>
    [SnapshotMissing] // states of builds before it: the running session's registrations stay
    readonly List<int> _powerCallbacks = [];

    void AfterSnapshotLoad()
    {
        if (_powerCallbacks.Count > 0)
        {
            Emu.Vita.Power.Callbacks.Restore(Emu, _powerCallbacks);
        }
    }
}
