using System.Text;
using VitaSharp.Core.Cpu.Native;
using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>What the launcher writes into the log of a game process that died (<see cref="NativeCrashRecord.ReportProcessEnd"/>).</summary>
public sealed class ProcessEndRecordTests : IDisposable
{
    private const string Cet = "Host process CET: shadow stack on, SetContextIpValidation on";
    private const int FastFail = unchecked((int)0xC0000409);
    private const uint Windows = NativeCrashRecord.OsWindows, Linux = NativeCrashRecord.OsLinux, Mac = NativeCrashRecord.OsMac;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vitasharp-processend-" + Guid.NewGuid().ToString("N"));
    private readonly string _log;

    public ProcessEndRecordTests()
    {
        Directory.CreateDirectory(_root);
        _log = Path.Combine(_root, "last.log");
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    /// <summary>The record of a Windows session that died, its last host fault's thread still being resumed.</summary>
    private static byte[] Record(int processId, string mitigations)
    {
        byte[] file = new byte[NativeCrashRecord.FileBytes];
        BitConverter.GetBytes(NativeCrashRecord.RecordMagic).CopyTo(file, NativeCrashRecord.OffMagic);
        BitConverter.GetBytes(NativeCrashRecord.RecordVersion).CopyTo(file, NativeCrashRecord.OffVersion);
        BitConverter.GetBytes(Windows).CopyTo(file, NativeCrashRecord.OffOs);
        BitConverter.GetBytes(processId).CopyTo(file, NativeCrashRecord.OffPid);
        BitConverter.GetBytes(1u).CopyTo(file, NativeCrashRecord.OffRunning);
        Encoding.UTF8.GetBytes(mitigations).CopyTo(file, NativeCrashRecord.OffMitigations);
        BitConverter.GetBytes(1L).CopyTo(file, NativeCrashRecord.LedgerOffset);
        BitConverter.GetBytes(1u).CopyTo(file, NativeCrashRecord.LedgerOffset + HostFaultLedger.EntriesOffset + HostFaultLedger.OffNumber);
        return file;
    }

    private string RecordPath => Path.Combine(_root, NativeCrashRecord.FileName);

    /// <summary>A fast fail has the same exit code for every reason: the refused address change is named only when Windows
    /// refuses them in that process and it died during one.</summary>
    [Theory]
    [InlineData(Cet, "exit code 0xC0000409 (fast fail, FAST_FAIL_SET_CONTEXT_DENIED)")]
    [InlineData("Host process CET: shadow stack off, SetContextIpValidation off", "exit code 0xC0000409 (fast fail)")]
    public void TheRecordNamesTheFastFail(string mitigations, string expected)
    {
        File.WriteAllBytes(RecordPath, Record(77, mitigations));
        File.WriteAllText(_log, "a line cut in the mid");
        Assert.Equal(["FATAL the game process ended without \"Process exit\": " + expected, mitigations], NativeCrashRecord.ReportProcessEnd(_log, 77, FastFail));
        string[] log = File.ReadAllLines(_log);
        Assert.Equal("a line cut in the mid", log[0]);
        Assert.StartsWith("FATAL the game process ended", log[1]);

        List<string> next = NativeCrashRecord.PreviousSessionReport(File.ReadAllBytes(RecordPath), out _);
        Assert.Contains("previous session's " + expected, next);
        Assert.Contains("previous session's " + mitigations, next);
    }

    /// <summary>Exit code 0, and any code of a session that exited in order (a missing license), add nothing.</summary>
    [Fact]
    public void AnOrderlyEndWritesNothing()
    {
        byte[] file = Record(77, Cet);
        file[NativeCrashRecord.OffRunning] = 0;
        File.WriteAllBytes(RecordPath, file);
        File.WriteAllText(_log, NativeCrashRecord.OrderlyExit + " 10\n");
        Assert.Empty(NativeCrashRecord.ReportProcessEnd(_log, 77, 0));
        Assert.Empty(NativeCrashRecord.ReportProcessEnd(_log, 77, 3));
        Assert.Empty(NativeCrashRecord.ReportProcessEnd(_log, 78, 3)); // no record of that process: its log says it
        Assert.Equal(NativeCrashRecord.OrderlyExit + " 10\n", File.ReadAllText(_log));
    }

    /// <summary>No record of the process: the ends of its log, here 64 MB with the game's log still open elsewhere, are read
    /// and nothing else of it; the user's folder does not come out.</summary>
    [Fact]
    public void WithoutARecordTheLastLinesComeFromTheLog()
    {
        File.WriteAllBytes(RecordPath, Record(77, Cet)); // another process's
        using (FileStream big = new(_log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            big.Write(Encoding.UTF8.GetBytes($"[12:00:00.000] [Info ] [1] {Cet}\r\n"));
            big.SetLength(64L << 20);
            big.Position = big.Length;
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            big.Write(Encoding.UTF8.GetBytes("\r\n" + string.Join("\r\n", Enumerable.Range(1, 20).Select(i => $"line {i} in {home}")) + "\r\n"));
            big.Flush();

            long before = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(["FATAL the game process ended without \"Process exit\": exit code " + NativeCrashRecord.DescribeExitCode(FastFail, NativeCrashRecord.HostOs, false), Cet],
                NativeCrashRecord.ReportProcessEnd(_log, 78, FastFail));
            Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 8 << 20, "the whole log was read");
        }

        string[] end = NativeCrashRecord.ReadLogPart(_log, fromEnd: true);
        Assert.Equal(16, end.Count(line => line.StartsWith("| line ", StringComparison.Ordinal)));
        Assert.StartsWith("| line 20 in <", end[^1]);
        Assert.Equal(Record(77, Cet), File.ReadAllBytes(RecordPath));
    }

    [Fact]
    public void AnEmptyAMissingOrAClosedLogIsNoError()
    {
        File.WriteAllText(_log, "");
        Assert.Single(NativeCrashRecord.ReportProcessEnd(_log, 78, FastFail));
        Assert.Contains("(oldest first): none", File.ReadAllText(_log));
        Assert.Single(NativeCrashRecord.ReportProcessEnd(Path.Combine(_root, "no folder", "last.log"), 78, FastFail));
        using (new FileStream(_log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Single(NativeCrashRecord.ReportProcessEnd(_log, 78, FastFail));
        }

        File.SetAttributes(_log, FileAttributes.ReadOnly);
        Assert.Single(NativeCrashRecord.ReportProcessEnd(_log, 78, FastFail));
        File.SetAttributes(_log, FileAttributes.Normal);
    }

    [Theory]
    [InlineData(FastFail, Windows, "0xC0000409 (fast fail)")]
    [InlineData(unchecked((int)0xC0000005), Windows, "0xC0000005 (access violation)")]
    [InlineData(unchecked((int)0xE0434352), Windows, "0xE0434352 (unhandled .NET exception)")]
    [InlineData(unchecked((int)0xC0001234), Windows, "0xC0001234 (native exception)")]
    [InlineData(-1, Windows, "0xFFFFFFFF (ended by force)")]
    [InlineData(57, Windows, "57")]
    [InlineData(139, Linux, "139 (SIGSEGV)")]
    [InlineData(134, Linux, "134 (SIGABRT)")]
    [InlineData(138, Mac, "138 (SIGBUS)")]
    [InlineData(57, Linux, "57")]
    public void AnExitCodeInWords(int exitCode, uint os, string expected)
    {
        Assert.Equal(expected, NativeCrashRecord.DescribeExitCode(exitCode, os, setContextDenied: false));
    }
}
