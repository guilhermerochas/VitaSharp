using VitaSharp.Core.Cpu;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>Thread suspension and context access used by managed runtimes (Mono/IL2CPP garbage collectors).</summary>
public sealed unsafe partial class VmThreads : HleModule
{
    private const int ERR_NOT_SUSPENDED = SceError.NOT_SUSPENDED, ERR_ILLEGAL_SIZE = SceError.ILLEGAL_SIZE;

    private GuestThread? Target(int uid) => uid == 0 ? null : K.GetThread(uid);

    [Hle("sceKernelSuspendThreadForMono")]
    [Hle("sceKernelSuspendThreadForVM")]
    [Hle("_sceKernelSuspendThreadForVM")] // the syscall the SceKernelForVM wrapper makes
    private int Suspend(int uid)
    {
        GuestThread? thread = Target(uid);
        if (thread == null)
        {
            return SceError.UNKNOWN_THREAD_ID;
        }

        if (thread == GuestThread.Current)
        {
            return SceError.ILLEGAL_THREAD_ID;
        }

        thread.SuspendForVm();
        return 0;
    }

    [Hle("sceKernelResumeThreadForMono")]
    [Hle("sceKernelResumeThreadForVM")]
    [Hle("_sceKernelResumeThreadForVM")]
    private int Resume(int uid)
    {
        GuestThread? thread = Target(uid);
        if (thread == null)
        {
            return SceError.UNKNOWN_THREAD_ID;
        }

        NoteResumed(thread);
        return thread.ResumeForVm() ? 0 : ERR_NOT_SUSPENDED;
    }

    [Hle("sceKernelGetThreadContextForMono")]
    [Hle("_sceKernelGetThreadContextForVM")]
    [Hle("sceKernelGetThreadContextForVM")]
    [Hle("__sceKernelGetThreadContextForVM")] // libkernel.suprx 3.74: a wrapper that forwards its arguments
    private int GetContext(int uid, uint cpuInfo, uint vfpInfo)
    {
        GuestThread? thread = Target(uid);
        if (thread == null)
        {
            return SceError.UNKNOWN_THREAD_ID;
        }

        if (thread.SuspendCount == 0)
        {
            return ERR_NOT_SUSPENDED;
        }

        CpuState* state = thread.Core.State;
        if (cpuInfo != 0)
        {
            uint cpuInfoSize = GuestMemory.R32(cpuInfo);
            if (cpuInfoSize < 0x58)
            {
                return ERR_ILLEGAL_SIZE;
            }

            GuestMemory.W32(cpuInfo + 4, (state->Cpsr & ~0x1Fu) | 0x10);
            for (int i = 0; i < 16; i++)
            {
                GuestMemory.W32(cpuInfo + 8 + (uint)i * 4, state->R[i]);
            }

            GuestMemory.W32(cpuInfo + 72, state->TpidrUrw);
            GuestMemory.W32(cpuInfo + 76, 100000);
            GuestMemory.W32(cpuInfo + 80, thread.StackAddr + thread.StackSize);
            GuestMemory.W32(cpuInfo + 84, thread.StackAddr);
            NoteContextAccess(thread, set: false);
        }

        if (vfpInfo != 0)
        {
            uint vfpInfoSize = GuestMemory.R32(vfpInfo);
            if (vfpInfoSize < 0x108)
            {
                return ERR_ILLEGAL_SIZE;
            }

            GuestMemory.W32(vfpInfo + 4, state->Fpscr);
            new ReadOnlySpan<byte>(state->D, 256).CopyTo(GuestMemory.Span(vfpInfo + 8, 256));
        }

        return 0;
    }

    [Hle("sceKernelSetThreadContextForMono")]
    [Hle("_sceKernelSetThreadContextForVM")]
    [Hle("sceKernelSetThreadContextForVM")]
    private int SetContext(int uid, uint cpuInfo, uint vfpInfo)
    {
        GuestThread? thread = Target(uid);
        if (thread == null)
        {
            return SceError.UNKNOWN_THREAD_ID;
        }

        if (thread.SuspendCount == 0)
        {
            return ERR_NOT_SUSPENDED;
        }

        CpuState* state = thread.Core.State;
        if (cpuInfo != 0)
        {
            for (int i = 0; i < 16; i++)
            {
                state->R[i] = GuestMemory.R32(cpuInfo + 8 + (uint)i * 4);
            }

            // the user-visible CPSR bits (flags, IT, T) as the context gives them; a pc with bit 0 set enters Thumb,
            // the way a runtime redirects a faulting thread to its (Thumb) exception handler
            state->Cpsr = GuestMemory.R32(cpuInfo + 4);
            if ((state->R[15] & 1) != 0)
            {
                state->Thumb = 1;
                state->R[15] &= ~1u;
            }
        }

        if (vfpInfo != 0)
        {
            state->Fpscr = GuestMemory.R32(vfpInfo + 4);
            GuestMemory.Span(vfpInfo + 8, 256).CopyTo(new Span<byte>(state->D, 256));
        }

        if (cpuInfo != 0)
        {
            NoteContextAccess(thread, set: true);
        }

        return 0;
    }
}
