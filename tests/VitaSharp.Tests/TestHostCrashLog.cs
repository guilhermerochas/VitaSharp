using System.Runtime.CompilerServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The test host installs the native crash log too (<see cref="NativeCrashLog"/>, Windows x64): a test that ends the
/// host in native code (an access violation in a driver or in the generated code, the 0x5xxxxxxx alias-window fault of
/// 27/11/2026) left only "Test host process crashed" with no address. The FATAL lines also go to the standard error,
/// which the test runner prints with the crash. Linux and macOS keep the runtime's own crash message: the record of
/// <see cref="NativeCrashRecord"/> is read by the next start of the same front-end, which a test host never has.
/// </summary>
internal static class TestHostCrashLog
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        NativeCrashLog.AlsoToStandardError = true;
        NativeCrashLog.Install();
    }
}
