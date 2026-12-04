using System.Runtime.InteropServices;

namespace VitaSharp.Core.Util;

/// <summary>
/// The CET mitigations Windows applies to this process (the log's first lines and the F8 capture's context.txt). With
/// SetContextIpValidation on, Windows ends a process whose thread is resumed at an address it does not accept:
/// 0xC0000409 with FAST_FAIL_SET_CONTEXT_DENIED, which runs no handler and leaves nothing in the log. The desktop
/// executable is built without CET (CETCompat in VitaSharp.Desktop.csproj); this line says what Windows really applied.
/// </summary>
public static partial class HostProcessMitigations
{
    private const int ProcessUserShadowStackPolicy = 15;
    private const uint EnableUserShadowStack = 1 << 0;
    private const uint SetContextIpValidation = 1 << 2;

    /// <summary>The policy of this process as a log line; null outside Windows, where it does not exist.</summary>
    public static string? Line()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        // Windows versions without CET refuse the query
        uint flags = 0;
        bool read = GetProcessMitigationPolicy(GetCurrentProcess(), ProcessUserShadowStackPolicy, ref flags, sizeof(uint)) != 0;
        return Format(read ? flags : null);
    }

    /// <summary>The line for the flags of PROCESS_MITIGATION_USER_SHADOW_STACK_POLICY (null: not readable).</summary>
    internal static string Format(uint? flags)
    {
        if (flags is not { } policy)
        {
            return "Host process CET: not readable on this Windows";
        }

        return $"Host process CET: shadow stack {OnOff(policy, EnableUserShadowStack)}, SetContextIpValidation {OnOff(policy, SetContextIpValidation)}";
    }

    private static string OnOff(uint flags, uint flag)
    {
        return (flags & flag) != 0 ? "on" : "off";
    }

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessMitigationPolicy(nint process, int policy, ref uint buffer, nuint length);
}
