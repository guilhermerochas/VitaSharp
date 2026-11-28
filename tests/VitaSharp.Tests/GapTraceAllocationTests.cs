using VitaSharp.Core.Hle;
using VitaSharp.Core.Kernel;
using VitaSharp.Core.Util;
using Xunit;

namespace VitaSharp.Tests;

/// <summary>
/// The gap trace (VITASHARP_GAP_TRACE) probes every HLE entry and return of the threads it traces, so its probe must
/// not allocate: on Android it read /proc/self/stat with File.ReadAllText and split the line at each probe, ~20-30 KB
/// per HLE call, and Dead Space ran at 5-53 MB per frame with it on (a young GC every ~20 ms, 25% of the time paused:
/// the very mixer timing the trace was there to measure was the GC's). Without the trace the same scenes ran at
/// 10-12 KB per frame.
/// </summary>
[Collection("guest")]
public sealed class GapTraceAllocationTests(GuestMemoryFixture fixture) : IDisposable
{
    private const int Calls = 1000;
    private const string Stat = "1234 (Thread (pool) 1) S 1 1234 1234 0 -1 4194560 5000 77 42 3 10 20 0 0 20 0 30 0\n";
    private readonly HleHarness _harness = new(fixture, "gap-trace-alloc");

    public void Dispose()
    {
        GuestThread.SetGapTraceRange(0, 0);
        _harness.Dispose();
    }

    [Fact]
    public void ReadingTheStatLineAllocatesNothing()
    {
        string path = Path.Combine(_harness.Root, "stat");
        File.WriteAllText(path, Stat);
        // shared for writing, as procfs is: the test rewrites the file under the open handle
        using Microsoft.Win32.SafeHandles.SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(5042, HostCosts.ReadProcStatFaults(handle));
        using (var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        {
            writer.Write(System.Text.Encoding.ASCII.GetBytes(Stat.Replace(" 5000 ", " 6000 ", StringComparison.Ordinal)));
        }

        Assert.Equal(6042, HostCosts.ReadProcStatFaults(handle)); // every read is a new one, from offset 0

        long before = GC.GetAllocatedBytesForCurrentThread();
        long sum = 0;
        for (int i = 0; i < Calls; i++)
        {
            sum += HostCosts.ReadProcStatFaults(handle);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(6042L * Calls, sum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ParsingFindsTheFaultFieldsInEveryLayout()
    {
        Assert.Equal(5042, HostCosts.ParseProcStatFaults(Stat));
        Assert.Equal(5042, HostCosts.ParseProcStatFaults(Stat.Replace(" ", "  ", StringComparison.Ordinal))); // runs of blanks
        Assert.Equal(5042, HostCosts.ParseProcStatFaults(Stat.TrimEnd('\n')));
        Assert.Equal(-1, HostCosts.ParseProcStatFaults("1234 (x) S 1 2 3 4 5 6 7 8\n")); // ends before majflt
        Assert.Equal(-1, HostCosts.ParseProcStatFaults("1234 (x) S 1 2 3 4 5 6 x 8 9\n")); // minflt not a number
        Assert.Equal(-1, HostCosts.ParseProcStatFaults("1234 x S 1 2 3 4 5 6 7 8 9\n")); // no command name
    }

    [Fact]
    public void ProbesAtEveryHleEntryAndReturnAllocateNothing()
    {
        var function = new HleFunction { Nid = 0, Name = "sceTestProbe", Library = "test" };
        long allocated = -1;
        long pageFaults = 0;
        _harness.OnGuest(thread =>
        {
            GuestThread.SetGapTraceRange(thread.Uid, thread.Uid);
            thread.SilenceGapTraceLines(); // a slow stretch on a loaded machine logs a line: the probes are tested
            pageFaults = HostCosts.ProcessPageFaults(); // opens the stat file once (Linux, Android)
            thread.GapTraceEntry(function.Name);
            thread.GapTraceReturn(function);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
            {
                thread.GapTraceEntry(function.Name);
                thread.GapTraceReturn(function);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        });

        Assert.True(OperatingSystem.IsMacOS() || pageFaults >= 0, "the page faults are read on Windows, Linux and Android");
        Assert.Equal(0, allocated);
    }
}
