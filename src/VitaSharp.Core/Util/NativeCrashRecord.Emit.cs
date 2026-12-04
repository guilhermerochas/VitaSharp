using Iced.Intel;
using System.Globalization;
using System.Runtime.InteropServices;
using VitaSharp.Core.Cpu;
using VitaSharp.Core.Cpu.Native;
using static Iced.Intel.AssemblerRegisters;
using static VitaSharp.Core.Cpu.Native.Arm64Assembler;

namespace VitaSharp.Core.Util;

/// <summary>Where a signal frame keeps what the record needs, per system and architecture.</summary>
/// <param name="SiAddr">siginfo's si_addr.</param>
/// <param name="Mcontext">The machine context in the ucontext (inline on Linux, a pointer on macOS).</param>
/// <param name="McontextIsPointer">macOS: uc_mcontext is a pointer.</param>
/// <param name="Pc">The pc (rip) in the machine context.</param>
/// <param name="Reg1">ARM64 x16, x86-64 rsp.</param>
/// <param name="Reg2">ARM64 x30, x86-64 rbp.</param>
/// <param name="StateReg">The generated code's state register: ARM64 x19, x86-64 rbx.</param>
public readonly record struct SignalFrameLayout(int SiAddr, int Mcontext, bool McontextIsPointer, int Pc, int Reg1, int Reg2, int StateReg)
{
    /// <summary>Linux/Android arm64 (glibc and bionic): uc_mcontext at 176 (fault_address, x0-x30, sp, pc).</summary>
    public static readonly SignalFrameLayout LinuxArm64 = new(16, 176, false, 264, 8 + 8 * 16, 8 + 8 * 30, 8 + 8 * 19);

    /// <summary>macOS arm64: uc_mcontext (a pointer at 48) = exception state (16 bytes), then x0-x28, fp, lr, sp, pc.</summary>
    public static readonly SignalFrameLayout MacArm64 = new(24, 48, true, 16 + 256, 16 + 8 * 16, 16 + 240, 16 + 8 * 19);

    /// <summary>Linux x86-64: uc_mcontext.gregs at 40 (r8-r15, rdi, rsi, rbp 10, rbx 11, rdx, rax, rcx, rsp 15, rip 16).</summary>
    public static readonly SignalFrameLayout LinuxX64 = new(16, 40, false, 8 * 16, 8 * 15, 8 * 10, 8 * 11);

    /// <summary>macOS x86-64: uc_mcontext (a pointer at 48) = exception state (16 bytes), then rax, rbx, ... rsp, r8-r15, rip.</summary>
    public static readonly SignalFrameLayout MacX64 = new(24, 48, true, 16 + 128, 16 + 56, 16 + 48, 16 + 8);

    public static SignalFrameLayout For(Architecture arch, bool mac) => (arch, mac) switch
    {
        (Architecture.Arm64, false) => LinuxArm64,
        (Architecture.Arm64, true) => MacArm64,
        (_, false) => LinuxX64,
        _ => MacX64,
    };
}

public static unsafe partial class NativeCrashRecord
{
    private const int X0 = 0, X1 = 1, X2 = 2, X8 = 8, X9 = 9, X10 = 10, X11 = 11, X12 = 12, X13 = 13, X14 = 14, X15 = 15,
        X16 = 16, X17 = 17, X19 = 19, X20 = 20, X21 = 21, X22 = 22, X23 = 23, X24 = 24;

    private const uint SysGettidArm64 = 178, SysPrctlArm64 = 167, SysRtSigactionArm64 = 134, SysGetpidArm64 = 172,
        SysProcessVmReadvArm64 = 270, SysWriteArm64 = 64;
    private const int SysGettidX64 = 186, SysPrctlX64 = 157, SysRtSigactionX64 = 13, SysGetpidX64 = 39,
        SysProcessVmReadvX64 = 310, SysWriteX64 = 1, PrGetName = 16;

    /// <summary>No guest memory read back by the handler (the emitters' memBaseOffset).</summary>
    public const uint NoMemBase = uint.MaxValue;

    /// <summary>
    /// The ARM64 handler (x0 = signal, x1 = siginfo, x2 = ucontext): see the class summary. It keeps x19-x24 (saved)
    /// across the previous handler's call and uses only x0-x17 besides (x18 is the platform register).
    /// <paramref name="linuxSyscalls"/>: the thread id and name (gettid, prctl) and the SIG_DFL reset through the
    /// kernel; off on macOS (libc's signal resets the action) and in the sandbox tests. A block found in the table also
    /// gives its guest code word (<see cref="OffGuestCode"/>); with <paramref name="memBaseOffset"/> (the state's
    /// MemBase) and the Linux syscalls, the block's guest bytes are read back into the page by process_vm_readv of the
    /// process itself (a bad address is an EFAULT, not a second fault), for the next start to say clean or dirty.
    /// </summary>
    public static byte[] EmitHandlerArm64(SignalFrameLayout layout, ulong page, ulong data, uint r15Offset, uint thumbOffset, bool linuxSyscalls, uint memBaseOffset = NoMemBase)
    {
        var a = new Arm64Assembler();
        int pending = a.NewLabel(), lookup = a.NewLabel(), entryLoop = a.NewLabel(), next = a.NewLabel(), chain = a.NewLabel();
        int handled = a.NewLabel(), dfl = a.NewLabel(), leave = a.NewLabel(), writeLine = a.NewLabel(), hex = a.NewLabel();
        int notFatal = a.NewLabel();
        a.Stp(FP, LR, SP, -64, PairMode.Pre);
        a.Stp(X19, X20, SP, 16);
        a.Stp(X21, X22, SP, 32);
        a.Stp(X23, X24, SP, 48);
        a.Mov(X19, X0, x: true);
        a.Mov(X20, X1, x: true);
        a.Mov(X21, X2, x: true);
        a.LdrLit(X22, page);
        a.LdrLit(X23, data);
        if (layout.McontextIsPointer)
        {
            a.LdrX(X24, X21, layout.Mcontext);
        }
        else
        {
            a.AddImm(X24, X21, (uint)layout.Mcontext, x: true);
        }

        a.Str(X19, X22, OffSignal);
        a.LdrX(X9, X24, layout.Pc);
        a.StrX(X9, X22, OffPc);
        a.LdrX(X10, X20, layout.SiAddr);
        a.StrX(X10, X22, OffAddress);
        a.LdrX(X10, X24, layout.Reg1);
        a.StrX(X10, X22, OffReg1);
        a.LdrX(X10, X24, layout.Reg2);
        a.StrX(X10, X22, OffReg2);
        a.LdrX(X11, X24, layout.StateReg);
        a.StrX(X11, X22, OffStatePointer);
        a.StrX(ZR, X22, OffArenaOffset);
        a.Str(ZR, X22, OffGuestR15);
        a.Str(ZR, X22, OffGuestThumb);
        a.Str(ZR, X22, OffInArena);
        a.MovImm(X10, uint.MaxValue);
        a.Str(X10, X22, OffBlockKey);
        a.Str(X10, X22, OffBlockOffset);
        a.Str(ZR, X22, OffGuestCode);
        a.Str(ZR, X22, OffGuestCodeRead);
        a.Str(ZR, X22, OffLineWritten);
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            a.Str(ZR, X22, OffGuestRegisters + i * 4);
        }

        if (linuxSyscalls)
        {
            a.MovImm(X8, SysGettidArm64);
            a.Emit(0xD4000001);                     // svc #0
            a.Str(X0, X22, OffThreadId);
            a.MovImm(X0, PrGetName);
            a.AddImm(X1, X22, OffThreadName, x: true);
            a.MovImm(X8, SysPrctlArm64);
            a.Emit(0xD4000001);
            a.LdrX(X9, X22, OffPc);
            a.LdrX(X11, X22, OffStatePointer);
        }

        // in the code arena: fatal now (nothing resumes it), then the riskier reads (the state, the block table)
        a.LdrX(X12, X23, DataArenaLo);
        a.LdrX(X13, X23, DataArenaHi);
        a.Cmp(X9, X12, x: true);
        a.BCond(Cond.LO, pending);
        a.Cmp(X9, X13, x: true);
        a.BCond(Cond.HS, pending);
        a.Sub(X14, X9, X12, x: true);
        a.StrX(X14, X22, OffArenaOffset);
        a.MovImm(X10, 1);
        a.Str(X10, X22, OffInArena);
        a.MovImm(X10, StateFatal);
        a.Str(X10, X22, OffState);
        a.Cbz(X11, lookup, x: true);
        a.TstImm(X11, 7, x: true);
        a.BCond(Cond.NE, lookup);
        a.Ldr(X10, X11, (int)r15Offset);
        a.Str(X10, X22, OffGuestR15);
        a.Ldr(X10, X11, (int)thumbOffset);
        a.Str(X10, X22, OffGuestThumb);
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            a.Ldr(X10, X11, (int)GuestR0Offset(r15Offset) + i * 4);
            a.Str(X10, X22, OffGuestRegisters + i * 4);
        }

        a.Bind(lookup);
        // the block: the granule's entry, else the one before (x16 = the entry, x17 = tries left)
        a.LdrX(X15, X23, DataTable);
        a.Cbz(X15, chain, x: true);
        a.LsrImm(X16, X14, GranuleShift, x: true);
        a.Add(X16, X15, X16, Shift.Lsl, 4, x: true);
        a.MovImm(X17, 2);
        a.Bind(entryLoop);
        a.Ldr(X10, X16, 0);                         // start offset
        a.Ldr(X12, X16, 4);                         // size
        a.Cbz(X12, next);
        a.Cmp(X14, X10, x: true);
        a.BCond(Cond.LO, next);
        a.Add(X13, X10, X12, x: true);
        a.Cmp(X14, X13, x: true);
        a.BCond(Cond.HS, next);
        a.Ldr(X12, X16, 8);
        a.Str(X12, X22, OffBlockKey);
        a.Str(X10, X22, OffBlockOffset);
        a.Ldr(X13, X16, 12);
        a.Str(X13, X22, OffGuestCode);
        if (memBaseOffset != NoMemBase)
        {
            // x13 = its length, x11 = MemBase + the block's guest address
            a.Uxth(X13, X13);
            a.Cbz(X13, chain);
            a.CmpImm(X13, GuestBytesMax);
            a.BCond(Cond.HI, chain);
            a.LdrX(X11, X22, OffStatePointer);
            a.Cbz(X11, chain, x: true);
            a.TstImm(X11, 7, x: true);
            a.BCond(Cond.NE, chain);
            a.LdrX(X11, X11, (int)memBaseOffset);
            a.Cbz(X11, chain, x: true);
            a.AndImm(X12, X12, 0xFFFFFFFE);
            a.Add(X11, X11, X12, x: true);
            if (!linuxSyscalls)
            {
                // macOS: mach_vm_read_overwrite(mach_task_self(), address, size, the page's bytes, &read), which
                // returns an error for a bad address instead of faulting (KSCrash's ksmem_copySafely)
                a.LdrX(X10, X23, DataMachReadFn);
                a.Cbz(X10, chain, x: true);
                a.Ldr(X0, X23, DataMachTask);
                a.Mov(X1, X11, x: true);
                a.Mov(X2, X13, x: true);
                a.AddImm(X3, X22, OffGuestBytes, x: true);
                a.AddImm(X4, X22, OffIovLocal, x: true);
                a.StrX(ZR, X22, OffIovLocal);
                a.Blr(X10);
                a.Cbnz(X0, chain);                  // kern_return_t: KERN_SUCCESS is 0
                a.LdrX(X0, X22, OffIovLocal);
                a.Str(X0, X22, OffGuestCodeRead);
                a.B(chain);
            }

            a.StrX(X11, X22, OffIovRemote);
            a.StrX(X13, X22, OffIovRemote + 8);
            a.AddImm(X10, X22, OffGuestBytes, x: true);
            a.StrX(X10, X22, OffIovLocal);
            a.StrX(X13, X22, OffIovLocal + 8);
            a.MovImm(X8, SysGetpidArm64);
            a.Emit(0xD4000001);                     // svc #0: x0 = the pid
            a.AddImm(X1, X22, OffIovLocal, x: true);
            a.MovImm(X2, 1);
            a.AddImm(X3, X22, OffIovRemote, x: true);
            a.MovImm(X4, 1);
            a.MovImm(X5, 0);
            a.MovImm(X8, SysProcessVmReadvArm64);
            a.Emit(0xD4000001);                     // x0 = the bytes read, or -errno
            a.CmpImm(X0, 0, x: true);
            a.BCond(Cond.LE, chain);
            a.Str(X0, X22, OffGuestCodeRead);
        }

        a.B(chain);
        a.Bind(next);
        a.SubImm(X17, X17, 1, x: true);
        a.Cbz(X17, chain, x: true);
        a.Cmp(X16, X15, x: true);
        a.BCond(Cond.LS, chain);
        a.SubImm(X16, X16, 16, x: true);
        a.B(entryLoop);
        a.Bind(pending);
        a.MovImm(X10, StatePending);
        a.Str(X10, X22, OffState);
        // the previous handler of the signal, called (not jumped to) so its outcome is seen; a fatal fault first
        // writes its line to stderr (the runtime's handler may end the process without returning)
        a.Bind(chain);
        a.Ldr(X10, X22, OffState);
        a.CmpImm(X10, StateFatal);
        a.BCond(Cond.NE, notFatal);
        a.Bl(writeLine);
        a.Bind(notFatal);
        a.Add(X9, X23, X19, Shift.Lsl, 5, x: true);
        a.LdrX(X10, X9, DataOld);
        a.CmpImm(X10, 1, x: true);
        a.BCond(Cond.LS, dfl);                      // SIG_DFL / SIG_IGN
        a.Mov(X0, X19, x: true);
        a.Mov(X1, X20, x: true);
        a.Mov(X2, X21, x: true);
        a.Blr(X10);
        // the pc unchanged: the fault runs again and kills the process; changed: the runtime took it
        a.LdrX(X9, X24, layout.Pc);
        a.LdrX(X10, X22, OffPc);
        a.Cmp(X9, X10, x: true);
        a.BCond(Cond.NE, handled);
        a.MovImm(X10, StateFatal);
        a.Str(X10, X22, OffState);
        a.Bl(writeLine);
        a.B(leave);
        a.Bind(handled);
        a.Str(ZR, X22, OffState);
        a.B(leave);
        // no handler before ours: the default action again; returning faults again and takes it
        a.Bind(dfl);
        a.MovImm(X10, StateFatal);
        a.Str(X10, X22, OffState);
        a.Bl(writeLine);
        if (linuxSyscalls)
        {
            a.Mov(X0, X19, x: true);
            a.AddImm(X1, X23, DataDefaultAction, x: true);
            a.MovImm(X2, 0);
            a.MovImm(X3, 8);
            a.MovImm(X8, SysRtSigactionArm64);
            a.Emit(0xD4000001);
        }
        else
        {
            a.LdrX(X10, X23, DataSignalFn);
            a.Cbz(X10, leave, x: true);
            a.Mov(X0, X19, x: true);
            a.MovImm(X1, 0);
            a.Blr(X10);
        }

        a.Bind(leave);
        a.Ldp(X23, X24, SP, 48);
        a.Ldp(X21, X22, SP, 32);
        a.Ldp(X19, X20, SP, 16);
        a.Ldp(FP, LR, SP, 64, PairMode.Post);
        a.Ret();
        EmitWriteLineArm64(a, writeLine, hex, linuxSyscalls);
        return a.Finish();
    }

    /// <summary>
    /// The ARM64 handler's stderr line (<see cref="s_lineFields"/>), once per fault: each field's digits written into
    /// the template in the data block (x22 = the page, x23 = the data block), then write(2, ...): the kernel's on
    /// Linux/Android, libc's on macOS (and the sandbox tests). Uses x0-x4, x8-x10 and the stack.
    /// </summary>
    private static void EmitWriteLineArm64(Arm64Assembler a, int writeLine, int hex, bool linuxSyscalls)
    {
        int done = a.NewLabel(), written = a.NewLabel(), loop = a.NewLabel();
        a.Bind(writeLine);
        a.Ldr(X10, X22, OffLineWritten);
        a.Cbnz(X10, done);
        a.MovImm(X10, 1);
        a.Str(X10, X22, OffLineWritten);
        a.Stp(FP, LR, SP, -16, PairMode.Pre);
        a.AddImm(X4, X23, DataHexDigits, x: true);
        foreach (LineField field in s_lineFields)
        {
            if (field.Digits > 8)
            {
                a.LdrX(X0, X22, field.Source);
            }
            else
            {
                a.Ldr(X0, X22, field.Source);
            }

            a.AddImm(X1, X23, (uint)(DataLine + field.Destination + field.Digits), x: true);
            a.MovImm(X2, (uint)field.Digits);
            a.Bl(hex);
        }

        a.MovImm(X0, 2);
        a.AddImm(X1, X23, DataLine, x: true);
        a.MovImm(X2, (uint)s_lineTemplateText.Length);
        if (linuxSyscalls)
        {
            a.MovImm(X8, SysWriteArm64);
            a.Emit(0xD4000001);                     // svc #0
        }
        else
        {
            a.LdrX(X10, X23, DataWriteFn);
            a.Cbz(X10, written, x: true);
            a.Blr(X10);
        }

        a.Bind(written);
        a.Ldp(FP, LR, SP, 16, PairMode.Post);
        a.Bind(done);
        a.Ret();
        // x0 = the value, x1 = the end of its digits, x2 = how many, x4 = "0123456789ABCDEF"
        a.Bind(hex);
        a.Bind(loop);
        a.AndImm(X3, X0, 15, x: true);
        a.LdStReg(LsKind.Ldrb, X3, X4, X3, xIndex: true);
        a.SubImm(X1, X1, 1, x: true);
        a.LdSt(LsKind.Strb, X3, X1, 0);
        a.LsrImm(X0, X0, 4, x: true);
        a.SubsImm(X2, X2, 1);
        a.BCond(Cond.NE, loop);
        a.Ret();
    }

    /// <summary>One value of the handler's stderr line: its label, the page offset it is read from, its hex digits
    /// (the low ones of the value) and where they go in <see cref="s_lineTemplateText"/>.</summary>
    internal readonly record struct LineField(string Label, int Source, int Digits, int Destination);

    /// <summary>The stderr line with every value's digits at zero.</summary>
    internal static readonly string s_lineTemplateText;

    /// <summary>
    /// The line the handler writes to stderr (fd 2, async-signal-safe) when a fault is fatal, so a process that has no
    /// next start to read <see cref="FileName"/> (a test host) still says where it crashed: the signal, the pc, the
    /// fault address, the arena offset, the guest block, the thread id, the guest R15/Thumb and r0-r14, in hex.
    /// </summary>
    internal static readonly LineField[] s_lineFields = BuildLineFields(out s_lineTemplateText);

    private static LineField[] BuildLineFields(out string template)
    {
        var labels = new List<(string Label, int Source, int Digits)>
        {
            ("FATAL native exception (crash record): signal 0x", OffSignal, 2),
            (" at pc 0x", OffPc, 16),
            (" address 0x", OffAddress, 16),
            (" generated code +0x", OffArenaOffset, 8),
            (" guest block 0x", OffBlockKey, 8),
            (" thread 0x", OffThreadId, 8),
            (" guest R15=0x", OffGuestR15, 8),
            (" thumb=", OffGuestThumb, 1),
        };
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            string name = i switch
            {
                13 => "sp",
                14 => "lr",
                _ => "r" + i.ToString(CultureInfo.InvariantCulture),
            };
            labels.Add((" " + name + "=0x", OffGuestRegisters + i * 4, 8));
        }

        var sb = new System.Text.StringBuilder();
        var fields = new LineField[labels.Count];
        for (int i = 0; i < labels.Count; i++)
        {
            sb.Append(labels[i].Label);
            fields[i] = new LineField(labels[i].Label, labels[i].Source, labels[i].Digits, sb.Length);
            sb.Append('0', labels[i].Digits);
        }

        sb.Append(" (hex; the full record is in " + FileName + ")\n");
        template = sb.ToString();
        return fields;
    }

    /// <summary>The handler's data block: the hex digits and the stderr line's template.</summary>
    internal static void WriteLineTemplate(byte* data)
    {
        System.Text.Encoding.ASCII.GetBytes("0123456789ABCDEF", new Span<byte>(data + DataHexDigits, 16));
        System.Text.Encoding.ASCII.GetBytes(s_lineTemplateText, new Span<byte>(data + DataLine, DataLineMax));
    }

    /// <summary>The CpuState offset of R[0] (R[15]'s minus 15 words: the registers are one array).</summary>
    private static uint GuestR0Offset(uint r15Offset) => r15Offset - 15 * 4;

    private const int X3 = 3, X4 = 4, X5 = 5;

    /// <summary>
    /// The x86-64 handler (System V: edi = signal, rsi = siginfo, rdx = ucontext), the same logic as
    /// <see cref="EmitHandlerArm64"/>: rbx, rbp and r12-r15 are kept across the previous handler's call.
    /// </summary>
    public static byte[] EmitHandlerX64(ulong rip, SignalFrameLayout layout, ulong page, ulong data, uint r15Offset, uint thumbOffset, bool linuxSyscalls, uint memBaseOffset = NoMemBase)
    {
        var a = new Assembler(64);
        Label pending = a.CreateLabel(), lookup = a.CreateLabel(), entryLoop = a.CreateLabel(), next = a.CreateLabel();
        Label chain = a.CreateLabel(), handled = a.CreateLabel(), dfl = a.CreateLabel(), leave = a.CreateLabel();
        Label writeLine = a.CreateLabel(), notFatal = a.CreateLabel();
        a.push(rbx);
        a.push(rbp);
        a.push(r12);
        a.push(r13);
        a.push(r14);
        a.push(r15);
        a.sub(rsp, 8);                              // 16-byte aligned for the calls
        a.mov(ebx, edi);
        a.mov(r12, rsi);
        a.mov(r13, rdx);
        a.mov(r14, page);
        a.mov(r15, data);
        if (layout.McontextIsPointer)
        {
            a.mov(rbp, __qword_ptr[r13 + layout.Mcontext]);
        }
        else
        {
            a.lea(rbp, __qword_ptr[r13 + layout.Mcontext]);
        }

        a.mov(__dword_ptr[r14 + OffSignal], ebx);
        a.mov(rax, __qword_ptr[rbp + layout.Pc]);
        a.mov(__qword_ptr[r14 + OffPc], rax);
        a.mov(rcx, __qword_ptr[r12 + layout.SiAddr]);
        a.mov(__qword_ptr[r14 + OffAddress], rcx);
        a.mov(rcx, __qword_ptr[rbp + layout.Reg1]);
        a.mov(__qword_ptr[r14 + OffReg1], rcx);
        a.mov(rcx, __qword_ptr[rbp + layout.Reg2]);
        a.mov(__qword_ptr[r14 + OffReg2], rcx);
        a.mov(rcx, __qword_ptr[rbp + layout.StateReg]);
        a.mov(__qword_ptr[r14 + OffStatePointer], rcx);
        a.mov(__qword_ptr[r14 + OffArenaOffset], 0);
        a.mov(__dword_ptr[r14 + OffGuestR15], 0);
        a.mov(__dword_ptr[r14 + OffGuestThumb], 0);
        a.mov(__dword_ptr[r14 + OffInArena], 0);
        a.mov(__dword_ptr[r14 + OffBlockKey], -1);
        a.mov(__dword_ptr[r14 + OffBlockOffset], -1);
        a.mov(__dword_ptr[r14 + OffGuestCode], 0);
        a.mov(__dword_ptr[r14 + OffGuestCodeRead], 0);
        a.mov(__dword_ptr[r14 + OffLineWritten], 0);
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            a.mov(__dword_ptr[r14 + OffGuestRegisters + i * 4], 0);
        }

        if (linuxSyscalls)
        {
            a.mov(eax, SysGettidX64);
            a.syscall();
            a.mov(__dword_ptr[r14 + OffThreadId], eax);
            a.mov(edi, PrGetName);
            a.lea(rsi, __qword_ptr[r14 + OffThreadName]);
            a.mov(eax, SysPrctlX64);
            a.syscall();
        }

        a.mov(rax, __qword_ptr[r14 + OffPc]);
        a.cmp(rax, __qword_ptr[r15 + DataArenaLo]);
        a.jb(pending);
        a.cmp(rax, __qword_ptr[r15 + DataArenaHi]);
        a.jae(pending);
        a.sub(rax, __qword_ptr[r15 + DataArenaLo]);
        a.mov(__qword_ptr[r14 + OffArenaOffset], rax);
        a.mov(__dword_ptr[r14 + OffInArena], 1);
        a.mov(__dword_ptr[r14 + OffState], (int)StateFatal);
        a.mov(rdx, __qword_ptr[r14 + OffStatePointer]);
        a.test(rdx, rdx);
        a.jz(lookup);
        a.test(dl, 7);
        a.jnz(lookup);
        a.mov(ecx, __dword_ptr[rdx + (int)r15Offset]);
        a.mov(__dword_ptr[r14 + OffGuestR15], ecx);
        a.mov(ecx, __dword_ptr[rdx + (int)thumbOffset]);
        a.mov(__dword_ptr[r14 + OffGuestThumb], ecx);
        for (int i = 0; i < GuestRegisterCount; i++)
        {
            a.mov(ecx, __dword_ptr[rdx + (int)GuestR0Offset(r15Offset) + i * 4]);
            a.mov(__dword_ptr[r14 + OffGuestRegisters + i * 4], ecx);
        }

        a.Label(ref lookup);
        // the block: the granule's entry, else the one before (r9 = the entry, r10d = tries left)
        a.mov(r8, __qword_ptr[r15 + DataTable]);
        a.test(r8, r8);
        a.jz(chain);
        a.mov(r9, rax);
        a.shr(r9, GranuleShift);
        a.shl(r9, 4);
        a.add(r9, r8);
        a.mov(r10d, 2);
        a.Label(ref entryLoop);
        a.mov(ecx, __dword_ptr[r9]);                // start offset
        a.mov(edx, __dword_ptr[r9 + 4]);            // size
        a.test(edx, edx);
        a.jz(next);
        a.cmp(rax, rcx);
        a.jb(next);
        a.add(rdx, rcx);
        a.cmp(rax, rdx);
        a.jae(next);
        a.mov(edx, __dword_ptr[r9 + 8]);
        a.mov(__dword_ptr[r14 + OffBlockKey], edx);
        a.mov(__dword_ptr[r14 + OffBlockOffset], ecx);
        a.mov(esi, __dword_ptr[r9 + 12]);
        a.mov(__dword_ptr[r14 + OffGuestCode], esi);
        if (memBaseOffset != NoMemBase)
        {
            // esi = its length, rdi = MemBase + the block's guest address
            a.movzx(esi, si);
            a.test(esi, esi);
            a.jz(chain);
            a.cmp(esi, GuestBytesMax);
            a.ja(chain);
            a.mov(rdi, __qword_ptr[r14 + OffStatePointer]);
            a.test(rdi, rdi);
            a.jz(chain);
            a.test(dil, 7);
            a.jnz(chain);
            a.mov(rdi, __qword_ptr[rdi + (int)memBaseOffset]);
            a.test(rdi, rdi);
            a.jz(chain);
            a.and(edx, -2);
            a.add(rdi, rdx);
            if (!linuxSyscalls)
            {
                // macOS: mach_vm_read_overwrite(mach_task_self(), address, size, the page's bytes, &read)
                a.mov(rax, __qword_ptr[r15 + DataMachReadFn]);
                a.test(rax, rax);
                a.jz(chain);
                a.mov(rdx, rsi);
                a.mov(rsi, rdi);
                a.mov(edi, __dword_ptr[r15 + DataMachTask]);
                a.lea(rcx, __qword_ptr[r14 + OffGuestBytes]);
                a.lea(r8, __qword_ptr[r14 + OffIovLocal]);
                a.mov(__qword_ptr[r14 + OffIovLocal], 0);
                a.call(rax);
                a.test(eax, eax);                   // kern_return_t: KERN_SUCCESS is 0
                a.jnz(chain);
                a.mov(rax, __qword_ptr[r14 + OffIovLocal]);
                a.mov(__dword_ptr[r14 + OffGuestCodeRead], eax);
                a.jmp(chain);
            }

            a.mov(__qword_ptr[r14 + OffIovRemote], rdi);
            a.mov(__qword_ptr[r14 + OffIovRemote + 8], rsi);
            a.lea(rdi, __qword_ptr[r14 + OffGuestBytes]);
            a.mov(__qword_ptr[r14 + OffIovLocal], rdi);
            a.mov(__qword_ptr[r14 + OffIovLocal + 8], rsi);
            a.mov(eax, SysGetpidX64);
            a.syscall();
            a.mov(edi, eax);
            a.lea(rsi, __qword_ptr[r14 + OffIovLocal]);
            a.mov(edx, 1);
            a.lea(r10, __qword_ptr[r14 + OffIovRemote]);
            a.mov(r8d, 1);
            a.xor(r9d, r9d);
            a.mov(eax, SysProcessVmReadvX64);
            a.syscall();                            // rax = the bytes read, or -errno
            a.test(rax, rax);
            a.jle(chain);
            a.mov(__dword_ptr[r14 + OffGuestCodeRead], eax);
        }

        a.jmp(chain);
        a.Label(ref next);
        a.dec(r10d);
        a.jz(chain);
        a.cmp(r9, r8);
        a.jbe(chain);
        a.sub(r9, 16);
        a.jmp(entryLoop);
        a.Label(ref pending);
        a.mov(__dword_ptr[r14 + OffState], (int)StatePending);
        // the previous handler of the signal, called (not jumped to) so its outcome is seen; a fatal fault first
        // writes its line to stderr (the runtime's handler may end the process without returning)
        a.Label(ref chain);
        a.cmp(__dword_ptr[r14 + OffState], (int)StateFatal);
        a.jne(notFatal);
        a.call(writeLine);
        a.Label(ref notFatal);
        a.mov(eax, ebx);
        a.shl(eax, 5);
        a.mov(rax, __qword_ptr[r15 + rax + DataOld]);
        a.cmp(rax, 1);
        a.jbe(dfl);                                 // SIG_DFL / SIG_IGN
        a.mov(edi, ebx);
        a.mov(rsi, r12);
        a.mov(rdx, r13);
        a.call(rax);
        // the pc unchanged: the fault runs again and kills the process; changed: the runtime took it
        a.mov(rax, __qword_ptr[rbp + layout.Pc]);
        a.cmp(rax, __qword_ptr[r14 + OffPc]);
        a.jne(handled);
        a.mov(__dword_ptr[r14 + OffState], (int)StateFatal);
        a.call(writeLine);
        a.jmp(leave);
        a.Label(ref handled);
        a.mov(__dword_ptr[r14 + OffState], (int)StateEmpty);
        a.jmp(leave);
        // no handler before ours: the default action again; returning faults again and takes it
        a.Label(ref dfl);
        a.mov(__dword_ptr[r14 + OffState], (int)StateFatal);
        a.call(writeLine);
        if (linuxSyscalls)
        {
            a.mov(edi, ebx);
            a.lea(rsi, __qword_ptr[r15 + DataDefaultAction]);
            a.xor(edx, edx);
            a.mov(r10d, 8);
            a.mov(eax, SysRtSigactionX64);
            a.syscall();
        }
        else
        {
            a.mov(rax, __qword_ptr[r15 + DataSignalFn]);
            a.test(rax, rax);
            a.jz(leave);
            a.mov(edi, ebx);
            a.xor(esi, esi);
            a.call(rax);
        }

        a.Label(ref leave);
        a.add(rsp, 8);
        a.pop(r15);
        a.pop(r14);
        a.pop(r13);
        a.pop(r12);
        a.pop(rbp);
        a.pop(rbx);
        a.ret();
        EmitWriteLineX64(a, writeLine, linuxSyscalls);
        using var stream = new MemoryStream();
        a.Assemble(new StreamCodeWriter(stream), rip);
        return stream.ToArray();
    }

    /// <summary>The x86-64 handler's stderr line (<see cref="EmitWriteLineArm64"/>; r14 = the page, r15 = the data
    /// block). Uses rax, rcx, rdx, rsi, rdi, r8-r11.</summary>
    private static void EmitWriteLineX64(Assembler a, Label writeLine, bool linuxSyscalls)
    {
        Label done = a.CreateLabel(), hex = a.CreateLabel(), written = a.CreateLabel();
        a.Label(ref writeLine);
        a.cmp(__dword_ptr[r14 + OffLineWritten], 0);
        a.jne(done);
        a.mov(__dword_ptr[r14 + OffLineWritten], 1);
        a.sub(rsp, 8);                              // 16-byte aligned for the call to write
        a.lea(r11, __qword_ptr[r15 + DataHexDigits]);
        foreach (LineField field in s_lineFields)
        {
            if (field.Digits > 8)
            {
                a.mov(rax, __qword_ptr[r14 + field.Source]);
            }
            else
            {
                a.mov(eax, __dword_ptr[r14 + field.Source]);
            }

            a.lea(rdi, __qword_ptr[r15 + DataLine + field.Destination + field.Digits]);
            a.mov(ecx, field.Digits);
            a.call(hex);
        }

        a.mov(edi, 2);
        a.lea(rsi, __qword_ptr[r15 + DataLine]);
        a.mov(edx, s_lineTemplateText.Length);
        if (linuxSyscalls)
        {
            a.mov(eax, SysWriteX64);
            a.syscall();
        }
        else
        {
            a.mov(rax, __qword_ptr[r15 + DataWriteFn]);
            a.test(rax, rax);
            a.jz(written);
            a.call(rax);
        }

        a.Label(ref written);
        a.add(rsp, 8);
        a.Label(ref done);
        a.ret();
        // rax = the value, rdi = the end of its digits, ecx = how many, r11 = "0123456789ABCDEF"
        a.Label(ref hex);
        a.mov(edx, eax);
        a.and(edx, 15);
        a.movzx(edx, __byte_ptr[r11 + rdx]);
        a.dec(rdi);
        a.mov(__byte_ptr[rdi], dl);
        a.shr(rax, 4);
        a.dec(ecx);
        a.jnz(hex);
        a.ret();
    }

    /// <summary>Tests: the handler's data block with an arena and a block table (no handler installed, no record page).</summary>
    internal static void PrepareDataForTests(byte* data, ulong arenaLo, ulong arenaHi, byte* table, ulong previousHandlerSignal11)
    {
        *(ulong*)(data + DataArenaLo) = arenaLo;
        *(ulong*)(data + DataArenaHi) = arenaHi;
        *(ulong*)(data + DataTable) = (ulong)table;
        *(ulong*)(data + DataOld + 11 * 32) = previousHandlerSignal11;
        WriteLineTemplate(data);
    }

    /// <summary>Tests: the CpuState offsets the handler reads (R15, Thumb).</summary>
    internal static (uint R15, uint Thumb) StateOffsets()
    {
        CpuState* probe = CpuState.Allocate();
        uint r15 = (uint)((byte*)&probe->R[15] - (byte*)probe);
        uint thumb = (uint)((byte*)&probe->Thumb - (byte*)probe);
        CpuState.Free(probe);
        return (r15, thumb);
    }

    /// <summary>The self-tests' guest block (thumb), in both crash logs.</summary>
    internal const uint SelfTestBlock = 0x81000100;

    /// <summary>
    /// The self-tests' guest code of <see cref="SelfTestBlock"/> (movs r0, #1; mov.w r1, #0; bx lr) in memory of its
    /// own (<paramref name="guestCode"/>), and its guest code word as the decoder hashes it (its halfwords): the state's MemBase is set so that the
    /// block's guest address lands on it.
    /// </summary>
    internal static uint SelfTestGuestCode(out byte* guestCode)
    {
        ReadOnlySpan<ushort> halfwords = [0x2001, 0xF04F, 0x0100, 0x4770];
        guestCode = (byte*)NativeMemory.AllocZeroed(16);
        uint hash = GuestHashSeed;
        for (int i = 0; i < halfwords.Length; i++)
        {
            ((ushort*)guestCode)[i] = halfwords[i];
            hash = HashHalfword(hash, halfwords[i]);
        }

        return PackGuestCode(hash, halfwords.Length * 2);
    }

    /// <summary>
    /// =fastfail: the process ends with no handler run (Windows: a fast fail, 0xC0000409; elsewhere SIGKILL), with two host
    /// fault data aborts in the ledger: one whose thread went on and one whose thread never did.
    /// </summary>
    internal static void PrepareDeathForTest()
    {
        HostFaultLedger.Prepare();
        CpuState* state = CpuState.Allocate();
        CpuState.SetThread(state, "crash self-test", (uint)NativeThread.CurrentId());
        HostFaultLedger.Enter(state, hostPc: 0, address: 0xDEA0, status: DataAborts.TranslationFault);
        state->SvcPc = SelfTestBlock + 4;
        state->AbortAddr = 0xDEA0;
        state->AbortStatus = DataAborts.TranslationFault;
        HostFaultLedger.Taken(state);
        HostFaultLedger.Enter(state, hostPc: 0, address: 0xDEA4, status: DataAborts.TranslationFault | DataAborts.WriteNotRead);
        Log.Info($"{EnvVars.DebugNativeCrash}=fastfail: the last line before the end, in {Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)}");
    }

    /// <summary>
    /// Developer self-test (<see cref="EnvVars.DebugNativeCrash"/>=jit, Linux/Android/macOS): a page of code standing in
    /// for the code arena, with one registered block (guest 0x81000100 thumb), is entered with a state whose R15 is
    /// 0x81000120 and loads from 0xDEA0 (SIGSEGV) on a thread named "crash self-test". The next start logs the record,
    /// "block clean", the guest r0-r14 and the self-test's last log line; =jit-dirty rewrites a byte
    /// of the block's guest code first (<see cref="SelfTestGuestCode"/>), and the record says "block dirty".
    /// </summary>
    public static void CrashForTest(string kind)
    {
        if (kind == "fastfail")
        {
            PrepareDeathForTest();
            System.Diagnostics.Process.GetCurrentProcess().Kill();
            return;
        }

        if (kind is not ("jit" or "jit-dirty") || !Installed)
        {
            return;
        }

        Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: ending the process with a SIGSEGV in generated code (self-test)");
        Log.Flush();
        Architecture arch = RuntimeInformation.ProcessArchitecture;
        byte* code = PlaceCode(arch, rip =>
        {
            if (arch == Architecture.Arm64)
            {
                var a = new Arm64Assembler();
                a.Stp(FP, LR, SP, -32, PairMode.Pre);
                a.StrX(X19, SP, 16);
                a.Mov(X19, X0, x: true);
                a.MovImm(X16, 0xDEA0);
                a.LdrX(X0, X16, 0);
                a.LdrX(X19, SP, 16);
                a.Ldp(FP, LR, SP, 32, PairMode.Post);
                a.Ret();
                return a.Finish();
            }

            var x = new Assembler(64);
            x.push(rbx);
            x.mov(rbx, rdi);
            x.mov(eax, 0xDEA0);
            x.mov(rax, __qword_ptr[rax]);
            x.pop(rbx);
            x.ret();
            using var stream = new MemoryStream();
            x.Assemble(new StreamCodeWriter(stream), rip);
            return stream.ToArray();
        });
        if (code == null)
        {
            Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: no code page");
            return;
        }

        SetCodeArena((ulong)code, PageBytes);
        uint guestCodeWord = SelfTestGuestCode(out byte* guestCode);
        RegisterBlock(0, 64, SelfTestBlock, thumb: true, guestCodeWord);
        CpuState* state = CpuState.Allocate();
        state->MemBase = guestCode - SelfTestBlock;
        state->R[15] = 0x81000120;
        state->Thumb = 1;
        if (kind == "jit-dirty")
        {
            // the guest rewrites its code (movs r0, #1 becomes movs r0, #2) and nothing invalidates the block
            guestCode[0] = 0x02;
        }

        Log.Info($"{EnvVars.DebugNativeCrash}=jit: the last line before the crash (the report quotes it)");
        var thread = new Thread(() => ((delegate* unmanaged<CpuState*, void>)code)(state))
        {
            Name = "crash self-test",
        };
        thread.Start();
        thread.Join();
        Log.Warn($"{EnvVars.DebugNativeCrash}={kind}: the process did not crash");
    }
}
