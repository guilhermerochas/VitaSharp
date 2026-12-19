using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;

namespace VitaSharp.Tests;

/// <summary>
/// What the signal frame of this ARM64 Linux host says about a fault. <see cref="HostFaultSignals"/> reads whether the
/// access was a write from the frame's ESR record (bit 6, WnR). The Linux kernel writes that record for every data abort
/// (arch/arm64/kernel/signal.c); qemu-user does not (linux-user/aarch64/signal.c of 10.0.2 writes the FPSIMD, SVE, ZA
/// and EXTRA records only), so under qemu every data abort reads as a load. A handler behind
/// <see cref="HostFaultSignals"/>'s copies the frame of a store and of a load the test makes outside every guest window.
/// </summary>
public sealed unsafe partial class NativeJitTests
{
    // struct ucontext of arm64 Linux: the pc, and the 4 KB of records after the registers
    private const int FramePc = 176 + 264, FrameRecords = 176 + 288, FrameRecordBytes = 4096;
    private const uint EsrRecord = 0x45535201;

    // the probe's data: the action behind it (KernelSigaction, 32 bytes), the pcs it takes, the faults seen, the records
    private const int ProbeStorePc = 32, ProbeLoadPc = 40, ProbeCount = 48, ProbeRecords = 64;

    /// <summary>The records of one fault's frame and the ESR of its ESR record (null: there is none).</summary>
    private sealed record FaultFrame(string Records, ulong? Esr);

    private static ExecutableMemory? s_probeCode;

    private static readonly Lazy<(FaultFrame Store, FaultFrame Load)?> s_faultFrames = new(ReadFaultFrames);

    /// <summary>
    /// The bits of <see cref="CpuState.AbortStatus"/> a test compares with the interpreter's: all of them, except the write
    /// bit under a qemu-user whose signal frame has no ESR record. Without qemu a missing record is a failure.
    /// </summary>
    private static uint ComparedStatusBits =>
        Arm64Runner.Native && HostCodeCoherence.QemuVersion != null && s_faultFrames.Value is { Store.Esr: null } ? ~DataAborts.WriteNotRead : ~0u;

    private static (FaultFrame Store, FaultFrame Load)? ReadFaultFrames()
    {
        if (!Arm64Runner.Native || OperatingSystem.IsWindows() || Arm64Runner.SkipReason != null || !HostFaultAborts.Supported || !HostFaultAborts.EnsureInstalled())
        {
            return null; // the guards serve this host: the write bit does not come from a signal frame
        }

        // both for the process: the handler stays in the chain (and its arena is not one a test resets)
        s_probeCode = new ExecutableMemory();
        byte* data = (byte*)NativeMemory.AllocZeroed(ProbeRecords + FrameRecordBytes);
        byte* store = s_probeCode.Place([.. BitConverter.GetBytes(0xB900001Fu), .. BitConverter.GetBytes(0xD65F03C0u)]); // str wzr, [x0] / ret
        byte* load = s_probeCode.Place([.. BitConverter.GetBytes(0xB9400000u), .. BitConverter.GetBytes(0xD65F03C0u)]);  // ldr w0, [x0] / ret
        *(ulong*)(data + ProbeStorePc) = (ulong)store;
        *(ulong*)(data + ProbeLoadPc) = (ulong)load;
        byte* handler = s_probeCode.Place(FrameProbeHandler((ulong)data));
        // the action behind is written before the handler is published
        Assert.True(HostFaultSignals.InsertBehind((ulong)handler, out *(KernelSigaction*)data));
        return (Fault(store, data, 1), Fault(load, data, 2));
    }

    private static FaultFrame Fault(byte* access, byte* data, ulong count)
    {
        ((delegate* unmanaged<nint, void>)access)(8); // page 0: in no guest window and never mapped
        Assert.Equal(count, *(ulong*)(data + ProbeCount));
        var records = new List<string>();
        ulong? esr = null;
        int at = 0;
        while (at + 16 <= FrameRecordBytes)
        {
            uint magic = *(uint*)(data + ProbeRecords + at), size = *(uint*)(data + ProbeRecords + at + 4);
            if (magic == 0 || size == 0)
            {
                break;
            }

            records.Add($"{magic:X8}+{size}");
            if (magic == EsrRecord)
            {
                esr = *(ulong*)(data + ProbeRecords + at + 8);
            }

            at += (int)size;
        }

        return new FaultFrame(string.Join(" ", records), esr);
    }

    /// <summary>A signal handler (x0 = signal, x1 = siginfo, x2 = ucontext) that copies the frame's records of a fault at
    /// one of the probe's two accesses and resumes after it; any other fault goes on to the action behind.</summary>
    private static byte[] FrameProbeHandler(ulong data)
    {
        const int Count = 5, Data = 9, Link = 10, Pc = 4, From = 6, To = 7, Word = 8;
        var a = new Arm64Assembler();
        int ours = a.NewLabel(), copy = a.NewLabel();
        a.LdrLit(Data, data);
        a.LdrX(Pc, 2, FramePc);
        a.LdrX(Word, Data, ProbeStorePc);
        a.Cmp(Pc, Word, x: true);
        a.BCond(Arm64Assembler.Cond.EQ, ours);
        a.LdrX(Word, Data, ProbeLoadPc);
        a.Cmp(Pc, Word, x: true);
        a.BCond(Arm64Assembler.Cond.EQ, ours);
        a.LdrX(Link, Data, 0);
        a.Br(Link);
        a.Bind(ours);
        a.AddImm(Pc, Pc, 4, x: true);
        a.StrX(Pc, 2, FramePc);
        a.LdrX(Word, Data, ProbeCount);
        a.AddImm(Word, Word, 1, x: true);
        a.StrX(Word, Data, ProbeCount);
        a.AddImm(From, 2, FrameRecords, x: true);
        a.AddImm(To, Data, ProbeRecords, x: true);
        a.MovImm(Count, FrameRecordBytes / 8);
        a.Bind(copy);
        a.LdrX(Word, From, 0);
        a.StrX(Word, To, 0);
        a.AddImm(From, From, 8, x: true);
        a.AddImm(To, To, 8, x: true);
        a.SubImm(Count, Count, 1, x: true);
        a.Cbnz(Count, copy, x: true);
        a.Ret();
        return a.Finish();
    }

    /// <summary>The frame of a data abort has the ESR record, and its write bit is the access's. Only under qemu-user may
    /// the record be missing (the output says which records there are); a wrong one fails there too.</summary>
    [HostCodeFact]
    public void TheSignalFrameSaysWhetherTheAccessWasAWrite()
    {
        if (s_faultFrames.Value is not { } frames)
        {
            return; // no signal frame in this host's data aborts
        }

        output.WriteLine($"store: records {frames.Store.Records}, ESR {frames.Store.Esr:X}");
        output.WriteLine($"load: records {frames.Load.Records}, ESR {frames.Load.Esr:X}");
        output.WriteLine($"ESR record: {(frames.Store.Esr is null ? "missing" : "present")} (qemu-user: {HostCodeCoherence.QemuVersion ?? "no"})");
        if (HostCodeCoherence.QemuVersion != null && frames.Store.Esr is null && frames.Load.Esr is null)
        {
            return;
        }

        Assert.True(frames.Store.Esr is { } store && (store >> 6 & 1) == 1, $"a store without WnR: ESR {frames.Store.Esr:X}, records {frames.Store.Records}");
        Assert.True(frames.Load.Esr is { } load && (load >> 6 & 1) == 0, $"a load with WnR: ESR {frames.Load.Esr:X}, records {frames.Load.Records}");
    }
}
