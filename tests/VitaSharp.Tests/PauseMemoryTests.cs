using VitaSharp.Core.Util;

namespace VitaSharp.Tests;

/// <summary>
/// The "Emulation resumed" line's memory part (Util/PauseMemory.cs): FIFA 13 on the phone, back from another app, had
/// 140 MB of managed allocations and young GCs 4-14 times slower than before in the window of the resume, and the log
/// could not say whether the memory went during the pause nor whether Android had swapped the process out.
/// </summary>
public sealed class PauseMemoryTests
{
    private const string Stat = "12345 (Thread (1) x) S 1 12345 0 0 -1 4194624 250000 0 1834 0 900 300 0 0 10 -10 129 0 100 0 0";
    private const string Status = "Name:\tio.github.vitasharp\nVmRSS:\t 1894000 kB\nVmSwap:\t   46080 kB\nThreads:\t129\n";

    [Fact]
    public void TheProcessFilesGiveTheMajorFaultsAndTheSwap()
    {
        Assert.Equal(1834, PauseMemory.MajorFaults(Stat));
        Assert.Equal(46080, PauseMemory.SwapKb(Status));
        Assert.Equal(-1, PauseMemory.MajorFaults("garbage"));
        Assert.Equal(-1, PauseMemory.SwapKb("Name:\tx\n"));
    }

    [Fact]
    public void TheLineSaysWhatThePauseAllocatedAndWhatWasSwappedOut()
    {
        var atPause = new PauseMemory.Sample(1216L << 20, 353L << 20, 97, 40, 13, 1000, 0);
        var now = new PauseMemory.Sample(1356L << 20, 434L << 20, 97, 40, 13, 5200, 46080);
        Assert.Equal("; during the pause: managed allocations +140.0 MB, heap 353 -> 434 MB, GCs gen0 +0 gen1 +0 gen2 +0; process: major page faults +4200, swapped out 0 -> 45 MB",
            PauseMemory.Describe(atPause, now));
    }

    /// <summary>Windows and macOS have no /proc: the process part is left out.</summary>
    [Fact]
    public void WithoutTheProcessFilesOnlyTheManagedPart()
    {
        var atPause = new PauseMemory.Sample(100L << 20, 50L << 20, 1, 0, 0, -1, -1);
        var now = new PauseMemory.Sample(101L << 20, 50L << 20, 2, 0, 0, -1, -1);
        Assert.Equal("; during the pause: managed allocations +1.0 MB, heap 50 -> 50 MB, GCs gen0 +1 gen1 +0 gen2 +0", PauseMemory.Describe(atPause, now));
    }
}
