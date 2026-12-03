using System.Runtime.InteropServices;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// A native crash leaves a FATAL line in the log and a clear exit code (<see cref="NativeCrashLog"/>). Headless runs from
/// a state died with nothing in the log (native heap corruption from a driver's thread-exit callback, 25/11/2026): only
/// the Windows Application Error event told what happened. The front-end runs as a child process that crashes on
/// purpose (<see cref="EnvVars.DebugNativeCrash"/>) right after its log opens.
/// </summary>
public sealed class NativeCrashLogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-crashlog-" + Guid.NewGuid().ToString("N"));

    public NativeCrashLogTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private (DesktopProcess.Result Result, string Log) CrashWith(string kind)
    {
        string log = Path.Combine(_root, kind + ".log");
        var env = new Dictionary<string, string> { [EnvVars.DebugNativeCrash] = kind };
        DesktopProcess.Result r = DesktopProcess.Run(_root, ["run", _root, "--headless", "--frames=1", $"--log={log}"], timeoutMs: 120_000, env: env, softwareVulkan: false);
        return (r, File.Exists(log) ? ReadShared(log) : "");
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>Native heap corruption (ntdll raises 0xC0000374 where it detects it, here in RtlFreeHeap like the
    /// driver's callback did): the handler's line with the code, then the detail with the module and the thread's
    /// name, and the process ends with that code.</summary>
    [WindowsX64Fact]
    public void HeapCorruptionLeavesAFatalLineAndItsExitCode()
    {
        (DesktopProcess.Result r, string log) = CrashWith("heap");
        Assert.Contains("ending the process with a native crash", log);
        Assert.Contains("FATAL native exception 0xC0000374 (native heap corruption)", log);
        Assert.Contains("exit code 0xC0000374", log);
        Assert.Matches(@"FATAL native exception detail: ntdll\.dll\+0x[0-9A-F]+ on thread \d+ 'crash self-test'", log);
        Assert.DoesNotContain("did not crash", log);
        Assert.Equal(unchecked((int)0xC0000374), r.ExitCode);
    }

    /// <summary>An access violation in native code reached through P/Invoke (the renderer disposed under the GPU
    /// worker: 0xC0000005 in vkResetCommandPool, 25/11/2026) leaves the FATAL lines too; the managed null reference
    /// caught before it (an access violation the runtime turns into a NullReferenceException) is not reported.</summary>
    [WindowsX64Fact]
    public void AnAccessViolationInNativeCodeLeavesAFatalLineAndAManagedNullReferenceDoesNot()
    {
        (DesktopProcess.Result r, string log) = CrashWith("access");
        Assert.Contains("a null reference in managed code was caught", log);
        Assert.Contains("FATAL native exception 0xC0000005 (access violation)", log);
        Assert.Contains("unless the native code handles it, the process ends with exit code 0xC0000005", log);
        Assert.Matches(@"FATAL native exception detail: ntdll\.dll\+0x[0-9A-F]+ on thread \d+ 'crash self-test'", log);
        Assert.Single(log.Split('\n'), l => l.Contains("FATAL native exception 0x", StringComparison.Ordinal));
        Assert.DoesNotContain("did not crash", log);
        Assert.NotEqual(0, r.ExitCode);
    }

    /// <summary>An access violation in the JIT's generated code (x64 backend) names where it is in the code arena, the
    /// guest block whose code holds it and the guest R15/Thumb of the state in rbx, as the Linux/Android/macOS record
    /// does; before, the Windows line had only the bare host address (no module: the arena is no DLL).</summary>
    [WindowsX64Fact]
    public void AnAccessViolationInGeneratedCodeNamesTheGuestBlockAndTheGuestPc()
    {
        (DesktopProcess.Result r, string log) = CrashWith("jit");
        Assert.Contains("FATAL native exception 0xC0000005 (access violation)", log);
        // the faulting load is 9 bytes into the block (push rbx; mov rbx, rcx; mov eax, 0xDEA0)
        Assert.Matches(@"FATAL native exception 0xC0000005 \(access violation\) at 0x[0-9A-F]+ \(generated code \+0x9, guest block 0x81000100 thumb \+0x9\) on thread \d+, guest R15=0x81000120 thumb \(state rbx=0x[0-9A-F]+\), guest r0=0xDEA0 r1=0x0 r2=0x0 r3=0x0 r4=0x0 r5=0x0 r6=0x0 r7=0x0 r8=0x0 r9=0x0 r10=0x0 r11=0x0 r12=0x0 sp=0x81FF0000 lr=0x81000111, block clean, rsp=0x[0-9A-F]+ rbp=0x[0-9A-F]+: unless the native code handles it", log);
        Assert.Matches(@"FATAL native exception detail: 0x[0-9A-F]+ \(generated code \+0x9, guest block 0x81000100 thumb \+0x9\) on thread \d+ 'crash self-test'", log);
        // the call chain from the crashing thread's CONTEXT starts at the faulting instruction of the block
        Assert.Matches(@"FATAL native exception call chain \(innermost first\): 0x[0-9A-F]+ \(generated code \+0x9, guest block 0x81000100 thumb \+0x9\)", log);
        Assert.DoesNotContain("block dirty", log);
        Assert.DoesNotContain("did not crash", log);
        Assert.NotEqual(0, r.ExitCode);
    }

    /// <summary>The guest rewrote a byte of the crashing block's code and nothing invalidated the block (self-modifying
    /// code the JIT missed): the line says "block dirty" with both hashes (Box64's dirty block), where the untouched
    /// block of the test above says "block clean".</summary>
    [WindowsX64Fact]
    public void AnAccessViolationInABlockWhoseGuestCodeChangedSaysTheBlockIsDirty()
    {
        (DesktopProcess.Result r, string log) = CrashWith("jit-dirty");
        Assert.Matches(@"guest block 0x81000100 thumb \+0x9\) on thread \d+, guest R15=0x81000120 thumb .* lr=0x81000111, block dirty \(guest code hash 0x[0-9A-F]{4} at compile, 0x[0-9A-F]{4} now: the guest code changed without the block being invalidated\), rsp=", log);
        Assert.DoesNotContain("block clean", log);
        Assert.NotEqual(0, r.ExitCode);
    }

    /// <summary>The report quotes the log's last lines (a ring of <see cref="Log.RecentLineCount"/>): the self-test's
    /// Info line written just before the crash is among them, after the FATAL lines.</summary>
    [WindowsX64Fact]
    public void TheCrashReportQuotesTheLastLogLines()
    {
        (_, string log) = CrashWith("jit");
        int quoted = log.IndexOf("FATAL last log lines before the crash (oldest first):", StringComparison.Ordinal);
        Assert.True(quoted >= 0, log);
        Assert.True(quoted > log.IndexOf("FATAL native exception detail:", StringComparison.Ordinal));
        string quote = log[quoted..];
        Assert.Contains("  | [", quote);
        Assert.Matches(@"  \| \[[0-9:.]+\] \[Info \] \[[^\]]+\] VITASHARP_DEBUG_NATIVE_CRASH=jit: the last line before the crash \(the report quotes it\)", quote);
    }

    [Fact]
    public void TheQuotedLinesAreOnePerLineOldestFirst()
    {
        string text = NativeCrashLog.FormatRecentLines(["a", "b"]);
        Assert.Equal($"FATAL last log lines before the crash (oldest first):{Environment.NewLine}  | a{Environment.NewLine}  | b", text);
        Assert.Equal("FATAL last log lines before the crash (oldest first): none", NativeCrashLog.FormatRecentLines([]));
    }

    /// <summary>The ring keeps the last <see cref="Log.RecentLineCount"/> lines in order, and reading it allocates
    /// nothing (it runs on the crash reporter).</summary>
    [Fact]
    public void TheLogRingKeepsTheLastLinesInOrder()
    {
        string tag = "ring-" + Guid.NewGuid().ToString("N");
        for (int i = 0; i < Log.RecentLineCount + 6; i++)
        {
            Log.Write(Log.Level, $"{tag} {i}");
        }

        string?[] lines = new string?[Log.RecentLineCount];
        long before = GC.GetAllocatedBytesForCurrentThread();
        int count = Log.CopyRecentLines(lines);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(Log.RecentLineCount, count);
        // other tests may log in parallel: ours are in order and end with the last one written
        int[] mine = lines.OfType<string>().Where(l => l.Contains(tag, StringComparison.Ordinal))
            .Select(l => int.Parse(l[(l.LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.NotEmpty(mine);
        Assert.Equal(Log.RecentLineCount + 5, mine[^1]);
        Assert.Equal(Enumerable.Range(mine[0], mine.Length), mine);
        Assert.Equal(1, Log.CopyRecentLines(lines.AsSpan(0, 1)));
    }

    /// <summary>The test host installs the log too (<see cref="TestHostCrashLog"/>), with the lines on the standard
    /// error, so a test that ends the host in native code says where in the runner's output.</summary>
    [WindowsX64Fact]
    public void TheTestHostInstallsTheCrashLog()
    {
        Assert.True(NativeCrashLog.Installed);
        Assert.True(NativeCrashLog.AlsoToStandardError);
    }

    [Fact]
    public void ALineInGeneratedCodeCarriesTheBlockAndTheGuestState()
    {
        string generated = NativeCrashRecord.FormatGenerated(0x2010, 0x81000101, 0x2000);
        Assert.Equal("(generated code +0x2010, guest block 0x81000100 thumb +0x10)", generated);
        Assert.Equal("(generated code +0x9000, guest block unknown)", NativeCrashRecord.FormatGenerated(0x9000, uint.MaxValue, 0));
        string state = NativeCrashRecord.FormatGuestState(0x81000104, 1, "rbx", 0x1F000) + ", rsp=0x7F0 rbp=0x7F8";
        Assert.Equal("FATAL native exception 0xC0000005 (access violation) at 0x7FF600002010 (generated code +0x2010, guest block 0x81000100 thumb +0x10) on thread 7, guest R15=0x81000104 thumb (state rbx=0x1F000), rsp=0x7F0 rbp=0x7F8: unless the native code handles it, the process ends with exit code 0xC0000005 (Windows Error Reporting records it as an Application Error)",
            NativeCrashLog.FormatLine(0xC0000005, 0x7FF6_0000_2010, null, 0, 7, null, generated, state));
    }

    /// <summary>The module lookup of the crash line works while another thread holds the loader lock (a thread crashing
    /// in a DLL's detach or thread-exit callback at process exit owns it): it names the image and its base without the
    /// loader. A contract test: GetModuleHandleExW/GetModuleFileNameW also pass it on Windows 11 24H2, the lookup is
    /// kept off the loader so no Windows version can block it.</summary>
    [WindowsX64Fact]
    public unsafe void TheModuleIsFoundWhileTheLoaderLockIsHeld()
    {
        nint kernel32 = NativeLibrary.Load("kernel32.dll");
        ulong export = (ulong)NativeLibrary.GetExport(kernel32, "SetEvent");
        (string? module, ulong moduleBase) = NativeCrashLog.ModuleOf(export);
        Assert.Equal((ulong)kernel32, moduleBase);
        Assert.EndsWith("kernel32.dll", module, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((null, 0UL), NativeCrashLog.ModuleOf(0x1000));

        using var locked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var lookedUp = new ManualResetEventSlim();
        (string? Module, ulong Base) underLock = (null, 0);
        int lockStatus = -1;
        int unlockStatus = -1;
        // both threads start before the lock is taken (a thread start needs the loader lock itself)
        var lookup = new Thread(() =>
        {
            locked.Wait();
            underLock = NativeCrashLog.ModuleOf(export + 1);
            lookedUp.Set();
        });
        var holder = new Thread(() =>
        {
            lockStatus = LdrLockLoaderLock(0, out _, out nuint cookie);
            locked.Set();
            release.Wait();
            unlockStatus = LdrUnlockLoaderLock(0, cookie);
        });
        lookup.Start();
        holder.Start();
        // a lookup through the loader blocks until the lock is released: it must end while the holder still has it
        // (the 60 s bound only ends a blocked lookup; a lookup that does not block takes microseconds)
        bool endedUnderLock = lookedUp.Wait(60_000);
        release.Set();
        holder.Join();
        lookup.Join();
        Assert.Equal(0, lockStatus);
        Assert.Equal(0, unlockStatus);
        Assert.True(endedUnderLock, "the module lookup waited for the loader lock");
        Assert.Equal(moduleBase, underLock.Base);
        Assert.Equal(module, underLock.Module);
    }

    [DllImport("ntdll.dll")]
    private static extern int LdrLockLoaderLock(uint flags, out uint disposition, out nuint cookie);

    [DllImport("ntdll.dll")]
    private static extern int LdrUnlockLoaderLock(uint flags, nuint cookie);

    [Fact]
    public void TheLineNamesTheCodeTheModuleAndTheThread()
    {
        string line = NativeCrashLog.FormatLine(0xC0000374, 0x7FFA80812000 + 0x6C, @"C:\drivers\igc64.dll", 0x7FFA80812000, 0x49A0, "save-state steps");
        Assert.Equal("FATAL native exception 0xC0000374 (native heap corruption) at igc64.dll+0x6C on thread 18848 'save-state steps': the process ends with exit code 0xC0000374 (Windows Error Reporting records it as an Application Error)", line);
        Assert.Equal("access violation", NativeCrashLog.Describe(0xC0000005));
        Assert.EndsWith(": unless the native code handles it, the process ends with exit code 0xC0000005 (Windows Error Reporting records it as an Application Error)",
            NativeCrashLog.FormatLine(0xC0000005, 0x1000, null, 0, 1, null));
        Assert.Equal("stack overflow", NativeCrashLog.Describe(0xC00000FD));
        Assert.Equal("native exception", NativeCrashLog.Describe(0xE0000001));
    }

    /// <summary>Off Windows x64 nothing is installed (the runtime owns the fault signals there); the Windows x64 case
    /// is the child-process tests above.</summary>
    [Fact]
    public void NothingIsInstalledOffWindowsX64()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            return;
        }

        Assert.False(NativeCrashLog.Install());
        Assert.False(NativeCrashLog.Installed);
    }
}

/// <summary>[Fact] for Windows x64 only (<see cref="NativeCrashLog"/>'s filters are x64 machine code and Windows APIs).</summary>
public sealed class WindowsX64FactAttribute : FactAttribute
{
    public WindowsX64FactAttribute()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            Skip = "native crash filters exist on Windows x64 only";
        }
    }
}
