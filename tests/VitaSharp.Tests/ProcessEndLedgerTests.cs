using VitaSharp.Core.Capture;
using VitaSharp.Core.Kernel;

namespace VitaSharp.Tests;

/// <summary>
/// The record of why each process ended (F8 capture "process-end:", report.txt "Process ends"): the line format, the
/// ring of the last ends and the requester off a guest thread. The paths that record (exit, kill by name, the shell's
/// destroy) are in <see cref="ProcessExitTests"/> and <see cref="ProcessEndThreadTests"/>.
/// </summary>
public sealed class ProcessEndLedgerTests
{
    [Fact]
    public void AnExitKeepsItsStatusAndAKillSaysItHasNone()
    {
        var ledger = new ProcessEndLedger();

        string exit = ledger.Record("TEST00001 (pid 0x40010003)", "exited (0x5)", 5, "thread 'main'");
        string kill = ledger.Record("TEST00002 (pid 0x40010005)", "ended by ksceAppMgrKillProcess", null, "thread 'x'");

        Assert.Equal("TEST00001 (pid 0x40010003) exited (0x5); status 0x00000005; asked by thread 'main'", exit);
        Assert.Equal("TEST00002 (pid 0x40010005) ended by ksceAppMgrKillProcess; killed (no status); asked by thread 'x'", kill);
        Assert.Equal([ProcessEndLedger.Prefix + exit, ProcessEndLedger.Prefix + kill], ledger.Lines());
        Assert.Equal(2, ledger.Recorded);
    }

    [Fact]
    public void OnlyTheLastEndsAreKeptAndTheOlderOnesAreCounted()
    {
        var ledger = new ProcessEndLedger();
        int total = ProcessEndLedger.Kept + 3;
        for (int i = 0; i < total; i++)
        {
            ledger.Record($"P{i}", "exited (0x0)", 0, "the host (no guest thread)");
        }

        List<string> lines = ledger.Lines();

        Assert.Equal(ProcessEndLedger.Kept + 1, lines.Count);
        Assert.Equal(ProcessEndLedger.Prefix + "(3 earlier ends not kept)", lines[0]);
        Assert.StartsWith(ProcessEndLedger.Prefix + "P3 exited", lines[1]);
        Assert.StartsWith(ProcessEndLedger.Prefix + $"P{total - 1} exited", lines[^1]);
    }

    [Fact]
    public void NoEndMeansNoLineAndNoSection()
    {
        Assert.Empty(new ProcessEndLedger().Lines());
        Assert.Empty(CaptureAnalyzer.ProcessEndsSection(["where: x", "screen: y"]));
    }

    [Fact]
    public void AnEndOffAGuestThreadIsAskedByTheHost()
    {
        Assert.Equal("the host (no guest thread)", ProcessEndLedger.DescribeRequester(null));
    }
}
