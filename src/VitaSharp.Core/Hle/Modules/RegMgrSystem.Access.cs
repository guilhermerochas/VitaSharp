using System.Text;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Memory;
using VitaSharp.Core.Util;

namespace VitaSharp.Core.Hle.Modules;

/// <summary>
/// Who may call SceRegMgr and SceRegMgrService. Every syscall of the two libraries (SceRegistryMgr FW 3.74, 0x8100C5B4 to
/// 0x8100D730: keys, key lists, callbacks, reset, backup, regions) asks ksceSblACMgrIsSystemProgram about the calling
/// process before it reads an argument, and answers 0x80010058 unless that is 1; no key is open to everyone. Only
/// sceRegMgrIsBlueScreen answers anyone (its result is masked to 0 or 1). SceRegMgrForGame and SceRegMgrForSDK, by system
/// parameter id, have no such check, and the kernel's SceRegMgrForDriver twins have none either.
/// </summary>
public sealed partial class RegMgrSystem
{
    /// <summary>The syscalls' answer to a caller that is not a system program.</summary>
    internal const int ErrNotSystemProgram = unchecked((int)0x80010058);

    /// <summary>The longest part of a registry path the refusal's log line shows.</summary>
    private const int LoggedPathLength = 0x80;

    /// <summary>
    /// The check at the start of every gated syscall. A refusal is logged once per program, call and key, with who called; only
    /// the key's name is read (never a value), and without trusting the pointers, which the firmware has not looked at yet.
    /// </summary>
    internal bool RefusesCaller(string function, uint category = 0, uint name = 0)
    {
        if (Emu.Access.IsSystemProgram || CalledByKernel())
        {
            return false;
        }

        string key = LoggedPath(category, name);
        Log.WarnOnce($"regmgr-refused-{Emu.TitleId}-{function}-{key}",
            $"SceRegMgr: {function}({key}) refused with 0x{ErrNotSystemProgram:X8}: the caller is not a system program (authority ID 0x{Emu.Access.AuthorityId:X16}, called from {CallerDescription()})");
        return true;
    }

    /// <summary>The call comes from kernel code: a SceRegMgrForDriver export, which shares its NID (and so its HLE
    /// function) with the syscall but checks nobody. A kernel thread, or kernel code on a user thread (a plugin's hook).</summary>
    private static unsafe bool CalledByKernel()
    {
        if (GuestThread.Current is not { } thread)
        {
            return false;
        }

        return thread.KernelMode || KernelSpace.IsKernelOwned(thread.Core.State->R[14] & ~1u);
    }

    private static string LoggedPath(uint category, uint name)
    {
        var path = new StringBuilder();
        AppendMapped(path, category);
        if (name != 0)
        {
            if (path.Length > 0 && path[^1] != '/')
            {
                path.Append('/');
            }

            AppendMapped(path, name);
        }

        return path.ToString();
    }

    private static void AppendMapped(StringBuilder path, uint address)
    {
        for (uint i = 0; address != 0 && i < LoggedPathLength && GuestMemory.IsMapped(address + i); i++)
        {
            byte character = GuestMemory.Read<byte>(address + i);
            if (character == 0)
            {
                return;
            }

            path.Append(character is >= 0x20 and < 0x7F ? (char)character : '?');
        }
    }
}
