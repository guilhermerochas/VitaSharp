using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace VitaSharp.Tests;

/// <summary>
/// The crash record's signal handlers, the rest of what a fault in generated code leaves (<see cref="NativeCrashRecord"/>):
/// the guest r0-r14 of the state in the record (and in the next start's line, as the Windows line has them), the line
/// the handler writes to stderr itself once the fault is fatal (a test host has no next start to read the record), and
/// the macOS read-back of the block's guest code through mach_vm_read_overwrite (block clean or dirty, as Linux's
/// process_vm_readv). libc's write and mach_vm_read_overwrite are fakes here: the macOS path is the one without
/// <c>linuxSyscalls</c>, which the sandbox (ARM64) and the System V thunk (x86-64 on Windows) run.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const uint FakeMachTask = 0x1203;

    private static uint MemBaseOffset()
    {
        CpuState* probe = CpuState.Allocate();
        uint offset = (uint)((byte*)&probe->MemBase - (byte*)probe);
        CpuState.Free(probe);
        return offset;
    }

    private static void SetGuestRegisters(CpuState* state)
    {
        for (int i = 0; i < 15; i++)
        {
            state->R[i] = 0xA0000000u + (uint)i * 0x111u;
        }
    }

    private static uint[] ExpectedGuestRegisters()
    {
        uint[] registers = new uint[15];
        for (int i = 0; i < 15; i++)
        {
            registers[i] = 0xA0000000u + (uint)i * 0x111u;
        }

        return registers;
    }

    /// <summary>The stderr line the handler fills, as expected for these values.</summary>
    private static void AssertStderrLine(string line, ulong pc, ulong address, ulong arenaOffset, uint blockKey, uint r15, uint thumb)
    {
        Assert.StartsWith(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"FATAL native exception (crash record): signal 0x0B at pc 0x{pc:X16} address 0x{address:X16} generated code +0x{arenaOffset:X8} guest block 0x{blockKey:X8} thread 0x"), line);
        Assert.Contains($" guest R15=0x{r15:X8} thumb={thumb}", line);
        uint[] guest = ExpectedGuestRegisters();
        Assert.Contains($" r0=0x{guest[0]:X8} r1=0x{guest[1]:X8}", line);
        Assert.Contains($" r12=0x{guest[12]:X8} sp=0x{guest[13]:X8} lr=0x{guest[14]:X8} (hex;", line);
        Assert.EndsWith("native-crash.bin)\n", line);
        Assert.Equal(NativeCrashRecord.s_lineTemplateText.Length, line.Length);
    }

    [Arm64SandboxFact]
    public void TheArm64CrashHandlerRecordsGuestRegistersReadsMacGuestCodeAndWritesItsLine()
    {
        if (Arm64Runner.Native)
        {
            return; // a device: the self-test (VITASHARP_DEBUG_NATIVE_CRASH=jit) runs the real handler
        }

        EnsureGuestPages();
        ExecutableMemory code = NativeRuntime.Instance.Code;
        using var rig = new CrashRecordRig();
        ulong arenaLo = (ulong)code.ExecBase;
        NativeCrashRecord.PrepareDataForTests(rig.Data, arenaLo, arenaLo + ExecutableMemory.ReserveSize, rig.Table, Arm64Sandbox.FakeStub);
        *(ulong*)(rig.Data + NativeCrashRecord.DataWriteFn) = Arm64Sandbox.FakeStub;
        *(ulong*)(rig.Data + NativeCrashRecord.DataMachReadFn) = Arm64Sandbox.FakeStub;
        *(uint*)(rig.Data + NativeCrashRecord.DataMachTask) = FakeMachTask;
        uint guestCodeWord = NativeCrashRecord.SelfTestGuestCode(out byte* guestCode);
        NativeCrashRecord.WriteEntries(rig.Table, rig.TableEntries, 0x1F80, 0x1A0, NativeCrashRecord.SelfTestBlock | 1, guestCodeWord);
        (uint r15, uint thumb) = NativeCrashRecord.StateOffsets();
        uint memBase = MemBaseOffset();
        SignalFrameLayout layout = SignalFrameLayout.LinuxArm64;
        byte* handler = code.Place(_ => NativeCrashRecord.EmitHandlerArm64(layout, (ulong)rig.Page, (ulong)rig.Data, r15, thumb, linuxSyscalls: false, memBase));
        using var sandbox = new Arm64Sandbox();
        using var frame = new SignalFrame();
        try
        {
            ulong pc = arenaLo + 0x2000;
            frame.State->R[15] = 0x81000120;
            frame.State->Thumb = 1;
            frame.State->MemBase = guestCode - NativeCrashRecord.SelfTestBlock;
            SetGuestRegisters(frame.State);
            frame.State->R[15] = 0x81000120;
            byte* mc = frame.Context + layout.Mcontext;
            *(ulong*)(frame.Info + layout.SiAddr) = 0xDEA0;
            *(ulong*)(mc + layout.Pc) = pc;
            *(ulong*)(mc + layout.StateReg) = (ulong)frame.State;
            var lines = new List<string>();
            (ulong Task, ulong Address, ulong Size) machRead = default;
            sandbox.FakeFunction = (x0, x1, x2, x3) =>
            {
                if (x0 == 2 && x1 == (ulong)(rig.Data + NativeCrashRecord.DataLine))
                {
                    lines.Add(System.Text.Encoding.ASCII.GetString((byte*)x1, (int)x2));
                    return x2;
                }

                if (x0 == FakeMachTask)
                {
                    // mach_vm_read_overwrite: the bytes into the page, their count into *outsize (x4)
                    machRead = (x0, x1, x2);
                    Buffer.MemoryCopy((void*)x1, (void*)x3, x2, x2);
                    *(ulong*)(rig.Page + NativeCrashRecord.OffIovLocal) = x2;
                    return 0;
                }

                return 0; // the previous handler: returns with the pc unchanged
            };
            sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Equal(((ulong)FakeMachTask, (ulong)guestCode, 8UL), machRead);
            *(uint*)(rig.Page + NativeCrashRecord.OffArch) = NativeCrashRecord.ArchArm64;
            Assert.True(rig.Parse(out NativeCrashRecord.CrashRecord record));
            Assert.Equal(ExpectedGuestRegisters(), record.GuestRegisters);
            Assert.Equal(guestCodeWord, record.GuestCode);
            Assert.Equal(guestCodeWord, record.GuestCodeNow);
            string full = NativeCrashRecord.FormatLine(record);
            Assert.Contains(NativeCrashRecord.FormatGuestState(0x81000120, 1, "x19", (ulong)frame.State) + NativeCrashRecord.FormatGuestRegisters(ExpectedGuestRegisters()) + ", block clean", full);
            string line = Assert.Single(lines);
            AssertStderrLine(line, pc, 0xDEA0, 0x2000, NativeCrashRecord.SelfTestBlock | 1, 0x81000120, 1);

            // the guest rewrote the block's code: dirty
            guestCode[0] = 0x02;
            lines.Clear();
            sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.True(rig.Parse(out record));
            Assert.Contains(", block dirty (", NativeCrashRecord.FormatLine(record));
            Assert.Single(lines);

            // outside the arena, the runtime takes the fault (moves the pc): no line, no guest registers
            *(ulong*)(mc + layout.Pc) = 0x4000;
            lines.Clear();
            sandbox.FakeFunction = (x0, x1, x2, _) =>
            {
                if (x0 == 2)
                {
                    lines.Add("write");
                    return x2;
                }

                *(ulong*)((byte*)x2 + layout.Mcontext + layout.Pc) = 0x5000;
                return 0;
            };
            sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Empty(lines);
            Assert.Equal(NativeCrashRecord.StateEmpty, rig.State);
        }
        finally
        {
            NativeMemory.Free(guestCode);
        }
    }

    [NativeFact]
    public void TheX64CrashHandlerRecordsGuestRegistersReadsMacGuestCodeAndWritesItsLine()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the thunk is a Windows x64 caller; a Linux host runs the real handler (the child-process test)
        }

        EnsureGuestPages();
        ExecutableMemory code = NativeRuntime.Instance.Code;
        using var rig = new CrashRecordRig();
        ulong arenaLo = (ulong)code.ExecBase;
        SignalFrameLayout layout = SignalFrameLayout.LinuxX64;
        // cell: [0] writes, [1] fd, [2] buffer, [3] length, [4] mach task, [5] address, [6] size, [7] previous handler's pc step
        ulong* cell = (ulong*)NativeMemory.AllocZeroed(64);
        byte* write = code.Place(rip => Assemble(rip, a =>
        {
            a.mov(rax, (ulong)cell);
            a.inc(__qword_ptr[rax]);
            a.mov(__qword_ptr[rax + 8], rdi);
            a.mov(__qword_ptr[rax + 16], rsi);
            a.mov(__qword_ptr[rax + 24], rdx);
            a.mov(rax, rdx);
            a.ret();
        }));
        byte* machRead = code.Place(rip => Assemble(rip, a =>
        {
            a.mov(rax, (ulong)cell);
            a.mov(__qword_ptr[rax + 32], rdi);
            a.mov(__qword_ptr[rax + 40], rsi);
            a.mov(__qword_ptr[rax + 48], rdx);
            a.mov(__qword_ptr[r8], rdx);
            a.mov(rdi, rcx);
            a.mov(rcx, rdx);
            a.rep.movsb();
            a.xor(eax, eax);
            a.ret();
        }));
        byte* previous = code.Place(rip => Assemble(rip, a =>
        {
            a.mov(rax, (ulong)cell);
            a.mov(rcx, __qword_ptr[rax + 56]);
            a.add(__qword_ptr[rdx + layout.Mcontext + layout.Pc], rcx);
            a.ret();
        }));
        NativeCrashRecord.PrepareDataForTests(rig.Data, arenaLo, arenaLo + ExecutableMemory.ReserveSize, rig.Table, (ulong)previous);
        *(ulong*)(rig.Data + NativeCrashRecord.DataWriteFn) = (ulong)write;
        *(ulong*)(rig.Data + NativeCrashRecord.DataMachReadFn) = (ulong)machRead;
        *(uint*)(rig.Data + NativeCrashRecord.DataMachTask) = FakeMachTask;
        uint guestCodeWord = NativeCrashRecord.SelfTestGuestCode(out byte* guestCode);
        NativeCrashRecord.WriteEntries(rig.Table, rig.TableEntries, 0x2000, 0x40, NativeCrashRecord.SelfTestBlock | 1, guestCodeWord);
        (uint r15, uint thumb) = NativeCrashRecord.StateOffsets();
        uint memBase = MemBaseOffset();
        byte* handler = code.Place(rip => NativeCrashRecord.EmitHandlerX64(rip, layout, (ulong)rig.Page, (ulong)rig.Data, r15, thumb, linuxSyscalls: false, memBase));
        byte* thunk = code.Place(rip => Assemble(rip, a =>
        {
            a.push(rdi);
            a.push(rsi);
            a.push(rbx);
            a.mov(rdi, rcx);
            a.mov(rsi, rdx);
            a.mov(rdx, r8);
            a.mov(rax, (ulong)handler);
            a.call(rax);
            a.pop(rbx);
            a.pop(rsi);
            a.pop(rdi);
            a.ret();
        }));
        var call = (delegate* unmanaged<long, byte*, byte*, void>)thunk;
        using var frame = new SignalFrame();
        try
        {
            ulong pc = arenaLo + 0x2010;
            SetGuestRegisters(frame.State);
            frame.State->R[15] = 0x81000120;
            frame.State->Thumb = 1;
            frame.State->MemBase = guestCode - NativeCrashRecord.SelfTestBlock;
            byte* mc = frame.Context + layout.Mcontext;
            *(ulong*)(frame.Info + layout.SiAddr) = 0xDEA0;
            *(ulong*)(mc + layout.Pc) = pc;
            *(ulong*)(mc + layout.StateReg) = (ulong)frame.State;
            call(11, frame.Info, frame.Context);
            Assert.Equal(new ulong[] { FakeMachTask, (ulong)guestCode, 8UL }, new[] { cell[4], cell[5], cell[6] });
            Assert.True(rig.Parse(out NativeCrashRecord.CrashRecord record));
            Assert.Equal(ExpectedGuestRegisters(), record.GuestRegisters);
            Assert.Equal(guestCodeWord, record.GuestCodeNow);
            Assert.Contains(NativeCrashRecord.FormatGuestRegisters(ExpectedGuestRegisters()) + ", block clean", NativeCrashRecord.FormatLine(record));
            Assert.Equal(1UL, cell[0]);
            Assert.Equal(2UL, cell[1]);
            Assert.Equal((ulong)(rig.Data + NativeCrashRecord.DataLine), cell[2]);
            string line = System.Text.Encoding.ASCII.GetString((byte*)cell[2], (int)cell[3]);
            AssertStderrLine(line, pc, 0xDEA0, 0x2010, NativeCrashRecord.SelfTestBlock | 1, 0x81000120, 1);

            // dirty guest code
            guestCode[0] = 0x02;
            call(11, frame.Info, frame.Context);
            Assert.True(rig.Parse(out record));
            Assert.Contains(", block dirty (", NativeCrashRecord.FormatLine(record));
            Assert.Equal(2UL, cell[0]);

            // outside the arena, the runtime takes it: no line; with the pc unchanged: fatal, one line
            cell[7] = 4;
            *(ulong*)(mc + layout.Pc) = 0x4000;
            call(11, frame.Info, frame.Context);
            Assert.Equal(NativeCrashRecord.StateEmpty, rig.State);
            Assert.Equal(2UL, cell[0]);
            cell[7] = 0;
            *(ulong*)(mc + layout.Pc) = 0x4000;
            call(11, frame.Info, frame.Context);
            Assert.Equal(NativeCrashRecord.StateFatal, rig.State);
            Assert.Equal(3UL, cell[0]);
            Assert.True(rig.Parse(out record));
            Assert.Null(record.GuestRegisters);
        }
        finally
        {
            NativeMemory.Free(cell);
            NativeMemory.Free(guestCode);
        }
    }
}
