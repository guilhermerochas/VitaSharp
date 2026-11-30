using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The order of the two SIGSEGV handlers in machine code (Linux/Android): the kernel enters the data aborts' handler
/// (<see cref="HostFaultSignals"/>), which chains to the crash record's (<see cref="NativeCrashRecord"/>), which chains
/// to the runtime's. In the other order every data abort would reach the crash record first: one the data aborts'
/// handler resumes by making the page read/write again (the access runs again at the same pc) would be written as a
/// fatal crash, so the next start would log a FATAL "previous session crashed" for a session that only took data
/// aborts, and every resumed one would pay the record's system calls (thread id and name).
/// The sessions open the record first (Runner, EmulationSession) and the data aborts' handler comes with the native
/// runtime; the record installed after it goes behind it. The installers run against a table in place of the kernel's
/// actions (<see cref="KernelSignalActions.s_testTable"/>), in both orders.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    private const ulong FakeRuntimeRestorer = 0x7100;

    /// <summary>The data aborts' block and the crash record's data block of a test, the kernel's actions a table.</summary>
    private sealed class SignalOrderRig : IDisposable
    {
        public readonly KernelSigaction[] Table = new KernelSigaction[65];
        public readonly byte* Block = (byte*)NativeMemory.AllocZeroed(HostFaultSignals.BlockBytes);
        private readonly (nint Block, bool Installed) _savedFaults;
        private readonly nint _savedData;

        public SignalOrderRig(byte* crashData, ulong runtimeHandler)
        {
            Table[KernelSignalActions.Sigsegv] = new KernelSigaction
            {
                Handler = runtimeHandler,
                Flags = KernelSignalActions.SaSiginfo | KernelSignalActions.SaRestorer,
                Restorer = FakeRuntimeRestorer,
            };
            _savedFaults = HostFaultSignals.SwapForTests((nint)Block, installed: false);
            _savedData = (nint)NativeCrashRecord.DataForTests;
            NativeCrashRecord.DataForTests = crashData;
            KernelSignalActions.s_testTable = Table;
        }

        /// <summary>Installs both handlers, the data aborts' one first or second.</summary>
        public void Install(bool dataAbortsFirst, ulong dataAbortsHandler, ulong crashHandler, bool x64)
        {
            if (dataAbortsFirst)
            {
                Assert.True(HostFaultSignals.InstallAction(dataAbortsHandler, x64));
                Assert.True(NativeCrashRecord.InstallLinux(KernelSignalActions.Sigsegv, (byte*)crashHandler, x64));
            }
            else
            {
                Assert.True(NativeCrashRecord.InstallLinux(KernelSignalActions.Sigsegv, (byte*)crashHandler, x64));
                Assert.True(HostFaultSignals.InstallAction(dataAbortsHandler, x64));
            }
        }

        public ulong KernelHandler => Table[KernelSignalActions.Sigsegv].Handler;

        public void Dispose()
        {
            KernelSignalActions.s_testTable = null;
            NativeCrashRecord.DataForTests = (byte*)_savedData;
            HostFaultSignals.SwapForTests(_savedFaults.Block, _savedFaults.Installed);
            NativeMemory.Free(Block);
        }
    }

    private static ulong CrashPrevious(byte* data, int field) => *(ulong*)(data + NativeCrashRecord.DataOld + KernelSignalActions.Sigsegv * 32 + field);

    [Theory]
    [InlineData(false, false)] // the sessions' order: the crash record at the start, the data aborts with the native runtime
    [InlineData(true, false)]  // the data aborts' handler first
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void TheKernelEntersTheDataAbortsHandlerThenTheCrashRecordThenTheRuntimeInEitherInstallOrder(bool dataAbortsFirst, bool x64)
    {
        const ulong Runtime = 0x7000, CrashHandler = 0xC0DE00, DataAbortsHandler = 0xFA1700;
        byte* data = (byte*)NativeMemory.AllocZeroed(NativeCrashRecord.DataSize);
        try
        {
            using var rig = new SignalOrderRig(data, Runtime);
            rig.Install(dataAbortsFirst, DataAbortsHandler, CrashHandler, x64);
            Assert.Equal(DataAbortsHandler, rig.KernelHandler);
            Assert.NotEqual(0UL, rig.Table[KernelSignalActions.Sigsegv].Flags & KernelSignalActions.SaSiginfo);
            Assert.Equal(CrashHandler, HostFaultSignals.PreviousHandler);
            Assert.Equal(Runtime, CrashPrevious(data, 0));
            Assert.Equal(FakeRuntimeRestorer, CrashPrevious(data, 16));
        }
        finally
        {
            NativeMemory.Free(data);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCrashRecordGoesInFrontOfTheKernelsActionWhenTheDataAbortsHandlerIsNotInstalled(bool x64)
    {
        // the other signals (SIGILL, SIGBUS) and SIGSEGV without data aborts: in front of the runtime, as before
        const ulong Runtime = 0x7000, CrashHandler = 0xC0DE00;
        byte* data = (byte*)NativeMemory.AllocZeroed(NativeCrashRecord.DataSize);
        try
        {
            using var rig = new SignalOrderRig(data, Runtime);
            rig.Table[4] = rig.Table[KernelSignalActions.Sigsegv];
            Assert.True(NativeCrashRecord.InstallLinux(KernelSignalActions.Sigsegv, (byte*)CrashHandler, x64));
            Assert.True(NativeCrashRecord.InstallLinux(4, (byte*)CrashHandler, x64));
            Assert.Equal(CrashHandler, rig.KernelHandler);
            Assert.Equal(CrashHandler, rig.Table[4].Handler);
            Assert.Equal(Runtime, CrashPrevious(data, 0));
            Assert.Equal(Runtime, *(ulong*)(data + NativeCrashRecord.DataOld + 4 * 32));
        }
        finally
        {
            NativeMemory.Free(data);
        }
    }

    [Arm64SandboxTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADataAbortInGeneratedCodeLeavesTheCrashRecordEmptyInEitherInstallOrder(bool dataAbortsFirst)
    {
        if (Arm64Runner.Native)
        {
            return; // a device: the real handlers run in the device tests
        }

        EnsureGuestPages();
        Assert.Equal(0, GuestMemory.MappedTable(GuestMemory.Base)[AbortTestAddress >> 12]);
        ExecutableMemory code = NativeRuntime.Instance.Code;
        ulong arenaLo = (ulong)code.ExecBase;
        using var record = new CrashRecordRig();
        NativeCrashRecord.PrepareDataForTests(record.Data, arenaLo, arenaLo + ExecutableMemory.ReserveSize, record.Table, 0);
        using var rig = new SignalOrderRig(record.Data, Arm64Sandbox.FakeStub);
        byte* block = HostFaultSignals.PrepareBlockForTests();
        Assert.Equal((nint)rig.Block, (nint)block);
        HostFaultSignals.AddWindow(GuestMemory.Base);
        byte* dataAborts = code.Place(_ => HostFaultSignals.EmitHandler((ulong)block, (uint)StateLayout.Of(nameof(CpuState.AbortAddr)),
            (uint)StateLayout.Of(nameof(CpuState.AbortStatus)), GuestMemory.MappedTableOffset));
        (uint r15, uint thumb) = NativeCrashRecord.StateOffsets();
        SignalFrameLayout layout = SignalFrameLayout.LinuxArm64;
        byte* crash = code.Place(_ => NativeCrashRecord.EmitHandlerArm64(layout, (ulong)record.Page, (ulong)record.Data, r15, thumb, linuxSyscalls: false));
        rig.Install(dataAbortsFirst, (ulong)dataAborts, (ulong)crash, x64: false);
        ulong pc = arenaLo + 0x40;
        ulong* sites = PublishFakeSite(pc);
        using var sandbox = new Arm64Sandbox();
        using var frame = new SignalFrame();
        int runtimeCalls = 0;
        sandbox.FakeFunction = (_, _, _, _) =>
        {
            runtimeCalls++;
            return 0;
        };
        try
        {
            // a data abort at a fault site on an unmapped guest page: resumed at the site's exit, the record untouched
            byte* mc = frame.Context + layout.Mcontext;
            *(ulong*)(frame.Info + layout.SiAddr) = (ulong)GuestMemory.Base + AbortTestAddress + 4;
            *(ulong*)(mc + layout.Pc) = pc;
            *(ulong*)(mc + layout.StateReg) = (ulong)frame.State;
            sandbox.Call(rig.KernelHandler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Equal(FakeExit, *(ulong*)(mc + layout.Pc));
            Assert.Equal(AbortTestAddress + 4, frame.State->AbortAddr);
            Assert.Equal(NativeCrashRecord.StateEmpty, record.State);
            Assert.Equal(0, runtimeCalls);

            // a fault on a mapped guest page (host code or a guarded block): the page made read/write again
            // (mprotect) and the access runs again at the same pc; in front, the record would keep this as fatal
            ulong protectedPage = 0;
            sandbox.Syscall = (number, x0, _, x2) =>
            {
                Assert.Equal(226UL, number); // mprotect
                Assert.Equal(3UL, x2);       // PROT_READ | PROT_WRITE
                protectedPage = x0;
                return 0;
            };
            *(ulong*)(frame.Info + layout.SiAddr) = (ulong)GuestMemory.Base + DataBase + 8;
            *(ulong*)(mc + layout.Pc) = pc;
            sandbox.Call(rig.KernelHandler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Equal(pc, *(ulong*)(mc + layout.Pc));
            Assert.Equal(((ulong)GuestMemory.Base + DataBase) & ~((ulong)Environment.SystemPageSize - 1), protectedPage);
            Assert.Equal(NativeCrashRecord.StateEmpty, record.State);
            Assert.Equal(0, runtimeCalls);

            // outside every guest window (a managed null reference): through the record to the runtime, which takes it
            *(ulong*)(frame.Info + layout.SiAddr) = 0x10;
            *(ulong*)(mc + layout.Pc) = 0x4000;
            sandbox.FakeFunction = (_, _, x2, _) =>
            {
                runtimeCalls++;
                *(ulong*)((byte*)x2 + layout.Mcontext + layout.Pc) = 0x5000;
                return 0;
            };
            sandbox.Call(rig.KernelHandler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Equal(1, runtimeCalls);
            Assert.Equal(NativeCrashRecord.StateEmpty, record.State);

            // a real crash in the generated code (outside every guest window): still the record's fatal line
            *(ulong*)(mc + layout.Pc) = pc;
            sandbox.FakeFunction = (_, _, _, _) =>
            {
                runtimeCalls++;
                return 0;
            };
            sandbox.Call(rig.KernelHandler, 11, (ulong)frame.Info, (ulong)frame.Context);
            Assert.Equal(2, runtimeCalls);
            Assert.Equal(NativeCrashRecord.StateFatal, record.State);
        }
        finally
        {
            HostFaultSignals.PublishSites(null, 0);
            NativeMemory.Free(sites);
        }
    }
}
