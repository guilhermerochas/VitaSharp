using VitaSharp.Core.Kernel;
using VitaSharp.Core.SaveState;

namespace VitaSharp.Core;

/// <summary>
/// Kernel objects in a save state, by UID (the snapshot primitives live in VitaSharp.Common, which cannot see the
/// kernel). In the VitaSharp.Core namespace so that every type of the core, and the code the snapshot generator writes
/// for it, finds them without a using.
/// </summary>
public static class SnapshotKernelObjects
{
    public static void WriteKernelObject(this SnapshotWriter w, KernelObject? o)
    {
        w.Write(o?.Uid ?? 0);
    }

    public static T? ReadKernelObject<T>(this SnapshotReader r) where T : KernelObject
    {
        int uid = r.ReadInt32();
        return uid == 0 ? null : r.Objects?.Get<T>(uid);
    }
}
