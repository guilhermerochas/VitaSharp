using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace VitaSharp.Tests;

/// <summary>
/// The crash record's signal handlers (<see cref="NativeCrashRecord"/>: Linux/Android/macOS, ARM64 and x86-64) on
/// hand-made signal frames, without a real signal: the ARM64 one in the sandbox, the x86-64 one through a System V
/// thunk. A fault at a pc in the code arena fills the record (signal, pc, address, registers, arena offset, guest block
/// from the granule table, guest R15/Thumb from the state register) as fatal before the previous handler runs; the
/// previous handler gets the signal's arguments; one that moves the pc (the runtime took the fault) clears the record.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private sealed class CrashRecordRig : IDisposable
    {
        public readonly byte* Page = (byte*)NativeMemory.AllocZeroed(NativeCrashRecord.PageBytes);
        public readonly byte* Data = (byte*)NativeMemory.AllocZeroed(NativeCrashRecord.DataSize);
        public readonly long TableEntries = ExecutableMemory.ReserveSize >> NativeCrashRecord.GranuleShift;
        public readonly byte* Table;

        public CrashRecordRig() => Table = (byte*)NativeMemory.AllocZeroed((nuint)(TableEntries * 16));

        public void Dispose()
        {
            NativeMemory.Free(Page);
            NativeMemory.Free(Data);
            NativeMemory.Free(Table);
        }

        public bool Parse(out NativeCrashRecord.CrashRecord record)
        {
            *(uint*)(Page + NativeCrashRecord.OffMagic) = NativeCrashRecord.RecordMagic;
            *(uint*)(Page + NativeCrashRecord.OffVersion) = NativeCrashRecord.RecordVersion;
            return NativeCrashRecord.TryParse(new ReadOnlySpan<byte>(Page, NativeCrashRecord.PageBytes), out record);
        }

        public uint State => *(uint*)(Page + NativeCrashRecord.OffState);
    }

    [Arm64SandboxFact]
    public void TheArm64CrashHandlerRecordsAFaultInGeneratedCodeAndChains()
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
        NativeCrashRecord.WriteEntries(rig.Table, rig.TableEntries, 0x1F80, 0x1A0, 0x81001234 | 1, 0xBEEF0040);
        (uint r15, uint thumb) = NativeCrashRecord.StateOffsets();
        SignalFrameLayout layout = SignalFrameLayout.LinuxArm64;
        byte* handler = code.Place(_ => NativeCrashRecord.EmitHandlerArm64(layout, (ulong)rig.Page, (ulong)rig.Data, r15, thumb, linuxSyscalls: false));
        using var sandbox = new Arm64Sandbox();
        using var frame = new SignalFrame();
        ulong pc = arenaLo + 0x2000;
        frame.State->R[15] = 0x81001250;
        frame.State->Thumb = 1;
        byte* mc = frame.Context + layout.Mcontext;
        *(ulong*)(frame.Info + layout.SiAddr) = 0xDEA0;
        *(ulong*)(mc + layout.Pc) = pc;
        *(ulong*)(mc + layout.Reg1) = 0x1616;
        *(ulong*)(mc + layout.Reg2) = 0x3030;
        *(ulong*)(mc + layout.StateReg) = (ulong)frame.State;
        uint stateSeenByPrevious = 0;
        ulong[] got = new ulong[3];
        sandbox.FakeFunction = (x0, x1, x2, _) =>
        {
            got[0] = x0;
            got[1] = x1;
            got[2] = x2;
            stateSeenByPrevious = rig.State;
            return 0;
        };
        sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
        Assert.Equal([11UL, (ulong)frame.Info, (ulong)frame.Context], got);
        Assert.Equal(NativeCrashRecord.StateFatal, stateSeenByPrevious);
        Assert.Equal(NativeCrashRecord.StateFatal, rig.State);
        Assert.True(rig.Parse(out NativeCrashRecord.CrashRecord record));
        Assert.Equal(11, record.Signal);
        Assert.Equal(pc, record.Pc);
        Assert.Equal(0xDEA0UL, record.Address);
        Assert.Equal(0x1616UL, record.Reg1);
        Assert.Equal(0x3030UL, record.Reg2);
        Assert.True(record.InArena);
        Assert.Equal(0x2000UL, record.ArenaOffset);
        Assert.Equal(0x81001235u, record.BlockKey);
        Assert.Equal(0x1F80u, record.BlockOffset);
        Assert.Equal(0x81001250u, record.GuestR15);
        Assert.Equal(1u, record.GuestThumb);
        Assert.Equal(0xBEEF0040u, record.GuestCode); // the block table's guest code word, for the next start
        Assert.Equal(0u, record.GuestCodeNow); // no syscalls in the sandbox: nothing read back

        // outside the arena, and the previous handler moves the pc (the runtime took the fault): cleared
        *(ulong*)(mc + layout.Pc) = 0x4000;
        sandbox.FakeFunction = (_, _, x2, _) =>
        {
            stateSeenByPrevious = rig.State;
            *(ulong*)((byte*)x2 + layout.Mcontext + layout.Pc) = 0x5000;
            return 0;
        };
        sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
        Assert.Equal(NativeCrashRecord.StatePending, stateSeenByPrevious);
        Assert.Equal(NativeCrashRecord.StateEmpty, rig.State);

        // outside the arena, the previous handler returns with the pc unchanged (the fault runs again): fatal
        *(ulong*)(mc + layout.Pc) = 0x4000;
        sandbox.FakeFunction = (_, _, _, _) => 0;
        sandbox.Call((ulong)handler, 11, (ulong)frame.Info, (ulong)frame.Context);
        Assert.Equal(NativeCrashRecord.StateFatal, rig.State);
        Assert.True(rig.Parse(out record));
        Assert.False(record.InArena);
        Assert.Equal(uint.MaxValue, record.BlockKey);
    }

    [NativeFact]
    public void TheX64CrashHandlerRecordsAFaultInGeneratedCodeAndChains()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the thunk is a Windows x64 caller; a Linux host runs the real handler (the child-process test)
        }

        EnsureGuestPages();
        ExecutableMemory code = NativeRuntime.Instance.Code;
        using var rig = new CrashRecordRig();
        ulong arenaLo = (ulong)code.ExecBase;
        // the previous handler: records its arguments and the record's state, adds cell[3] to the pc
        ulong* cell = (ulong*)NativeMemory.AllocZeroed(32);
        SignalFrameLayout layout = SignalFrameLayout.LinuxX64;
        byte* previous = code.Place(rip => Assemble(rip, a =>
        {
            a.mov(rax, (ulong)cell);
            a.mov(__qword_ptr[rax], rdi);
            a.mov(__qword_ptr[rax + 8], rdx);
            a.mov(rcx, (ulong)rig.Page);
            a.mov(ecx, __dword_ptr[rcx + NativeCrashRecord.OffState]);
            a.mov(__qword_ptr[rax + 16], rcx);
            a.mov(rcx, __qword_ptr[rax + 24]);
            a.add(__qword_ptr[rdx + layout.Mcontext + layout.Pc], rcx);
            a.ret();
        }));
        NativeCrashRecord.PrepareDataForTests(rig.Data, arenaLo, arenaLo + ExecutableMemory.ReserveSize, rig.Table, (ulong)previous);
        NativeCrashRecord.WriteEntries(rig.Table, rig.TableEntries, 0x2000, 0x40, 0x81000400, 0xCAFE0008);
        (uint r15, uint thumb) = NativeCrashRecord.StateOffsets();
        byte* handler = code.Place(rip => NativeCrashRecord.EmitHandlerX64(rip, layout, (ulong)rig.Page, (ulong)rig.Data, r15, thumb, linuxSyscalls: false));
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
            frame.State->R[15] = 0x81000404;
            frame.State->Thumb = 0;
            byte* mc = frame.Context + layout.Mcontext;
            *(ulong*)(frame.Info + layout.SiAddr) = pc;
            *(ulong*)(mc + layout.Pc) = pc;
            *(ulong*)(mc + layout.Reg1) = 0x7FF0;
            *(ulong*)(mc + layout.Reg2) = 0x7FF8;
            *(ulong*)(mc + layout.StateReg) = (ulong)frame.State;
            call(11, frame.Info, frame.Context);
            Assert.Equal(11UL, cell[0]);
            Assert.Equal((ulong)frame.Context, cell[1]);
            Assert.Equal(NativeCrashRecord.StateFatal, (uint)cell[2]);
            Assert.Equal(NativeCrashRecord.StateFatal, rig.State);
            Assert.True(rig.Parse(out NativeCrashRecord.CrashRecord record));
            Assert.Equal(pc, record.Pc);
            Assert.Equal(pc, record.Address);
            Assert.Equal(0x7FF0UL, record.Reg1);
            Assert.Equal(0x7FF8UL, record.Reg2);
            Assert.Equal(0x2010UL, record.ArenaOffset);
            Assert.Equal(0x81000400u, record.BlockKey);
            Assert.Equal(0x2000u, record.BlockOffset);
            Assert.Equal(0x81000404u, record.GuestR15);
            Assert.Equal(0xCAFE0008u, record.GuestCode);
            Assert.Equal(0u, record.GuestCodeNow);

            // a pc in the arena but in no registered block: fatal, block unknown
            *(ulong*)(mc + layout.Pc) = arenaLo + 0x9000;
            call(11, frame.Info, frame.Context);
            Assert.True(rig.Parse(out record));
            Assert.True(record.InArena);
            Assert.Equal(uint.MaxValue, record.BlockKey);

            // outside the arena, the previous handler moves the pc: pending while it runs, cleared after
            cell[3] = 4;
            *(ulong*)(mc + layout.Pc) = 0x4000;
            call(11, frame.Info, frame.Context);
            Assert.Equal(NativeCrashRecord.StatePending, (uint)cell[2]);
            Assert.Equal(NativeCrashRecord.StateEmpty, rig.State);

            // ... and with the pc unchanged: fatal
            cell[3] = 0;
            *(ulong*)(mc + layout.Pc) = 0x4000;
            call(11, frame.Info, frame.Context);
            Assert.Equal(NativeCrashRecord.StateFatal, rig.State);
        }
        finally
        {
            NativeMemory.Free(cell);
        }
    }
}
