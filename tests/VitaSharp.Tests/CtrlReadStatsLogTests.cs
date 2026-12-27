using VitaSharp.Core.Hle.Modules;
using VitaSharp.Core.Host;
using VitaSharp.Core.Util;
using static VitaSharp.Tests.HleHarness;

namespace VitaSharp.Tests;

/// <summary>
/// The "ctrl reads" line of every periodic summary (the log and the "Gravar tudo" capture): per process and port, the
/// n the last Read and Peek asked for and got and the unread samples the Reads skipped because their n was smaller,
/// so a capture shows how many samples a game got per read without the game.
/// </summary>
[Collection("guest")]
public sealed class CtrlReadStatsLogTests : IDisposable
{
    private sealed class NeutralInput : IInputBackend
    {
        public ControllerState GetController(int port) => ControllerState.Neutral;
        public IReadOnlyList<TouchPoint> GetTouches(bool back) => [];
    }

    private readonly HleHarness _harness;
    private readonly ControlledGuestClock _clock;
    private readonly Ctrl _ctrl;
    private readonly uint _buf;

    public CtrlReadStatsLogTests(GuestMemoryFixture fixture)
    {
        _harness = new HleHarness(fixture, "ctrlstats");
        _clock = ControlledGuestClock.Stop();
        _harness.Emu.Host.Input = new NeutralInput();
        _ctrl = _harness.Module<Ctrl>();
        _buf = _harness.Alloc(32 * 64);
        Vblanks(1);
    }

    public void Dispose()
    {
        _clock.Dispose();
        _harness.Dispose();
    }

    private void Vblanks(int count)
    {
        long target = VBlank.Count + count;
        while (VBlank.Count < target)
        {
            _clock.Advance(500);
        }
    }

    [Fact]
    public void TheLineCountsWhatEachReadAndPeekAskedForAndGot()
    {
        _harness.OnGuest(_ =>
        {
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 1u);
            Vblanks(3);
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 8u);
            Vblanks(3);
            Call(_ctrl, "sceCtrlReadBufferPositive", 0, _buf, 1u);
        });
        Call(_ctrl, "sceCtrlPeekBufferPositive", 0, _buf, 4u);

        Ctrl.CtrlReadStats stats = _ctrl.ReadStats(0);
        // the first read: 63 unread, 1 taken; the second: 3 of 3; the third: 1 of 3
        Assert.Equal((3L, 1u, 1, 62L + 2L), (stats.Reads, stats.ReadAsked, stats.ReadReturned, stats.SkippedBeyondCount));
        Assert.Equal((1L, 4u, 4), (stats.Peeks, stats.PeekAsked, stats.PeekReturned));
        Assert.Equal(default, _ctrl.ReadStats(1));
        string line = Assert.Single(_ctrl.ReadStatsLines());
        Assert.Contains("ctrl reads ", line, StringComparison.Ordinal);
        Assert.Contains(" port 0: Read n asked 1, returned 1 (last; 3 reads), Peek n asked/returned 4/4 (1 peeks), samples skipped beyond n 64", line, StringComparison.Ordinal);
    }
}
