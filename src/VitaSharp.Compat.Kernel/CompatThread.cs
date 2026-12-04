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

/// <summary>What a waiting thread waits for.</summary>
public enum CompatWaitKind
{
    None,

    /// <summary>sceKernelDelayThread: its wake time.</summary>
    Delay,

    /// <summary>sceKernelSleepThread: sceKernelWakeupThread.</summary>
    Sleep,

    /// <summary>sceKernelWaitThreadEnd: the end of thread <see cref="CompatThread.WaitUid"/>.</summary>
    ThreadEnd,

    /// <summary>The start or stop function of module <see cref="CompatThread.WaitUid"/>.</summary>
    Module,

    /// <summary>The count of semaphore <see cref="CompatThread.WaitUid"/>.</summary>
    Semaphore,

    /// <summary>The bits of event flag <see cref="CompatThread.WaitUid"/>.</summary>
    EventFlag,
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
    private uint _pc;
    private uint _fcr31;

    public int Uid => uid;

    public string Name => name;

    public uint Entry => entry;

    public int Priority => priority;

    public uint StackAddress => stackAddress;

    public uint StackSize => stackSize;

    public uint Attributes => attributes;

    public CompatThreadStatus Status { get; set; }

    public CompatWaitKind WaitKind { get; set; }

    /// <summary>The object waited for.</summary>
    public int WaitUid { get; set; }

    /// <summary>The order in which threads began to wait.</summary>
    public long WaitOrder { get; set; }

    /// <summary>The semaphore's count or the event flag's bits the thread wants.</summary>
    public uint WaitValue { get; set; }

    /// <summary>How it wants an event flag's bits.</summary>
    public uint WaitMode { get; set; }

    /// <summary>Where an event flag's bits go as the wait ends; 0: nowhere.</summary>
    public uint WaitResultAddress { get; set; }

    /// <summary>The kernel time at which the wait ends by itself; null: only by its event.</summary>
    public long? WakeTimeUs { get; set; }

    /// <summary>Where the time left of a wait with a timeout is written; 0: nowhere.</summary>
    public uint TimeoutAddress { get; set; }

    /// <summary>The wake-ups that came while the thread was not asleep.</summary>
    public int WakeupCount { get; set; }

    /// <summary>The order among the ready threads of one priority (lower runs first).</summary>
    public long ReadyOrder { get; set; }

    /// <summary>The module start or stop the thread runs; null for the title's own threads.</summary>
    internal CompatModuleCall? ModuleCall { get; set; }

    public uint ExitStatus { get; set; } = CompatKernelError.Dormant;

    /// <summary>The saved general registers (current only while the thread does not run).</summary>
    public uint[] Gpr => _gpr;

    /// <summary>The registers of a fresh start at the entry point.</summary>
    public void ResetContext(uint stackPointer, uint k0, uint returnAddress)
    {
        Array.Clear(_gpr);
        Array.Clear(_fpr);
        _hi = 0;
        _lo = 0;
        _fcr31 = 0;
        _pc = entry;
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

    /// <summary>Takes the registers off the core (never between a branch and its delay slot).</summary>
    public void SaveContext(AllegrexCore core)
    {
        core.Gpr.CopyTo(_gpr, 0);
        core.Fpr.CopyTo(_fpr, 0);
        _hi = core.Hi;
        _lo = core.Lo;
        _pc = core.Pc;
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

        core.ReturnTo(_pc);
    }
}
