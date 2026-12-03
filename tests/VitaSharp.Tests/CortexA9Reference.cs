using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UnicornEngine.Const;
using UcArm = UnicornEngine.Const.Arm;

namespace VitaSharp.Tests;

/// <summary>
/// One Unicorn (QEMU) Cortex-A9 in user mode with VFP/NEON on, used as the reference of single instructions. Every
/// instruction runs at its own address (QEMU keeps the translation of an address), so one instance serves a whole test.
/// The managed binding has no uc_ctl (the CPU model) and throws on every undefined instruction, hence the direct calls.
/// </summary>
internal sealed unsafe partial class CortexA9Reference : IDisposable
{
    public const uint CodeBase = 0x0040_0000, CodeSize = 0x20_0000, DataBase = 0x0020_0000, DataSize = 0x4000;

    /// <summary>How the instruction ended.</summary>
    public enum Outcome
    {
        Completed, Undefined, Svc, Breakpoint, MemoryFault, Other
    }

    private const int RegisterCount = 15 + 1 + 1 + 32 + 1;
    private const int CpsrSlot = 0, CoreSlot = 1, FpscrSlot = 16, DoubleSlot = 17, PcSlot = 49;
    private const int ErrorReadUnmapped = 6, ErrorWriteUnmapped = 7, ErrorFetchUnmapped = 8, ErrorInvalidInstruction = 10, ErrorFetchProtected = 14;
    private const int InterruptSvc = 2, InterruptBreakpoint = 7;

    private static readonly int[] s_ids = BuildIds();
    private static uint s_interrupt;
    private static int s_remaining;
    private readonly ulong[] _values = new ulong[RegisterCount + 1];
    private nint _uc;

    public CortexA9Reference()
    {
        Check(uc_open(Common.UC_ARCH_ARM, Common.UC_MODE_ARM, out _uc));
        // UC_CTL_WRITE(UC_CTL_CPU_MODEL, 1)
        Check(uc_ctl(_uc, Common.UC_CTL_CPU_MODEL | (1 << 26) | (Common.UC_CTL_IO_WRITE << 30), UcArm.UC_CPU_ARM_CORTEX_A9));
        Check(uc_mem_map(_uc, CodeBase, CodeSize, Common.UC_PROT_ALL));
        Check(uc_mem_map(_uc, DataBase, DataSize, Common.UC_PROT_READ | Common.UC_PROT_WRITE));
        Check(uc_hook_add(_uc, out _, Common.UC_HOOK_INTR, (void*)(delegate* unmanaged<nint, uint, void*, void>)&OnInterrupt, null, 1, 0));
        // Unicorn's own instruction limit lets a branch into code it translated before run on: count here instead
        Check(uc_hook_add(_uc, out _, Common.UC_HOOK_CODE, (void*)(delegate* unmanaged<nint, ulong, uint, void*, void>)&OnInstruction, null, 1, 0));
        s_remaining = int.MaxValue;
        uint[] enableVfp =
        [
            0xEE110F50, // mrc p15, 0, r0, c1, c0, 2
            0xE380060F, // orr r0, r0, #0xF00000
            0xEE010F50, // mcr p15, 0, r0, c1, c0, 2
            0xF57FF06F, // isb
            0xE3A00101, // mov r0, #0x40000000
            0xEEE80A10, // vmsr fpexc, r0
            0xE59F0000, // ldr r0, [pc, #0]
            0xEA000000, // b over the literal
            TlsReadOnly,
            0xEE0D0F70, // mcr p15, 0, r0, c13, c0, 3 (TPIDRURO, only written by the kernel)
        ];
        ReadOnlySpan<byte> code = MemoryMarshal.AsBytes<uint>(enableVfp);
        Write(CodeBase, code);
        Check(uc_emu_start(_uc, CodeBase, CodeBase + (uint)code.Length, 0, 0));
    }

    /// <summary>TPIDRURO as the kernel set it.</summary>
    public const uint TlsReadOnly = 0x8123_4560;

    /// <summary>The address of a scratch instruction (MCR/MRC of TPIDRURW), outside the code under test.</summary>
    private const uint ScratchCode = CodeBase + 0x100;

    /// <summary>TPIDRURW, which user code reads and writes: it has no register id in Unicorn. Uses R0 of the values set.</summary>
    public uint Tls
    {
        get => RunTlsAccess(ScratchCode, 0xEE1D0F50);
        set
        {
            Cpsr = 0x10;
            Core[0] = value;
            RunTlsAccess(ScratchCode + 16, 0xEE0D0F50);
        }
    }

    /// <summary>TPIDRURW after a run, with the registers the run left still readable.</summary>
    public uint ReadTlsKeepingState()
    {
        ulong[] values = (ulong[])_values.Clone();
        uint tls = Tls;
        values.CopyTo(_values, 0);
        return tls;
    }

    private uint RunTlsAccess(uint address, uint instruction)
    {
        Write(address, BitConverter.GetBytes(instruction));
        Cpsr = 0x10;
        Outcome outcome = Run(address, thumb: false, 1);
        return outcome == Outcome.Completed ? (uint)Core[0] : throw new InvalidOperationException($"TPIDRURW access: {outcome}");
    }

    public uint Cpsr
    {
        get => (uint)_values[CpsrSlot];
        set => _values[CpsrSlot] = value;
    }

    public uint Fpscr
    {
        get => (uint)_values[FpscrSlot];
        set => _values[FpscrSlot] = value;
    }

    public uint Pc => (uint)_values[PcSlot];

    public Span<ulong> Core => _values.AsSpan(CoreSlot, 15);

    public Span<ulong> Doubles => _values.AsSpan(DoubleSlot, 32);

    public void Write(uint address, ReadOnlySpan<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            Check(uc_mem_write(_uc, address, p, (nuint)bytes.Length));
        }
    }

    /// <summary>Writes an instruction. A branch tried before may have translated the old bytes there.</summary>
    public void WriteCode(uint address, ReadOnlySpan<byte> bytes)
    {
        Write(address, bytes);
        // UC_CTL_WRITE(UC_CTL_TB_REMOVE_CACHE, 2)
        Check(uc_ctl_range(_uc, Common.UC_CTL_TB_REMOVE_CACHE | (2 << 26) | (Common.UC_CTL_IO_WRITE << 30), address, address + (uint)bytes.Length));
    }

    public void Read(uint address, Span<byte> bytes)
    {
        fixed (byte* p = bytes)
        {
            Check(uc_mem_read(_uc, address, p, (nuint)bytes.Length));
        }
    }

    /// <summary>Runs <paramref name="count"/> instructions at <paramref name="address"/> from the register values set,
    /// and reads the registers back.</summary>
    public Outcome Run(uint address, bool thumb, int count)
    {
        _values[PcSlot] = address;
        Transfer(write: true);
        s_interrupt = 0;
        s_remaining = count;
        int error = uc_emu_start(_uc, address | (thumb ? 1u : 0), CodeBase + CodeSize - 4, 0, 0);
        Array.Clear(_values);
        Transfer(write: false);
        if (s_interrupt != 0)
        {
            return s_interrupt switch
            {
                InterruptSvc => Outcome.Svc,
                InterruptBreakpoint => Outcome.Breakpoint,
                _ => Outcome.Other,
            };
        }

        return error switch
        {
            0 => Outcome.Completed,
            // the next instruction: a branch outside the mapped code completed
            ErrorFetchUnmapped or ErrorFetchProtected => Outcome.Completed,
            ErrorInvalidInstruction => Outcome.Undefined,
            ErrorReadUnmapped or ErrorWriteUnmapped => Outcome.MemoryFault,
            _ => Outcome.Other,
        };
    }

    public void Dispose()
    {
        if (_uc != 0)
        {
            _ = uc_close(_uc);
            _uc = 0;
        }
    }

    private void Transfer(bool write)
    {
        void** pointers = stackalloc void*[RegisterCount];
        fixed (int* ids = s_ids)
        fixed (ulong* values = _values)
        {
            for (int i = 0; i < RegisterCount; i++)
            {
                pointers[i] = values + i;
            }

            Check(write ? uc_reg_write_batch(_uc, ids, pointers, RegisterCount) : uc_reg_read_batch(_uc, ids, pointers, RegisterCount));
        }
    }

    /// <summary>The CPSR goes first: R13/R14 are banked by its mode.</summary>
    private static int[] BuildIds()
    {
        var ids = new List<int> { UcArm.UC_ARM_REG_CPSR };
        for (int r = 0; r < 13; r++)
        {
            ids.Add(UcArm.UC_ARM_REG_R0 + r);
        }

        ids.Add(UcArm.UC_ARM_REG_SP);
        ids.Add(UcArm.UC_ARM_REG_LR);
        ids.Add(UcArm.UC_ARM_REG_FPSCR);
        for (int d = 0; d < 32; d++)
        {
            ids.Add(UcArm.UC_ARM_REG_D0 + d);
        }

        ids.Add(UcArm.UC_ARM_REG_PC);
        return ids.ToArray();
    }

    [UnmanagedCallersOnly]
    private static void OnInstruction(nint uc, ulong address, uint size, void* userData)
    {
        if (--s_remaining < 0)
        {
            _ = uc_emu_stop(uc);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnInterrupt(nint uc, uint number, void* userData)
    {
        s_interrupt = number;
        _ = uc_emu_stop(uc);
    }

    private static void Check(int error, [CallerArgumentExpression(nameof(error))] string call = "")
    {
        if (error != 0)
        {
            throw new InvalidOperationException($"Unicorn error {error}: {call}");
        }
    }

    [LibraryImport("unicorn")] private static partial int uc_open(int arch, int mode, out nint uc);
    [LibraryImport("unicorn")] private static partial int uc_close(nint uc);
    // uc_ctl and uc_hook_add are variadic; their arguments are passed like a normal call on x64
    [LibraryImport("unicorn")] private static partial int uc_ctl(nint uc, int control, nint value);
    [LibraryImport("unicorn", EntryPoint = "uc_ctl")] private static partial int uc_ctl_range(nint uc, int control, ulong begin, ulong end);
    [LibraryImport("unicorn")] private static partial int uc_hook_add(nint uc, out nint hook, int type, void* callback, void* userData, ulong begin, ulong end);
    [LibraryImport("unicorn")] private static partial int uc_mem_map(nint uc, ulong address, nuint size, int permissions);
    [LibraryImport("unicorn")] private static partial int uc_mem_write(nint uc, ulong address, void* bytes, nuint size);
    [LibraryImport("unicorn")] private static partial int uc_mem_read(nint uc, ulong address, void* bytes, nuint size);
    [LibraryImport("unicorn")] private static partial int uc_reg_write_batch(nint uc, int* ids, void** values, int count);
    [LibraryImport("unicorn")] private static partial int uc_reg_read_batch(nint uc, int* ids, void** values, int count);
    [LibraryImport("unicorn")] private static partial int uc_emu_start(nint uc, ulong begin, ulong until, ulong timeout, nuint count);
    [LibraryImport("unicorn")] private static partial int uc_emu_stop(nint uc);
}
