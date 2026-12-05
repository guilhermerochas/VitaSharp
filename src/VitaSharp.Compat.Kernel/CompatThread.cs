using VitaSharp.Core.Compat.Allegrex;

namespace VitaSharp.Core.Compat.Kernel;

/// <summary>A thread's state in the compat kernel.</summary>
public enum CompatThreadStatus
{
    /// <summary>Created, or ended: it runs again after a start.</summary>
    Dormant,
    Ready,
    Running,
    Waiting,
}

/// <summary>One thread of the compat kernel: what it was created with, its scheduling state and, while it does not run,
/// its registers.</summary>
public sealed class CompatThread(int uid, string name, uint entry, int priority, uint stackAddress, uint stackSize, uint attributes, uint globalPointer)
{
    /// <summary>The thread uses the VFPU: its registers are part of the context.</summary>
    public const uint AttributeVfpu = 0x00004000;

    /// <summary>The stack is not filled with 0xFF when the thread starts.</summary>
    public const uint AttributeNoFillStack = 0x00100000;

    private const int VfpuRegisterCount = 128;

    private readonly uint[] _gpr = new uint[32];
    private readonly uint[] _fpr = new uint[32];
    private readonly uint[]? _vfpu = (attributes & AttributeVfpu) != 0 ? new uint[VfpuRegisterCount] : null;
    private readonly uint[]? _vfpuControl = (attributes & AttributeVfpu) != 0 ? new uint[AllegrexCore.VfpuControlCount] : null;
    private uint _hi;
    private uint _lo;
    private uint _fcr31;

    public int Uid => uid;

    public string Name => name;

    public uint Entry => entry;

    public int Priority { get; set; } = priority;

    public uint StackAddress => stackAddress;

    public uint StackSize => stackSize;

    public uint Attributes => attributes;

    /// <summary>$gp at its start.</summary>
    public uint GlobalPointer => globalPointer;

    public CompatThreadStatus Status { get; set; }

    /// <summary>What the thread waits for, while it does.</summary>
    public CompatWait Wait { get; set; } = new();

    /// <summary>The callbacks the thread made, oldest first; never changed in place (the F8 reads them).</summary>
    internal CompatCallback[] Callbacks { get; set; } = [];

    /// <summary>The first callback to run; null when none was notified.</summary>
    internal CompatCallback? NotifiedCallback => Array.Find(Callbacks, callback => callback.NotifyCount != 0);

    /// <summary>The callbacks the thread is in, the innermost on top.</summary>
    internal Stack<CompatCallbackFrame> Frames { get; } = [];

    /// <summary>The wake-ups that came while the thread was not asleep.</summary>
    public int WakeupCount { get; set; }

    /// <summary>The order among the ready threads of one priority (lower runs first).</summary>
    public long ReadyOrder { get; set; }

    /// <summary>The module start or stop the thread runs; null for the title's own threads.</summary>
    internal CompatModuleCall? ModuleCall { get; set; }

    public uint ExitStatus { get; set; } = CompatKernelError.Dormant;

    /// <summary>The saved general registers (current only while the thread does not run).</summary>
    public uint[] Gpr => _gpr;

    /// <summary>Where the thread goes on.</summary>
    internal uint Pc { get; set; }

    /// <summary>The registers of a fresh start at the entry point.</summary>
    public void ResetContext(uint stackPointer, uint k0, uint returnAddress)
    {
        Wait = new CompatWait();
        Frames.Clear();
        Array.Clear(_gpr);
        Array.Clear(_fpr);
        _hi = 0;
        _lo = 0;
        _fcr31 = 0;
        Pc = entry;
        _gpr[26] = k0;
        _gpr[28] = globalPointer;
        _gpr[29] = stackPointer;
        _gpr[30] = stackPointer;
        _gpr[31] = returnAddress;
        if (_vfpu != null && _vfpuControl != null)
        {
            Array.Clear(_vfpu);
            Array.Clear(_vfpuControl);
            _vfpuControl[AllegrexCore.VfpuSPrefix] = AllegrexCore.VfpuIdentityPrefix;
            _vfpuControl[AllegrexCore.VfpuTPrefix] = AllegrexCore.VfpuIdentityPrefix;
        }
    }

    internal static CompatThread? Transfer(CompatStateStream stream, CompatThread? thread)
    {
        return stream.Object(
            thread,
            kept => new CompatThread(
                stream.Value(kept?.Uid ?? 0),
                stream.Name(kept?.Name),
                stream.Value(kept?.Entry ?? 0),
                stream.Value(kept?.Priority ?? 0),
                stream.Value(kept?.StackAddress ?? 0),
                stream.Value(kept?.StackSize ?? 0),
                stream.Value(kept?.Attributes ?? 0),
                stream.Value(kept?.GlobalPointer ?? 0)),
            kept => kept.Transfer(stream));
    }

    private void Transfer(CompatStateStream stream)
    {
        stream.Fixed(_gpr);
        stream.Fixed(_fpr);
        if (_vfpu != null && _vfpuControl != null)
        {
            stream.Fixed(_vfpu);
            stream.Fixed(_vfpuControl);
        }

        _hi = stream.Value(_hi);
        _lo = stream.Value(_lo);
        _fcr31 = stream.Value(_fcr31);
        Pc = stream.Value(Pc);
        Status = stream.Value(Status);
        Wait = CompatWait.Transfer(stream, Wait);
        WakeupCount = stream.Value(WakeupCount);
        ReadyOrder = stream.Value(ReadyOrder);
        ExitStatus = stream.Value(ExitStatus);
        ModuleCall = CompatModuleCall.Transfer(stream, ModuleCall);
        Callbacks = [.. stream.Items(Callbacks, callback => CompatCallback.Transfer(stream, callback)!)];

        stream.Stack(Frames, frame => CompatCallbackFrame.Transfer(stream, frame)!);
    }

    /// <summary>Takes the registers off the core (never between a branch and its delay slot).</summary>
    public void SaveContext(AllegrexCore core)
    {
        core.Gpr.CopyTo(_gpr, 0);
        core.Fpr.CopyTo(_fpr, 0);
        _hi = core.Hi;
        _lo = core.Lo;
        Pc = core.Pc;
        _fcr31 = core.Fcr31;
        if (_vfpu == null || _vfpuControl == null)
        {
            return;
        }

        for (int i = 0; i < _vfpu.Length; i++)
        {
            _vfpu[i] = core.ReadVfpuRegister(i);
        }

        for (int i = 0; i < _vfpuControl.Length; i++)
        {
            _vfpuControl[i] = core.ReadVfpuControl(i);
        }
    }

    /// <summary>Puts the registers on the core, which goes on at the thread's PC.</summary>
    public void LoadContext(AllegrexCore core)
    {
        _gpr.CopyTo(core.Gpr, 0);
        _fpr.CopyTo(core.Fpr, 0);
        core.Hi = _hi;
        core.Lo = _lo;
        core.Fcr31 = _fcr31;
        if (_vfpu != null && _vfpuControl != null)
        {
            for (int i = 0; i < _vfpu.Length; i++)
            {
                core.WriteVfpuRegister(i, _vfpu[i]);
            }

            for (int i = 0; i < _vfpuControl.Length; i++)
            {
                core.WriteVfpuControl(i, _vfpuControl[i]);
            }
        }

        core.ReturnTo(Pc);
    }
}
