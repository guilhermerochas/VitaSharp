using VitaSharp.Core.SaveState;

namespace VitaSharp.Core.Compat;

/// <summary>Save states: the pending lines of both sides and the ring register (the callbacks are the session's).</summary>
[GenerateSnapshot, SnapshotIgnoreFields("ArmInterrupt", "PspInterruptLevel")]
public sealed partial class CompatMailbox
{
}

/// <summary>Save states: the shared SRAM's words.</summary>
[GenerateSnapshot]
public sealed partial class CompatSharedSram
{
}
