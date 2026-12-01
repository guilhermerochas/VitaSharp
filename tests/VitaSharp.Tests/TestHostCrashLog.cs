using System.Runtime.CompilerServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The test host installs the native crash logs too: a test that ends the host in native code (an access violation in
/// a driver or in the generated code, the 0x5xxxxxxx alias-window fault of 27/11/2026) left only "Test host process
/// crashed" with no address. Windows x64: <see cref="NativeCrashLog"/>, its FATAL lines also on the standard error,
/// which the test runner prints with the crash. Linux and macOS: <see cref="NativeCrashRecord"/>, whose handler writes
/// its "FATAL native exception (crash record)" line to the standard error itself on a fatal fault. Its record file is
/// read by the next start of a front-end, which a test host never has: it is mapped in a folder of the host's own in
/// the temporary folder and unlinked at once (the mapping stays the handler's page), so nothing is left behind.
/// </summary>
internal static class TestHostCrashLog
{
    /// <summary>The folder the test host's crash record is opened in (deleted right after), per process.</summary>
    internal static string RecordFolder { get; } = Path.Combine(Path.GetTempPath(), $"vitasharp-testhost-crash-{Environment.ProcessId}");

    [ModuleInitializer]
    internal static void Initialize()
    {
        NativeCrashLog.AlsoToStandardError = true;
        NativeCrashLog.Install();
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        NativeCrashRecord.Open(RecordFolder);
        try
        {
            File.Delete(Path.Combine(RecordFolder, NativeCrashRecord.FileName));
            Directory.Delete(RecordFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"test host crash record folder not removed: {e.Message}");
        }
    }
}
