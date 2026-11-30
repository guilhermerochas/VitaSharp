using System.Runtime.InteropServices;

namespace VitaSharp.Core.Cpu.Native;

/// <summary>Linux kernel struct sigaction (rt_sigaction, arm64 and x86-64 alike): handler, flags, restorer, mask (8 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct KernelSigaction
{
    public ulong Handler, Flags, Restorer, Mask;
}

/// <summary>
/// The Linux signal actions as the kernel keeps them (rt_sigaction), read and written by the machine-code signal
/// handlers' installers (<see cref="HostFaultSignals"/>, <see cref="Util.NativeCrashRecord"/>). The tests replace the
/// kernel with a table (<see cref="s_testTable"/>), so the order of the handlers' chain is checked on every host.
/// </summary>
internal static unsafe partial class KernelSignalActions
{
    /// <summary>Linux SIGSEGV.</summary>
    internal const int Sigsegv = 11;

    internal const ulong SaSiginfo = 4, SaOnstack = 0x0800_0000, SaRestorer = 0x0400_0000;

    /// <summary>Tests: the actions by signal number in place of the kernel's (null: the kernel).</summary>
    internal static KernelSigaction[]? s_testTable;

    private static long SysRtSigaction => RuntimeInformation.ProcessArchitecture == Architecture.X64 ? 13 : 134;

    /// <summary>The current action of <paramref name="signal"/> (false: it could not be read).</summary>
    internal static bool Get(int signal, out KernelSigaction action)
    {
        if (s_testTable is { } table)
        {
            action = table[signal];
            return true;
        }

        KernelSigaction old = default;
        bool ok = syscall(SysRtSigaction, signal, null, &old, 8) == 0;
        action = old;
        return ok;
    }

    /// <summary>Makes <paramref name="action"/> the action of <paramref name="signal"/> (false: refused).</summary>
    internal static bool Set(int signal, in KernelSigaction action)
    {
        if (s_testTable is { } table)
        {
            table[signal] = action;
            return true;
        }

        KernelSigaction copy = action;
        return syscall(SysRtSigaction, signal, &copy, null, 8) == 0;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static partial long syscall(long number, long a, void* b, void* c, long d);
}
